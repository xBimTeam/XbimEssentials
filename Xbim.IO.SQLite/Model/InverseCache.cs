using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Xbim.Common;
using UniqueLabelSet = System.Collections.Generic.HashSet<int>;

namespace Xbim.IO.SQLite
{
    internal sealed class InverseCache : IInverseCache
    {
        private Dictionary<Relation, Dictionary<int, UniqueLabelSet>> _index = new Dictionary<Relation, Dictionary<int, UniqueLabelSet>>();
        private IModel _model;
        private Action _onDispose;

        public InverseCache(IModel model, Action onDispose)
        {
            _model = model;
            _onDispose = onDispose;
        }

        public void Add(Type type, string property, int entityKey, IPersistEntity value)
        {
            var index = GetIndex(type, property);
            if (!index.TryGetValue(entityKey, out UniqueLabelSet set))
            {
                set = new UniqueLabelSet();
                index.Add(entityKey, set);
            }
            set.Add(value.EntityLabel);
        }

        private Dictionary<int, UniqueLabelSet> GetIndex(Type type, string property)
        {
            var key = new Relation(type, property);
            if (_index.TryGetValue(key, out Dictionary<int, UniqueLabelSet> result))
                return result;

            result = new Dictionary<int, UniqueLabelSet>();
            _index.Add(key, result);
            return result;
        }

        private bool _disposed;

        public int Size => _index.Sum(i => i.Value.Sum(k => k.Value.Count));

        public bool IsDisposed => _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;

            _index.Clear();
            _index = null;

            //explicitly free reference to this
            _onDispose();
            _onDispose = null;
            _model = null;
            _disposed = true;
        }

        public bool TryGet<T>(string inverseProperty, IPersistEntity inverseArgument, out IEnumerable<T> entities) where T : IPersistEntity
        {
            var type = typeof(T);
            var key = new Relation(type,inverseProperty);
            if (!_index.TryGetValue(key, out Dictionary<int, UniqueLabelSet> index))
            {
                entities = Enumerable.Empty<T>();
                return false;
            }

            if (!index.TryGetValue(inverseArgument.EntityLabel, out UniqueLabelSet labels))
            {
                // we have this type of relation cached, but there are no related entities.
                entities = Enumerable.Empty<T>();
                return true;
            }

            entities = labels.Select(label => (T)_model.Instances[label]);
            return true;
        }

        public void Clear()
        {
            _index.Clear();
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