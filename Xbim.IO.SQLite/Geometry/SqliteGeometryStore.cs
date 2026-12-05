using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Linq;
using Xbim.Common;
using Xbim.Common.Geometry;

namespace Xbim.IO.SQLite
{
    /// <summary>Stores xBIM shape geometry, instances, and regions in a SQLite database.</summary>
    public sealed class SqliteGeometryStore : IGeometryStore
    {
        private const string ShapesTable = "xbim_geometry_store_shapes";
        private const string InstancesTable = "xbim_geometry_store_instances";
        private const string RegionsTable = "xbim_geometry_store_regions";

        private readonly SqliteGeometryDatabase _database;
        private readonly bool _readOnly;
        private readonly object _initialiserLock = new();
        private bool _initialiserActive;
        private bool _disposed;
        private Initialiser _activeInitialiser;

        public SqliteGeometryStore(SqliteGeometryDatabase database, bool readOnly = false)
        {
            _database = database ?? throw new ArgumentNullException(nameof(database));
            _readOnly = readOnly;
            if (!_readOnly)
                EnsureSchema();
        }

        public bool IsEmpty
        {
            get
            {
                EnsureNotDisposed();
                using var connection = _database.GetConnection();
                long geometryCount = 0;
                if (TableExists(connection, ShapesTable))
                {
                    using var shapesCommand = connection.CreateCommand();
                    shapesCommand.CommandText = $"SELECT COUNT(*) FROM {ShapesTable}";
                    geometryCount += Convert.ToInt64(shapesCommand.ExecuteScalar());
                }
                if (TableExists(connection, RegionsTable))
                {
                    using var regionsCommand = connection.CreateCommand();
                    regionsCommand.CommandText = $"SELECT COUNT(*) FROM {RegionsTable}";
                    geometryCount += Convert.ToInt64(regionsCommand.ExecuteScalar());
                }
                return geometryCount == 0;
            }
        }

        public IGeometryStoreInitialiser BeginInit()
        {
            lock (_initialiserLock)
            {
                EnsureNotDisposed();
                if (_readOnly)
                    throw new InvalidOperationException("The geometry store is read-only.");
                if (_initialiserActive)
                    throw new InvalidOperationException("A geometry store initialisation is already in progress.");

                _initialiserActive = true;
                SqliteConnection connection = null;
                SqliteTransaction transaction = null;
                try
                {
                    connection = _database.GetConnection();
                    transaction = connection.BeginTransaction();
                    Execute(connection, transaction, $"DELETE FROM {InstancesTable}; DELETE FROM {ShapesTable}; DELETE FROM {RegionsTable};");
                    var initialiser = new Initialiser(this, connection, transaction);
                    _activeInitialiser = initialiser;
                    return initialiser;
                }
                catch
                {
                    transaction?.Dispose();
                    connection?.Dispose();
                    EndInitialisation();
                    throw;
                }
            }
        }

        public IGeometryStoreReader BeginRead()
        {
            EnsureNotDisposed();
            return new Reader(_database.GetConnection());
        }

        public void Dispose()
        {
            Initialiser initialiser;
            lock (_initialiserLock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                initialiser = _activeInitialiser;
            }
            initialiser?.Dispose();
        }

        private void EnsureNotDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SqliteGeometryStore));
        }

        private void EnsureSchema()
        {
            using var connection = _database.GetConnection();
            using var command = connection.CreateCommand();
            command.CommandText = $@"
CREATE TABLE IF NOT EXISTS {ShapesTable}(
    shape_label INTEGER PRIMARY KEY,
    ifc_shape_label INTEGER NOT NULL,
    geometry_hash INTEGER NOT NULL,
    reference_count INTEGER NOT NULL,
    lod INTEGER NOT NULL,
    format INTEGER NOT NULL,
    bounding_box BLOB NOT NULL,
    shape_data BLOB,
    displacement_x REAL,
    displacement_y REAL,
    displacement_z REAL
);
CREATE TABLE IF NOT EXISTS {InstancesTable}(
    instance_label INTEGER PRIMARY KEY AUTOINCREMENT,
    ifc_type_id INTEGER NOT NULL,
    ifc_product_label INTEGER NOT NULL,
    style_label INTEGER NOT NULL,
    shape_geometry_label INTEGER NOT NULL,
    representation_context INTEGER NOT NULL,
    representation_type INTEGER NOT NULL,
    transformation BLOB NOT NULL,
    bounding_box BLOB NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_xbim_geometry_store_instances_product ON {InstancesTable}(ifc_product_label);
CREATE INDEX IF NOT EXISTS idx_xbim_geometry_store_instances_type ON {InstancesTable}(ifc_type_id);
CREATE INDEX IF NOT EXISTS idx_xbim_geometry_store_instances_style ON {InstancesTable}(style_label);
CREATE INDEX IF NOT EXISTS idx_xbim_geometry_store_instances_geometry ON {InstancesTable}(shape_geometry_label);
CREATE INDEX IF NOT EXISTS idx_xbim_geometry_store_instances_context ON {InstancesTable}(representation_context);
CREATE TABLE IF NOT EXISTS {RegionsTable}(
    shape_label INTEGER PRIMARY KEY,
    context_label INTEGER NOT NULL UNIQUE,
    data BLOB NOT NULL
);";
            command.ExecuteNonQuery();
        }

        private void EndInitialisation()
        {
            lock (_initialiserLock)
            {
                _initialiserActive = false;
                _activeInitialiser = null;
            }
        }

        private static bool TableExists(SqliteConnection connection, string tableName)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=@name LIMIT 1";
            command.Parameters.AddWithValue("@name", tableName);
            return command.ExecuteScalar() != null;
        }

        private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        private sealed class Initialiser : IGeometryStoreInitialiser, IDisposable
        {
            private readonly SqliteGeometryStore _store;
            private SqliteConnection _connection;
            private SqliteTransaction _transaction;

            public Initialiser(SqliteGeometryStore store, SqliteConnection connection, SqliteTransaction transaction)
            {
                _store = store;
                _connection = connection;
                _transaction = transaction;
            }

            public int AddShapeGeometry(XbimShapeGeometry geometry)
            {
                EnsureActive();
                if (geometry == null)
                    throw new ArgumentNullException(nameof(geometry));

                var label = GetNextShapeGeometryLabel();
                using var command = _connection.CreateCommand();
                command.Transaction = _transaction;
                command.CommandText = $@"INSERT INTO {ShapesTable}
(shape_label, ifc_shape_label, geometry_hash, reference_count, lod, format, bounding_box, shape_data, displacement_x, displacement_y, displacement_z)
VALUES(@label, @ifcLabel, @hash, @references, @lod, @format, @bounds, @data, @dx, @dy, @dz);";
                command.Parameters.AddWithValue("@label", label);
                AddGeometryParameters(command, geometry);
                command.ExecuteNonQuery();
                geometry.ShapeLabel = label;
                return label;
            }

            public int AddShapeInstance(XbimShapeInstance instance, int geometryLabel)
            {
                EnsureActive();
                if (instance == null)
                    throw new ArgumentNullException(nameof(instance));
                if (geometryLabel <= 0)
                    throw new ArgumentOutOfRangeException(nameof(geometryLabel));

                using (var geometryCommand = _connection.CreateCommand())
                {
                    geometryCommand.Transaction = _transaction;
                    geometryCommand.CommandText = $"SELECT 1 FROM {ShapesTable} WHERE shape_label=@label LIMIT 1";
                    geometryCommand.Parameters.AddWithValue("@label", geometryLabel);
                    if (geometryCommand.ExecuteScalar() == null)
                        throw new ArgumentException($"No shape geometry with label {geometryLabel} exists.", nameof(geometryLabel));
                }

                using var command = _connection.CreateCommand();
                command.Transaction = _transaction;
                command.CommandText = $@"INSERT INTO {InstancesTable}
(ifc_type_id, ifc_product_label, style_label, shape_geometry_label, representation_context, representation_type, transformation, bounding_box)
VALUES(@type, @product, @style, @geometry, @context, @representation, @transformation, @bounds);";
                command.Parameters.AddWithValue("@type", instance.IfcTypeId);
                command.Parameters.AddWithValue("@product", instance.IfcProductLabel);
                command.Parameters.AddWithValue("@style", instance.StyleLabel);
                command.Parameters.AddWithValue("@geometry", geometryLabel);
                command.Parameters.AddWithValue("@context", instance.RepresentationContext);
                command.Parameters.AddWithValue("@representation", (int)instance.RepresentationType);
                command.Parameters.AddWithValue("@transformation", instance.Transformation.ToArray(false));
                command.Parameters.AddWithValue("@bounds", instance.BoundingBox.ToDoublesArray());
                command.ExecuteNonQuery();
                using var labelCommand = _connection.CreateCommand();
                labelCommand.Transaction = _transaction;
                labelCommand.CommandText = "SELECT last_insert_rowid()";
                instance.InstanceLabel = checked(Convert.ToInt32(labelCommand.ExecuteScalar()));
                instance.ShapeGeometryLabel = geometryLabel;
                return instance.InstanceLabel;
            }

            public int AddRegions(XbimRegionCollection regions)
            {
                EnsureActive();
                if (regions == null)
                    throw new ArgumentNullException(nameof(regions));

                var label = GetNextShapeGeometryLabel();
                using var command = _connection.CreateCommand();
                command.Transaction = _transaction;
                command.CommandText = $@"INSERT INTO {RegionsTable}(shape_label, context_label, data) VALUES(@label, @context, @data);";
                command.Parameters.AddWithValue("@label", label);
                command.Parameters.AddWithValue("@context", regions.ContextLabel);
                command.Parameters.AddWithValue("@data", regions.ToArray());
                command.ExecuteNonQuery();
                ((IXbimShapeGeometryData)regions).ShapeLabel = label;
                return label;
            }

            private int GetNextShapeGeometryLabel()
            {
                using var command = _connection.CreateCommand();
                command.Transaction = _transaction;
                command.CommandText = $@"SELECT COALESCE(MAX(shape_label), 0) + 1 FROM (
SELECT shape_label FROM {ShapesTable}
UNION ALL
SELECT shape_label FROM {RegionsTable});";
                return checked(Convert.ToInt32(command.ExecuteScalar()));
            }

            public void Commit()
            {
                EnsureActive();
                try
                {
                    using var command = _connection.CreateCommand();
                    command.Transaction = _transaction;
                    command.CommandText = $@"UPDATE {ShapesTable}
SET reference_count = (SELECT COUNT(*) FROM {InstancesTable} WHERE shape_geometry_label={ShapesTable}.shape_label);";
                    command.ExecuteNonQuery();
                    _transaction.Commit();
                }
                finally
                {
                    Finish();
                }
            }

            private static void AddGeometryParameters(SqliteCommand command, XbimShapeGeometry geometry)
            {
                command.Parameters.AddWithValue("@ifcLabel", geometry.IfcShapeLabel);
                command.Parameters.AddWithValue("@hash", geometry.GeometryHash);
                command.Parameters.AddWithValue("@references", geometry.ReferenceCount);
                command.Parameters.AddWithValue("@lod", (int)geometry.LOD);
                command.Parameters.AddWithValue("@format", (int)geometry.Format);
                command.Parameters.AddWithValue("@bounds", geometry.BoundingBox.ToDoublesArray());
                var geometryData = (IXbimShapeGeometryData)geometry;
                command.Parameters.AddWithValue("@data", (object)geometryData.ShapeData ?? DBNull.Value);
                var displacement = geometry.LocalShapeDisplacement;
                if (displacement.HasValue)
                {
                    var vector = (IVector3D)displacement.Value;
                    command.Parameters.AddWithValue("@dx", vector.X);
                    command.Parameters.AddWithValue("@dy", vector.Y);
                    command.Parameters.AddWithValue("@dz", vector.Z);
                }
                else
                {
                    command.Parameters.AddWithValue("@dx", DBNull.Value);
                    command.Parameters.AddWithValue("@dy", DBNull.Value);
                    command.Parameters.AddWithValue("@dz", DBNull.Value);
                }
            }

            private void EnsureActive()
            {
                if (_transaction == null)
                    throw new InvalidOperationException("The geometry store initialiser has already completed.");
            }

            private void Finish()
            {
                _transaction?.Dispose();
                _transaction = null;
                _connection?.Dispose();
                _connection = null;
                _store.EndInitialisation();
            }

            public void Dispose()
            {
                if (_transaction == null)
                    return;
                try
                {
                    _transaction.Rollback();
                }
                finally
                {
                    Finish();
                }
            }
        }

        private sealed class Reader : IGeometryStoreReader
        {
            private readonly XbimContextRegionCollection _regions = new();
            private readonly HashSet<int> _contextIds = new();
            private readonly bool _hasSchema;
            private SqliteConnection _connection;

            public Reader(SqliteConnection connection)
            {
                _connection = connection;
                try
                {
                    _hasSchema = TableExists(connection, ShapesTable) && TableExists(connection, InstancesTable);
                    ReadRegions(connection);
                    foreach (var region in _regions)
                        _contextIds.Add(region.ContextLabel);
                }
                catch
                {
                    _connection.Dispose();
                    _connection = null;
                    throw;
                }
            }

            public IEnumerable<XbimShapeInstance> ShapeInstances => ReadInstances(null, null);
            public IEnumerable<XbimShapeGeometry> ShapeGeometries => ReadGeometries(null, true);
            public ISet<int> StyleIds => new HashSet<int>(ReadInstances(null, null, true).Select(instance => instance.StyleLabel).Where(style => style > 0));
            public XbimContextRegionCollection ContextRegions => _regions;
            public IEnumerable<int> ContextIds => _contextIds;

            public IEnumerable<XbimShapeInstance> ShapeInstancesOfContext(int contextId) => ReadInstances("representation_context", contextId);
            public XbimShapeGeometry ShapeGeometry(int geometryLabel) => ReadGeometries(geometryLabel, false).FirstOrDefault() ?? new XbimShapeGeometry();
            public XbimShapeGeometry ShapeGeometryOfInstance(XbimShapeInstance instance) => instance == null ? throw new ArgumentNullException(nameof(instance)) : ShapeGeometry(instance.ShapeGeometryLabel);
            public IEnumerable<XbimShapeInstance> ShapeInstancesOfEntity(IPersistEntity entity) => entity == null ? throw new ArgumentNullException(nameof(entity)) : ShapeInstancesOfEntity(entity.EntityLabel);
            public IEnumerable<XbimShapeInstance> ShapeInstancesOfEntity(int entityLabel) => ReadInstances("ifc_product_label", entityLabel, true);
            public IEnumerable<XbimShapeInstance> ShapeInstancesOfEntityType(int typeId) => ReadInstances("ifc_type_id", typeId, true);
            public IEnumerable<XbimShapeInstance> ShapeInstancesOfStyle(int styleId) => ReadInstances("style_label", styleId, true);
            public IEnumerable<XbimShapeInstance> ShapeInstancesOfGeometry(int geometryLabel) => ReadInstances("shape_geometry_label", geometryLabel, true);

            public XbimRect3D BoundingBox(int entityLabel)
            {
                var bounds = XbimRect3D.Empty;
                foreach (var instance in ShapeInstancesOfEntity(entityLabel))
                    bounds.Union(instance.BoundingBox);
                return bounds;
            }

            private IEnumerable<XbimShapeInstance> ReadInstances(string column, int? value, bool onlyKnownContexts = false)
            {
                EnsureNotDisposed();
                if (!_hasSchema)
                    yield break;

                using var command = _connection.CreateCommand();
                command.CommandText = $@"SELECT instance_label, ifc_type_id, ifc_product_label, style_label, shape_geometry_label, representation_context, representation_type, transformation, bounding_box FROM {InstancesTable}"
                    + (column == null ? string.Empty : $" WHERE {column}=@value")
                    + " ORDER BY instance_label";
                if (value.HasValue)
                    command.Parameters.AddWithValue("@value", value.Value);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var instance = new XbimShapeInstance(reader.GetInt32(0))
                    {
                        IfcTypeId = reader.GetInt16(1),
                        IfcProductLabel = reader.GetInt32(2),
                        StyleLabel = reader.GetInt32(3),
                        ShapeGeometryLabel = reader.GetInt32(4),
                        RepresentationContext = reader.GetInt32(5),
                        RepresentationType = (XbimGeometryRepresentationType)reader.GetInt32(6),
                        Transformation = XbimMatrix3D.FromArray((byte[])reader[7]),
                        BoundingBox = XbimRect3D.FromArray((byte[])reader[8])
                    };
                    if (!onlyKnownContexts || _contextIds.Contains(instance.RepresentationContext))
                        yield return instance;
                }
            }

            private IEnumerable<XbimShapeGeometry> ReadGeometries(int? label, bool excludeRegions)
            {
                EnsureNotDisposed();
                if (!_hasSchema)
                    yield break;

                using var command = _connection.CreateCommand();
                command.CommandText = $@"SELECT shape_label, ifc_shape_label, geometry_hash, reference_count, lod, format, bounding_box, shape_data, displacement_x, displacement_y, displacement_z FROM {ShapesTable}"
                    + (label.HasValue ? " WHERE shape_label=@label" : string.Empty)
                    + (label.HasValue ? string.Empty : " ORDER BY shape_label");
                if (label.HasValue)
                    command.Parameters.AddWithValue("@label", label.Value);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var geometry = new XbimShapeGeometry
                    {
                        ShapeLabel = reader.GetInt32(0),
                        IfcShapeLabel = reader.GetInt32(1),
                        GeometryHash = reader.GetInt32(2),
                        ReferenceCount = reader.GetInt32(3),
                        LOD = (XbimLOD)reader.GetInt32(4),
                        Format = (XbimGeometryType)reader.GetInt32(5),
                        BoundingBox = XbimRect3D.FromArray((byte[])reader[6])
                    };
                    if (!reader.IsDBNull(7))
                        ((IXbimShapeGeometryData)geometry).ShapeData = (byte[])reader[7];
                    if (!reader.IsDBNull(8))
                        geometry.LocalShapeDisplacement = new XbimVector3D(reader.GetDouble(8), reader.GetDouble(9), reader.GetDouble(10));
                    if (!excludeRegions || geometry.Format != XbimGeometryType.Region)
                        yield return geometry;
                }
            }

            private void ReadRegions(SqliteConnection connection)
            {
                if (!TableExists(connection, RegionsTable))
                    return;
                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT shape_label, context_label, data FROM {RegionsTable} ORDER BY shape_label";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var regions = XbimRegionCollection.FromArray((byte[])reader[2]);
                    ((IXbimShapeGeometryData)regions).ShapeLabel = reader.GetInt32(0);
                    regions.ContextLabel = reader.GetInt32(1);
                    _regions.Add(regions);
                }
            }

            private void EnsureNotDisposed()
            {
                if (_connection == null)
                    throw new ObjectDisposedException(nameof(Reader));
            }

            public void Dispose()
            {
                _connection?.Dispose();
                _connection = null;
            }
        }
    }
}
