using System;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Xbim.Common;
using Xbim.Common.Geometry;
using Xbim.Common.Step21;
using Xbim.Ifc4.SharedBldgElements;
using Xbim.IO.SQLite;
using Xunit;

namespace Xbim.IO.SQLite.Tests
{
    [Collection("SampleHouse file")]
    public class SqliteModelTests
    {
        [Theory]
        [InlineData("SmokeTest2x3.ifc", XbimSchemaVersion.Ifc2X3)]
        [InlineData("SmokeTest4.ifc", XbimSchemaVersion.Ifc4)]
        [InlineData("IFC4x1.ifc", XbimSchemaVersion.Ifc4x1)]
        [InlineData("SmokeTest4x3.ifc", XbimSchemaVersion.Ifc4x3)]
        public void Import_ProvidesStandaloneIModel(string file, XbimSchemaVersion schema)
        {
            using var sqlite = new SqliteModel();
            sqlite.Open();
            using var input = File.OpenRead(Path.Combine("IfcFiles", file));
            sqlite.ImportStep21(input);
            IModel model = sqlite;

            model.SchemaVersion.Should().Be(schema);
            model.Instances.Should().NotBeEmpty();
            var entity = model.Instances.First();
            model.Activate(entity).Should().BeTrue();
            entity.Activated.Should().BeTrue();
            entity.Model.Should().BeSameAs(model);
        }

        [Fact]
        public void Transactions_PersistEditsAndLabels_AndRollbackChanges()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
            try
            {
                int firstLabel;
                using (var sqlite = new SqliteModel())
                {
                    sqlite.Open(path);
                    IModel model = sqlite;
                    using (var transaction = model.BeginTransaction("create"))
                    {
                        var wall = model.Instances.New<IfcWall>();
                        wall.Name = "committed";
                        firstLabel = wall.EntityLabel;
                        transaction.Commit();
                    }
                    using (model.BeginTransaction("rollback"))
                    {
                        var wall = (IfcWall)model.Instances[firstLabel];
                        wall.Name = "first edit";
                        wall.Name = "second edit";
                        model.Instances.New<IfcWall>().Name = "discarded";
                    }
                    ((IfcWall)model.Instances[firstLabel]).Name.ToString().Should().Be("committed");
                    model.Instances.OfType<IfcWall>().Should().ContainSingle();
                }
                using (var sqlite = new SqliteModel())
                {
                    sqlite.Open(path);
                    IModel model = sqlite;
                    ((IfcWall)model.Instances[firstLabel]).Name.ToString().Should().Be("committed");
                    using (var transaction = model.BeginTransaction("delete and create"))
                    {
                        var next = model.Instances.New<IfcWall>();
                        next.EntityLabel.Should().BeGreaterThan(firstLabel);
                        next.Name = "second";
                        model.Delete(model.Instances[firstLabel]);
                        transaction.Commit();
                    }
                }
                using (var sqlite = new SqliteModel())
                {
                    sqlite.Open(path);
                    sqlite.Instances.OfType<IfcWall>(true).Select(w => w.Name.ToString()).Should().Equal("second");
                }
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        [Fact]
        public void EmptyClone_PreservesModelTypeAndSchema()
        {
            using var sqlite = new SqliteModel();
            sqlite.Open();
            using var input = File.OpenRead(Path.Combine("IfcFiles", "SmokeTest2x3.ifc"));
            sqlite.ImportStep21(input);
            using var clone = sqlite.CreateEmptyClone(null);
            clone.SchemaVersion.Should().Be(XbimSchemaVersion.Ifc2X3);
            clone.Instances.Should().BeEmpty();
        }

        [Fact]
        public async Task ReadOnlyImage_RestoresSchemaEntitiesAndGeometry()
        {
            using var source = new SqliteModel();
            source.Open();
            using var input = File.OpenRead(Path.Combine("IfcFiles", "SmokeTest2x3.ifc"));
            source.ImportStep21(input);
            var bytes = new byte[] { 1, 2, 3, 0xff };
            var geometry = new XbimShapeGeometry { IfcShapeLabel = 11 };
            ((IXbimShapeGeometryData)geometry).ShapeData = bytes;
            using (var initialiser = source.GeometryStore.BeginInit())
            {
                initialiser.AddShapeGeometry(geometry);
                initialiser.Commit();
            }
            using var image = new MemoryStream();
            source.Save(image);
            image.Position = 0;

            using var restored = new SqliteModel();
            await restored.OpenReadOnly(image);
            restored.SchemaVersion.Should().Be(XbimSchemaVersion.Ifc2X3);
            restored.Header.XbimSchemaVersion.Should().Be(XbimSchemaVersion.Ifc2X3);
            restored.Instances.Count.Should().Be(source.Instances.Count);
            var entity = restored.Instances.First();
            restored.Activate(entity).Should().BeTrue();
            entity.Activated.Should().BeTrue();
            using (var reader = restored.GeometryStore.BeginRead())
                reader.ShapeGeometry(geometry.ShapeLabel).ToByteArray().Should().Equal(bytes);
            Action writeGeometry = () => restored.GeometryStore.BeginInit();
            writeGeometry.Should().Throw<InvalidOperationException>();
        }

        [Fact]
        public void Reopen_DoesNotReuseReadersFromThePreviousDatabase()
        {
            using var model = new SqliteModel();
            model.Open();
            using (var transaction = model.BeginTransaction())
            {
                model.Instances.New<IfcWall>().Name = "old";
                transaction.Commit();
            }
            using var oldReader = model.GetEntityReaderHandle();
            oldReader.GetAllTypes().Should().ContainKey(1);
            model.Close();
            model.Open();
            oldReader.Invoking(reader => reader.GetAllTypes()).Should().Throw<ObjectDisposedException>();
            model.Instances.Should().BeEmpty();
            using var transaction2 = model.BeginTransaction(IsolationLevel.Serializable);
            model.Instances.New<IfcWall>().Name = "new";
            transaction2.Commit();
            model.Instances.OfType<IfcWall>(true).Single().Name.ToString().Should().Be("new");
        }

    }
}
