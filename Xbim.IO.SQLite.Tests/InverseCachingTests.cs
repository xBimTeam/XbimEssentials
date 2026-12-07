using FluentAssertions;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xbim.Common;
using Xbim.Common.Model;
using Xbim.Ifc;
using Xbim.Ifc4.Interfaces;
using Xbim.Ifc4.Kernel;
using Xbim.Ifc4.MeasureResource;
using Xbim.Ifc4.SharedBldgElements;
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

            output.WriteLine($"Inverse traversal: indexed {timeA}, cached {timeB}");
            countA.Should().Be(500);
            countB.Should().Be(500);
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

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void Cache_hits_apply_predicates_and_reuse_activated_relations(bool withEntityCache, bool indexed)
        {
            using var model = new SqliteModel();
            model.Open();
            int wallLabel;
            int firstLabel;
            int secondLabel;
            using (var transaction = model.BeginTransaction())
            {
                var wall = model.Instances.New<IfcWall>();
                var first = model.Instances.New<IfcRelDefinesByProperties>();
                first.RelatedObjects.Add(wall);
                first.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>();
                var second = model.Instances.New<IfcRelDefinesByProperties>();
                second.RelatedObjects.Add(wall);
                second.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>();
                wallLabel = wall.EntityLabel;
                firstLabel = first.EntityLabel;
                secondLabel = second.EntityLabel;
                transaction.Commit();
            }
            if (!indexed) model.UpsertSetting(SqliteModel.InverseIndexSetting, "0");
            var storedWall = (IfcWall)model.Instances[wallLabel];
            using var entities = withEntityCache ? model.BeginEntityCaching() : null;
            using var cache = model.BeginInverseCaching();
            var activatedRelations = 0;
            model.OnActivated += (label, _) => { if (label == firstLabel || label == secondLabel) activatedRelations++; };
            model.Instances.Where<IfcRelDefinesByProperties>(r => r.EntityLabel == firstLabel, "RelatedObjects", storedWall)
                .Select(r => r.EntityLabel).Should().Equal(firstLabel);
            activatedRelations.Should().Be(2);
            model.Instances.Where<IfcRelDefinesByProperties>(r => r.EntityLabel == secondLabel, "RelatedObjects", storedWall)
                .Select(r => r.EntityLabel).Should().Equal(secondLabel);
            model.Instances.Where<IfcRelDefinesByProperties>(r => false, "RelatedObjects", storedWall).Should().BeEmpty();
            activatedRelations.Should().Be(2);
            cache.Size.Should().Be(2);
            cache.Clear();
            cache.Size.Should().Be(0);
            model.Instances.Where<IfcRelDefinesByProperties>(r => true, "RelatedObjects", storedWall)
                .Select(r => r.EntityLabel).Should().BeEquivalentTo(new[] { firstLabel, secondLabel });
            cache.Size.Should().Be(2);
        }

        [Fact]
        public void Concurrent_inverse_queries_share_one_cache_build()
        {
            using var model = new SqliteModel();
            model.Open();
            int wallLabel;
            int relationLabel;
            using (var transaction = model.BeginTransaction())
            {
                var wall = model.Instances.New<IfcWall>();
                var relation = model.Instances.New<IfcRelDefinesByProperties>();
                relation.RelatedObjects.Add(wall);
                relation.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>();
                wallLabel = wall.EntityLabel;
                relationLabel = relation.EntityLabel;
                transaction.Commit();
            }
            var storedWall = (IfcWall)model.Instances[wallLabel];
            using var cache = model.BeginInverseCaching();
            var activations = 0;
            model.OnActivated += (label, _) =>
            {
                if (label == relationLabel) System.Threading.Interlocked.Increment(ref activations);
            };
            var results = new int[8];
            System.Threading.Tasks.Parallel.For(0, results.Length, i =>
                results[i] = storedWall.IsDefinedBy.Single().EntityLabel);
            results.Should().OnlyContain(label => label == relationLabel);
            activations.Should().Be(1);
            cache.Size.Should().Be(1);
        }

        [Fact]
        public void Cache_is_invalidated_for_transactions_and_bypassed_until_they_end()
        {
            using var model = new SqliteModel();
            model.Open();
            int firstLabel;
            int secondLabel;
            int relationLabel;
            using (var transaction = model.BeginTransaction())
            {
                var first = model.Instances.New<IfcWall>();
                var second = model.Instances.New<IfcWall>();
                var relation = model.Instances.New<IfcRelDefinesByProperties>();
                relation.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>();
                relation.RelatedObjects.Add(first);
                firstLabel = first.EntityLabel;
                secondLabel = second.EntityLabel;
                relationLabel = relation.EntityLabel;
                transaction.Commit();
            }
            var firstWall = (IfcWall)model.Instances[firstLabel];
            var secondWall = (IfcWall)model.Instances[secondLabel];
            using var cache = model.BeginInverseCaching();
            firstWall.IsDefinedBy.Should().ContainSingle();
            cache.Size.Should().Be(1);
            using (var transaction = model.BeginTransaction())
            {
                cache.Size.Should().Be(0);
                var relation = (IfcRelDefinesByProperties)model.Instances[relationLabel];
                relation.RelatedObjects.Remove(firstWall);
                relation.RelatedObjects.Add(secondWall);
                firstWall.IsDefinedBy.Should().BeEmpty();
                secondWall.IsDefinedBy.Should().ContainSingle();
                cache.Size.Should().Be(0);
            }
            firstWall.IsDefinedBy.Should().ContainSingle();
            secondWall.IsDefinedBy.Should().BeEmpty();
            using (var transaction = model.BeginTransaction())
            {
                var relation = (IfcRelDefinesByProperties)model.Instances[relationLabel];
                relation.RelatedObjects.Remove(firstWall);
                relation.RelatedObjects.Add(secondWall);
                transaction.Commit();
            }
            firstWall.IsDefinedBy.Should().BeEmpty();
            secondWall.IsDefinedBy.Should().ContainSingle().Which.EntityLabel.Should().Be(relationLabel);
            int replacementLabel;
            using (var transaction = model.BeginTransaction())
            {
                model.Delete(model.Instances[relationLabel]);
                var replacement = model.Instances.New<IfcRelDefinesByProperties>();
                replacement.RelatingPropertyDefinition = model.Instances.New<IfcPropertySet>();
                replacement.RelatedObjects.Add(firstWall);
                replacementLabel = replacement.EntityLabel;
                firstWall.IsDefinedBy.Should().ContainSingle().Which.EntityLabel.Should().Be(replacementLabel);
                secondWall.IsDefinedBy.Should().BeEmpty();
                transaction.Commit();
            }
            firstWall.IsDefinedBy.Should().ContainSingle().Which.EntityLabel.Should().Be(replacementLabel);
            secondWall.IsDefinedBy.Should().BeEmpty();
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
