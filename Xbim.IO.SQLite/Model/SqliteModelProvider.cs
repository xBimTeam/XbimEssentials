using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using Xbim.Common;
using Xbim.Common.Step21;
using Xbim.IO.Memory;

namespace Xbim.IO.SQLite
{
    /// <summary>A model provider backed by SQLite, independent of the ESENT database format.</summary>
    /// <remarks>For stream imports, EsentModel is retained as a compatibility alias for a temporary SQLite model;
    /// new callers should use SqliteModel. XBIMP database streams are read-only.</remarks>
    public class SqliteModelProvider : BaseModelProvider
    {
        public override StoreCapabilities Capabilities => new StoreCapabilities(isTransient: false, supportsTransactions: true);

        public override IModel Create(XbimSchemaVersion ifcVersion, string dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath)) throw new ArgumentException("A database path is required.", nameof(dbPath));
            if (!IsDatabasePath(dbPath)) throw new NotSupportedException("SQLite model files must use .xbimp, .db, .sqlite or .sqlite3.");
            if (File.Exists(dbPath)) throw new IOException($"The database already exists: {dbPath}");
            ValidateSchema(ifcVersion);
            var model = NewModel();
            try
            {
                model.OpenNewFile(dbPath);
                model.InitialiseNewSchema(ifcVersion);
                return model;
            }
            catch
            {
                model.Dispose();
                throw;
            }
        }

        public override IModel Create(XbimSchemaVersion ifcVersion, XbimStoreType storageType)
        {
            ValidateSchema(ifcVersion);
            if (storageType != XbimStoreType.InMemoryModel && storageType != XbimStoreType.SqliteDatabase)
                throw new ArgumentOutOfRangeException(nameof(storageType));
            var model = NewModel();
            try
            {
                if (storageType == XbimStoreType.InMemoryModel) model.Open();
                else model.OpenTemporary();
                model.InitialiseNewSchema(ifcVersion);
                return model;
            }
            catch
            {
                model.Dispose();
                throw;
            }
        }

        public override void Close(IModel model)
        {
            if (model == null) return;
            var sqlite = RequireSqliteModel(model);
            try
            {
                if (sqlite.IsOpen)
                {
                    sqlite.CurrentTransaction?.Dispose();
                    if (!sqlite.IsReadOnly) sqlite.PersistHeader();
                    sqlite.Close();
                }
            }
            finally { sqlite.Dispose(); }
        }

        public override string GetLocation(IModel model)
            => model == null ? null : RequireSqliteModel(model).DatabaseLocation;

        public override XbimSchemaVersion GetXbimSchemaVersion(string modelPath)
        {
            if (IsDatabasePath(modelPath))
            {
                using var model = NewModel();
                model.Open(modelPath, readOnly: true, pooling: false);
                return model.SchemaVersion;
            }
            if (IsStepPath(modelPath))
                return MemoryModel.GetSchemaVersion(modelPath);
            if (IsZipPath(modelPath))
            {
                using var archive = ZipFile.OpenRead(modelPath);
                var entry = archive.Entries.FirstOrDefault(e => IsStepPath(e.Name));
                if (entry == null) throw new InvalidDataException("The archive contains no IFC or STEP text file.");
                using var stream = entry.Open();
                return MemoryModel.GetStepFileXbimSchemaVersion(stream);
            }
            throw new NotSupportedException($"Unsupported model format: {modelPath}");
        }

        public override IModel Open(string path, XbimSchemaVersion schema, double? ifcDatabaseSizeThreshHold = null,
            ReportProgressDelegate progDelegate = null, XbimDBAccess accessMode = XbimDBAccess.Read, int codePageOverride = -1)
        {
            ValidateOptions(accessMode, codePageOverride);
            if (ifcDatabaseSizeThreshHold.HasValue)
                throw new NotSupportedException("The SQLite provider does not use a model size threshold.");
            if (!File.Exists(path)) throw new FileNotFoundException("Model file not found.", path);
            if (IsDatabasePath(path))
            {
                var model = NewModel();
                try
                {
                    model.Open(path, readOnly: accessMode == XbimDBAccess.Read, pooling: false);
                    CheckSchema(model, schema);
                    progDelegate?.Invoke(100, null);
                    return model;
                }
                catch
                {
                    model.Dispose();
                    throw;
                }
            }
            var type = IsStepPath(path) ? StorageType.Ifc : IsZipPath(path) ? StorageType.Zip : StorageType.Invalid;
            using var stream = File.OpenRead(path);
            return Open(stream, type, schema, XbimModelType.SqliteModel, accessMode, progDelegate, codePageOverride);
        }

        public override IModel Open(Stream stream, StorageType dataType, XbimSchemaVersion schema, XbimModelType modelType,
            XbimDBAccess accessMode = XbimDBAccess.Read, ReportProgressDelegate progDelegate = null, int codePageOverride = -1)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            ValidateOptions(accessMode, codePageOverride);
            if (modelType != XbimModelType.MemoryModel && modelType != XbimModelType.EsentModel && modelType != XbimModelType.SqliteModel)
                throw new ArgumentOutOfRangeException(nameof(modelType));
            if (dataType != StorageType.Ifc && dataType != StorageType.Stp && dataType != StorageType.IfcZip &&
                dataType != StorageType.StpZip && dataType != StorageType.Zip && dataType != StorageType.Xbimp)
                throw new NotSupportedException($"Unsupported model format: {dataType}");
            if (dataType == StorageType.Xbimp && accessMode != XbimDBAccess.Read)
                throw new NotSupportedException("SQLite database images can only be opened read-only from streams.");
            var model = NewModel();
            try
            {
                if (dataType == StorageType.Xbimp)
                    model.OpenReadOnly(stream).GetAwaiter().GetResult();
                else
                {
                    if (modelType == XbimModelType.MemoryModel) model.Open();
                    else model.OpenTemporary();
                    if (dataType == StorageType.Ifc || dataType == StorageType.Stp)
                        model.ImportStep21(stream);
                    else
                    {
                        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                        var entry = archive.Entries.FirstOrDefault(e => IsStepPath(e.Name));
                        if (entry == null) throw new InvalidDataException("The archive contains no IFC or STEP text file.");
                        using var input = entry.Open();
                        model.ImportStep21(input);
                    }
                }
                CheckSchema(model, schema);
                progDelegate?.Invoke(100, null);
                return model;
            }
            catch
            {
                model.Dispose();
                throw;
            }
        }

        public override void Persist(IModel model, string fileName, ReportProgressDelegate progDelegate = null)
        {
            var sqlite = RequireSqliteModel(model);
            if (!IsDatabasePath(fileName)) throw new NotSupportedException("SQLite model files must use .xbimp, .db, .sqlite or .sqlite3.");
            if (sqlite.CurrentTransaction != null) throw new InvalidOperationException("Commit or roll back the transaction before persisting the model.");
            if (!sqlite.IsReadOnly) sqlite.PersistHeader();
            var location = sqlite.DatabaseLocation;
            if (!string.IsNullOrEmpty(location) && string.Equals(Path.GetFullPath(location), Path.GetFullPath(fileName),
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                progDelegate?.Invoke(100, null);
                return;
            }
            var temporaryPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(fileName)), Path.GetRandomFileName());
            using (new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            try
            {
                sqlite.BackupTo(temporaryPath);
                using var input = new FileStream(temporaryPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var output = new FileStream(fileName, FileMode.Create, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
            progDelegate?.Invoke(100, null);
        }

        private SqliteModel NewModel() => new SqliteModel { EntityFactoryResolver = GetFactory, PersistHeaderOnCommit = true };

        private void ValidateSchema(XbimSchemaVersion schema)
        {
            if (schema != XbimSchemaVersion.Ifc2X3 && schema != XbimSchemaVersion.Ifc4 &&
                schema != XbimSchemaVersion.Ifc4x1 && schema != XbimSchemaVersion.Ifc4x3)
                throw new NotSupportedException($"Schema '{schema}' is not supported.");
            GetFactory(schema);
        }

        private static void CheckSchema(SqliteModel model, XbimSchemaVersion schema)
        {
            if (schema != XbimSchemaVersion.Unsupported && schema != model.SchemaVersion)
                throw new InvalidDataException($"Model schema {model.SchemaVersion} does not match requested schema {schema}.");
        }

        private static void ValidateOptions(XbimDBAccess accessMode, int codePageOverride)
        {
            if (accessMode != XbimDBAccess.Read && accessMode != XbimDBAccess.ReadWrite)
                throw new NotSupportedException($"Access mode {accessMode} is not supported.");
            if (codePageOverride != -1) throw new NotSupportedException("Code page overrides are not supported.");
        }

        private static SqliteModel RequireSqliteModel(IModel model)
            => model as SqliteModel ?? throw new NotSupportedException("Only SQLite models are supported.");

        private static bool IsDatabasePath(string path)
        {
            var extension = Path.GetExtension(path);
            return string.Equals(extension, ".db", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(extension, ".sqlite", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(extension, ".sqlite3", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(extension, ".xbimp", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsStepPath(string path) => path.IsStepTextFile();
        private static bool IsZipPath(string path) => path.IsStepZipFile();
    }
}
