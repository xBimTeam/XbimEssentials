using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using Xbim.Common;

namespace Xbim.IO.SQLite
{
    internal sealed class InverseCache : IInverseCache
    {
        private Dictionary<Relation, Dictionary<int, Dictionary<int, IPersistEntity>>> _index = new Dictionary<Relation, Dictionary<int, Dictionary<int, IPersistEntity>>>();
        private Action _onDispose;

        public InverseCache(Action onDispose)
        {
            _onDispose = onDispose;
        }

        internal void Build<T>(string property, PropertyInfo propertyInfo, IEnumerable<T> relations) where T : IPersistEntity
        {
            var index = new Dictionary<int, Dictionary<int, IPersistEntity>>();
            void Add(int target, T relation)
            {
                if (!index.TryGetValue(target, out var values))
                    index.Add(target, values = new Dictionary<int, IPersistEntity>());
                values[relation.EntityLabel] = relation;
            }

            foreach (var relation in relations)
            {
                var indexed = propertyInfo.GetValue(relation);
                if (indexed == null) continue;
                if (indexed is IPersistEntity target)
                    Add(target.EntityLabel, relation);
                else if (indexed is IEnumerable<IPersistEntity> targets)
                {
                    foreach (var targetEntity in targets)
                        Add(targetEntity.EntityLabel, relation);
                }
                else
                    throw new NotSupportedException($"Unexpected type of indexed property: {indexed.GetType().Name}");
            }
            _index[new Relation(typeof(T), property)] = index;
        }

        private bool _disposed;

        public int Size
        {
            get { lock (this) return _index.Sum(i => i.Value.Sum(k => k.Value.Count)); }
        }

        public bool IsDisposed => _disposed;

        public void Dispose()
        {
            lock (this)
            {
                if (_disposed)
                    return;

                _index.Clear();
                _index = null;
                _onDispose();
                _onDispose = null;
                _disposed = true;
            }
        }

        public bool TryGet<T>(string inverseProperty, IPersistEntity inverseArgument, out IEnumerable<T> entities) where T : IPersistEntity
        {
            var type = typeof(T);
            var key = new Relation(type,inverseProperty);
            if (!_index.TryGetValue(key, out var index))
            {
                entities = Enumerable.Empty<T>();
                return false;
            }

            if (!index.TryGetValue(inverseArgument.EntityLabel, out var values))
            {
                entities = Enumerable.Empty<T>();
                return true;
            }

            entities = values.Values.Cast<T>();
            return true;
        }

        public void Clear()
        {
            lock (this) _index.Clear();
        }

        private struct Relation
        {
            public Type Type;
            public string Property;

            public Relation(Type type, string property)
            {
                Type = type;
                Property = property;
            }

#if NET8_0_OR_GREATER
            public override bool Equals([NotNullWhen(true)] object obj)
#else
            public override bool Equals(object obj)
#endif
            {
                if (obj == null) return false;
                if (obj is not Relation rel) return false;
                return Type == rel.Type && Property == rel.Property;
            }

            public override int GetHashCode()
            {
#if NETSTANDARD2_0
                return Type.GetHashCode() ^ Property.GetHashCode();
#else
                return HashCode.Combine(Type, Property);
#endif
            }

            public override string ToString()
            {
                return $"{Type.Name}.{Property}";
            }
        }
    }
}