using System;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xbim.Common.Configuration;
using Xbim.Common.Geometry;
using Xbim.Common.Step21;
using Xbim.Ifc;
using Xbim.Ifc4.Kernel;
using Xbim.Ifc4.SharedBldgElements;
using Xbim.IO;
using Xbim.IO.SQLite;
using Xunit;

namespace Xbim.Essentials.Tests
{
    [CollectionDefinition(nameof(SqliteLegacyFrameworkCollection), DisableParallelization = true)]
    public class SqliteLegacyFrameworkCollection : ICollectionFixture<xUnitReinit>
    {
    }

    [Collection(nameof(SqliteLegacyFrameworkCollection))]
    public class SqliteLegacyFrameworkTests : IDisposable
    {
        public SqliteLegacyFrameworkTests()
        {
            XbimServices.Current.Rebuild();
            XbimServices.Current.ConfigureServices(services => services.AddXbimToolkit(options => options.AddSqliteModel()));
        }

        public void Dispose() => XbimServices.Current.Rebuild();

        [Fact]
        public void FileModel_CreatesEditsAndReopens()
        {
#if NETFRAMEWORK
            var target = (TargetFrameworkAttribute)Attribute.GetCustomAttribute(typeof(SqliteModel).Assembly, typeof(TargetFrameworkAttribute));
            target.FrameworkName.Should().Be(".NETStandard,Version=v2.0");
#endif
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xbimp");
            try
            {
                using (var store = IfcStore.Create(path, null, XbimSchemaVersion.Ifc4))
                {
                    store.Model.Should().BeOfType<SqliteModel>();
                    using (var transaction = store.BeginTransaction())
                    {
                        store.Instances.New<IfcWall>().Name = "original";
                        transaction.Commit();
                    }
                    store.SaveAs(path);
                }
                using (var store = IfcStore.Open(path, accessMode: XbimDBAccess.ReadWrite))
                {
                    store.Instances.OfType<IfcWall>().Single().Name.ToString().Should().Be("original");
                    using (var transaction = store.BeginTransaction())
                    {
                        store.Instances.OfType<IfcWall>().Single().Name = "updated";
                        transaction.Commit();
                    }
                }
                using (var store = IfcStore.Open(path))
                    store.Instances.OfType<IfcWall>().Single().Name.ToString().Should().Be("updated");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public void FileModel_IndexedInverseSurvivesReopen()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xbimp");
            try
            {
                int relationLabel;
                using (var store = IfcStore.Create(path, null, XbimSchemaVersion.Ifc4))
                {
                    using (var transaction = store.BeginTransaction())
                    {
                        var wall = store.Instances.New<IfcWall>();
                        var relation = store.Instances.New<IfcRelDefinesByProperties>();
                        relation.RelatingPropertyDefinition = store.Instances.New<IfcPropertySet>();
                        relation.RelatedObjects.Add(wall);
                        relationLabel = relation.EntityLabel;
                        transaction.Commit();
                    }
                }
                using (var store = IfcStore.Open(path))
                {
                    var wall = store.Instances.OfType<IfcWall>().Single();
                    wall.IsDefinedBy.Single().EntityLabel.Should().Be(relationLabel);
                    using (var cache = store.Model.BeginInverseCaching())
                    {
                        store.Instances.Where<IfcRelDefinesByProperties>(r => true, "RelatedObjects", wall)
                            .Single().EntityLabel.Should().Be(relationLabel);
                        store.Instances.Where<IfcRelDefinesByProperties>(r => false, "RelatedObjects", wall).Should().BeEmpty();
                    }
                }
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public void DeepSize_CountsSharedReferencesOnceForEachRoot()
        {
            using (var graph = new SqliteGraphDatabase(nameof(DeepSize_CountsSharedReferencesOnceForEachRoot)))
            {
                graph.Open();
                const string first = "(#2,#3);";
                const string second = "(#3);";
                const string third = "($);";
                using (var transaction = graph.BeginTransaction())
                {
                    graph.UpsertNode(1, 1, first);
                    graph.UpsertNode(2, 1, second);
                    graph.UpsertNode(3, 1, third);
                    transaction.Commit();
                }
                var sizes = graph.GetNodesDeepSize(new[] { 1, 2, 3 });
                sizes.Should().HaveCount(3);
                sizes[1].Should().Be(first.Length + second.Length + third.Length);
                sizes[2].Should().Be(second.Length + third.Length);
                sizes[3].Should().Be(third.Length);
            }
        }

        [Theory]
        [InlineData(XbimStoreType.InMemoryModel)]
        [InlineData(XbimStoreType.SqliteDatabase)]
        public void SaveAndOpenStream_PreservesEntitiesAndGeometry(XbimStoreType storageType)
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xbimp");
            var geometryBytes = new byte[] { 1, 2, 3, 255 };
            var geometry = new XbimShapeGeometry { IfcShapeLabel = 11 };
            ((IXbimShapeGeometryData)geometry).ShapeData = geometryBytes;
            string temporaryPath = null;
            try
            {
                using (var store = IfcStore.Create(XbimSchemaVersion.Ifc4, storageType))
                {
                    temporaryPath = store.Location;
                    if (storageType == XbimStoreType.SqliteDatabase)
                        File.Exists(temporaryPath).Should().BeTrue();
                    else
                        temporaryPath.Should().BeEmpty();
                    int wallLabel;
                    using (var transaction = store.BeginTransaction())
                    {
                        var wall = store.Instances.New<IfcWall>();
                        wall.Name = "stream wall";
                        wallLabel = wall.EntityLabel;
                        transaction.Commit();
                    }
                    var sizes = ((SqliteModel)store.Model).GetNodesDeepSize(new[] { wallLabel });
                    sizes[wallLabel].Should().BeGreaterThan(0);
                    using (var initialiser = store.GeometryStore.BeginInit())
                    {
                        initialiser.AddShapeGeometry(geometry);
                        initialiser.Commit();
                    }
                    store.SaveAs(path);
                }
                if (storageType == XbimStoreType.SqliteDatabase)
                    File.Exists(temporaryPath).Should().BeFalse();
                using (var stream = File.OpenRead(path))
                using (var restored = IfcStore.Open(stream, StorageType.Xbimp, XbimModelType.SqliteModel))
                {
                    restored.SchemaVersion.Should().Be(XbimSchemaVersion.Ifc4);
                    restored.Instances.OfType<IfcWall>().Single().Name.ToString().Should().Be("stream wall");
                    using (var reader = restored.GeometryStore.BeginRead())
                        reader.ShapeGeometry(geometry.ShapeLabel).ToByteArray().Should().Equal(geometryBytes);
                }
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }
    }
}
