using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Xbim.IO.SQLite
{
    public class SqliteGeometryDatabase
: IDisposable
    {

        private bool _disposedValue;
        private string _temporaryDbFile;
        private string _filePath;
        private byte[] _readOnlyDatabaseImage;
        private SqliteConnection _memoryConnection;
        protected string connectionString;

        const string cmdCreateShapeTable = @"CREATE TABLE IF NOT EXISTS shapes(id INTEGER PRIMARY KEY ASC, status INTEGER, data BLOB);
                                                CREATE INDEX idx_status ON shapes (status);";
        
        const string cmdCreateShapePartsTable = @"CREATE TABLE IF NOT EXISTS shape_parts(id INTEGER NOT NULL, part_id INTEGER NOT NULL, data BLOB, PRIMARY KEY (id, part_id));";
       
        const string cmdCreateMeshTable = @"CREATE TABLE IF NOT EXISTS meshes(id INTEGER NOT NULL, granularity INTEGER NOT NULL, data BLOB, PRIMARY KEY (id, granularity));";
        const string cmdCreateBoundsTable = @"CREATE TABLE IF NOT EXISTS bounds(id INTEGER PRIMARY KEY ASC,  data BLOB);";
        const string cmdCreateSettingTable = @"CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY ASC, value TEXT) WITHOUT ROWID";

        const string cmdGetSetting = @"SELECT value FROM settings WHERE key=@key LIMIT 1";
        const string cmdGetVersionString = "SELECT SQLITE_VERSION()";

        const string cmdAddMesh = @"INSERT OR IGNORE INTO meshes(id, granularity, data) VALUES(@id, @granularity, @data)";
        const string cmdAddShape = @"INSERT OR IGNORE INTO shapes(id, status, data) VALUES(@id,@status,@data)";
        const string cmdAddBound = @"INSERT OR IGNORE INTO bounds(id, data) VALUES(@id,@data)";
        
        const string cmdAddShapePart = @"INSERT OR IGNORE INTO shape_parts(id, part_id, data) VALUES(@id,@part_id,@data)";

        const string cmdGetShapeData = @"SELECT  data FROM shapes WHERE id=@id LIMIT 1";
        const string cmdGetMeshData = @"SELECT granularity, data FROM meshes WHERE id=@id LIMIT 1";
        const string cmdGetBoundsData = @"SELECT data FROM bounds WHERE id=@id LIMIT 1";
        
        const string cmdGetAllShapePartsData = @"SELECT part_id, data FROM shape_parts WHERE id=@id";
        const string cmdGetShapePartData = @"SELECT data FROM shape_parts WHERE id=@id AND part_id=@part_id LIMIT 1";
        
        const string cmdUpsertSetting = @"INSERT INTO settings(key, value) VALUES(@key,@value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
        const string cmdShapeCount = @"SELECT count(*) FROM shapes";
        
        const string cmdAttachDb = @"ATTACH @dbpath AS TOIMPORT";
        const string cmdInsertShapesFromImport = @"INSERT INTO shapes SELECT * FROM TOIMPORT.shapes";
        const string cmdInsertBoundsFromImport = @"INSERT INTO bounds SELECT * FROM TOIMPORT.bounds";
        const string cmdInsertMeshesFromImport = @"INSERT INTO meshes SELECT * FROM TOIMPORT.meshes";
        const string cmdInsertShapePartsFromImport = @"INSERT INTO shape_parts SELECT * FROM TOIMPORT.shape_parts";
        
        
        public string ConnectionString => connectionString;


        /// <summary>
        /// Opens an existing SQLite data source using its connection string.
        /// </summary>
        public void OpenConnectionString(string existingConnectionString)
        {
            if (connectionString != null || _temporaryDbFile != null)
                throw new IOException("A database is already open, close it first");
            if (string.IsNullOrWhiteSpace(existingConnectionString))
                throw new ArgumentException("A connection string is required.", nameof(existingConnectionString));

            connectionString = existingConnectionString;
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="name">Short name to identify the database in transactions etc, this is not the file name of the db, set that in Open</param>
        public SqliteGeometryDatabase(string name)
        {
            Name = name;
        }
        
        /// <summary>
        /// Opens a read-only database from a stream without creating a temporary file.
        /// </summary>
        public async Task OpenReadOnly(Stream stream)
        {
            if (connectionString != null || _temporaryDbFile != null)
                throw new IOException("A database is already open, close it first");
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));
            if (!stream.CanRead)
                throw new ArgumentException("The database stream must be readable.", nameof(stream));

            var databaseImage = await SqliteDatabaseStream.ReadImageAsync(stream).ConfigureAwait(false);
            using (var validationConnection = new SqliteConnection("Data Source=:memory:"))
            {
                validationConnection.Open();
                SqliteDatabaseStream.DeserializeReadOnly(validationConnection, databaseImage);
            }

            _readOnlyDatabaseImage = databaseImage;
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = ":memory:",
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            };
            connectionString = builder.ConnectionString;
        }

        /// <summary>
        /// Writes a consistent SQLite database image to the supplied stream.
        /// </summary>
        public void Save(Stream stream)
        {
            if (connectionString == null)
                throw new InvalidOperationException("The database must be open before it can be saved.");
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));

            using var connection = GetConnection();
            SqliteDatabaseStream.Serialize(connection, stream);
        }
        /// <summary>
        /// Opens a temporary copy and deletes it on dispose
        /// </summary>
        /// <param name="fileName"></param>
        /// <param name="readOnly">default is readonly</param>
        /// <param name="pooling">default is true</param>
        /// <param name="timeout"></param>
        /// <returns></returns>
        /// <exception cref="IOException"></exception>
        public void OpenTemporaryCopy(string fileName, bool readOnly = true, bool pooling = false, int? timeout = null)
        {
            if (_temporaryDbFile != null)
                throw new IOException("A temporary database file is already open, close first");

            var tempPath = Path.GetTempPath();
            var tempDbName = Path.Combine(tempPath, Guid.NewGuid().ToString() + ".tmp");
            File.Copy(fileName, tempDbName);
            if (!File.Exists(tempDbName))
            {
                _temporaryDbFile = null;
                throw new IOException("Could not create temporary database file");
            }
            _temporaryDbFile = tempDbName;
            Open(tempDbName, readOnly, pooling, timeout);
        }


        /// <summary>
        /// Closes a temprary database, must be used with OpenTemporary
        /// </summary>
        /// <param name="saveDb">if true saves the database and returns the filename, if false deletes the database on disposal, </param>
        /// <returns></returns>

        public string CloseTemporary(bool saveDb = true)
        {
            Close();

            if (saveDb)
            {

                var name = Path.ChangeExtension(_temporaryDbFile, ".db");
                File.Move(_temporaryDbFile, name);
                _temporaryDbFile = null;
                return name;
            }
            return _temporaryDbFile;
        }

        /// <summary>
        /// Opens a db on a specified temporary file, the file will be deleted on dispose
        /// </summary>
        /// <param name="tmpFilename"></param>
        /// <param name="pooling"></param>
        /// <param name="timeout"></param>
        public void OpenTemporary(string tmpFilename, bool pooling = false, int? timeout = null)
        {
            if (_temporaryDbFile != null)
                throw new IOException("A  database file is already open, close first");
            _temporaryDbFile = tmpFilename;
            Open(_temporaryDbFile, readOnly: false, pooling, timeout);
        }

        public void OpenTemporary(bool pooling = false, int? timeout = null)
        {
            if (_temporaryDbFile != null)
                throw new IOException("A  database file is already open, close first");
            var tempPath = Path.GetTempPath();
            _temporaryDbFile = Path.Combine(tempPath, Guid.NewGuid().ToString() + ".tmp");
            this.Open(_temporaryDbFile, readOnly: false, pooling, timeout);
        }

        public SqliteConnection GetConnection()
        {
            //connections are pooled for efficiency
            var connection = new SqliteConnection(connectionString);
            connection.Open();
            if (_readOnlyDatabaseImage != null)
            {
                try
                {
                    SqliteDatabaseStream.DeserializeReadOnly(connection, _readOnlyDatabaseImage);
                }
                catch
                {
                    connection.Dispose();
                    throw;
                }
            }
            return connection;
        }

        /// <summary>
        /// Creates or opens a persistent file based or an in-memory graph database
        /// </summary>
        /// <param name="dbFileName">Name of the database file, if null an in memory database is created</param>
        /// <param name="readOnly">Specifies whether the database should be opened in read-only mode</param>
        /// <param name="pooling">Specifies whether connection pooling should be enabled</param>
        /// <param name="timeout">Specifies the default timeout for the database connection</param>
        public virtual void Open(string dbFileName = null, bool readOnly = false, bool pooling = false, int? timeout = null)
        {

            var databaseHasNoSchema = true;

            var builder = new SqliteConnectionStringBuilder();

            if (timeout.HasValue)
                builder.DefaultTimeout = timeout.Value;
            builder.Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate;
            builder.Pooling = pooling;
            builder.Cache = SqliteCacheMode.Shared;
            if (dbFileName == null) //create an in-memory database shared by the keeper and operation connections
            {
                builder.DataSource = $"file:geometry-{Guid.NewGuid():N}?mode=memory&cache=shared";
                builder.Mode = SqliteOpenMode.ReadWriteCreate;
                builder.Pooling = false;
                connectionString = builder.ConnectionString;
                _memoryConnection = new SqliteConnection(connectionString);
                _memoryConnection.Open();
            }
            else
            {
                var fullPath = Path.GetFullPath(dbFileName); //this will throw exceptions if the path contains invalid characters or invalid full path
                builder.DataSource = dbFileName;
                _filePath = fullPath;
                connectionString = builder.ConnectionString;
                databaseHasNoSchema = !File.Exists(fullPath);
            }

            if (databaseHasNoSchema)
                OnCreateTables();
            //Initialise();
        }
        
        /// <summary>
        /// Imports the geometrical tables from another geometry database.
        /// This will not work if the database is in memory.
        /// Note that will not import settings from the other database.
        /// </summary>
        /// <param name="toImport"> The other DB to import. </param>
        public void Import(SqliteGeometryDatabase toImport)
        {
            if(string.IsNullOrEmpty(toImport._filePath))
                throw new ArgumentException("The database to import must be a file based database");
            Import(toImport._filePath);
        }
        
        /// <summary>
        /// Imports the geometrical tables from another geometry database.
        /// This will not work if the database is in memory.
        /// Note that will not import settings from the other database.
        /// </summary>
        /// <param name="dbPathToImport"> The path to the other DB to import. </param>
        public void Import(string dbPathToImport)
        {
            var connection = GetConnection();
            using var importCmd = connection.CreateCommand();
            importCmd.CommandText = cmdAttachDb;
            importCmd.Parameters.SetWithValue("@dbpath", dbPathToImport);
            importCmd.ExecuteNonQuery();
            importCmd.CommandText = cmdInsertShapesFromImport;
            importCmd.ExecuteNonQuery();
            importCmd.CommandText = cmdInsertBoundsFromImport;
            importCmd.ExecuteNonQuery();
            importCmd.CommandText = cmdInsertMeshesFromImport;
            importCmd.ExecuteNonQuery();
            importCmd.CommandText = cmdInsertShapePartsFromImport;
            importCmd.ExecuteNonQuery();
            connection.Close();
        }

        protected virtual void OnCreateTables()
        {
            var connection = GetConnection();
            using var cmd = new SqliteCommand(cmdCreateShapeTable, connection);

            cmd.CommandText = cmdCreateShapeTable;
            cmd.ExecuteNonQuery();
            cmd.CommandText = cmdCreateBoundsTable;
            cmd.ExecuteNonQuery();
            cmd.CommandText = cmdCreateMeshTable;
            cmd.ExecuteNonQuery();
            cmd.CommandText = cmdCreateShapePartsTable;
            cmd.ExecuteNonQuery();
            cmd.CommandText = cmdCreateSettingTable;
            cmd.ExecuteNonQuery();
            connection.Close();
        }

        /// <summary>
        /// Initialise ensure Write Ahead Logging used
        /// </summary>
        protected virtual void Initialise()
        {
            var connection = GetConnection();
            using var walCmd = new SqliteCommand(@" PRAGMA journal_mode = 'wal' ", connection);
            walCmd.ExecuteNonQuery();
            connection.Close();
        }

        public Version DatabaseVersion
        {
            get
            {
                var connection = GetConnection();
                using var getVersionCmd = new SqliteCommand(cmdGetVersionString, connection);
                string versionString = getVersionCmd.ExecuteScalar().ToString();
                connection.Close();
                return new Version(versionString);
            }
        }

        public void Close()
        {
            _memoryConnection?.Dispose();
            _memoryConnection = null;
            SqliteConnection.ClearAllPools();
        }

        /// <summary>
        /// Add shapes to the DB as a batch operation. This will be more performant, because all the inserts will reuse the command.
        /// </summary>
        /// <param name="connection">DB connection</param>
        /// <param name="shapes">Collection of shapes</param>
        /// <returns>Number of inserted rows</returns>
        public int AddShapes(SqliteConnection connection, IEnumerable<(int id, int status, byte[] data)> shapes)
        {
            var result = 0;
            using var addShapeCommand = connection.CreateCommand();
            addShapeCommand.CommandText = cmdAddShape;

            foreach (var (id, status, data) in shapes)
            {
                addShapeCommand.Parameters.SetWithValue("@id", id);
                addShapeCommand.Parameters.SetWithValue("@status", status);
                addShapeCommand.Parameters.SetWithValue("@data", data);
                result += addShapeCommand.ExecuteNonQuery();
            }

            return result;
        }

        /// <summary>
        /// Add a single shape
        /// </summary>
        /// <param name="connection"></param>
        /// <param name="id"></param>
        /// <param name="status"></param>
        /// <param name="data"></param>
        /// <returns></returns>
        public int AddShape(SqliteConnection connection, int id, int status, byte[] data)
        {
            using var addShapeCommand = connection.CreateCommand();
            addShapeCommand.CommandText = cmdAddShape;
            addShapeCommand.Parameters.SetWithValue("@id", id);
            addShapeCommand.Parameters.SetWithValue("@status", status);
            addShapeCommand.Parameters.SetWithValue("@data", data);
            return addShapeCommand.ExecuteNonQuery();
        }
        
        public int AddBounds(SqliteConnection connection, int id, byte[] data)
        {
            using var addBoundsCommand = connection.CreateCommand();
            addBoundsCommand.CommandText = cmdAddBound;
            addBoundsCommand.Parameters.SetWithValue("@id", id);
            addBoundsCommand.Parameters.SetWithValue("@data", data);
            return addBoundsCommand.ExecuteNonQuery();
        }
        
        public int AddMesh(SqliteConnection connection, int id, int granularity, byte[] data)
        {
            using var addMeshCommand = connection.CreateCommand();
            addMeshCommand.CommandText = cmdAddMesh;
            addMeshCommand.Parameters.SetWithValue("@id", id);
            addMeshCommand.Parameters.SetWithValue("@granularity", granularity);
            addMeshCommand.Parameters.SetWithValue("@data", data);
            return addMeshCommand.ExecuteNonQuery();
        }
        
        public int AddShapePart(SqliteConnection connection, int id, int part_id, byte[] data)
        {
            using var addShapePartCommand = connection.CreateCommand();
            addShapePartCommand.CommandText = cmdAddShapePart;
            addShapePartCommand.Parameters.SetWithValue("@id", id);
            addShapePartCommand.Parameters.SetWithValue("@part_id", part_id);
            addShapePartCommand.Parameters.SetWithValue("@data", data);
            return addShapePartCommand.ExecuteNonQuery();
        }
        
        public int AddShapeParts(SqliteConnection connection, IEnumerable<(int, int, byte[])> partsData)
        {
            var result = 0;
            using var addShapePartCommand = connection.CreateCommand();
            addShapePartCommand.CommandText = cmdAddShapePart;
            foreach (var (shapeId, part_id, data) in partsData)
            {
                addShapePartCommand.Parameters.SetWithValue("@id", shapeId);
                addShapePartCommand.Parameters.SetWithValue("@part_id", part_id);
                addShapePartCommand.Parameters.SetWithValue("@data", data);
                result += addShapePartCommand.ExecuteNonQuery();
            }
            return result;
        }

        public int UpsertSetting(SqliteConnection connection, string key, string value)
        {
            using var upsertSettingCmd = connection.CreateCommand();
            upsertSettingCmd.CommandText = cmdUpsertSetting;
            upsertSettingCmd.Parameters.SetWithValue("@key", key);
            upsertSettingCmd.Parameters.SetWithValue("@value", value);
            return upsertSettingCmd.ExecuteNonQuery();
        }

        public string GetSetting(SqliteConnection connection, string key)
        {
            using var getSettingCmd = new SqliteCommand(cmdGetSetting, connection);
            getSettingCmd.Parameters.SetWithValue("@key", key);
            return (string)getSettingCmd.ExecuteScalar();
        }

        public byte[] GetShapeData(SqliteConnection connection, int nodeId)
        {
            using var getShapeDataCmd = connection.CreateCommand();
            getShapeDataCmd.CommandText = cmdGetShapeData;
            getShapeDataCmd.Parameters.SetWithValue("@id", nodeId);
            return (byte[])getShapeDataCmd.ExecuteScalar();
        }
        

        public IDictionary<int, byte[]> GetShapePartData(SqliteConnection connection, int nodeId)
        {
            using var getShapePartDataCmd = connection.CreateCommand();
            getShapePartDataCmd.CommandText = cmdGetAllShapePartsData;
            getShapePartDataCmd.Parameters.SetWithValue("@id", nodeId);
            var layers = new Dictionary<int, byte[]>();
            using var sqlReader = getShapePartDataCmd.ExecuteReader();
            while (sqlReader.Read())
            {
                var layerData = GetDataBytes(sqlReader, 1);
                var part_id = sqlReader.GetInt16(0);
                if (layerData != null && layerData.Length > 0)
                {
                    layers[part_id] = layerData;
                }
            }
            return layers;
        }
        
        public byte[] GetShapePartData(SqliteConnection connection, int nodeId, int part_id)
        {
            using var getShapePartDataCmd = connection.CreateCommand();
            getShapePartDataCmd.CommandText = cmdGetShapePartData;
            getShapePartDataCmd.Parameters.SetWithValue("@id", nodeId);
            getShapePartDataCmd.Parameters.SetWithValue("@part_id", part_id);
            return (byte[])getShapePartDataCmd.ExecuteScalar();
        }
        
        public IDictionary<int, byte[]> GetMeshData(SqliteConnection connection, int id)
        {

            using var getMeshDataCmd = connection.CreateCommand();
            getMeshDataCmd.CommandText = cmdGetMeshData;

            getMeshDataCmd.Parameters.SetWithValue("@id", id);

            using var sqlReader = getMeshDataCmd.ExecuteReader();
            var result = new Dictionary<int, byte[]>();

            while (sqlReader.Read())
            {
                var meshData = GetDataBytes(sqlReader, 1);
                var granularity = sqlReader.GetInt16(0);
                if (meshData != null && meshData.Length > 0)
                {
                    result[granularity] = meshData;
                }
            }
            return result;

        }
        
        public byte[] GetBoundsData(SqliteConnection connection, int nodeId)
        {
            using var getBoundsDataCmd = connection.CreateCommand();
            getBoundsDataCmd.CommandText = cmdGetBoundsData;
            getBoundsDataCmd.Parameters.SetWithValue("@id", nodeId);
            return (byte[])getBoundsDataCmd.ExecuteScalar();
        }

        private byte[] GetDataBytes(SqliteDataReader sqlReader, int col)
        {
            int numBytes = (int)sqlReader.GetBytes(col, 0, null, 0, 0);
            if (numBytes > 0)
            {
                var buffer = new byte[numBytes];
                sqlReader.GetBytes(col, 0, buffer, 0, numBytes);
                return buffer;
            }
            else
                return null;
        }


        #region Dispose

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposedValue)
            {
                if (disposing)
                {
                    Close();
                    _readOnlyDatabaseImage = null;
                    if (_temporaryDbFile != null && File.Exists(_temporaryDbFile))
                        File.Delete(_temporaryDbFile);
                }
                _disposedValue = true;
            }
        }



        public void Dispose()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
        #endregion


        internal List<SqliteCommand> Commands { get; set; }
        public string Name { get; private set; }
        /// <summary>
        ///  Counts instances, if the connection is not open -1 returned;
        /// </summary>
        /// <returns></returns>
        public long Count()
        {
            using var connection = GetConnection();
            using var shapeCountCommand = new SqliteCommand(cmdShapeCount, connection);
            return (long)shapeCountCommand.ExecuteScalar();

        }
    }
}