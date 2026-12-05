using FluentAssertions;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xbim.Common;
using Xbim.Common.Model;
using Xbim.Ifc;
using Xbim.Ifc4.Interfaces;
using Xbim.Ifc4.MeasureResource;
using Xunit;
using Xunit.Abstractions;

namespace Xbim.IO.SQLite.Tests
{
    public class InverseCachingTests
    {
        private readonly ITestOutputHelper output;

        public InverseCachingTests(ITestOutputHelper output)
        {
            this.output = output;
        }

        [Fact]
        public void Should_return_all_property_sets()
        {
            var model = GivenModelIFC4()
                .WithProperties(50, 10, 10)
                .OpenAsSQLiteDb();

            var w = Stopwatch.StartNew();
            var countA = CountPropertySetsFromProducts(model);
            var timeA = w.Elapsed;

            w.Restart();
            using var ic = model.BeginInverseCaching();
            var countB = CountPropertySetsFromProducts(model);
            var timeB = w.Elapsed;

            output.WriteLine($"Inverse cashing is {(timeA.Ticks / (double)timeB.Ticks):N0} times faster");
            countA.Should().Be(500);
            countB.Should().Be(500);
            timeA.Ticks.Should().BeGreaterThan(timeB.Ticks * 30);
        }

        [Fact]
        public void Should_return_same_relations_both_directions()
        {
            var model = GivenModelIFC4()
                .WithProperties(100, 10, 10)
                .OpenAsSQLiteDb();
            using var ic = model.BeginInverseCaching();
            var countA = CountPropertySetsFromProducts(model);
            var countB = CountWallsFromPropertySets(model);
            var countC = CountWallsFromPropertySets(model);
            var countD = CountPropertySetsFromProducts(model);

            countA.Should().Be(1000);
            countB.Should().Be(1000);
            countC.Should().Be(1000);
            countD.Should().Be(1000);
        }

        [Fact]
        public void Should_work_with_products_with_no_relations()
        {
            var model = GivenModelIFC4()
                .WithProperties(100, 10, 10)
                .AndWithoutProperties(20)
                .OpenAsSQLiteDb();
            using var ic = model.BeginInverseCaching();
            var countA = CountPropertySetsFromProducts(model);
            var countB = CountWallsFromPropertySets(model);

            countA.Should().Be(1000);
            countB.Should().Be(1000);
        }

        [Fact]
        public void Should_work_with_interfaces()
        {
            var model = GivenModelIFC2x3()
                .WithProperties(10, 10, 10)
                .OpenAsSQLiteDb();
            
            using var ic = model.BeginInverseCaching();
            var countA = CountPropertySetsFromProducts(model);

            countA.Should().Be(100);
        }

        private static long CountPropertySetsFromProducts(IModel model)
        {
            var count = 0;
            foreach (var product in model.Instances.OfType<IIfcProduct>())
            {
                count += product.IsDefinedBy.SelectMany(r => r.RelatingPropertyDefinition.PropertySetDefinitions).Count();
            }
            return count;
        }

        private static long CountWallsFromPropertySets(IModel model)
        {
            var count = 0;
            foreach (var pset in model.Instances.OfType<IIfcPropertySet>())
            {
                count += pset.DefinesOccurrence.SelectMany(r => r.RelatedObjects).Count();
            }
            return count;
        }

        private static IModel GivenModelIFC4()
        {
            return new StepModel(new Ifc4.EntityFactoryIfc4());
        }

        private static IModel GivenModelIFC2x3()
        {
            return new StepModel(new Ifc2x3.EntityFactoryIfc2x3());
        }
    }

    internal static class TestExtensions
    {
        public static SqliteModel OpenAsSQLiteDb(this IModel model)
        {
            var ifcFileName = Guid.NewGuid().ToString() + ".ifc";
            using (var file = File.Create(ifcFileName))
                model.SaveAsIfc(file);


            var sqlModel = new SqliteModel();
            sqlModel.Open(Guid.NewGuid().ToString() + ".db");
            using (var file = File.OpenRead(ifcFileName))
                sqlModel.ImportStep21(file);

            File.Delete(ifcFileName);

            sqlModel.BeginTypeCaching();
            return sqlModel;
        }

        public static IModel AndWithoutProperties(this IModel model, int wallsWithoutProperties)
        {
            using var txn = model.BeginTransaction("Model with properties");
            var c = new EntityCreator(model);
            for (int wi = 0; wi < wallsWithoutProperties; wi++)
            {
                var wall = c.Wall(w =>
                {
                    w.GlobalId = Guid.NewGuid();
                });
            }
            txn.Commit();
            return model;
        }

        public static IModel WithProperties(this IModel model, int walls, int psets, int props)
        {
            using var txn = model.BeginTransaction("Model with properties");
            var c = new EntityCreator(model);
            for (int wi = 0; wi < walls; wi++)
            {
                var wall = c.Wall(w =>
                {
                    w.GlobalId = Guid.NewGuid();
                });
                for (int psi = 0; psi < psets; psi++)
                {
                    c.RelDefinesByProperties(r =>
                    {
                        r.RelatedObjects.Add(wall);
                        r.RelatingPropertyDefinition = c.PropertySet(ps =>
                        {
                            ps.Name = $"PSet #{psi + 1}";
                            for (int pi = 0; pi < props; pi++)
                            {
                                ps.HasProperties.Add(c.PropertySingleValue(p =>
                                {
                                    p.Name = $"Property #{pi + 1}";
                                    p.NominalValue = new IfcLabel($"Property value {pi + 1}");
                                }));
                            }

                        });
                    });
                }
            }
            txn.Commit();
            return model;
        }
    }
}
