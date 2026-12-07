using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xbim.Common;
using Xbim.Common.Configuration;
using Xbim.Common.Step21;
using Xbim.Ifc4.SharedBldgElements;
using Xbim.IO.Memory;
using Xunit;

namespace Xbim.IO.SQLite.Tests
{
    public class SqliteModelProviderTests
    {
        [Fact]
        public void Builder_RegistersSingleton_AndExposesTheServices()
        {
            var services = new ServiceCollection();
            IServiceCollection observed = null;
            services.AddXbimToolkit(builder => builder.AddSqliteModel(sqlite => observed = sqlite.Services));
            using var container = services.BuildServiceProvider();
            observed.Should().BeSameAs(services);
            var provider = container.GetRequiredService<IModelProvider>();
            provider.Should().BeOfType<SqliteModelProvider>();
            container.GetRequiredService<IModelProvider>().Should().BeSameAs(provider);
            provider.Capabilities.IsTransient.Should().BeFalse();
            provider.Capabilities.SupportsTransactions.Should().BeTrue();
        }

        [Fact]
        public void Builder_DoesNotReplaceExistingProvider()
        {
            var services = new ServiceCollection();
            var existing = new MemoryModelProvider();
            services.AddSingleton<IModelProvider>(existing);
            services.AddXbimToolkit(builder => builder.AddSqliteModel());
            using var container = services.BuildServiceProvider();
            container.GetRequiredService<IModelProvider>().Should().BeSameAs(existing);
        }

        [Theory]
        [InlineData(XbimSchemaVersion.Ifc2X3)]
        [InlineData(XbimSchemaVersion.Ifc4)]
        [InlineData(XbimSchemaVersion.Ifc4x1)]
        [InlineData(XbimSchemaVersion.Ifc4x3)]
        public void Create_FileModel_PersistsSchemaHeaderAndEntities(XbimSchemaVersion schema)
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xbimp");
            var provider = new SqliteModelProvider();
            var requests = new List<XbimSchemaVersion>();
            var factory = IfcSchemaAccessors.GetEntityFactory(schema);
            provider.EntityFactoryResolver = version => { requests.Add(version); return version == schema ? factory : IfcSchemaAccessors.GetEntityFactory(version); };
            try
            {
                var model = provider.Create(schema, path);
                model.SchemaVersion.Should().Be(schema);
                ((SqliteModel)model).EntityFactory.Should().BeSameAs(factory);
                model.Header.FileName.Name = "created model";
                using (var transaction = model.BeginTransaction("create"))
                {
                    var type = model.Metadata.ExpressType("IFCWALL").Type;
                    model.Instances.New(type);
                    transaction.Commit();
                }
                provider.GetLocation(model).Should().Be(path);
                provider.Close(model);
                provider.GetXbimSchemaVersion(path).Should().Be(schema);
                using var reopened = (SqliteModel)provider.Open(path, schema);
                reopened.SchemaVersion.Should().Be(schema);
                reopened.EntityFactory.Should().BeSameAs(factory);
                reopened.Header.FileName.Name.Should().Be("created model");
                reopened.Instances.Count.Should().Be(1);
                reopened.Activate(reopened.Instances.First()).Should().BeTrue();
                requests.Should().Contain(schema);
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public void Persist_ProducesReadOnlyImageAndPreservesExistingModel()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".XBIMP");
            var provider = new SqliteModelProvider();
            try
            {
                using var source = (SqliteModel)provider.Create(XbimSchemaVersion.Ifc4, XbimStoreType.InMemoryModel);
                provider.GetLocation(source).Should().BeEmpty();
                using (var transaction = source.BeginTransaction())
                {
                    source.Instances.New<IfcWall>().Name = "wall";
                    transaction.Commit();
                }
                provider.Persist(source, path);
                provider.GetXbimSchemaVersion(path).Should().Be(XbimSchemaVersion.Ifc4);
                using (var fileModel = (SqliteModel)provider.Open(path, XbimSchemaVersion.Ifc4))
                    fileModel.Instances.OfType<IfcWall>().Single().Name.ToString().Should().Be("wall");
                using var input = File.OpenRead(path);
                using var restored = (SqliteModel)provider.Open(input, StorageType.Xbimp, XbimSchemaVersion.Ifc4, XbimModelType.MemoryModel);
                restored.Instances.OfType<IfcWall>().Single().Name.ToString().Should().Be("wall");
                Action write = () => { using var transaction = restored.BeginTransaction(); restored.Instances.New<IfcWall>(); transaction.Commit(); };
                write.Should().Throw<SqliteException>().Which.SqliteErrorCode.Should().Be(8);
                input.CanRead.Should().BeTrue();
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Theory]
        [InlineData(XbimStoreType.InMemoryModel)]
        [InlineData(XbimStoreType.SqliteDatabase)]
        public void Persist_OverwritesExistingFileAndPreservesModel(XbimStoreType storageType)
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xbimp");
            var provider = new SqliteModelProvider();
            try
            {
                using var source = (SqliteModel)provider.Create(XbimSchemaVersion.Ifc4, storageType);
                source.Header.FileName.Name = "backup header";
                using (var transaction = source.BeginTransaction())
                {
                    source.Instances.New<IfcWall>().Name = "backed up wall";
                    transaction.Commit();
                }
                File.WriteAllText(path, "old destination");
                provider.Persist(source, path);
                using var restored = (SqliteModel)provider.Open(path, XbimSchemaVersion.Ifc4);
                restored.Header.FileName.Name.Should().Be("backup header");
                restored.Instances.OfType<IfcWall>().Single().Name.ToString().Should().Be("backed up wall");
                source.Instances.OfType<IfcWall>().Single().Name.ToString().Should().Be("backed up wall");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public void Persist_IncludesCommittedWalAndCanCopyReadOnlyDatabaseImage()
        {
            var sourcePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xbimp");
            var outputPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xbimp");
            var imagePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xbimp");
            var provider = new SqliteModelProvider();
            try
            {
                using (var source = (SqliteModel)provider.Create(XbimSchemaVersion.Ifc4, sourcePath))
                using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath, Pooling = false }.ConnectionString))
                {
                    connection.Open();
                    using (var command = connection.CreateCommand())
                    {
                        command.CommandText = "PRAGMA journal_mode = WAL";
                        command.ExecuteScalar().ToString().Should().Be("wal");
                        command.CommandText = "INSERT INTO settings(key, value) VALUES ('backup-test', 'wal value')";
                        command.ExecuteNonQuery();
                    }
                    File.Exists(sourcePath + "-wal").Should().BeTrue();
                    provider.Persist(source, outputPath);
                }
                using (var restored = (SqliteModel)provider.Open(outputPath, XbimSchemaVersion.Ifc4))
                    restored.GetSetting("backup-test").Should().Be("wal value");
                using (var stream = File.OpenRead(outputPath))
                using (var image = (SqliteModel)provider.Open(stream, StorageType.Xbimp, XbimSchemaVersion.Ifc4, XbimModelType.MemoryModel))
                    provider.Persist(image, imagePath);
                using var copiedImage = (SqliteModel)provider.Open(imagePath, XbimSchemaVersion.Ifc4);
                copiedImage.GetSetting("backup-test").Should().Be("wal value");
            }
            finally
            {
                if (File.Exists(sourcePath)) File.Delete(sourcePath);
                if (File.Exists(outputPath)) File.Delete(outputPath);
                if (File.Exists(imagePath)) File.Delete(imagePath);
            }
        }

        [Theory]
        [InlineData("SmokeTest2x3.ifc", XbimSchemaVersion.Ifc2X3)]
        [InlineData("SmokeTest4.ifc", XbimSchemaVersion.Ifc4)]
        [InlineData("IFC4x1.ifc", XbimSchemaVersion.Ifc4x1)]
        [InlineData("SmokeTest4x3.ifc", XbimSchemaVersion.Ifc4x3)]
        public void Open_ImportsStepFileIntoTemporarySqliteModel(string file, XbimSchemaVersion schema)
        {
            var provider = new SqliteModelProvider();
            var path = Path.Combine("IfcFiles", file);
            provider.GetXbimSchemaVersion(path).Should().Be(schema);
            var model = (SqliteModel)provider.Open(path, schema);
            var tempPath = provider.GetLocation(model);
            model.SchemaVersion.Should().Be(schema);
            model.Instances.Should().NotBeEmpty();
            File.Exists(tempPath).Should().BeTrue();
            provider.Close(model);
            File.Exists(tempPath).Should().BeFalse();
        }

        [Fact]
        public void Open_ZipSelectsStepEntryForDetectionAndImport()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".ifczip");
            try
            {
                using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                {
                    using (var writer = new StreamWriter(archive.CreateEntry("ignored.ifcxml").Open()))
                        writer.Write("not a STEP file");
                    using var input = File.OpenRead(Path.Combine("IfcFiles", "SmokeTest4.ifc"));
                    using var output = archive.CreateEntry("model.ifc").Open();
                    input.CopyTo(output);
                }
                var provider = new SqliteModelProvider();
                provider.GetXbimSchemaVersion(path).Should().Be(XbimSchemaVersion.Ifc4);
                using var model = (SqliteModel)provider.Open(path, XbimSchemaVersion.Ifc4);
                model.Instances.Should().NotBeEmpty();
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public void Create_DoesNotOverwriteAnExistingFile()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
            try
            {
                File.WriteAllText(path, "original");
                Action create = () => new SqliteModelProvider().Create(XbimSchemaVersion.Ifc4, path);
                create.Should().Throw<IOException>();
                File.ReadAllText(path).Should().Be("original");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public void XbimExtension_IsRejectedForSqliteModels()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".xbim");
            var provider = new SqliteModelProvider();
            try
            {
                File.WriteAllText(path, "existing ESENT file");
                using var model = (SqliteModel)provider.Create(XbimSchemaVersion.Ifc4, XbimStoreType.InMemoryModel);
                Action create = () => provider.Create(XbimSchemaVersion.Ifc4, path);
                Action detect = () => provider.GetXbimSchemaVersion(path);
                Action open = () => provider.Open(path, XbimSchemaVersion.Ifc4);
                Action persist = () => provider.Persist(model, path);
                create.Should().Throw<NotSupportedException>();
                detect.Should().Throw<NotSupportedException>();
                open.Should().Throw<NotSupportedException>();
                persist.Should().Throw<NotSupportedException>();
                File.ReadAllText(path).Should().Be("existing ESENT file");
            }
            finally { if (File.Exists(path)) File.Delete(path); }
        }

        [Fact]
        public void UnsupportedOptionsAndMismatchedSchemasFailExplicitly()
        {
            var provider = new SqliteModelProvider();
            using var input = File.OpenRead(Path.Combine("IfcFiles", "SmokeTest4.ifc"));
            Action unsupported = () => provider.Open(input, StorageType.IfcXml, XbimSchemaVersion.Ifc4, XbimModelType.MemoryModel);
            unsupported.Should().Throw<NotSupportedException>();
            Action codepage = () => provider.Open(input, StorageType.Ifc, XbimSchemaVersion.Ifc4, XbimModelType.MemoryModel, codePageOverride: 1252);
            codepage.Should().Throw<NotSupportedException>();
            Action mismatch = () => provider.Open(input, StorageType.Ifc, XbimSchemaVersion.Ifc2X3, XbimModelType.MemoryModel);
            mismatch.Should().Throw<InvalidDataException>();
            Action unsupportedSchema = () => provider.Create(XbimSchemaVersion.Unsupported, XbimStoreType.InMemoryModel);
            unsupportedSchema.Should().Throw<NotSupportedException>();
            Action exclusive = () => provider.Open(input, StorageType.Ifc, XbimSchemaVersion.Ifc4, XbimModelType.MemoryModel, XbimDBAccess.Exclusive);
            exclusive.Should().Throw<NotSupportedException>();
        }
    }
}
