using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xbim.Common.Configuration;
using Xbim.Common.Step21;
using Xbim.Ifc;
using Xbim.Ifc4.SharedBldgElements;
using Xbim.IO;
using Xbim.IO.Esent;
using Xbim.IO.Memory;
using Xbim.IO.SQLite;
using Xunit;

namespace Xbim.Essentials.NetCore.Tests
{
    [CollectionDefinition(nameof(SqliteIfcStoreCollection), DisableParallelization = true)]
    public class SqliteIfcStoreCollection : ICollectionFixture<xUnitReinit>
    {
    }

    [Collection(nameof(SqliteIfcStoreCollection))]
    public class SqliteIfcStoreTests : IDisposable
    {
        public SqliteIfcStoreTests()
        {
            XbimServices.Current.Rebuild();
            XbimServices.Current.ConfigureServices(services => services.AddXbimToolkit(options => options.AddSqliteModel()));
        }

        public void Dispose() => XbimServices.Current.Rebuild();

        [Fact]
        public void CreateFile_EditAndReopen_RoundTripsThroughConfiguredProvider()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xbimp");
            try
            {
                using (var store = IfcStore.Create(path, null, XbimSchemaVersion.Ifc4))
                {
                    store.ModelProvider.Should().BeOfType<SqliteModelProvider>();
                    store.Model.Should().BeOfType<SqliteModel>();
                    store.Location.Should().Be(path);
                    using var transaction = store.BeginTransaction();
                    store.Instances.New<IfcWall>().Name = "portable wall";
                    transaction.Commit();
                }

                using (var reopened = IfcStore.Open(path, accessMode: XbimDBAccess.ReadWrite))
                {
                    reopened.SchemaVersion.Should().Be(XbimSchemaVersion.Ifc4);
                    reopened.Instances.OfType<IfcWall>().Single().Name.ToString().Should().Be("portable wall");
                    using var edit = reopened.BeginTransaction();
                    reopened.Instances.OfType<IfcWall>().Single().Name = "edited wall";
                    edit.Commit();
                }
                using var verified = IfcStore.Open(path);
                verified.Instances.OfType<IfcWall>().Single().Name.ToString().Should().Be("edited wall");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Theory]
        [InlineData(XbimStoreType.InMemoryModel)]
        [InlineData(XbimStoreType.SqliteDatabase)]
        public void Create_SaveAsAndOpenStreams_RoundTrips(XbimStoreType storageType)
        {
            var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            var inferredPath = root + ".xbimp";
            var explicitPath = root + "-explicit.xbimp";
            string temporaryPath = null;
            try
            {
                using (var store = IfcStore.Create(XbimSchemaVersion.Ifc4, storageType))
                {
                    store.Model.Should().BeOfType<SqliteModel>();
                    temporaryPath = store.Location;
                    if (storageType == XbimStoreType.SqliteDatabase)
                        File.Exists(temporaryPath).Should().BeTrue();
                    else
                        temporaryPath.Should().BeEmpty();
                    using (var transaction = store.BeginTransaction())
                    {
                        store.Instances.New<IfcWall>().Name = "saved wall";
                        transaction.Commit();
                    }
                    store.SaveAs(inferredPath);
                    store.SaveAs(root + "-explicit.ifc", StorageType.Xbimp);
                }

                if (storageType == XbimStoreType.SqliteDatabase)
                    File.Exists(temporaryPath).Should().BeFalse();
                File.Exists(inferredPath).Should().BeTrue();
                File.Exists(explicitPath).Should().BeTrue();
                File.Exists(inferredPath + ".ifc").Should().BeFalse();
                using (var reopened = IfcStore.Open(inferredPath))
                    reopened.Instances.OfType<IfcWall>().Single().Name.ToString().Should().Be("saved wall");
                using (var stream = File.OpenRead(explicitPath))
                using (var reopened = IfcStore.Open(stream, StorageType.Xbimp, XbimSchemaVersion.Ifc4, XbimModelType.SqliteModel))
                    reopened.Instances.OfType<IfcWall>().Single().Name.ToString().Should().Be("saved wall");
                using (var stream = File.OpenRead(explicitPath))
                using (var reopened = IfcStore.Open(stream, StorageType.Xbimp, XbimModelType.SqliteModel))
                    reopened.SchemaVersion.Should().Be(XbimSchemaVersion.Ifc4);
                using (var stream = File.OpenRead(explicitPath))
                {
                    Action readWrite = () => IfcStore.Open(stream, StorageType.Xbimp, XbimModelType.SqliteModel, accessMode: XbimDBAccess.ReadWrite);
                    readWrite.Should().Throw<NotSupportedException>();
                    Action wrongSchema = () => IfcStore.Open(stream, StorageType.Xbimp, XbimSchemaVersion.Ifc2X3, XbimModelType.SqliteModel);
                    wrongSchema.Should().Throw<InvalidDataException>();
                }
            }
            finally
            {
                if (File.Exists(inferredPath)) File.Delete(inferredPath);
                if (File.Exists(explicitPath)) File.Delete(explicitPath);
            }
        }

        [Fact]
        public void IncompatibleProvidersRejectPortableFormatAndStoreType()
        {
            "model.XBIMP".StorageType().Should().Be(StorageType.Xbimp);
            "model.xbim".StorageType().Should().Be(StorageType.Xbim);
            var sqlite = new SqliteModelProvider();
            Action esentStore = () => sqlite.Create(XbimSchemaVersion.Ifc4, XbimStoreType.EsentDatabase);
            esentStore.Should().Throw<ArgumentOutOfRangeException>();
            using var input = new MemoryStream();
            Action esentStream = () => sqlite.Open(input, StorageType.Xbim, XbimSchemaVersion.Ifc4, XbimModelType.MemoryModel);
            esentStream.Should().Throw<NotSupportedException>();

            foreach (var provider in new IModelProvider[] { new MemoryModelProvider(), new HeuristicModelProvider(), new EsentModelProvider() })
            {
                Action create = () => provider.Create(XbimSchemaVersion.Ifc4, XbimStoreType.SqliteDatabase);
                Action detect = () => provider.GetXbimSchemaVersion("model.xbimp");
                Action open = () => provider.Open("model.xbimp", XbimSchemaVersion.Ifc4);
                create.Should().Throw<NotSupportedException>();
                detect.Should().Throw<NotSupportedException>();
                open.Should().Throw<NotSupportedException>();
            }
            foreach (var provider in new IModelProvider[] { new HeuristicModelProvider(), new EsentModelProvider() })
            {
                Action createFile = () => provider.Create(XbimSchemaVersion.Ifc4, "model.xbimp");
                Action persist = () => provider.Persist(null, "model.xbimp");
                createFile.Should().Throw<NotSupportedException>();
                persist.Should().Throw<NotSupportedException>();
            }
        }
    }
}
