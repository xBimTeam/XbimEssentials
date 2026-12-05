using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using Xbim.Common;

namespace Xbim.IO.SQLite
{
    internal class EntityCache : IEntityCache
    {
        private Action _onDispose;
        private ConcurrentDictionary<int, IPersistEntity> _cache = new ConcurrentDictionary<int, IPersistEntity>();

        public EntityCache(Action onDispose)
        {
            _onDispose = onDispose;
        }

        public int Size => _cache.Count;

        public bool IsActive { get; private set; } = true;

        public void Clear()
        {
            _cache.Clear();
        }

        public void Dispose()
        {
            if (_onDispose != null)
            {
                _cache.Clear();
                _onDispose();
                _onDispose = null;
            }
        }

        public void Start()
        {
            IsActive = true;
        }

        public void Stop()
        {
            IsActive = false;
        }

        public bool TryGetValue(int label, out IPersistEntity entity) => _cache.TryGetValue(label, out entity);

        public bool TryAdd(int label, IPersistEntity entity) => IsActive ? _cache.TryAdd(label, entity) : false;

        public bool TryRemove(int label, out IPersistEntity entity) => _cache.TryRemove(label, out entity);

        public IPersistEntity this[int label] => _cache[label];
    }
}
