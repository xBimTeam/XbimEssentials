using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Xbim.Common;
using Xbim.Common.Exceptions;
using Xbim.Common.Metadata;
using GraphNode = Xbim.IO.SQLite.SqliteNode;

namespace Xbim.IO.SQLite
{
    /// <summary>
    /// An accessor to the instances held in the entire database, this class does not hold the results of a query, it only provides access to the IPersistEntity collection
    /// </summary>
    public class SqliteEntityCollection : IEntityCollection
    {
        private readonly SqliteModel _model;
        private ISet<short> _typesToFullyLoad;

        private EntityCache EntityCache => _model.EntityCacheReference;
        internal readonly ConcurrentDictionary<int, IPersistEntity> ModCache = new ConcurrentDictionary<int, IPersistEntity>();
        internal readonly ConcurrentDictionary<int, IPersistEntity> DelCache = new ConcurrentDictionary<int, IPersistEntity>();

        public IEntityFactory EntityFactory { get; internal set; }

        private int _lastLabel;
        public int LastLabel { get => _lastLabel; internal set => _lastLabel = value; }

        protected internal SqliteEntityCollection(SqliteModel model)
        {
            _model = model;
        }

        public void SetEntityTypesToFullyLoad(Type[] include, Type[] exclude)
        {
            _typesToFullyLoad = GetTypeIds(include, exclude);
        }
        public IPersistEntity this[int label] => GetEntity(label, true);

        public bool TryGetEntity(int label, out IPersistEntity entity)
        {
            if (DelCache.ContainsKey(label))
                throw new XbimException("It isn't possible to access deleted entity");

            //it might be in modified cache
            if (ModCache.TryGetValue(label, out entity))
            {
                return true;
            }

            //or it might already be in a cache (if it exists)
            if (EntityCache?.TryGetValue(label, out entity) == true)
                return true;

            entity = GetEntity(label, false);
            return entity != null;
        }

        internal bool TryGetEntity(int label, short typeId, out IPersistEntity entity)
        {
            entity = GetOrCreateEntity(label, typeId, false);
            return entity != null;
        }

        public long Count => _model.Count();

        public ExpressMetaData MetaData
        {
            get;
            internal set;
        }

        public long CountOf<T>() where T : IPersistEntity => _model.CountOf<T>();

        public T FirstOrDefault<T>() where T : IPersistEntity
        {
            return OfType<T>().FirstOrDefault();
        }


        public T FirstOrDefault<T>(Func<T, bool> condition) where T : IPersistEntity
        {
            return Where(condition).FirstOrDefault();
        }

        public T FirstOrDefault<T>(Func<T, bool> condition, string inverseProperty, IPersistEntity inverseArgument) where T : IPersistEntity
        {
            return Where(condition, inverseProperty, inverseArgument).FirstOrDefault();
        }

        public IEnumerator<IPersistEntity> GetEnumerator()
        {
            return GetAllEntities(false).GetEnumerator();
        }
        private IEnumerable<IPersistEntity> GetAllEntities(bool activated)
        {
            return _model.GetAllNodes(activated).Where(n => n.Id > 0).Select(r => GetOrCreateEntity(r, activated));
        }
        IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
        internal IPersistEntity New(Type t, int label)
        {
            if (_model.CurrentTransaction == null)
                throw new XbimException("Operation out of transaction");

            if (label > _lastLabel)
                _lastLabel = label;

            label = label < 0 ?
                Interlocked.Increment(ref _lastLabel) :
                label;

            var entity = EntityFactory.New(_model, t, label, true) as IPersistEntity;
            //SRL use db transactions to make this reversible
            Action doAction = () =>
            {
                var cache = EntityCache;
                ModCache.TryAdd(entity.EntityLabel, entity);
                if (cache != null)
                    cache.TryAdd(label, entity);
            };
            Action undoAction = () =>
            {
                var cache = EntityCache;
                ModCache.TryRemove(entity.EntityLabel, out entity);
                if (cache != null)
                    cache.TryRemove(label, out entity);
            };
            _model.CurrentTransaction.DoReversibleAction(doAction, undoAction, entity, ChangeType.New, 0);
            return entity;
        }

        public IPersistEntity New(Type t)
        {
            return New(t, -1);
        }

        public T New<T>(Action<T> initPropertiesFunc) where T : IInstantiableEntity
        {
            var entity = (T)New(typeof(T));
            initPropertiesFunc?.Invoke(entity);
            return entity;
        }

        public T New<T>() where T : IInstantiableEntity
        {
            return New<T>(null);
        }
        /// <summary>
        /// Variant that allows types to be excluded at a database level
        /// </summary>
        /// <typeparam name="TInclude">Include types</typeparam>
        /// <typeparam name="TExclude">Exclude types</typeparam>
        /// <param name="activate"></param>
        /// <returns></returns>
        public IEnumerable<TInclude> OfType<TInclude, TExclude>(bool activate = false) where TInclude : IPersistEntity where TExclude : IPersistEntity
        {
            var resultTypes = GetQueryTypeIds(typeof(TInclude), typeof(TExclude));
            return _model.GetNodesForTypes(resultTypes, activate).Select(node => GetOrCreateEntity(node, activate)).Cast<TInclude>();
        }
        public IEnumerable<T> OfType<T>() where T : IPersistEntity
        {
            return OfType<T>(false);
        }

        public IEnumerable<T> OfType<T>(bool activate) where T : IPersistEntity
        {
            return OfType(typeof(T), activate).Cast<T>();
        }

        public IEnumerable<IPersistEntity> OfType(string stringType, bool activate)
        {
            var expType = _model.Metadata.ExpressType(stringType.ToUpperInvariant());
            return expType == null ? Enumerable.Empty<IPersistEntity>() : OfType(expType.Type, activate);
        }
        /// <summary>
        /// Retrieves all entities of the type without any consideration for secondary index.
        /// </summary>
        /// <param name="queryType">Entity type to return</param>
        /// <param name="activate">If set to true, all entities will be activated</param>
        /// <returns></returns>
        private IEnumerable<IPersistEntity> OfType(Type queryType, bool activate)
        {
            var resultTypes = GetQueryTypeIds(queryType);
            var depth = _model.GetActivationDepth(queryType);
            var result = _model.GetNodesForTypes(resultTypes, activate)
                .Where(node => !DelCache.ContainsKey(node.Id))
                .Select(node => GetOrCreateEntity(node, activate));

            if (!activate || depth <= 1)
                return result;

            result = result.ToList();
            _model.Activate(result, depth);
            return result;
        }

        private IPersistEntity GetOrCreateEntity(GraphNode node, bool activate, IDictionary<int, short> referenceTypes = null)
        {
            return GetOrCreateEntity(node.Id, node.Type, activate, node.Data, referenceTypes);
        }
        private IPersistEntity GetOrCreateEntity(int id, short typeId, bool activate, byte[] data = null, IDictionary<int, short> referenceTypes = null)
        {
            if (DelCache.ContainsKey(id))
                throw new XbimException("It isn't possible to activate deleted entity");

            if (ModCache.TryGetValue(id, out IPersistEntity entity))
            {
                if (activate)
                    _model.Activate(entity, null, data);
                return entity;
            }

            //keep local variable to avoid unnecessary retrieval from weak reference
            //and for the case it gets set to null in other thread
            var cache = EntityCache;
            if (cache == null)
            {
                entity = EntityFactory.New(_model, typeId, id, false);
                if (activate)
                    _model.Activate(entity, null, data, referenceTypes);
                return entity;
            }

            if (!cache.TryGetValue(id, out entity))
            {
                entity = EntityFactory.New(_model, typeId, id, false);
                if (!cache.TryAdd(id, entity))
                    //it was added in another thread in the meantime
                    entity = cache[id];
            }
            if (activate)
                _model.Activate(entity, null, data);
            return entity;
        }

        private ISet<short> GetTypeIds(Type[] includeTypes, Type[] excludeTypes)
        {
            var result = new HashSet<short>();
            foreach (var type in includeTypes)
            {
                var expType = _model.Metadata.ExpressType(type);
                IEnumerable<short> ids = Enumerable.Empty<short>();
                if (expType != null)
                    ids = expType.NonAbstractSubTypes.Select(e => e.TypeId);
                else if (type.GetTypeInfo().IsInterface)
                    ids = _model.Metadata.ExpressTypesImplementing(type).Where(i => !i.Type.GetTypeInfo().IsAbstract).Select(e => e.TypeId);
                foreach (var id in ids) result.Add(id);
            }
            foreach (var type in excludeTypes)
            {
                var expType = _model.Metadata.ExpressType(type);
                IEnumerable<short> ids = Enumerable.Empty<short>();
                if (expType != null)
                    ids = expType.NonAbstractSubTypes.Select(e => e.TypeId);
                else if (type.GetTypeInfo().IsInterface)
                    ids = _model.Metadata.ExpressTypesImplementing(type).Where(i => !i.Type.GetTypeInfo().IsAbstract).Select(e => e.TypeId);
                foreach (var id in ids) result.Remove(id);

            }
            return result;
        }

        private ISet<short> GetQueryTypeIds(Type type, Type excludeType = null)
        {
            IEnumerable<short> toExclude = Enumerable.Empty<short>();
            if (excludeType != null)
            {
                toExclude = GetQueryTypeIds(excludeType);
            }
            var expType = _model.Metadata.ExpressType(type);
            if (expType != null)
                return new HashSet<short>(expType.NonAbstractSubTypes.Select(e => e.TypeId).Except(toExclude));
            else
                return new HashSet<short>(!type.GetTypeInfo().IsInterface
                    ? new HashSet<short>()
                    : _model.Metadata.ExpressTypesImplementing(type).Where(i => !i.Type.GetTypeInfo().IsAbstract).Select(e => e.TypeId).Except(toExclude));
        }

        private IEnumerable<ExpressType> GetQueryTypes(Type type, Type excludeType = null)
        {
            IEnumerable<ExpressType> toExclude = Enumerable.Empty<ExpressType>();
            if (excludeType != null)
            {
                toExclude = GetQueryTypes(excludeType);
            }
            var expType = _model.Metadata.ExpressType(type);
            if (expType != null)
            {
                return expType.NonAbstractSubTypes.Except(toExclude);
            }
            return !type.GetTypeInfo().IsInterface
                ? Enumerable.Empty<ExpressType>()
                : _model.Metadata.ExpressTypesImplementing(type).Where(i => !i.Type.GetTypeInfo().IsAbstract).Except(toExclude);
        }

        public IEnumerable<T> Where<T>(Func<T, bool> condition) where T : IPersistEntity
        {
            return OfType<T>().Where(condition);
        }

        public IEnumerable<T> Where<T>(Func<T, bool> condition, string inverseProperty, IPersistEntity inverseArgument) where T : IPersistEntity
        {
            //get the candidate inverse entities
            //check if the property is inverse property
            var type = typeof(T);
            var expTypes = GetQueryTypes(type).ToList();
            var secondaryIndex = expTypes.All(resultType => resultType.IndexedClass &&
                                     resultType.IndexedProperties.Any(p => p.Name == inverseProperty))
                                    ? inverseArgument.EntityLabel
                                    : -1;


            _model.NotifyInversePropertyAccessed(inverseArgument.EntityLabel, inverseProperty);

            // It is not a proper call to secondary index
            if (secondaryIndex < 0)
                return Where(condition);

            if (_model.CurrentTransaction != null || _model.InverseCache is not InverseCache cache)
            {
                using var reader = _model.GetEntityReaderHandle();
                var indexed = _model.CurrentTransaction != null ? _model.HasInverseReferenceIndex() : reader.HasInverseReferenceIndex();
                if (!indexed)
                    return Where(condition);

                var nodes = reader.GetInverseCandidates(secondaryIndex, GetQueryTypeIds(type));
                var candidates = GetIndexedCandidates<T>(nodes);
                // References do not encode property names; the predicate also filters references through other properties.
                return candidates.Concat(ModCache.Values.OfType<T>().Where(entity => !DelCache.ContainsKey(entity.EntityLabel)))
                    .Where(condition);
            }

            IEnumerable<T> result;
            lock (cache)
            {
                if (!cache.TryGet(inverseProperty, inverseArgument, out result))
                {
                    var expType = GetRootExpressType(expTypes);
                    var pInfo = expType.Properties.First(p => string.Equals(p.Value.Name, inverseProperty, StringComparison.Ordinal)).Value.PropertyInfo;
                    IEnumerable<T> relations = null;
                    if (_model.EntityTypeCache == null && EntityCache == null && ModCache.IsEmpty && _model.GetActivationDepth(type) <= 1)
                    {
                        using var reader = _model.GetEntityReaderHandle();
                        if (reader.HasInverseReferenceIndex())
                        {
                            var nodes = reader.GetNodesForTypes(GetQueryTypeIds(type), true).ToList();
                            relations = GetIndexedCandidates<T>(nodes);
                        }
                    }
                    cache.Build(inverseProperty, pInfo, relations ?? OfType<T>(true));
                    cache.TryGet(inverseProperty, inverseArgument, out result);
                }
            }
            return result.Where(condition);
        }

        private IEnumerable<T> GetIndexedCandidates<T>(IList<GraphNode> nodes) where T : IPersistEntity
        {
            const int batchSize = 32;
            for (var offset = 0; offset < nodes.Count; offset += batchSize)
            {
                var batch = nodes.Skip(offset).Take(batchSize)
                    .Where(node => !DelCache.ContainsKey(node.Id) && !ModCache.ContainsKey(node.Id)).ToList();
                if (batch.Count == 0) continue;

                IDictionary<int, short> referenceTypes = null;
                if (_model.EntityTypeCache == null && EntityCache == null)
                {
                    using var reader = _model.GetEntityReaderHandle();
                    referenceTypes = reader.GetReferencedTypes(batch.Select(node => node.Id).ToArray());
                }
                foreach (var node in batch)
                {
                    if (!DelCache.ContainsKey(node.Id) && !ModCache.ContainsKey(node.Id))
                        yield return (T)GetOrCreateEntity(node, true, referenceTypes);
                }
            }
        }

        private ExpressType GetRootExpressType(List<ExpressType> types)
        {
            var lookup = new HashSet<ExpressType>(types);
            foreach (var type in lookup)
            {
                if (type.SuperType == null) return type;
                if (!lookup.Contains(type.SuperType)) return type;
            }
            throw new Exception("Inconclusive root type");
        }

        internal IPersistEntity GetEntity(int label, bool activated = false)
        {
            if (DelCache.ContainsKey(label))
                throw new XbimException("It isn't possible to access deleted entity");

            if (ModCache.TryGetValue(label, out var entity))
                return entity;

            if (EntityCache?.TryGetValue(label, out entity) == true)
                return entity;

            //specialised method for improving geometry handling
            var node = _model.GetNode(label, activated); //get the full definition or type only if not activated
            if (node == null)
                return null;
            else
            {
                var ent = EntityFactory.New(_model, node.Type, node.Id, false);
                if (activated)
                    _model.Activate(ent, null, node.Data);
                EntityCache?.TryAdd(label, ent);
                return ent;
            }
        }

        internal IPersist GetNewValueType(string name)
        {
            return EntityFactory.New(name);
        }

    }
}
