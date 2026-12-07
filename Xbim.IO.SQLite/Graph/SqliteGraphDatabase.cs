using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Xbim.Common;

namespace Xbim.IO.SQLite
{
    /// <summary>A SQLite-backed store for graph nodes, references and settings.</summary>
    /// <remarks>Open a file or in-memory database before accessing its contents. Dispose the instance to release resources and delete any temporary file.</remarks>
    public class SqliteGraphDatabase : IDisposable
    {
        protected SqliteConnection writeConnection;
        private bool _disposedValue;
        private SqliteCommand _upsertNodeCommand;
        private SqliteCommand _upsertEmptyNodeCommand;
        private SqliteCommand _addArcCommand;
        private SqliteCommand _selectArcsToCommand;
        private SqliteCommand _nodeCountCommand;
        private SqliteCommand _nodeCountOfCommand;
        private SqliteCommand _getNodeCmd;
        private SqliteCommand _getTypeCmd;
        private SqliteCommand _getNodeAndArcsCmd;
        private SqliteCommand _upsertSettingCmd;
        private SqliteCommand _getSettingCmd;
        private SqliteCommand _getDataCmd;
        private SqliteCommand _getVersionCmd;
        private SqliteCommand _addNodeCommand;
        private SqliteCommand _deleteNodeCommand;
        private SqliteCommand _useWAL;

        private string _temporaryDbFile;
        private byte[] _readOnlyDatabaseImage;
        private SqliteTransaction _currentTransaction;
        internal GraphDbTransaction ActiveTransaction { get; set; }
        protected string connectionString;
        protected bool _inMemoryDb;
        const string cmdCreateSettingTable = @"CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY ASC, value TEXT) WITHOUT ROWID";
        const string cmdUpsertSetting = @"INSERT INTO settings(key, value) VALUES(@key,@value) ON CONFLICT(key) DO UPDATE SET value=excluded.value";
        const string cmdGetSetting = @"SELECT value FROM settings WHERE key=@key LIMIT 1";
        const string cmdGetVersionString = "SELECT SQLITE_VERSION()";
        const string cmdCreateNodeTable = @"CREATE TABLE IF NOT EXISTS nodes(id INTEGER PRIMARY KEY ASC, type INTEGER, data BLOB);
                                                CREATE INDEX idx_type ON nodes (type);";
        const string cmdUpsertNode = @"INSERT INTO nodes(id, type, data) VALUES(@id,@type,@data) ON CONFLICT(id) DO UPDATE SET type=excluded.type, data=excluded.data";
        const string cmdUpsertEmptyNode = @"INSERT OR IGNORE INTO nodes(id, type) VALUES(@id, @type)";
        const string cmdDeleteNode = @"DELETE FROM nodes WHERE id=@id";

        //the references table
        const string cmdCreateArcTable = @"CREATE TABLE IF NOT EXISTS arcs(from_node INTEGER, to_node INTEGER, PRIMARY KEY (from_node, to_node)) WITHOUT ROWID";
        const string cmdAddArc = @"INSERT OR IGNORE INTO arcs(from_node, to_node) VALUES(@from_id, @to_id)";
        const string cmdAddNode = @"INSERT OR IGNORE INTO nodes(id, type, data) VALUES(@id,@type,@data)";


        //queries
        const string cmdGetNodeAndArcs = @"SELECT type, data, arcs.to_node FROM nodes 
                                                INNER JOIN arcs ON id=from_node WHERE id=@id";
        internal const string cmdGetNode = @"SELECT type, data FROM nodes WHERE id=@id LIMIT 1";

        internal const string cmdGetData = @"SELECT data FROM nodes WHERE id=@id LIMIT 1";


        internal const string cmdGetType = @"SELECT type FROM nodes WHERE id=@id LIMIT 1";
        const string cmdSelectArcsTo = @"SELECT id, type, data FROM arcs 
                                                INNER JOIN nodes ON id=to_node
                                                WHERE from_node = @select";
        const string cmdNodeCount = @"SELECT count(*) FROM nodes";
        const string cmdNodeCountOf = @"SELECT count(type) FROM nodes WHERE type=@type";

        /// <summary>Gets the connection string of the opened database.</summary>
        public string ConnectionString => connectionString;

        /// <summary>Gets the active SQLite transaction, or <see langword="null"/> when none is active.</summary>
        public SqliteTransaction CurrentTransaction { get => _currentTransaction; internal set => _currentTransaction = value; }

        /// <summary>Creates a graph database instance without opening it.</summary>
        /// <param name="name">A descriptive name; the database path is supplied to <see cref="Open"/>.</param>
        public SqliteGraphDatabase(string name)
        {
            Name = name;
        }

        /// <summary>Begins a transaction using read-uncommitted isolation.</summary>
        /// <param name="name">A descriptive transaction name.</param>
        /// <returns>The transaction; dispose it when finished.</returns>
        public virtual ITransaction BeginTransaction(string name = "")
            => new GraphDbTransaction(this, writeConnection.BeginTransaction(IsolationLevel.ReadUncommitted)) { Name = name };

        /// <summary>Begins a transaction using the specified isolation level.</summary>
        /// <param name="isolationLevel">The requested SQLite transaction isolation level.</param>
        /// <param name="name">A descriptive transaction name.</param>
        /// <returns>The transaction; dispose it when finished.</returns>
        public virtual ITransaction BeginTransaction(IsolationLevel isolationLevel, string name = "")
            => new GraphDbTransaction(this, writeConnection.BeginTransaction(isolationLevel)) { Name = name };

        /// <summary>Opens a read-only SQLite database image in memory without creating a temporary file.</summary>
        /// <param name="stream">The readable stream containing the image, starting at its current position. It remains open.</param>
        /// <returns>A task that completes when the image is loaded.</returns>
        /// <exception cref="IOException">A database or temporary file is already open.</exception>
        /// <exception cref="InvalidDataException">The image is empty or cannot be deserialized.</exception>
        /// <exception cref="NotSupportedException">The image exceeds the supported size of 2 GB.</exception>
        public async Task OpenReadOnly(Stream stream)
        {
            if (_temporaryDbFile != null || IsOpen)
                throw new IOException("A database is already open, close it first");
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));
            if (!stream.CanRead)
                throw new ArgumentException("The database stream must be readable.", nameof(stream));

            var databaseImage = await SqliteDatabaseStream.ReadImageAsync(stream).ConfigureAwait(false);
            Open();
            try
            {
                SqliteDatabaseStream.DeserializeReadOnly(writeConnection, databaseImage);
                _readOnlyDatabaseImage = databaseImage;
                OnDatabaseImageLoaded();
            }
            catch
            {
                Close();
                throw;
            }
        }

        protected virtual void OnDatabaseImageLoaded()
        {
        }

        /// <summary>Writes a SQLite database image to a stream at its current position.</summary>
        /// <param name="stream">The writable destination stream, which remains open.</param>
        /// <exception cref="InvalidOperationException">The database is not open or SQLite cannot serialize it.</exception>
        public void Save(Stream stream)
        {
            if (!IsOpen)
                throw new InvalidOperationException("The database must be open before it can be saved.");

            SqliteDatabaseStream.Serialize(writeConnection, stream);
        }

        internal void BackupTo(string path)
        {
            if (!IsOpen)
                throw new InvalidOperationException("The database must be open before it can be saved.");

            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            };
            using var destination = new SqliteConnection(builder.ConnectionString);
            destination.Open();
            writeConnection.BackupDatabase(destination);
            using var command = destination.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = DELETE";
            if (!string.Equals(command.ExecuteScalar()?.ToString(), "delete", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Could not set the backup database journal mode to DELETE.");
        }

        /// <summary>Copies a database to a temporary file and opens the copy.</summary>
        /// <param name="fileName">The source database file.</param>
        /// <param name="readOnly">Whether to open the copy read-only.</param>
        /// <param name="pooling">Whether SQLite connection pooling is enabled.</param>
        /// <param name="timeout">The connection timeout in seconds, or <see langword="null"/> for the provider default.</param>
        /// <remarks>The temporary file is deleted on disposal unless preserved with <see cref="CloseTemporary"/>.</remarks>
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


        /// <summary>Closes a temporary database and optionally preserves its file.</summary>
        /// <param name="saveDb">If true, rename the file with a .db extension; otherwise leave it for deletion on disposal.</param>
        /// <returns>The preserved file path, or the temporary file path if it is scheduled for deletion.</returns>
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

        /// <summary>Opens a database at a specified temporary path.</summary>
        /// <param name="tmpFilename">The temporary database path.</param>
        /// <param name="pooling">Whether SQLite connection pooling is enabled.</param>
        /// <param name="timeout">The connection timeout in seconds, or <see langword="null"/> for the provider default.</param>
        /// <remarks>The file is deleted on disposal unless preserved with <see cref="CloseTemporary"/>.</remarks>
        public void OpenTemporary(string tmpFilename, bool pooling = false, int? timeout = null)
        {
            if (_temporaryDbFile != null || IsOpen)
                throw new IOException("A  database file is already open, close first");
            _temporaryDbFile = tmpFilename;
            Open(_temporaryDbFile, readOnly: false, pooling, timeout);
        }

        /// <summary>Creates and opens a database at a generated temporary path.</summary>
        /// <param name="pooling">Whether SQLite connection pooling is enabled.</param>
        /// <param name="timeout">The connection timeout in seconds, or <see langword="null"/> for the provider default.</param>
        /// <remarks>The file is deleted on disposal unless preserved with <see cref="CloseTemporary"/>.</remarks>
        public void OpenTemporary(bool pooling = false, int? timeout = null)
        {
            if (_temporaryDbFile != null || IsOpen)
                throw new IOException("A  database file is already open, close first");
            var tempPath = Path.GetTempPath();
            _temporaryDbFile = Path.Combine(tempPath, Guid.NewGuid().ToString() + ".tmp");
            this.Open(_temporaryDbFile, readOnly: false, pooling, timeout);
        }

        protected SqliteConnection GetConnection()
        {
            if (_readOnlyDatabaseImage != null)
            {
                var readOnlyConnection = new SqliteConnection("Data Source=:memory:");
                readOnlyConnection.Open();
                try
                {
                    SqliteDatabaseStream.DeserializeReadOnly(readOnlyConnection, _readOnlyDatabaseImage);
                    return readOnlyConnection;
                }
                catch
                {
                    readOnlyConnection.Dispose();
                    throw;
                }
            }

            var connection = new SqliteConnection(connectionString);
            connection.Open();
            if (_inMemoryDb)
            {
                //shared-cache tables are locked while a write transaction is open, allow readers to proceed as the single connection previously did
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "PRAGMA read_uncommitted = 1";
                cmd.ExecuteNonQuery();
            }
            return connection;
        }

        /// <summary>Opens or creates a file-backed graph database, or creates an in-memory database.</summary>
        /// <param name="dbFileName">The database file path, or <see langword="null"/> for a new in-memory database.</param>
        /// <param name="readOnly">Whether to open a file read-only; in-memory databases are writable.</param>
        /// <param name="pooling">Whether SQLite connection pooling is enabled for a file.</param>
        /// <param name="timeout">The connection timeout in seconds, or <see langword="null"/> for the provider default.</param>
        public virtual void Open(string dbFileName = null, bool readOnly = false, bool pooling = true, int? timeout = null)
            => OpenCore(dbFileName, readOnly, pooling, timeout, false);

        internal void OpenNewFile(string dbFileName)
        {
            using (new FileStream(dbFileName, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            OpenCore(dbFileName, false, false, null, true);
        }

        private void OpenCore(string dbFileName, bool readOnly, bool pooling, int? timeout, bool newFile)
        {
            var databaseHasNoSchema = true;
            _inMemoryDb = false;

            var builder = new SqliteConnectionStringBuilder();

            if (timeout.HasValue)
                builder.DefaultTimeout = timeout.Value;
            builder.Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate;
            builder.Pooling = pooling;
            builder.Cache = SqliteCacheMode.Shared;

            if (dbFileName == null) //create an in memory database
            {
                //a uniquely named shared-cache database lets additional (reader) connections see the same data, it is destroyed when the last connection closes
                builder.DataSource = $"file:xbimsql-{Guid.NewGuid():N}?mode=memory&cache=shared";
                builder.Mode = SqliteOpenMode.ReadWriteCreate;
                builder.Pooling = false;
                connectionString = builder.ConnectionString;
                _inMemoryDb = true;
            }
            else
            {
                var fullPath = Path.GetFullPath(dbFileName); //this will throw exceptions if the path contains invalid characters or invalid full path
                builder.DataSource = dbFileName;

                connectionString = builder.ConnectionString;
                databaseHasNoSchema = newFile || !File.Exists(fullPath);
            }

            //if we are writeable create a single connection to handle all write transactions, sqlite only allows single write transactions at a time
            writeConnection = new SqliteConnection(connectionString);
            writeConnection.Open();

            if (databaseHasNoSchema)
                OnCreateTables();

            Initialise();

        }

        protected virtual void OnCreateTables()
        {
            using var cmd = new SqliteCommand(cmdCreateNodeTable, writeConnection);
            cmd.ExecuteNonQuery();
            cmd.CommandText = cmdCreateArcTable;
            cmd.ExecuteNonQuery();
            cmd.CommandText = cmdCreateSettingTable;
            cmd.ExecuteNonQuery();
        }

        /// <summary>
        /// Does nothing overriden in base classes
        /// </summary>
        protected virtual void Initialise()
        {  //setup the cached commands
            //if you add any commands below here ensure you also add them to the dispose methods
            Commands = new List<SqliteCommand>(20)
            {
                (_upsertNodeCommand = new SqliteCommand(cmdUpsertNode, writeConnection)),
                (_upsertEmptyNodeCommand = new SqliteCommand(cmdUpsertEmptyNode, writeConnection)),
                (_addArcCommand = new SqliteCommand(cmdAddArc, writeConnection)),
                (_addNodeCommand = new SqliteCommand(cmdAddNode, writeConnection)),
                (_deleteNodeCommand = new SqliteCommand(cmdDeleteNode, writeConnection)),
                (_selectArcsToCommand = new SqliteCommand(cmdSelectArcsTo, writeConnection)),
                (_nodeCountCommand = new SqliteCommand(cmdNodeCount, writeConnection)),
                (_nodeCountOfCommand = new SqliteCommand(cmdNodeCountOf, writeConnection)),
                (_getNodeCmd = new SqliteCommand(cmdGetNode, writeConnection)),
                (_getTypeCmd = new SqliteCommand(cmdGetType, writeConnection)),
                (_getDataCmd = new SqliteCommand(cmdGetData, writeConnection)),
                (_getNodeAndArcsCmd = new SqliteCommand(cmdGetNodeAndArcs, writeConnection)),
                (_upsertSettingCmd = new SqliteCommand(cmdUpsertSetting, writeConnection)),
                (_getSettingCmd = new SqliteCommand(cmdGetSetting, writeConnection)),
                (_getVersionCmd = new SqliteCommand(cmdGetVersionString, writeConnection)),
                (_useWAL = new SqliteCommand(@" PRAGMA journal_mode = 'wal' ", writeConnection))
            };
            //_useWAL.ExecuteNonQuery();
        }

        /// <summary>Gets the version of the SQLite engine serving the open database.</summary>
        public Version DatabaseVersion
        {
            get
            {
                string versionString = _getVersionCmd.ExecuteScalar().ToString();
                return new Version(versionString);
            }
        }

        /// <summary>Closes the database and releases its cached commands.</summary>
        /// <remarks>Temporary files remain until disposal unless preserved with <see cref="CloseTemporary"/>.</remarks>
        public virtual void Close()
        {
            ReleaseDatabaseResources();
        }

        private void ReleaseDatabaseResources()
        {
            ActiveTransaction?.Dispose();
            if (Commands != null)
            {
                Commands.ForEach(c => c?.Dispose());
                Commands.Clear();
            }
            writeConnection?.Dispose();
            writeConnection = null;
            _upsertNodeCommand = _upsertEmptyNodeCommand = _addArcCommand = _selectArcsToCommand = null;
            _nodeCountCommand = _nodeCountOfCommand = _getNodeCmd = _getTypeCmd = _getNodeAndArcsCmd = null;
            _upsertSettingCmd = _getSettingCmd = _getDataCmd = _getVersionCmd = null;
            _addNodeCommand = _deleteNodeCommand = _useWAL = null;
            _readOnlyDatabaseImage = null;
            SqliteConnection.ClearAllPools();
        }

        /// <summary>Inserts or updates a node and optionally adds outgoing references.</summary>
        /// <param name="id">The node identifier.</param>
        /// <param name="type">The node type identifier.</param>
        /// <param name="data">The node payload.</param>
        /// <param name="arcs">Optional referenced node identifiers. Existing arcs are not removed.</param>
        /// <returns>The number of node rows affected.</returns>
        public int UpsertNode(int id, int type, byte[] data, IEnumerable<int> arcs = null)
        {
            _upsertNodeCommand.Parameters.SetWithValue("@id", id);
            _upsertNodeCommand.Parameters.SetWithValue("@type", type);
            _upsertNodeCommand.Parameters.SetWithValue("@data", data);

            var result = _upsertNodeCommand.ExecuteNonQuery();
            if (arcs != null)
            {
                arcs.Select(arc => AddArc(id, arc)).ToList();
            }

            return result;
        }

        /// <summary>Inserts a node if its identifier is not already present.</summary>
        /// <param name="id">The node identifier.</param>
        /// <param name="type">The node type identifier.</param>
        /// <param name="data">The node payload.</param>
        /// <returns>The number of rows inserted.</returns>
        public int AddNode(int id, int type, byte[] data)
        {
            _addNodeCommand.Parameters.SetWithValue("@id", id);
            _addNodeCommand.Parameters.SetWithValue("@type", type);
            _addNodeCommand.Parameters.SetWithValue("@data", data);
            var result = _addNodeCommand.ExecuteNonQuery();
            return result;
        }

        /// <summary>Deletes a node row by identifier.</summary>
        /// <param name="id">The identifier of the node to delete.</param>
        /// <returns>The number of rows deleted.</returns>
        /// <remarks>This operation does not remove associated arc rows.</remarks>
        public int DeleteNode(int id)
        {
            _deleteNodeCommand.Parameters.SetWithValue("@id", id);
            return _deleteNodeCommand.ExecuteNonQuery();
        }

        /// <summary>Inserts or updates a node using an ASCII-encoded payload.</summary>
        /// <param name="id">The node identifier.</param>
        /// <param name="type">The node type identifier.</param>
        /// <param name="data">The node payload as text.</param>
        /// <param name="arcs">Currently ignored by this overload.</param>
        /// <returns>The number of node rows affected.</returns>
        public int UpsertNode(int id, int type, string data, IEnumerable<int> arcs = null)
        {
            return UpsertNode(id, type, Encoding.ASCII.GetBytes(data));
        }

        /// <summary>Inserts or updates a string setting.</summary>
        /// <param name="key">The setting key.</param>
        /// <param name="value">The setting value.</param>
        /// <returns>The number of rows affected.</returns>
        public int UpsertSetting(string key, string value)
        {
            _upsertSettingCmd.Parameters.SetWithValue("@key", key);
            _upsertSettingCmd.Parameters.SetWithValue("@value", value);
            return _upsertSettingCmd.ExecuteNonQuery();
        }

        /// <summary>Gets a setting by key.</summary>
        /// <param name="key">The setting key.</param>
        /// <returns>The stored value, or <see langword="null"/> if the key does not exist.</returns>
        public string GetSetting(string key)
        {
            _getSettingCmd.Parameters.SetWithValue("@key", key);
            return (string)_getSettingCmd.ExecuteScalar();
        }

        /// <summary>Inserts a placeholder node with type -1 if it does not already exist.</summary>
        /// <param name="nodeId">The node identifier.</param>
        /// <returns>The number of rows inserted.</returns>
        public int UpsertNode(int nodeId)
        {
            return UpsertNode(nodeId, -1);
        }

        /// <summary>Inserts a node without data if its identifier does not already exist.</summary>
        /// <param name="nodeId">The node identifier.</param>
        /// <param name="type">The node type identifier.</param>
        /// <returns>The number of rows inserted.</returns>
        public int UpsertNode(int nodeId, int type)
        {
            _upsertEmptyNodeCommand.Parameters.SetWithValue("@id", nodeId);
            _upsertEmptyNodeCommand.Parameters.SetWithValue("@type", type);
            return _upsertEmptyNodeCommand.ExecuteNonQuery();
        }

        /// <summary>Inserts placeholder nodes for identifiers not already present.</summary>
        /// <param name="nodeIds">The node identifiers.</param>
        /// <returns>The total number of rows inserted.</returns>
        public int UpsertNodes(IEnumerable<int> nodeIds)
        {
            int added = 0;
            foreach (var id in nodeIds)
            {
                _upsertEmptyNodeCommand.Parameters.SetWithValue("@id", id);
                added += _upsertEmptyNodeCommand.ExecuteNonQuery();
            }
            return added;
        }


        /// <summary>Adds an outgoing reference from one node to another.</summary>
        /// <param name="nodeId">The source node identifier.</param>
        /// <param name="referenceId">The target identifier; a placeholder is inserted if it is absent.</param>
        /// <returns>The number of arc rows inserted.</returns>
        public int AddArc(int nodeId, int referenceId)
        {
            //make sure there is a node in the nodes table for the node we are going to embed as a reference
            //the nodeid is assumed to be there
            UpsertNode(referenceId);
            _addArcCommand.Parameters.SetWithValue("@from_id", nodeId);
            _addArcCommand.Parameters.SetWithValue("@to_id", referenceId);
            return _addArcCommand.ExecuteNonQuery();
        }
        internal int AddNode(SqliteNode node)
        {
            return AddNode(node.Id, node.Type, node.Data);
        }
        internal void UpsertNode(SqliteNode node)
        {
            UpsertNode(node.Id, node.Type, node.Data);
            foreach (var arc in node.Arcs)
            {
                AddArc(node.Id, arc);
            }
        }
        internal IEnumerable<SqliteNode> GetArcsTo(int nodeId)
        {
            _selectArcsToCommand.Parameters.SetWithValue("@select", nodeId);
            using var sqlReader = _selectArcsToCommand.ExecuteReader();
            while (sqlReader.Read())
            {
                var id = sqlReader.GetInt32(0);
                short typeId = sqlReader.IsDBNull(1) ? (short)0 : sqlReader.GetInt16(1);
                var dataBytes = (byte[])sqlReader[2];
                yield return new SqliteNode { Id = id, Type = typeId, Data = dataBytes };

            }
        }

        internal SqliteNode GetNodeAndArcs(int nodeId)
        {

            _getNodeAndArcsCmd.Parameters.SetWithValue("@id", nodeId);
            using var sqlReader = _getNodeAndArcsCmd.ExecuteReader();
            SqliteNode node = null;
            while (sqlReader.Read())
            {
                if (node == null)
                {
                    node = new SqliteNode { Id = nodeId, Type = sqlReader.GetInt16(0), Data = (byte[])sqlReader[1] };
                }
                node.Arcs.Add(sqlReader.GetInt32(2));
            }
            return node;
        }

        protected internal virtual SqliteNode GetNode(int nodeId, bool loadData = true)
        {
            if (loadData)
            {
                _getNodeCmd.Parameters.SetWithValue("@id", nodeId);
                using var sqlReader = _getNodeCmd.ExecuteReader();

                if (!sqlReader.Read())
                {
                    return null;
                }
                return new SqliteNode { Id = nodeId, Type = sqlReader.GetInt16(0), Data = (byte[])sqlReader[1] };
            }
            else
            {
                var typeId = GetType(nodeId);
                return new SqliteNode { Id = nodeId, Type = typeId };
            }
        }


        internal virtual IList<SqliteNode> GetNodes(IEnumerable<int> nodeIds)
        {
            //Max permitted number of typeids is 999, split the query

            int i = 900;
            var toProcess = nodeIds;
            var results = new List<SqliteNode>();
            while (toProcess.Any())
            {
                var nodeIdBatch = toProcess.Take(i);
                var ids = string.Join(",", nodeIdBatch);
                using var cmd = new SqliteCommand($@"SELECT id, type, data FROM nodes WHERE id IN ({ids})", writeConnection);
                using var sqlReader = cmd.ExecuteReader();
                while (sqlReader.Read())
                {
                    results.Add(new SqliteNode { Id = sqlReader.GetInt32(0), Type = sqlReader.GetInt16(1), Data = (byte[])sqlReader[2] });
                }
                toProcess = toProcess.Skip(i);
            }
            return results;
        }

        internal IEnumerable<SqliteNode> GetAllNodes(bool withData)
        {
            var fields = withData ? "*" : "id, type";

            using var cmd = writeConnection.CreateCommand();
            cmd.CommandText = $"SELECT {fields} FROM nodes ORDER BY id";
            using var sqlReader = cmd.ExecuteReader();
            while (sqlReader.Read())
            {
                if (withData)
                    yield return new SqliteNode { Id = sqlReader.GetInt32(0), Type = sqlReader.GetInt16(1), Data = (byte[])sqlReader[2] };
                else
                    yield return new SqliteNode { Id = sqlReader.GetInt32(0), Type = sqlReader.GetInt16(1) };
            }
        }

        /// <summary>Gets the type identifier of a node.</summary>
        /// <param name="nodeId">The node identifier.</param>
        /// <returns>The stored type identifier.</returns>
        public virtual short GetType(int nodeId)
        {
            _getTypeCmd.Parameters.SetWithValue("@id", nodeId);
            return (short)(Int64)_getTypeCmd.ExecuteScalar();
        }
        /// <summary>Gets the stored payload of a node.</summary>
        /// <param name="nodeId">The node identifier.</param>
        /// <returns>The payload bytes, or <see langword="null"/> if the node is absent.</returns>
        public byte[] GetData(int nodeId)
        {
            _getDataCmd.Parameters.SetWithValue("@id", nodeId);
            return (byte[])_getDataCmd.ExecuteScalar();
        }
        /// <summary>Gets a node payload decoded as ASCII text.</summary>
        /// <param name="nodeId">The node identifier.</param>
        /// <returns>The decoded payload.</returns>
        public string GetDataString(int nodeId) => Encoding.ASCII.GetString(GetData(nodeId));


        /// <summary>Gets nodes with any of the specified type identifiers.</summary>
        /// <param name="typeIds">Up to 999 type identifiers.</param>
        /// <param name="withData">Whether to include node payloads.</param>
        /// <returns>The matching nodes.</returns>
        internal virtual IEnumerable<SqliteNode> GetNodesForTypes(ISet<short> typeIds, bool withData = false)
        {
            int i = 0;
            if (typeIds.Count > 999) throw new ArgumentException("Max permitted number of typeids is 999, split the query");
            var paramNames = typeIds.Select(t => $"@p{++i:D3}").ToList();
            var paramLabels = string.Join(",", paramNames);
            var fields = withData ? "*" : "id, type";

            using var cmd = writeConnection.CreateCommand();
            cmd.CommandText = $"SELECT {fields} FROM nodes WHERE type IN ({paramLabels})";
            cmd.Parameters.AddRange(paramNames.Zip(typeIds, (name, id) => new SqliteParameter(name, id)).ToArray());

            using var sqlReader = cmd.ExecuteReader();
            while (sqlReader.Read())
            {
                if (withData)
                    yield return new SqliteNode { Id = sqlReader.GetInt32(0), Type = sqlReader.GetInt16(1), Data = (byte[])sqlReader[2] };
                else
                    yield return new SqliteNode { Id = sqlReader.GetInt32(0), Type = sqlReader.GetInt16(1) };
            }
        }

        /// <summary>
        /// Computes size of node data and all directly referenced nodes recursively.
        /// However, this is not a recursive function.
        /// </summary>
        /// <param name="ids">Node IDs</param>
        /// <returns>Sizes of the nodes and all their references in STEP21 bytes</returns>
        public Dictionary<int, long> GetNodesDeepSize(IEnumerable<int> ids)
        {
            // collect all the data in strides
            var data = new Dictionary<int, (long size, List<int> references)>();
            var scanner = new Xbim.IO.Parser.Scanner();
            var toProcess = new HashSet<int>(ids);
            while (toProcess.Any())
            {
                var nextProcess = new List<int>();
                foreach (var node in EnumerateNodes(toProcess))
                {
                    var size = node.Data.Length;

                    var references = GetReferencesFromNode(node.DataString, scanner);
                    nextProcess.AddRange(references);

                    data.Add(node.Id, (size, references));
                }

                toProcess = new HashSet<int>(nextProcess.Where(id => !data.ContainsKey(id)));
            }

            // sum all the data in strides
            var results = ids.Distinct().ToDictionary(id => id, id => 0L);
            foreach (var id in results.Keys.ToList())
            {
                var (size, references) = data[id];
                var toCount = new HashSet<int>(references);
                var counted = new HashSet<int> { id };
                while (toCount.Any())
                {
                    var records = toCount.Select(reference => data[reference]).ToList();
                    size += records.Sum(r => r.size);

                    foreach (var r in toCount) counted.Add(r);
                    toCount = new HashSet<int>(records.SelectMany(r => r.references)
                        .Where(r => !counted.Contains(r)));
                }

                results[id] = size;
            }

            return results;
        }

        private static List<int> GetReferencesFromNode(string data, Xbim.IO.Parser.Scanner scanner)
        {
            scanner.SetSource(data, 0);
            var result = new List<int>();
            var token = scanner.yylex();
            while (token != -1 && token != 64)
            {
                if (token == (int)Xbim.IO.Parser.Tokens.IDENTITY)
                {
                    var id = GetLabel(scanner.yytext);
                    result.Add(id);
                }
                token = scanner.yylex();
            }
            return result;
        }

        private static int GetLabel(ReadOnlySpan<char> value)
        {
            //the code below is significantly faster as we do not need to trim or consider negative numbers or culture see http://cc.davelozinski.com/c-sharp/fastest-way-to-convert-a-string-to-an-int
            var label = 0;
            for (int i = 1; i < value.Length; i++) //start from 1 to skip '#' instead of comparison on every digit
            {
                var c = value[i] - '0';
                if (c > -1 && c < 10) //makes sure we don't add any # or other characters in
                    label = label * 10 + c;
            }
            return label;
        }

        private IEnumerable<SqliteNode> EnumerateNodes(IEnumerable<int> nodeIds)
        {
            //Max permitted number of typeids is 999, split the query

            int i = 900;
            var toProcess = nodeIds;
            while (toProcess.Any())
            {
                var nodeIdBatch = toProcess.Take(i);
                var ids = string.Join(",", nodeIdBatch);
                using var cmd = new SqliteCommand($@"SELECT id, type, data FROM nodes WHERE id IN ({ids})", writeConnection);
                using var sqlReader = cmd.ExecuteReader();
                while (sqlReader.Read())
                {
                    yield return new SqliteNode { Id = sqlReader.GetInt32(0), Type = sqlReader.GetInt16(1), Data = (byte[])sqlReader[2] };
                }
                toProcess = toProcess.Skip(i);
            }
        }

        #region Dispose

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposedValue)
            {
                if (disposing)
                {
                    ReleaseDatabaseResources();
                    if (_temporaryDbFile != null && File.Exists(_temporaryDbFile))
                        File.Delete(_temporaryDbFile);
                }

                _disposedValue = true;
            }
        }

        /// <summary>Releases database resources and deletes any unpreserved temporary file.</summary>
        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
        #endregion

        /// <summary>Gets whether the database connection is open.</summary>
        public bool IsOpen => writeConnection != null && writeConnection.State == ConnectionState.Open;

        protected bool IsReadOnlyDatabase => _readOnlyDatabaseImage != null ||
            (connectionString != null && new SqliteConnectionStringBuilder(connectionString).Mode == SqliteOpenMode.ReadOnly);

        protected bool IsImageBackedReadOnlyDatabase => _readOnlyDatabaseImage != null;

        protected internal List<SqliteCommand> Commands { get; set; }
        /// <summary>Gets the descriptive database name supplied at construction.</summary>
        public string Name { get; private set; }
        #region IEntityCollection helpers
        /// <summary>Counts node rows in the database.</summary>
        /// <returns>The node count, or -1 if the connection is not open.</returns>
        public long Count()
        {
            if (!IsOpen) return -1;

            return (long)_nodeCountCommand.ExecuteScalar();

        }

        /// <summary>Counts node rows with the specified type identifier.</summary>
        /// <param name="type">The type identifier.</param>
        /// <returns>The count, or -1 if the connection is not open.</returns>
        public long CountOf(int type)
        {
            if (!IsOpen) return -1;
            _nodeCountOfCommand.Parameters.SetWithValue("@type", type);
            return (long)_nodeCountOfCommand.ExecuteScalar();
        }
        #endregion
    }



    public class GraphDbTransaction : DbTransaction, ITransaction
    {
        private readonly SqliteTransaction _dbTransaction;
        private readonly SqliteGraphDatabase _db;

#pragma warning disable CS0067
        public event EntityChangedHandler EntityChanged;
        public event EntityChangingHandler EntityChanging;
#pragma warning restore
        public static implicit operator SqliteTransaction(GraphDbTransaction d) => d._dbTransaction;
        public GraphDbTransaction(SqliteGraphDatabase db, SqliteTransaction dbTransaction)
        {
            _dbTransaction = dbTransaction;
            _db = db;
            _db.CurrentTransaction = dbTransaction;
            _db.ActiveTransaction = this;
            _db.Commands.ForEach(c => c.Transaction = dbTransaction);
            IsTransactionOpen = true;
        }

        public override IsolationLevel IsolationLevel => _dbTransaction.IsolationLevel;

        protected override DbConnection DbConnection => _dbTransaction.Connection;

        protected bool IsTransactionOpen { get; set; }

        public string Name { get; set; }

        public override void Commit()
        {
            if (IsTransactionOpen)
                _dbTransaction.Commit();
            IsTransactionOpen = false;
            ReleaseTransaction();
        }

        public override void Rollback()
        {
            if (IsTransactionOpen) _dbTransaction.Rollback();
            IsTransactionOpen = false;
            ReleaseTransaction();
        }

        private void ReleaseTransaction()
        {
            if (IsTransactionOpen) Rollback();
            if (ReferenceEquals(_db.ActiveTransaction, this))
            {
                _db.CurrentTransaction = null;
                _db.ActiveTransaction = null;
                _db.Commands.ForEach(c => c.Transaction = null);
                _dbTransaction.Dispose();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ReleaseTransaction();
            }
            base.Dispose(disposing);
        }

        public virtual void DoReversibleAction(Action doAction, Action undoAction, IPersistEntity entity, ChangeType changeType, int property)
        {
            throw new NotImplementedException();
        }

        [Obsolete("Use Rollback with a small 'b' instead")]
        public void RollBack()
        {
            Rollback();
        }

        protected virtual void OnEntityChanged(IPersistEntity entity, ChangeType change, int property)
        {
            EntityChanged?.Invoke(entity, change, property);
        }

        protected virtual void OnEntityChanging(IPersistEntity entity, ChangeType change, int property)
        {
            EntityChanging?.Invoke(entity, change, property);
        }

    }

}
