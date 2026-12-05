using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Xbim.Common;
using Xbim.Common.Exceptions;
using GraphNode = Xbim.IO.SQLite.SqliteNode;

namespace Xbim.IO.SQLite
{
    internal class SqliteEntityReader
    {
        private SqliteConnection _connection;
        private bool _disposed;
        private readonly object _lock = new { };
        private int _length = 0x8000;
        private SqliteEntityCollection _entities;
        private readonly Action<IModel, int, int, string> _addError;
        private byte[] _data;
        private Scanner _scanner;
        private SqliteCommand _getDataCmd;
        private SqliteCommand _getTypeCmd;
        private SqliteCommand _getNodeCmd;
        private SqliteCommand _getNodesForTypesCmd;

        internal SqliteEntityReader(SqliteConnection connection, SqliteEntityCollection entities, Action<IModel, int, int, string> addError)
        {
            _connection = connection;
            _entities = entities;
            _addError = addError;
            _data = new byte[_length];
            _scanner = CreateScanner();
            _getDataCmd = _connection.CreateCommand();
            _getDataCmd.CommandText = Xbim.IO.SQLite.SqliteGraphDatabase.cmdGetData;
            _getTypeCmd = _connection.CreateCommand();
            _getTypeCmd.CommandText = Xbim.IO.SQLite.SqliteGraphDatabase.cmdGetType;
            _getNodeCmd = _connection.CreateCommand();
            _getNodeCmd.CommandText = Xbim.IO.SQLite.SqliteGraphDatabase.cmdGetNode;
            _getNodesForTypesCmd = _connection.CreateCommand();

        }
        public bool Disposed => _disposed;

        private Scanner CreateScanner()
        {
            return new Scanner(_entities.TryGetEntity, _entities.GetNewValueType, _addError, _data);
        }

        internal SqliteConnection Connection
        {
            get
            {
                ThrowIfDisposed();
                return _connection;
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(SqliteEntityReader));
        }

        public bool Activate(IPersistEntity entity, byte[] dataBytes, IDictionary<int, IPersistEntity> localCache)
        {
            ThrowIfDisposed();
            if (entity.Activated)
                return true;

            lock (entity)
            {
                if (entity.Activated)
                    return true;

                try
                {
                    if (dataBytes == null)
                    {
                        _getDataCmd.Parameters.SetWithValue("@id", entity.EntityLabel);
                        var res = _getDataCmd.ExecuteScalar();
                        if (res == null)
                            throw new XbimParserException($"Entity #{entity.EntityLabel} doesn't exist in the DB. Inconsistent data.");
                        dataBytes = res as byte[];
                    }
                    if (dataBytes == null)
                        return false;

                    var length = dataBytes.Length;
                    if (length > _data.Length)
                    {
                        //grow into a reader-owned buffer rather than adopting the caller's array
                        _length = Math.Max(length, _data.Length * 2);
                        _data = new byte[_length];
                        _scanner = CreateScanner();
                    }
                    if (length > 0)
                    {
                        //copy the entity data to the scan buffer data
                        Buffer.BlockCopy(dataBytes, 0, _data, 0, length);
                        _scanner.FillEntity(entity, length, localCache);
                        FlagSetter.SetActivationFlag(entity, true);
                        return true;
                    }
                }
                catch (Exception ex) when (ex is not XbimException)
                {
                    throw new XbimParserException($"Failed to activate entity #{entity.EntityLabel}.", ex);
                }
                return true;
            }
        }

        public short GetType(int id)
        {
            ThrowIfDisposed();
            _getTypeCmd.Parameters.SetWithValue("@id", id);
            var typeId = _getTypeCmd.ExecuteScalar() ??
                throw new XbimParserException($"Entity #{id} doesn't exist in the DB. Inconsistent data.");

            return (short)(long)typeId;
        }
        internal GraphNode GetEntityNode(int nodeId)
        {
            ThrowIfDisposed();
            _getNodeCmd.Parameters.SetWithValue("@id", nodeId);
            using var sqlReader = _getNodeCmd.ExecuteReader(CommandBehavior.SingleResult);

            if (!sqlReader.Read())
            {
                return null;
            }
            return new GraphNode { Id = nodeId, Type = sqlReader.GetInt16(0), Data = GetDataBytes(sqlReader, 1) };
        }

        internal IEnumerable<GraphNode> GetNodesForTypes(ISet<short> typeIds, bool withData = false)
        {
            ThrowIfDisposed();
            int i = 0;
            if (typeIds.Count > 999) throw new ArgumentException("Max permitted number of typeids is 999, split the query");
            var paramNames = typeIds.Select(t => $"@p{++i:D3}").ToList();
            var paramLabels = string.Join(",", paramNames);
            var fields = withData ? "*" : "id, type";
            _getNodesForTypesCmd.CommandText = $"SELECT {fields} FROM nodes WHERE type IN ({paramLabels})";
            _getNodesForTypesCmd.Parameters.Clear();
            _getNodesForTypesCmd.Parameters.AddRange(paramNames.Zip(typeIds, (name, id) => new SqliteParameter(name, id)).ToArray());
            try
            {

                using var sqlReader = _getNodesForTypesCmd.ExecuteReader();
                var nodes = new List<GraphNode>(100);
                while (sqlReader.Read())
                {
                    if (withData)
                        nodes.Add(new GraphNode { Id = sqlReader.GetInt32(0), Type = sqlReader.GetInt16(1), Data = GetDataBytes(sqlReader, 2) });
                    else
                        nodes.Add(new GraphNode { Id = sqlReader.GetInt32(0), Type = sqlReader.GetInt16(1) });
                }
                return nodes;
            }
            catch (Exception)
            {

                throw;
            }

        }
        public IList<GraphNode> GetNodes(IEnumerable<int> nodeIds)
        {
            ThrowIfDisposed();
            int i = 900;
            var toProcess = nodeIds;
            var results = new List<GraphNode>(100);
            while (toProcess.Any())
            {
                var nodeIdBatch = toProcess.Take(i);
                var ids = string.Join(",", nodeIdBatch);
                using var cmd = new SqliteCommand($@"SELECT id, type, data FROM nodes WHERE id IN ({ids})", _connection);
                using var sqlReader = cmd.ExecuteReader();
                while (sqlReader.Read())
                {
                    results.Add(new GraphNode { Id = sqlReader.GetInt32(0), Type = sqlReader.GetInt16(1), Data = GetDataBytes(sqlReader, 2) });
                }
                toProcess = toProcess.Skip(i);
            }
            return results;
        }

        public IDictionary<int, short> GetAllTypes()
        {
            ThrowIfDisposed();
            using var cmdCount = new SqliteCommand($@"SELECT count(id) FROM nodes", _connection);
            var count = (int)(long)cmdCount.ExecuteScalar();

            var results = new Dictionary<int, short>(count);
            using var cmd = new SqliteCommand($@"SELECT id, type FROM nodes", _connection);
            using var sqlReader = cmd.ExecuteReader();
            while (sqlReader.Read())
            {
                results.Add(sqlReader.GetInt32(0), sqlReader.GetInt16(1));
            }
            return results;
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

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _getDataCmd.Dispose();
            _getTypeCmd.Dispose();
            _getNodeCmd.Dispose();
            _getNodesForTypesCmd.Dispose();
            _connection.Close();
            _connection.Dispose();

            //free references because this might hold significant memory
            _entities = null;
            _scanner = null;
            _data = null;
        }
    }
}
