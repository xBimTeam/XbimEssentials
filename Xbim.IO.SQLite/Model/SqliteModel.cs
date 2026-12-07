using Microsoft.Extensions.Logging;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Xbim.Common;
using Xbim.Common.Exceptions;
using Xbim.Common.Geometry;
using Xbim.Common.Metadata;
using Xbim.Common.Model;
using Xbim.Common.Step21;
using Xbim.Ifc4.Interfaces;
using Xbim.Ifc4.MeasureResource;
using Xbim.IO.SQLite.Exceptions;
using Xbim.IO.SQLite.Step21;
using Xbim.IO.Step21;
using GraphNode = Xbim.IO.SQLite.SqliteNode;


namespace Xbim.IO.SQLite
{
    /// <summary>Handles an error reported while working with a model.</summary>
    /// <param name="arg">The reported model error.</param>
    public delegate void ModelErrorEventHandler(IModelError arg);

    /// <summary>An xBIM model backed by a SQLite graph and geometry store.</summary>
    /// <remarks>Open the model before accessing its contents. Entity changes must be made in a model transaction.</remarks>
    public class SqliteModel : SqliteGraphDatabase, IModel
    {
        private ILogger _logger;
        private int _userDefinedId;
        private object _tag;
        private IStepFileHeader _header;
        private bool _isActivationDepth = false;
        private XbimSchemaVersion _schemaVersion;
        internal Func<XbimSchemaVersion, IEntityFactory> EntityFactoryResolver { get; set; }
        internal bool PersistHeaderOnCommit { get; set; }
        internal string DatabaseLocation => _inMemoryDb || !IsOpen ? string.Empty : new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(ConnectionString).DataSource;
        internal bool IsReadOnly => IsReadOnlyDatabase;
        private readonly ConcurrentStack<SqliteEntityReader> _readers = new();
        private volatile bool _readersClosed;
        private int _readerGeneration;
        private readonly SqliteEntityCollection _dbInstances;
        private WeakReference<EntityCache> _entityCacheReference;
        private IModelFactors _modelFactors;
        private readonly Dictionary<Type, int> _activationDepths = new();
        private readonly HashSet<IModelError> _errors = new();
        private readonly bool _fullLoadGeometryItems = false;
        private WeakReference _transactionReference;
        private WeakReference _cacheReference;
        private SqliteGeometryDatabase _geometryDatabase;
        private IGeometryStore _geometryStore;
        private readonly object _geometryStoreLock = new();

        protected static readonly string HEADER_NODE_KEY = "IfcHeader";//special ids for the header data
        protected static readonly string LAST_LABEL_KEY = "IfcLastLabel";
        protected static readonly string IFC_FILE_SIZE = "ifcFileSize";
        protected static readonly string ENTITY_COUNT = "EntityCount";
        internal const string InverseIndexSetting = "XbimInverseReferenceIndex";

        /// <inheritdoc />
        public event NewEntityHandler EntityNew;
        /// <inheritdoc />
        public event ModifiedEntityHandler EntityModified;
        /// <inheritdoc />
        public event DeletedEntityHandler EntityDeleted;
        /// <summary>Occurs when a new model error is recorded.</summary>
        public event ModelErrorEventHandler OnModelError;
        /// <summary>Occurs after an entity is activated by a reader.</summary>
        public event ActivationEventHandler OnActivated
        {
            add { lock (activationEventHandlers) activationEventHandlers.Add(value); }
            remove { lock (activationEventHandlers) activationEventHandlers.Remove(value); }
        }

        /// <summary>Creates a model instance without opening its database.</summary>
        /// <param name="name">A descriptive model name, not a database path.</param>
        /// <param name="fullLoadGeometryItems">Whether to configure full loading of geometric representation items, excluding mapped items.</param>
        public SqliteModel(string name = "SqliteModel", bool fullLoadGeometryItems = false)
            : this(name, fullLoadGeometryItems, model => new SqliteEntityCollection(model))
        {
        }

        protected SqliteModel(string name, bool fullLoadGeometryItems, Func<SqliteModel, SqliteEntityCollection> createCollection) : base(name)
        {
            _fullLoadGeometryItems = fullLoadGeometryItems;
            _dbInstances = createCollection(this);
        }

        /// <summary>Gets the last entity label assigned or loaded by the model.</summary>
        public int LastLabel => _dbInstances.LastLabel;

        /// <summary>Gets the model errors recorded since they were last cleared.</summary>
        public IEnumerable<IModelError> Errors => _errors;

        /// <summary>Gets or sets the logger used by the model.</summary>
        public ILogger Logger { get => _logger; set => _logger = value; }

        /// <inheritdoc />
        public int UserDefinedId { get => _userDefinedId; set => _userDefinedId = value; }

        /// <summary>Gets or sets an application-defined value associated with the model.</summary>
        public object Tag { get => _tag; set => _tag = value; }

        internal SqliteEntityTypeCache EntityTypeCache { get; set; }

        /// <summary>Starts caching entity type identifiers.</summary>
        /// <returns>A cache scope that should be disposed when no longer needed.</returns>
        public IDisposable BeginTypeCaching() => EntityTypeCache = new SqliteEntityTypeCache(this);

        /// <summary>Gets the SQLite-backed geometry store for the open model.</summary>
        /// <exception cref="InvalidOperationException">The model is not open.</exception>
        public IGeometryStore GeometryStore
        {
            get
            {
                lock (_geometryStoreLock)
                {
                    if (_geometryStore != null)
                        return _geometryStore;
                    if (!IsOpen)
                        throw new InvalidOperationException("The model must be open before its geometry store can be accessed.");

                    var database = new SqliteGeometryDatabase($"{Name} GeometryStore");
                    try
                    {
                        if (IsImageBackedReadOnlyDatabase)
                        {
                            using var image = new MemoryStream();
                            Save(image);
                            image.Position = 0;
                            database.OpenReadOnly(image).GetAwaiter().GetResult();
                        }
                        else
                        {
                            database.OpenConnectionString(ConnectionString);
                        }

                        _geometryStore = new SqliteGeometryStore(database, IsReadOnlyDatabase);
                        _geometryDatabase = database;
                        return _geometryStore;
                    }
                    catch
                    {
                        database.Dispose();
                        throw;
                    }
                }
            }
        }

        /// <summary>Gets the model's STEP file header.</summary>
        public IStepFileHeader Header
        {
            get
            {
                if (_header == null) //read it in or set default
                    Initialise();
                return _header;
            }
            private set => _header = value;
        }

        /// <summary>Gets a value indicating that this model supports transactions.</summary>
        public bool IsTransactional => true;

        /// <summary>Gets a list of handles for the model's instances.</summary>
        public IList<XbimInstanceHandle> InstanceHandles => Instances.Select(i => new XbimInstanceHandle(i)).ToList();

        /// <inheritdoc />
        public IEntityCollection Instances => _dbInstances;

        protected internal SqliteEntityCollection InstancesInternal => _dbInstances;

        /// <inheritdoc />
        public ExpressMetaData Metadata => _dbInstances.MetaData;

        /// <summary>Gets the model's lazily calculated geometry and unit factors.</summary>
        public IModelFactors ModelFactors => _modelFactors ?? GetModelFactors();

        /// <inheritdoc />
        public IInverseCache InverseCache
        {
            get
            {
                if (_cacheReference == null || !_cacheReference.IsAlive)
                    return null;
                return _cacheReference.Target as IInverseCache;
            }
            internal set
            {
                if (value == null)
                {
                    _cacheReference = null;
                    return;
                }
                if (_cacheReference == null)
                    _cacheReference = new WeakReference(value);
                else
                    _cacheReference.Target = value;
            }
        }

        /// <inheritdoc />
        public IEntityCache EntityCache => EntityCacheReference;

        /// <inheritdoc />
        public XbimSchemaVersion SchemaVersion => _schemaVersion;

        internal IEntityFactory EntityFactory { get => _dbInstances.EntityFactory; }

        internal EntityCache EntityCacheReference
        {
            get
            {
                if (_entityCacheReference == null)
                    return null;
                if (_entityCacheReference.TryGetTarget(out EntityCache c))
                    return c;
                return null;
            }
            set
            {
                if (value == null)
                {
                    _entityCacheReference = null;
                    return;
                }
                if (_entityCacheReference == null)
                    _entityCacheReference = new WeakReference<EntityCache>(value);
                else
                    _entityCacheReference.SetTarget(value);
            }
        }

        /// <summary>Gets the active model transaction, or <see langword="null"/> if there is none.</summary>
        public new ITransaction CurrentTransaction
        {
            get
            {
                if (_transactionReference == null || !_transactionReference.IsAlive)
                    return null;
                return _transactionReference.Target as ITransaction;
            }
            internal set
            {
                if (value == null)
                {
                    _transactionReference = null;
                    return;
                }
                if (_transactionReference == null)
                    _transactionReference = new WeakReference(value);
                else
                    _transactionReference.Target = value;
            }
        }

        /// <summary>Gets the byte position recorded when a STEP file was imported, or zero when none was recorded.</summary>
        public long IfcFileSize { get; private set; }

        /// <inheritdoc />
        public override ITransaction BeginTransaction(string name = "")
            => BeginTransaction(IsolationLevel.ReadUncommitted, name);

        /// <inheritdoc />
        public override ITransaction BeginTransaction(IsolationLevel isolationLevel, string name = "")
        {
            CurrentTransaction = new SqliteModelTransaction(this, writeConnection.BeginTransaction(isolationLevel),
                HandleEntityChange, Flush, () => CurrentTransaction = null)
            { Name = name };
            InverseCache?.Clear();

            return CurrentTransaction;
        }

        /// <summary>Counts instances of types matching an EXPRESS type or interface.</summary>
        /// <typeparam name="T">The EXPRESS type or interface to count.</typeparam>
        /// <returns>The sum of the matching type counts.</returns>
        public long CountOf<T>()
        {
            var theType = typeof(T);
            var expressType = Metadata.ExpressType(theType);
            var typesToSearch = expressType != null ?
                expressType.NonAbstractSubTypes :
                Metadata.TypesImplementing(theType);

            return typesToSearch.Sum(t => CountOf(Metadata.ExpressTypeId(t.Type)));
        }

        private IModelFactors GetModelFactors()
        {
            _modelFactors = new XbimModelFactors(Math.PI / 180, 1e-3, 1e-5);
            double angleToRadiansConversionFactor = 1; //assume radians
            double lengthToMetresConversionFactor = 1; //assume metres
            var instOfType = Instances.OfType<IIfcUnitAssignment>();
            var ua = instOfType.FirstOrDefault();
            if (ua != null)
            {
                foreach (var unit in ua.Units)
                {
                    var value = 1.0;
                    var siUnit = unit as IIfcSIUnit;
                    if (unit is IIfcConversionBasedUnit cbUnit)
                    {
                        var mu = cbUnit.ConversionFactor;
                        if (mu.UnitComponent is IIfcSIUnit component)
                            siUnit = component;
                        var et = ((IExpressValueType)mu.ValueComponent);

                        if (et.UnderlyingSystemType == typeof(double))
                            value *= (double)et.Value;
                        else if (et.UnderlyingSystemType == typeof(int))
                            value *= (int)et.Value;
                        else if (et.UnderlyingSystemType == typeof(long))
                            value *= (long)et.Value;
                    }
                    if (siUnit == null) continue;
                    value *= siUnit.Power;
                    switch (siUnit.UnitType)
                    {
                        case IfcUnitEnum.LENGTHUNIT:
                            lengthToMetresConversionFactor = value;
                            break;
                        case IfcUnitEnum.PLANEANGLEUNIT:
                            angleToRadiansConversionFactor = value;
                            //need to guarantee precision to avoid errors in Boolean operations
                            if (Math.Abs(angleToRadiansConversionFactor - (Math.PI / 180)) < 1e-9)
                                angleToRadiansConversionFactor = Math.PI / 180;
                            break;
                    }
                }
            }

            var gcs = Instances.OfType<IIfcGeometricRepresentationContext>();
            var defaultPrecision = 1e-5;
            //get the Model precision if it is correctly defined
            foreach (var gc in gcs.Where(g => g is not IIfcGeometricRepresentationSubContext).Where(gc => gc.ContextType.HasValue && string.Compare(gc.ContextType.Value, "model", true) == 0).Where(gc => gc.Precision.HasValue))
            {
                if (gc.Precision != null) defaultPrecision = gc.Precision.Value;
                break;
            }
            //sort out precision, esp for some legacy models
            if (defaultPrecision > 1e-8) //sometimes found in old revit models where the precision should really be 1e-5
                defaultPrecision = 1e-5;
            defaultPrecision = Math.Max(defaultPrecision, 1e-7); //if greater than 1e-7 make it 1e-7
            defaultPrecision *= 1.1; //this fixes errors where things are nearly coincidental like faces
            //check if angle units are incorrectly defined, this happens in some old models
            if (Math.Abs(angleToRadiansConversionFactor - 1) < 1e-10)
            {
                var trimmed = Instances.Where<IIfcTrimmedCurve>(trimmedCurve => trimmedCurve.BasisCurve is IIfcConic);
                if (trimmed.Where(trimmedCurve => trimmedCurve.MasterRepresentation == IfcTrimmingPreference.PARAMETER).Any(trimmedCurve => trimmedCurve.Trim1.Concat(trimmedCurve.Trim2).OfType<IfcParameterValue>().Select(trim => (double)trim.Value).Any(val => val > Math.PI * 2)))
                {
                    angleToRadiansConversionFactor = Math.PI / 180;
                }
            }
            _modelFactors.Initialise(angleToRadiansConversionFactor, lengthToMetresConversionFactor, defaultPrecision);
            return _modelFactors;
        }

        /// <inheritdoc />
        public override void Open(string dbFileName = null, bool readOnly = false, bool pooling = true, int? timeout = null)
        {
            _readersClosed = false;
            base.Open(dbFileName, readOnly, pooling, timeout);
        }

        /// <summary>Closes the model, releases its caches and readers, and closes the underlying database.</summary>
        public override void Close()
        {
            ReleaseModelResources();
            base.Close();
        }

        private void ReleaseModelResources()
        {
            CurrentTransaction?.Dispose();
            _readersClosed = true;
            Interlocked.Increment(ref _readerGeneration);
            DisposePooledReaders();
            EntityCacheReference?.Dispose();
            InverseCache?.Dispose();
            EntityTypeCache?.Dispose();
            _dbInstances.ModCache.Clear();
            _dbInstances.DelCache.Clear();
            _modelFactors = null;
            lock (_geometryStoreLock)
            {
                _geometryStore?.Dispose();
                _geometryDatabase?.Dispose();
                _geometryDatabase = null;
                _geometryStore = null;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ReleaseModelResources();
                _errors.Clear();
                activationEventHandlers.Clear();
                inversePropertyEventHandlers.Clear();
                _transactionReference = null;
            }
            base.Dispose(disposing);
        }

        internal void HandleEntityChange(ChangeType changeType, IPersistEntity entity, int propertyOrder)
        {
            switch (changeType)
            {
                case ChangeType.New:
                    EntityNew?.Invoke(entity);
                    break;
                case ChangeType.Deleted:
                    EntityDeleted?.Invoke(entity);
                    break;
                case ChangeType.Modified:
                    InstancesInternal.ModCache.TryAdd(entity.EntityLabel, entity);
                    EntityModified?.Invoke(entity, propertyOrder);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(changeType), changeType, null);
            }
        }

        internal void Flush()
        {
            var indexAvailable = HasInverseReferenceIndex();
            using var index = indexAvailable ? new InverseReferenceWriter(writeConnection, base.CurrentTransaction) : null;
            foreach (var id in InstancesInternal.DelCache.Keys)
            {
                DeleteNode(id);
                index?.RemoveSource(id);
            }

            foreach (var entry in InstancesInternal.ModCache)
            {
                var entity = entry.Value;
                var sw = new StringWriter();
                Part21Writer.WriteEntity(entity, sw, Metadata, null, false);
                var data = Encoding.ASCII.GetBytes(sw.ToString());
                UpsertNode(entry.Key, Metadata.ExpressTypeId(entity), data);
                if (index != null)
                {
                    var scanner = new FileScanner(data, data.Length) { MatchIdentities = true };
                    var references = new HashSet<int>();
                    Token token;
                    while ((token = scanner.Next()) != Token.EOF)
                        if (token == Token.Identity) references.Add(scanner.Label);
                    index.ReplaceSource(entry.Key, references);
                }
            }
            if (indexAvailable) UpsertSetting(InverseIndexSetting, "1");
            UpsertSetting(LAST_LABEL_KEY, LastLabel.ToString());
            if (PersistHeaderOnCommit)
                PersistHeader();
            InstancesInternal.ModCache.Clear();
            InstancesInternal.DelCache.Clear();
        }

        /// <inheritdoc />
        public bool Activate(IPersistEntity owningEntity)
        {
            if (!_isActivationDepth)
                return Activate(owningEntity, null);

            var type = owningEntity.GetType();
            if (_activationDepths.TryGetValue(type, out int depth))
                return Activate(new[] { owningEntity }, depth);

            return Activate(owningEntity, null);

        }

        internal int GetActivationDepth<T>()
        {
            var type = typeof(T);
            return GetActivationDepth(type);
        }

        internal int GetActivationDepth(Type type)
        {
            if (!_isActivationDepth)
                return 1;

            IEnumerable<Type> types;
            if (type.GetTypeInfo().IsInterface)
                types = Metadata.TypesImplementing(type).Where(t => !t.Type.GetTypeInfo().IsAbstract).Select(t => t.Type);
            else
            {
                var eType = Metadata.ExpressType(type);
                if (eType == null)
                    return 1;
                types = eType.NonAbstractSubTypes.Select(t => t.Type);
                if (!eType.Type.GetTypeInfo().IsAbstract)
                    _ = types.Concat(new[] { eType.Type });
            }

            //merge with eventual previous definitions. Maximal depth takes preference.
            foreach (var t in types)
            {
                if (_activationDepths.TryGetValue(t, out var depth))
                    return depth;
            }
            return 1;
        }

        internal bool Activate(IEnumerable<IPersistEntity> entities, int depth)
        {
            var localCache = EntityCache != null ? null : new Dictionary<int, IPersistEntity>();
            //This should be atomic operation within a single thread.
            //It intentionally uses the same object to lock as Activate(IPersistEntity owningEntity)
            var level = new HashSet<IPersistEntity>(entities);
            for (var i = 0; i < depth; i++)
            {
                //stop if there are no further objects to activate
                if (level.Count == 0)
                    break;

                //activate any that are not activated
                var toActivate = level.Where(e => !e.Activated).ToList();

                if (toActivate.Count == 1)
                    Activate(toActivate[0], null); //just do the singleton
                else if (toActivate.Count > 1)
                    Activate(toActivate, localCache);

                level = new HashSet<IPersistEntity>(level.SelectMany(e =>
                {
                    //all non-abstract types from the schema should implement this interface if they reference other entities
                    return e is not IContainsEntityReferences refEntities ? Enumerable.Empty<IPersistEntity>() : refEntities.References;
                }), EqualityComparer<IPersistEntity>.Default);
            }
            return true;
        }

        private void Activate(List<IPersistEntity> toActivate, IDictionary<int, IPersistEntity> localCache)
        {
            var graphNodes = GetNodes(toActivate.Select(i => i.EntityLabel));
            var entityDict = toActivate.ToDictionary(k => k.EntityLabel, v => v);
            foreach (var node in graphNodes)
            {
                Activate(entityDict[node.Id], localCache, node.Data);
            }
        }

        internal readonly List<InversePropertyEventHandler> inversePropertyEventHandlers = new();

        /// <summary>Handles notification that an inverse property was accessed.</summary>
        /// <param name="label">The owning entity label.</param>
        /// <param name="property">The inverse property name.</param>
        public delegate void InversePropertyEventHandler(int label, string property);

        /// <summary>Occurs when an entity's inverse property is accessed.</summary>
        public event InversePropertyEventHandler OnInversePropertyAccessed
        {
            add { lock (inversePropertyEventHandlers) inversePropertyEventHandlers.Add(value); }
            remove { lock (inversePropertyEventHandlers) inversePropertyEventHandlers.Remove(value); }
        }

        private readonly List<ActivationEventHandler> activationEventHandlers = new();

        /// <summary>Handles notification of an entity activation.</summary>
        /// <param name="label">The entity label.</param>
        /// <param name="type">The EXPRESS type identifier.</param>
        public delegate void ActivationEventHandler(int label, short type);

        internal bool Activate(IPersistEntity entity, IDictionary<int, IPersistEntity> localCache = null, byte[] dataBytes = null, IDictionary<int, short> referenceTypes = null)
        {
            if (entity.Activated)
                return true;
            else
            {
                using var reader = GetEntityReaderHandle();
                var activated = reader.Activate(entity, dataBytes, localCache, referenceTypes);
                activationEventHandlers.ForEach(h => h(entity.EntityLabel, entity.ExpressType.TypeId));
                return activated;
            }
        }

        internal bool IsReaderGenerationValid(int generation) => !_readersClosed && generation == _readerGeneration && IsOpen;

        internal void ReleaseEntityReaderHandle(SqliteEntityReader reader, int generation)
        {
            if (!IsReaderGenerationValid(generation) || reader.Disposed)
            {
                reader.Dispose();
                return;
            }
            _readers.Push(reader);
            //the db may have been disposed while the reader was being pushed
            if (!IsReaderGenerationValid(generation))
                DisposePooledReaders();
        }

        private void DisposePooledReaders()
        {
            while (_readers.TryPop(out var pooled))
                pooled.Dispose();
        }

        protected internal SqliteEntityReaderHandle GetEntityReaderHandle()
        {
            if (!_readers.TryPop(out SqliteEntityReader reader))
            {
                reader = new SqliteEntityReader(GetConnection(), _dbInstances,
                    (model, label, property, message) => ((SqliteModel)model).AddError(CreateActivationError(label, property, message)));
            }
            return new SqliteEntityReaderHandle(reader, this, _readerGeneration);
        }

        /// <summary>Starts entity caching, disposing any previously active entity cache.</summary>
        /// <returns>The cache scope; dispose it when no longer needed.</returns>
        public IEntityCache BeginEntityCaching()
        {
            //if there is some cache still active dispose it now
            //dispose will also clear the cache
            EntityCacheReference?.Dispose();

            //create new cache and keep weak reference to it
            return EntityCacheReference = new EntityCache(() => EntityCacheReference = null);
        }

        /// <summary>Starts inverse-property caching or returns the active inverse cache.</summary>
        /// <remarks>The cache retains activated relationship entities and their references until cleared or disposed.
        /// Starting a transaction clears the cache and bypasses it until the transaction ends.</remarks>
        /// <returns>The inverse cache scope.</returns>
        /// <exception cref="XbimException">A model transaction is active.</exception>
        public IInverseCache BeginInverseCaching()
        {
            if (CurrentTransaction != null)
                throw new XbimException("Inverse caching is not allowed within active transaction.");

            return InverseCache ??= new InverseCache(() => InverseCache = null);
        }

        /// <inheritdoc />
        /// <exception cref="XbimException">No model transaction is active.</exception>
        public void Delete(IPersistEntity entity)
        {
            if (CurrentTransaction == null)
                throw new XbimException("Entities can only be deleted in transaction.");

            ModelHelper.Delete(this, entity, ent =>
            {
                void doAction()
                {
                    _dbInstances.ModCache.TryRemove(ent.EntityLabel, out var _);
                    _dbInstances.DelCache.TryAdd(ent.EntityLabel, ent);
                }
                void undoAction()
                {
                    _dbInstances.ModCache.TryAdd(ent.EntityLabel, ent);
                    _dbInstances.DelCache.TryRemove(ent.EntityLabel, out var _);
                }
                CurrentTransaction.DoReversibleAction(doAction, undoAction, ent, ChangeType.Deleted, 0);
                return true;
            });
        }

        /// <summary>Deletes entities and removes references to them from the model.</summary>
        /// <param name="entities">The entities to delete.</param>
        /// <exception cref="XbimException">No model transaction is active.</exception>
        public void Delete(IEnumerable<IPersistEntity> entities)
        {
            if (CurrentTransaction == null)
                throw new XbimException("Entities can only be deleted in transaction.");

            ModelHelper.Delete(this, entities.ToArray(), ents =>
            {
                foreach (var e in ents)
                {
                    void doAction()
                    {
                        _dbInstances.ModCache.TryRemove(e.EntityLabel, out var _);
                        _dbInstances.DelCache.TryAdd(e.EntityLabel, e);
                    }
                    void undoAction()
                    {
                        _dbInstances.ModCache.TryAdd(e.EntityLabel, e);
                        _dbInstances.DelCache.TryRemove(e.EntityLabel, out var _);
                    }
                    CurrentTransaction.DoReversibleAction(doAction, undoAction, e, ChangeType.Deleted, 0);
                }
            });
        }

        /// <summary>Replaces references to an entity and deletes the original entity.</summary>
        /// <param name="old">The entity to replace.</param>
        /// <param name="replacement">The replacement entity.</param>
        /// <remarks>Perform this operation within an active model transaction.</remarks>
        public void Replace(IPersistEntity old, IPersistEntity replacement)
        {
            ModelHelper.Replace(this, old, replacement, ent => {
                {
                    void doAction()
                    {
                        _dbInstances.ModCache.TryRemove(ent.EntityLabel, out var _);
                        _dbInstances.DelCache.TryAdd(ent.EntityLabel, ent);
                    }
                    void undoAction()
                    {
                        _dbInstances.ModCache.TryAdd(ent.EntityLabel, ent);
                        _dbInstances.DelCache.TryRemove(ent.EntityLabel, out var _);
                    }
                    CurrentTransaction.DoReversibleAction(doAction, undoAction, ent, ChangeType.Deleted, 0);
                    return true;
                }
            });
        }

        /// <summary>Creates a replacement of the specified type, copies common properties, and replaces the original entity.</summary>
        /// <typeparam name="TReplacement">The replacement EXPRESS type.</typeparam>
        /// <param name="old">The entity to replace.</param>
        /// <returns>The new entity.</returns>
        public IPersistEntity Replace<TReplacement>(IPersistEntity old)
        {
            return Replace(old, typeof(TReplacement).Name);
        }

        /// <summary>Creates a replacement of the specified type, copies common properties, and replaces the original entity.</summary>
        /// <param name="old">The entity to replace.</param>
        /// <param name="newType">The replacement EXPRESS type.</param>
        /// <returns>The new entity.</returns>
        public IPersistEntity Replace(IPersistEntity old, Type newType)
        {
            return Replace(old, newType.Name);
        }

        /// <summary>Creates a replacement of the named type, copies common properties, and replaces the original entity.</summary>
        /// <param name="old">The entity to replace.</param>
        /// <param name="newType">The replacement EXPRESS type name.</param>
        /// <returns>The new entity.</returns>
        /// <remarks>The types must have a common supertype. Perform this operation within an active transaction.</remarks>
        public IPersistEntity Replace(IPersistEntity old, string newType)
        {
            var type = old.Model.Metadata.ExpressType(newType.ToUpperInvariant()) ?? 
                throw new XbimException($"Type '{newType}' doesn't exist in the schema '{old.Model.SchemaVersion}'");
            if (type.Type.IsAbstract)
                throw new XbimException($"Type '{newType}' is abstract. Only non-abstract types can be used for replacement");

            // find common supertype
            var parent = old.ExpressType;
            while (parent != null && !parent.NonAbstractSubTypes.Contains(type))
                parent = parent.SuperType;
            if (parent is null)
                throw new XbimException($"Required type '{newType}' and existing type '{old.ExpressType.Name}' don't have any common ancestor. It can't be used as a replacement.");

            // shallow copy of common properties
            var instance = old.Model.Instances.New(type.Type);
            foreach (var prop in parent.Properties.Values.Select(p => p.PropertyInfo))
            {
                var value = prop.GetValue(old);
                if (value is null) continue;

                if (value is IEnumerable list)
                {
                    foreach (var item in list)
                    {
                        var newList = prop.GetValue(instance) as IList
                            ?? throw new XbimException("Only 'IList' can be copied for replacement list properties.");
                        newList.Add(item);
                    }
                }
                else
                {
                    prop.SetValue(instance, value);
                }
            }

            // replace all references and delete old
            Replace(old, instance);

            return instance;
        }

        /// <summary>Invokes an action sequentially for each entity in a sequence.</summary>
        /// <typeparam name="TSource">The entity type.</typeparam>
        /// <param name="source">The entities to enumerate.</param>
        /// <param name="body">The action to invoke for each entity.</param>
        public void ForEach<TSource>(IEnumerable<TSource> source, Action<TSource> body) where TSource : IPersistEntity
        {
            foreach (var item in source)
                body(item);
        }

        /// <inheritdoc />
        /// <remarks>The source and target must use the same schema. The caller must manage the model transaction.</remarks>
        public T InsertCopy<T>(T toCopy, XbimInstanceHandleMap mappings, PropertyTranformDelegate propTransform, bool includeInverses, bool keepLabels) where T : IPersistEntity
        {
            int entitySize = 0;
            return InsertCopy(toCopy, mappings, propTransform, includeInverses, keepLabels, (type, label) => InstancesInternal.New(type, label), ref entitySize);
        }

        /// <summary>Copies an entity and its forward references, retaining labels and accumulating serialized size.</summary>
        /// <typeparam name="T">The entity type.</typeparam>
        /// <param name="toCopy">The source entity.</param>
        /// <param name="mappings">Mappings of source entities to previously created copies.</param>
        /// <param name="entitySize">Receives the accumulated serialized byte count.</param>
        /// <param name="propTransform">An optional property transformation or filter.</param>
        /// <returns>The copied entity.</returns>
        /// <remarks>The source and target must use the same schema. The caller must manage the model transaction.</remarks>
        public T InsertCopy<T>(T toCopy, XbimInstanceHandleMap mappings, ref int entitySize, PropertyTranformDelegate propTransform = null) where T : IPersistEntity
        {
            return InsertCopy(toCopy, mappings, propTransform, false, true, (type, label) => InstancesInternal.New(type, label), ref entitySize);
        }

        /// <summary>Copies a stored node and its recursively referenced nodes into another model.</summary>
        /// <param name="copyInto">The target model.</param>
        /// <param name="toCopy">The source node identifier.</param>
        /// <param name="written">Node identifiers already copied; newly copied identifiers are added to this set.</param>
        /// <returns>The total number of payload bytes copied by this call.</returns>
        public int CopyInto(SqliteModel copyInto, int toCopy, ISet<int> written)
        {
            if (written.Contains(toCopy))
                return 0;
            written.Add(toCopy);
            //get the data
            var node = GetNode(toCopy);
            var data = node.Data;
            var entityDeepSize = data.Length;
            //read any references

            var references = new HashSet<int>();

            var scanner = new FileScanner(data, data.Length) { MatchIdentities = true };
            Token tok;

            do
            {
                tok = scanner.Next();
                if (tok == Token.Identity)
                    references.Add(scanner.Label);
            } while (tok != Token.EOF);

            copyInto.UpsertNode(node);

            foreach (var reference in references)
            {
                if (!written.Contains(reference))
                    entityDeepSize += CopyInto(copyInto, reference, written);
            }

            return entityDeepSize;
        }

        /// <summary>Copies an entity graph using a caller-supplied factory for retained labels.</summary>
        /// <typeparam name="T">The entity type.</typeparam>
        /// <param name="toCopy">The source entity.</param>
        /// <param name="mappings">Mappings of source entities to previously created copies.</param>
        /// <param name="propTransform">An optional property transformation or filter.</param>
        /// <param name="includeInverses">Whether inverse relationships are traversed.</param>
        /// <param name="keepLabels">Whether to retain source labels.</param>
        /// <param name="getLabeledEntity">Creates an entity of a specified type and label when labels are retained.</param>
        /// <param name="entitySize">Receives the accumulated serialized byte count.</param>
        /// <returns>The copied entity.</returns>
        /// <remarks>The source and target must use the same schema. The caller must manage the model transaction.</remarks>
        public T InsertCopy<T>(T toCopy, XbimInstanceHandleMap mappings, PropertyTranformDelegate propTransform, bool includeInverses,
           bool keepLabels, Func<Type, int, IPersistEntity> getLabeledEntity, ref int entitySize) where T : IPersistEntity
        {
            try
            {
                var toCopyLabel = toCopy.EntityLabel;
                var toCopyHandle = new XbimInstanceHandle(toCopy);
                //try to get the value if it was created before
                if (mappings.TryGetValue(toCopyHandle, out XbimInstanceHandle copyHandle))
                {
                    return (T)copyHandle.GetEntity(); //if we got it from here we have added it to the database
                }

                var expressType = Metadata.ExpressType(toCopy);
                var copy = keepLabels ? getLabeledEntity(toCopy.GetType(), toCopyLabel) : Instances.New(toCopy.GetType());

                copyHandle = new XbimInstanceHandle(copy);
                //key is the label in original model
                mappings.Add(toCopyHandle, copyHandle);

                var props = expressType.Properties.Values.Where(p => !p.EntityAttribute.IsDerived);
                if (includeInverses)
                    props = props.Union(expressType.Inverses);

                foreach (var prop in props)
                {
                    var value = propTransform != null
                        ? propTransform(prop, toCopy)
                        : prop.PropertyInfo.GetValue(toCopy, null);
                    if (value == null) continue;

                    var isInverse = (prop.EntityAttribute.Order == -1); //don't try and set the values for inverses
                    var theType = value.GetType();
                    //if it is an express type or a value type, set the value
                    if (theType.GetTypeInfo().IsValueType || typeof(ExpressType).GetTypeInfo().IsAssignableFrom(theType) ||
                        theType == typeof(string))
                    {
                        prop.PropertyInfo.SetValue(copy, value, null);
                    }
                    else if (!isInverse && typeof(IPersistEntity).GetTypeInfo().IsAssignableFrom(theType))
                    {
                        prop.PropertyInfo.SetValue(copy,
                            InsertCopy((IPersistEntity)value, mappings, propTransform, includeInverses, keepLabels, getLabeledEntity, ref entitySize), null);
                    }
                    else if (!isInverse && typeof(IList).GetTypeInfo().IsAssignableFrom(theType))
                    {
                        var itemType = theType.GetItemTypeFromGenericType();

                        if (prop.PropertyInfo.GetValue(copy, null) is not IList copyColl)
                            throw new Exception(string.Format("Unexpected collection type ({0}) found", itemType.Name));

                        foreach (var item in (IList)value)
                        {
                            var actualItemType = item.GetType();
                            if (actualItemType.GetTypeInfo().IsValueType || typeof(ExpressType).GetTypeInfo().IsAssignableFrom(actualItemType))
                                copyColl.Add(item);
                            else if (typeof(IPersistEntity).GetTypeInfo().IsAssignableFrom(actualItemType))
                            {
                                var cpy = InsertCopy((IPersistEntity)item, mappings, propTransform, includeInverses,
                                    keepLabels, getLabeledEntity, ref entitySize);
                                copyColl.Add(cpy);
                            }
                            else if (typeof(IList).GetTypeInfo().IsAssignableFrom(actualItemType)) //list of lists
                            {
                                var listColl = (IList)item;
                                var getAt = copyColl.GetType().GetTypeInfo().GetMethod("GetAt");
                                if (getAt == null) throw new Exception(string.Format("GetAt Method not found on ({0}) found", copyColl.GetType().Name));
                                if (getAt.Invoke(copyColl, new object[] { copyColl.Count }) is not IList copyListColl)
                                    throw new XbimException("Collection can't be used as IList");
                                foreach (var listItem in listColl)
                                {
                                    var actualListItemType = listItem.GetType();
                                    if (actualListItemType.GetTypeInfo().IsValueType ||
                                        typeof(ExpressType).GetTypeInfo().IsAssignableFrom(actualListItemType))
                                        copyListColl.Add(listItem);
                                    else if (typeof(IPersistEntity).GetTypeInfo().IsAssignableFrom(actualListItemType))
                                    {
                                        var cpy = InsertCopy((IPersistEntity)listItem, mappings, propTransform,
                                            includeInverses,
                                            keepLabels, getLabeledEntity, ref entitySize);
                                        copyListColl.Add(cpy);
                                    }
                                    else
                                        throw new Exception(string.Format("Unexpected collection item type ({0}) found",
                                            itemType.Name));
                                }
                            }
                            else
                                throw new Exception(string.Format("Unexpected collection item type ({0}) found",
                                    itemType.Name));
                        }
                    }
                    else if (isInverse && value is IEnumerable<IPersistEntity> entities) //just an enumeration of IPersistEntity
                    {
                        foreach (var ent in entities)
                        {
                            InsertCopy(ent, mappings, propTransform, includeInverses, keepLabels, getLabeledEntity, ref entitySize);
                        }
                    }
                    else if (isInverse && value is IPersistEntity entity) //it is an inverse and has a single value
                    {
                        InsertCopy(entity, mappings, propTransform, includeInverses, keepLabels, getLabeledEntity, ref entitySize);
                    }
                    else
                        throw new Exception(string.Format("Unexpected item type ({0})  found", theType.Name));
                }
                //SRL add it as a record, this could be optimised to resue the strams but avoiding threading issues for now

                var sw = new StringWriter();
                Part21Writer.WriteEntity(copy, sw, Metadata, null, false);
                var data = Encoding.ASCII.GetBytes(sw.ToString());
                UpsertNode(copy.EntityLabel, copy.ExpressType.TypeId, data);
                entitySize += data.Length;
                return (T)copy;
            }
            catch (Exception e)
            {
                throw new XbimException(string.Format("General failure in InsertCopy ({0})", e.Message), e);
            }
        }

        protected override void OnCreateTables()
        {
            base.OnCreateTables();
            using var command = writeConnection.CreateCommand();
            // Low-level or older writers invalidate the marker; only a complete transactional update restores it.
            command.CommandText = @"CREATE TABLE inverse_references(to_node INTEGER NOT NULL, from_node INTEGER NOT NULL, PRIMARY KEY(to_node, from_node)) WITHOUT ROWID;
                CREATE INDEX inverse_references_source ON inverse_references(from_node);
                INSERT INTO settings(key, value) VALUES('XbimInverseReferenceIndex', '1');
                CREATE TRIGGER inverse_index_node_insert AFTER INSERT ON nodes BEGIN DELETE FROM settings WHERE key='XbimInverseReferenceIndex'; END;
                CREATE TRIGGER inverse_index_node_update AFTER UPDATE ON nodes BEGIN DELETE FROM settings WHERE key='XbimInverseReferenceIndex'; END;
                CREATE TRIGGER inverse_index_node_delete AFTER DELETE ON nodes BEGIN DELETE FROM settings WHERE key='XbimInverseReferenceIndex'; END;";
            command.ExecuteNonQuery();
        }

        internal bool HasInverseReferenceIndex() => GetSetting(InverseIndexSetting) == "1";

        protected override void Initialise()
        {
            base.Initialise();
            InitialiseModelState();
        }

        protected override void OnDatabaseImageLoaded()
        {
            base.OnDatabaseImageLoaded();
            Interlocked.Increment(ref _readerGeneration);
            DisposePooledReaders();
            _modelFactors = null;
            InitialiseModelState();
        }

        private void InitialiseModelState()
        {
            var headerData = GetSetting(HEADER_NODE_KEY);
            using var maxLabelCommand = writeConnection.CreateCommand();
            maxLabelCommand.CommandText = "SELECT COALESCE(MAX(id), 0) FROM nodes";
            _dbInstances.LastLabel = Math.Max(Convert.ToInt32(GetSetting(LAST_LABEL_KEY)), Convert.ToInt32(maxLabelCommand.ExecuteScalar()));
            IfcFileSize = long.TryParse(GetSetting(IFC_FILE_SIZE), out long fileSize) ? fileSize : 0;

            if (!string.IsNullOrWhiteSpace(headerData))
            {
                _header = StepModel.LoadStep21Header(new MemoryStream(Encoding.ASCII.GetBytes(headerData)));
                _schemaVersion = _header.XbimSchemaVersion;

                // TODO: this is a hotfix. Should be fixed in future version of Xbim.Common
                if (
                    _schemaVersion == XbimSchemaVersion.Unsupported &&
                    _header.SchemaVersion.StartsWith("IFC4x1", StringComparison.OrdinalIgnoreCase))
                { 
                    _schemaVersion = XbimSchemaVersion.Ifc4x1;
                }

                _dbInstances.EntityFactory = ResolveEntityFactory(_schemaVersion);
                _dbInstances.MetaData = ExpressMetaData.GetMetadata(_dbInstances.EntityFactory);
            }
            else //default to IFC 4
            {
                _schemaVersion = XbimSchemaVersion.Ifc4;
                _dbInstances.EntityFactory = ResolveEntityFactory(_schemaVersion);
                _dbInstances.MetaData = ExpressMetaData.GetMetadata(_dbInstances.EntityFactory);
                _header = new StepFileHeader(StepFileHeader.HeaderCreationMode.InitWithXbimDefaults, this);
            }

            if (_fullLoadGeometryItems)
                _dbInstances.SetEntityTypesToFullyLoad(new[] { typeof(IIfcGeometricRepresentationItem) }, new[] { typeof(IIfcMappedItem) });
        }

        private IEntityFactory ResolveEntityFactory(XbimSchemaVersion schema)
        {
            var factory = EntityFactoryResolver?.Invoke(schema) ?? IfcSchemaAccessors.GetEntityFactory(schema);
            GetSchemaIdentifier(factory, schema);
            return factory;
        }

        private static string GetSchemaIdentifier(IEntityFactory factory, XbimSchemaVersion schema)
            => factory.SchemasIds.FirstOrDefault(id => IfcSchemaAccessors.GetVersion(id) == schema)
                ?? throw new InvalidOperationException($"The entity factory does not support schema {schema}.");

        internal void InitialiseNewSchema(XbimSchemaVersion schema)
        {
            var factory = ResolveEntityFactory(schema);
            var schemaId = GetSchemaIdentifier(factory, schema);
            Header.FileSchema.Schemas.Clear();
            Header.FileSchema.Schemas.Add(schemaId);
            _schemaVersion = schema;
            _dbInstances.EntityFactory = factory;
            _dbInstances.MetaData = ExpressMetaData.GetMetadata(factory);
            PersistHeader();
        }

        internal void PersistHeader()
        {
            if (Header.FileSchema.Schemas.Count == 0)
                Header.FileSchema.Schemas.Add(GetSchemaIdentifier(_dbInstances.EntityFactory, _schemaVersion));
            if (IfcSchemaAccessors.GetVersion(Header.FileSchema.Schemas[0]) != _schemaVersion)
                throw new InvalidOperationException("The header schema must match the model schema.");
            using var writer = new StringWriter();
            Part21Writer.WriteHeader(Header, writer);
            UpsertSetting(HEADER_NODE_KEY, writer.ToString());
        }

        /// <summary>Creates and opens an empty model initialized from the stored header and schema.</summary>
        /// <param name="name">The destination database path, or <see langword="null"/> for an in-memory database.</param>
        /// <returns>The open model; the caller must dispose it.</returns>
        public SqliteModel CreateEmptyClone(string name)
        {
            var cloneDb = new SqliteModel(name);
            InitialiseClone(cloneDb, name);
            return cloneDb;
        }

        protected void InitialiseClone(SqliteModel cloneDb, string name)
        {
            cloneDb.Open(name);
            using var txn = cloneDb.BeginTransaction();
            var header = GetSetting(HEADER_NODE_KEY);
            if (header != null)
                cloneDb.UpsertSetting(HEADER_NODE_KEY, header);
            txn.Commit();
            cloneDb.InitialiseModelState();
        }

        /// <summary>
        /// Gets a model as a stream, only use for relative small Ifc models, say up to 20Mb as it is held in memory
        /// For larger models using the ExportToIfc with TextWriter input and pass in a file stream 
        /// </summary>
        /// <returns></returns>
        internal Stream ExportToIfc()
        {
            var ms = new MemoryStream(4 * 1024 * 1024);
            var strm = new StreamWriter(ms, Encoding.ASCII, 1024, true);
            ExportToIfc(strm);
            return ms;
        }

        /// <summary>Writes the model as IFC STEP text.</summary>
        /// <param name="writer">The destination writer, which remains open.</param>
        /// <param name="useObjectGraph">If true, serialize model entities; otherwise write the stored header and node data.</param>
        public void ExportToIfc(TextWriter writer, bool useObjectGraph = false)
        {
            if (useObjectGraph)
                Part21Writer.Write(this, writer, Metadata);
            else
            {
                //write out literally what is in the database
                writer.WriteLine(GetSetting(HEADER_NODE_KEY));
                foreach (var node in GetAllNodes(true))
                {
                    writer.WriteLine($"#{node.Id}={Metadata.ExpressType(node.Type).Name.ToUpperInvariant()}{node.DataString}");
                }
                writer.WriteLine("ENDSEC");
                writer.WriteLine("END-ISO-10303-21;");
            }
        }

        /// <summary>Imports IFC STEP text into an open, new and empty model.</summary>
        /// <param name="step21Stream">The source stream containing STEP text, starting at its current position.</param>
        /// <param name="batchSize">Reserved for batching; currently ignored.</param>
        /// <param name="includeArcs">Whether to record references between imported entities as graph arcs.</param>
        /// <returns>The highest entity label found, or -1 if no entities were found.</returns>
        /// <exception cref="InvalidOperationException">The model is not open.</exception>
        /// <exception cref="IOException">The STEP input is malformed or incomplete.</exception>
        public virtual int ImportStep21(Stream step21Stream, int batchSize = -1, bool includeArcs = false)
        {
            if (!IsOpen) throw new InvalidOperationException("Database must be open before import");

            var indexAvailable = HasInverseReferenceIndex();
            var reader = new ForwardReadBytesProvider(step21Stream, withCache: true);
            var scanner = new FileScanner(reader) { MatchIdentities = includeArcs || indexAvailable };
            GraphNode currentyEntity = null;
            int maxLabel = -1;
            bool inHeader = true;
            reader.BeginCache();

            _schemaVersion = XbimSchemaVersion.Unsupported; //set default
            _dbInstances.MetaData = null;
            bool readComplete = false;
            bool entityStarted = false;
            int numberOfEntities = 0;
            using var txn = BeginTransaction();
            using var index = indexAvailable ? new InverseReferenceWriter(writeConnection, base.CurrentTransaction) : null;
            Token tok;
            do
            {
                tok = scanner.Next();
                switch (tok)
                {

                    case Token.Schema:
                        // set up metadata from here if not specified yet
                        _schemaVersion = IfcSchemaAccessors.GetVersion(scanner.Schema);
                        _dbInstances.EntityFactory = ResolveEntityFactory(SchemaVersion);
                        _dbInstances.MetaData = ExpressMetaData.GetMetadata(_dbInstances.EntityFactory);
                        break;
                    case Token.EndSection:
                        if (inHeader)
                        {
                            inHeader = false;
                            if (_schemaVersion == XbimSchemaVersion.Unsupported)
                                throw new XbimParserException("Ifc Schema version is not supported or not defined");
                            //write the header to the database, node id 0 and type id 0 are servered for the header
                            var header = reader.EndCache();
                            UpsertSetting(HEADER_NODE_KEY, Encoding.ASCII.GetString(header) + Environment.NewLine + "DATA;");
                            _header = StepModel.LoadStep21Header(new MemoryStream(header));
                        }
                        break;
                    case Token.Entity:
                        reader.BeginCache();
                        maxLabel = Math.Max(maxLabel, scanner.Label);
                        var eType = _dbInstances.MetaData.ExpressType(scanner.Type);
                        if (eType == null)
                            throw new XbimParserException("Type " + scanner.Type + " is not defined in the specified schema");
                        if (entityStarted)
                            throw new IOException($"The Ifc file is not formatted correctly, Entity #{currentyEntity.Id} is not terminated.");
                        currentyEntity = new GraphNode { Id = scanner.Label, Type = eType.TypeId };
                        entityStarted = true;
                        break;
                    case Token.Identity:
                        currentyEntity.Arcs.Add(scanner.Label);
                        break;
                    case Token.EndEntity:
                        if (!inHeader) //ignore end entities whilst in the header block
                        {
                            currentyEntity.Data = reader.EndCache();
                            UpsertNode(currentyEntity.Id, currentyEntity.Type, currentyEntity.Data,
                                includeArcs ? currentyEntity.Arcs : null);
                            index?.ReplaceSource(currentyEntity.Id, currentyEntity.Arcs);
                            entityStarted = false;
                            numberOfEntities++;
                        }
                        break;
                    case Token.EndIso:
                        readComplete = true;
                        break;
                }

            } while (tok != Token.EOF);

            if (!readComplete)
                throw new IOException("The Ifc file is not terminated correctly, no END-ISO-10303-21; found");

            //clear out any buffered entities

            UpsertSetting(LAST_LABEL_KEY, maxLabel.ToString());
            UpsertSetting(IFC_FILE_SIZE, scanner.Position.ToString());
            IfcFileSize = scanner.Position;
            UpsertSetting(ENTITY_COUNT, IfcFileSize.ToString());
            _dbInstances.LastLabel = maxLabel;
            if (indexAvailable) UpsertSetting(InverseIndexSetting, "1");
            txn.Commit();
            return maxLabel;
        }

        protected virtual ActivationError CreateActivationError(int label, int property, string message)
            => new ActivationError(label, property, message);

        internal void AddError(ActivationError activationError)
        {
            lock (_errors)
            {
                //don't duplicate
                if (_errors.Add(activationError))
                {
                    OnModelError?.Invoke(activationError);
                }
            }
        }

        /// <summary>Clears configured deep-activation depths and restores default activation behavior.</summary>
        public void ClearActivationDepths()
        {
            _activationDepths.Clear();
            _isActivationDepth = false;
        }

        /// <summary>Configures a deep-activation depth for types matching an EXPRESS type or interface.</summary>
        /// <typeparam name="T">The EXPRESS type or interface.</typeparam>
        /// <param name="depth">The number of reference levels to activate; larger existing depths are retained.</param>
        public void AddActivationDepth<T>(int depth) where T : IPersistEntity
        {
            var type = typeof(T);
            IEnumerable<Type> types;
            if (type.GetTypeInfo().IsInterface)
                types = Metadata.TypesImplementing(type).Where(t => !t.Type.GetTypeInfo().IsAbstract).Select(t => t.Type);
            else
            {
                var eType = Metadata.ExpressType(type);
                types = eType.NonAbstractSubTypes.Select(t => t.Type);
                if (!eType.Type.GetTypeInfo().IsAbstract)
                    _ = types.Concat(new[] { eType.Type });
            }

            //merge with eventual previous definitions. Maximal depth takes preference.
            foreach (var t in types)
            {
                if (_activationDepths.ContainsKey(t))
                    _activationDepths[t] = Math.Max(_activationDepths[t], depth);
                else
                    _activationDepths.Add(t, depth);
            }

            if (_activationDepths.Any())
                _isActivationDepth = true;
        }

        /// <summary>Configures deep activation for geometry, units, materials and placements.</summary>
        public void SetOptimalActivationDepthsForGeometry()
        {
            var maxDepth = 12;
            AddActivationDepth<IIfcGeometricRepresentationItem>(maxDepth);
            AddActivationDepth<IIfcUnitAssignment>(maxDepth);
            AddActivationDepth<IIfcMaterialSelect>(maxDepth);
            AddActivationDepth<IIfcObjectPlacement>(maxDepth);

        }

        /// <inheritdoc />
        public override short GetType(int nodeId)
        {
            using var reader = GetEntityReaderHandle();
            return reader.GetType(nodeId);
        }

        protected internal override GraphNode GetNode(int nodeId, bool loadData = true)
        {
            if (loadData)
            {
                using var reader = GetEntityReaderHandle();
                return reader.GetEntityNode(nodeId);

            }
            else
            {
                var typeId = GetType(nodeId);
                return new GraphNode { Id = nodeId, Type = typeId };
            }
        }

        internal override IEnumerable<GraphNode> GetNodesForTypes(ISet<short> typeIds, bool withData = false)
        {
            using var reader = GetEntityReaderHandle();
            return reader.GetNodesForTypes(typeIds, withData);
        }

        internal override IList<GraphNode> GetNodes(IEnumerable<int> nodeIds)
        {
            using var reader = GetEntityReaderHandle();
            return reader.GetNodes(nodeIds);
        }

        /// <summary>Gets the type identifier for each stored node.</summary>
        /// <returns>A dictionary keyed by node identifier.</returns>
        public IDictionary<int, short> GetAllTypes()
        {
            using var reader = GetEntityReaderHandle();
            return reader.GetAllTypes();
        }

        internal void NotifyInversePropertyAccessed(int label, string property)
        {
            inversePropertyEventHandlers.ForEach(handler =>
            {
                try
                {
                    handler(label, property);
                }
                catch (Exception exception)
                {
                    Logger.LogError(exception, "Exception thrown in inverse property access event handler");
                }
            });
        }
    }
}

