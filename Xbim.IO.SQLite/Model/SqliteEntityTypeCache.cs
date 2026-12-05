using System;
using System.Collections.Generic;

namespace Xbim.IO.SQLite
{
    internal sealed class SqliteEntityTypeCache : IDisposable
    {
        private SqliteModel _model;
        private readonly IDictionary<int, short> _types;

        internal SqliteEntityTypeCache(SqliteModel model)
        {
            _model = model;
            _types = model.GetAllTypes();
        }

        internal short GetType(int label) => _types[label];

        public void Dispose()
        {
            if (_model == null)
                return;
            _types.Clear();
            _model.EntityTypeCache = null;
            _model = null;
        }
    }
}
