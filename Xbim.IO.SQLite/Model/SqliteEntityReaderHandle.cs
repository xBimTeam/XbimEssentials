using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using Xbim.Common;

namespace Xbim.IO.SQLite
{
    /// <summary>A leased entity reader; dispose the handle when its operations are complete.</summary>
    public sealed class SqliteEntityReaderHandle : IDisposable
    {
        private readonly SqliteEntityReader _reader;
        private readonly int _generation;
        private SqliteModel _model;
        private bool _disposed;

        internal SqliteEntityReaderHandle(SqliteEntityReader reader, SqliteModel model, int generation)
        {
            _reader = reader;
            _model = model;
            _generation = generation;
        }

        private SqliteEntityReader Reader => !_disposed && _model.IsReaderGenerationValid(_generation)
            ? _reader : throw new ObjectDisposedException(nameof(SqliteEntityReaderHandle));

        public SqliteConnection Connection => Reader.Connection;
        public bool Activate(IPersistEntity entity, byte[] data, IDictionary<int, IPersistEntity> cache) => Reader.Activate(entity, data, cache);
        internal bool Activate(IPersistEntity entity, byte[] data, IDictionary<int, IPersistEntity> cache, IDictionary<int, short> referenceTypes) => Reader.Activate(entity, data, cache, referenceTypes);
        public short GetType(int id)
        {
            var reader = Reader;
            return _model.EntityTypeCache != null ? _model.EntityTypeCache.GetType(id) : reader.GetType(id);
        }
        public SqliteNode GetEntityNode(int id) => Reader.GetEntityNode(id);
        internal IEnumerable<SqliteNode> GetNodesForTypes(ISet<short> ids, bool withData) => Reader.GetNodesForTypes(ids, withData);
        internal bool HasInverseReferenceIndex() => Reader.HasInverseReferenceIndex();
        internal IList<SqliteNode> GetInverseCandidates(int target, ISet<short> ids) => Reader.GetInverseCandidates(target, ids);
        internal IDictionary<int, short> GetReferencedTypes(int[] sources) => Reader.GetReferencedTypes(sources);
        public IList<SqliteNode> GetNodes(IEnumerable<int> ids) => Reader.GetNodes(ids);
        public IDictionary<int, short> GetAllTypes() => Reader.GetAllTypes();

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _model.ReleaseEntityReaderHandle(_reader, _generation);
            _model = null;
        }
    }
}
