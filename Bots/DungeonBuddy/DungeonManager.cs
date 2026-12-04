using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Bots.DungeonBuddy.Attributes;
using Bots.DungeonBuddy.Enums;
using Bots.DungeonBuddy.Helpers;
using Bots.DungeonBuddy.Profiles;
using Styx;
using Styx.Helpers;
using Styx.Loaders;
using Styx.Logic.Pathing;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;
using TreeSharp;

namespace Bots.DungeonBuddy
{
    /// <summary>
    /// Charge et gère les scripts de donjons.
    /// Scripts dynamiques depuis Dungeon Scripts\ + types compilés dans l'assembly.
    /// </summary>
    public static class DungeonManager
    {
        private static readonly Dictionary<uint, Type> _dungeonTypes = new();
        private static readonly Dictionary<uint, Dungeon> _entranceNavScripts = new();
        private static readonly Dictionary<uint, Dictionary<int, MethodInfo>> _encounterHandlers = new();
        private static readonly Dictionary<uint, Dictionary<int, MethodInfo>> _objectHandlers = new();
        
        private static Dungeon? _currentDungeon;
        private static Composite? _currentDungeonBehavior;
        private static Composite? _currentEncounterHandlersBehavior;
        private static Composite? _currentObjectHandlersBehavior;
        private static Composite? _currentPartyGrindObjectHandlersBehavior;
        private static Composite? _currentObjectAvoidanceHandlersBehavior;
        private static readonly HashSet<uint> _objectAvoidanceEntries = new();

        public static Func<WoWGameObject, bool>? IsObjectHandlerSuppressed { get; set; }
        internal static Func<Composite, bool>? IsObjectHandlerCompositeSuppressed { get; set; }

        private static ObjectTrackingDecorator? _activeObjectTracker;

        internal static ulong LastActiveObjectGuid { get; private set; }
        internal static string? LastActiveObjectName { get; private set; }
        internal static string? LastActiveObjectHandlerName { get; private set; }
        internal static Composite? LastActiveObjectComposite { get; private set; }
        internal static bool LastActiveObjectIsContinuousEvent { get; private set; }

        internal static void MarkContinuousObjectEvent()
        {
            ObjectTrackingDecorator? tracker = _activeObjectTracker;
            if (tracker != null)
                tracker.MarkContinuousEventNotified();
            else
                LastActiveObjectIsContinuousEvent = true;
        }

        internal static void ResetLastActiveObject()
        {
            LastActiveObjectGuid = 0UL;
            LastActiveObjectName = null;
            LastActiveObjectHandlerName = null;
            LastActiveObjectComposite = null;
            LastActiveObjectIsContinuousEvent = false;
        }

        private sealed class ObjectTrackingDecorator : Decorator
        {
            private readonly Func<object?, WoWGameObject?> _resolveObject;
            private readonly string _handlerName;
            private bool _continuousEventNotified;

            public ObjectTrackingDecorator(Composite child, Func<object?, WoWGameObject?> resolveObject, string handlerName)
                : base(child)
            {
                _resolveObject = resolveObject;
                _handlerName = handlerName;
            }

            internal void MarkContinuousEventNotified()
            {
                _continuousEventNotified = true;
            }

            private void StartTrackedChild(object context)
            {
                ObjectTrackingDecorator? previousTracker = _activeObjectTracker;
                _activeObjectTracker = this;
                try
                {
                    DecoratedChild.Start(context);
                }
                finally
                {
                    _activeObjectTracker = previousTracker;
                }
            }

            private RunStatus TickTrackedChild(object context)
            {
                ObjectTrackingDecorator? previousTracker = _activeObjectTracker;
                _activeObjectTracker = this;
                try
                {
                    return DecoratedChild.Tick(context);
                }
                finally
                {
                    _activeObjectTracker = previousTracker;
                }
            }

            protected override bool CanRun(object context)
            {
                return IsObjectHandlerCompositeSuppressed?.Invoke(this) != true && base.CanRun(context);
            }

            protected override IEnumerable<RunStatus> Execute(object context)
            {
                if (IsObjectHandlerCompositeSuppressed?.Invoke(this) == true)
                {
                    yield return RunStatus.Failure;
                    yield break;
                }
                if (DecoratedChild == null)
                {
                    yield return RunStatus.Failure;
                    yield break;
                }

                _continuousEventNotified = false;
                StartTrackedChild(context);
                while (true)
                {
                    WoWGameObject? preTarget = _resolveObject(context);
                    ulong preGuid = preTarget != null && preTarget.IsValid ? preTarget.Guid : 0UL;
                    string? preName = preTarget != null && preTarget.IsValid ? preTarget.Name : null;
                    RunStatus status = TickTrackedChild(context);
                    bool notifiedDuringTick = _continuousEventNotified;
                    _continuousEventNotified = false;
                    if (status == RunStatus.Running || status == RunStatus.Success)
                    {
                        LastActiveObjectComposite = this;
                        LastActiveObjectHandlerName = _handlerName;
                        LastActiveObjectIsContinuousEvent = notifiedDuringTick;
                        WoWGameObject? target = _resolveObject(context);
                        if (target != null && target.IsValid)
                        {
                            LastActiveObjectGuid = target.Guid;
                            LastActiveObjectName = target.Name;
                        }
                        else if (preGuid != 0UL)
                        {
                            LastActiveObjectGuid = preGuid;
                            if (!string.IsNullOrEmpty(preName))
                                LastActiveObjectName = preName;
                        }
                    }

                    if (status != RunStatus.Running)
                        break;

                    yield return RunStatus.Running;
                }

                DecoratedChild.Stop(context);
                yield return DecoratedChild.LastStatus == RunStatus.Failure
                    ? RunStatus.Failure
                    : RunStatus.Success;
            }
        }

        /// <summary>
        /// Donjon actif
        /// </summary>
        public static Dungeon? CurrentDungeon
        {
            get => _currentDungeon;
            set
            {
                _currentDungeon = value;
                ResetCachedBehaviors();
            }
        }

        public static Composite CurrentDungeonBehavior =>
            _currentDungeonBehavior ??= BuildDungeonBehavior(includeEncounterHandlers: true, includeObjectHandlers: true);

        public static Composite CurrentEncounterHandlersBehavior =>
            _currentEncounterHandlersBehavior ??= BuildDungeonBehavior(includeEncounterHandlers: true, includeObjectHandlers: false);

        public static Composite CurrentObjectHandlersBehavior =>
            _currentObjectHandlersBehavior ??= BuildDungeonBehavior(includeEncounterHandlers: false, includeObjectHandlers: true);

        internal static Composite CurrentPartyGrindObjectHandlersBehavior
        {
            get
            {
                EnsurePartyGrindObjectBehaviors();
                return _currentPartyGrindObjectHandlersBehavior!;
            }
        }

        internal static Composite CurrentObjectAvoidanceHandlersBehavior
        {
            get
            {
                EnsurePartyGrindObjectBehaviors();
                return _currentObjectAvoidanceHandlersBehavior!;
            }
        }

        private static void EnsurePartyGrindObjectBehaviors()
        {
            if (_currentPartyGrindObjectHandlersBehavior != null)
                return;
            var avoidanceBehaviors = new List<Composite>();
            _currentPartyGrindObjectHandlersBehavior = BuildDungeonBehavior(
                includeEncounterHandlers: false, includeObjectHandlers: true, avoidanceBehaviors: avoidanceBehaviors);
            _currentObjectAvoidanceHandlersBehavior = new PrioritySelector(avoidanceBehaviors.ToArray());
        }

        internal static bool IsObjectAvoidanceEntry(uint entry)
        {
            EnsurePartyGrindObjectBehaviors();
            return _objectAvoidanceEntries.Contains(entry);
        }

        internal static bool IsPureObjectAvoidance(Composite? composite) =>
            IsPureObjectAvoidance(composite, new HashSet<Composite>());

        private static bool IsPureObjectAvoidance(Composite? composite, HashSet<Composite> visited)
        {
            if (composite == null || !visited.Add(composite))
                return false;
            if (composite is RunAwayFromBadBehavior)
                return true;
            if (composite.GetType() != typeof(PrioritySelector) || composite.HasContextChanger)
                return false;
            var group = (GroupComposite)composite;
            return group.Children.Count > 0 && group.Children.All(child => IsPureObjectAvoidance(child, visited));
        }

        private static void StopCachedBehavior(Composite? behavior)
        {
            if (behavior != null && behavior.IsRunning)
            {
                try { behavior.Stop(null); }
                catch (Exception ex) { Logging.WriteException(ex); }
            }
        }

        internal static void StopEncounterHandlersBehaviorIfRunning()
        {
            StopCachedBehavior(_currentEncounterHandlersBehavior);
        }

        internal static void StopObjectAvoidanceHandlersBehaviorIfRunning()
        {
            StopCachedBehavior(_currentObjectAvoidanceHandlersBehavior);
        }

        private static void ResetCachedBehaviors()
        {
            StopCachedBehavior(_currentDungeonBehavior);
            StopCachedBehavior(_currentEncounterHandlersBehavior);
            StopCachedBehavior(_currentObjectHandlersBehavior);
            StopCachedBehavior(_currentPartyGrindObjectHandlersBehavior);
            StopCachedBehavior(_currentObjectAvoidanceHandlersBehavior);
            _currentPartyGrindObjectHandlersBehavior = null;
            _objectAvoidanceEntries.Clear();
            _currentObjectAvoidanceHandlersBehavior = null;
            _currentDungeonBehavior = null;
            _currentEncounterHandlersBehavior = null;
            _currentObjectHandlersBehavior = null;
            ResetLastActiveObject();
        }

        /// <summary>
        /// Port de HB 4.3.4 ns26.Class147.smethod_0(Dungeon).
        /// Construit le comportement de script de donjon en enveloppant les handlers
        /// EncounterHandler et ObjectHandler avec leur contexte approprié.
        /// </summary>
        private static Composite BuildDungeonBehavior(bool includeEncounterHandlers, bool includeObjectHandlers, List<Composite>? avoidanceBehaviors = null)
        {
            if (_currentDungeon == null)
                return new PrioritySelector();

            var methodInfos = _currentDungeon.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .Where(m => m.GetParameters().Length == 0 &&
                            (m.ReturnType == typeof(Composite) || m.ReturnType.IsSubclassOf(typeof(Composite))))
                .Where(m => (includeEncounterHandlers && m.GetCustomAttributes(typeof(EncounterHandlerAttribute), false).Any()) ||
                            (includeObjectHandlers && m.GetCustomAttributes(typeof(ObjectHandlerAttribute), false).Any()));

            var behaviors = new List<Composite>();

            foreach (var method in methodInfos)
            {
                try
                {
                    var composite = method.Invoke(_currentDungeon, null) as Composite;
                    if (composite == null)
                    {
                        Logging.WriteDiagnostic("[DungeonBuddy] Error building dungeon behavior for {0}.{1}: returned null composite", _currentDungeon.Name, method.Name);
                        continue;
                    }

                    var encounterAttrs = includeEncounterHandlers
                        ? method.GetCustomAttributes<EncounterHandlerAttribute>(false).ToList()
                        : new List<EncounterHandlerAttribute>();
                    var objectAttrs = includeObjectHandlers
                        ? method.GetCustomAttributes<ObjectHandlerAttribute>(false).ToList()
                        : new List<ObjectHandlerAttribute>();

                    if (encounterAttrs.Count > 0)
                    {
                        if (encounterAttrs.Any(attr => attr.BossEntry == 0))
                        {
                            behaviors.Add(new PrioritySelector(
                                new ContextChangeHandler(context => ObjectManager.GetObjectsOfType<WoWUnit>(false, false)),
                                composite));
                        }
                        else
                        {
                            behaviors.Add(new PrioritySelector(
                                new ContextChangeHandler(context => (object)FindBestEncounterUnit(encounterAttrs)!),
                                new Decorator(
                                    ctx => ctx != null || ShouldRunCurrentBossHandler(encounterAttrs),
                                    composite)));
                        }
                    }
                    else if (objectAttrs.Count > 0)
                    {
                        if (avoidanceBehaviors != null && IsPureObjectAvoidance(composite))
                        {
                            foreach (var attr in objectAttrs)
                                if (attr.ObjectEntry > 0)
                                    _objectAvoidanceEntries.Add((uint)attr.ObjectEntry);
                            if (objectAttrs[0].ObjectEntry == 0)
                            {
                                var objectRangeSqr = objectAttrs[0].ObjectRangeSqr;
                                avoidanceBehaviors.Add(new PrioritySelector(
                                    new ContextChangeHandler(context => ObjectManager.GetObjectsOfType<WoWGameObject>(false, false)
                                        .Where(o => o.IsValid && o.DistanceSqr <= objectRangeSqr)),
                                    composite));
                            }
                            else
                            {
                                avoidanceBehaviors.Add(new PrioritySelector(
                                    new ContextChangeHandler(context => (object)FindNearestObject(objectAttrs, respectSuppression: false)!),
                                    new Decorator(ctx => ctx != null, composite)));
                            }
                            continue;
                        }
                        if (objectAttrs[0].ObjectEntry == 0)
                        {
                            var objectRangeSqr = objectAttrs[0].ObjectRangeSqr;
                            behaviors.Add(new PrioritySelector(
                                new ContextChangeHandler(context => ObjectManager.GetObjectsOfType<WoWGameObject>(false, false)
                                    .Where(o => o.IsValid && o.DistanceSqr <= objectRangeSqr && !IsObjectSuppressed(o))),
                                new ObjectTrackingDecorator(composite, _ => null, method.Name)));
                        }
                        else
                        {
                            behaviors.Add(new PrioritySelector(
                                new ContextChangeHandler(context => (object)FindNearestObject(objectAttrs)!),
                                new Decorator(ctx => ctx != null,
                                    new ObjectTrackingDecorator(composite, ctx => ctx as WoWGameObject, method.Name))));
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logging.WriteDiagnostic("[DungeonBuddy] Error building dungeon behavior for {0}.{1}: {2}",
                        _currentDungeon.Name, method.Name, ex.Message);
                }
            }

            return new PrioritySelector(behaviors.ToArray());
        }

        private static WoWUnit? FindBestEncounterUnit(List<EncounterHandlerAttribute> encounterAttrs)
        {
            return ObjectManager.GetObjectsOfType<WoWUnit>(false, false)
                .Where(unit => unit.IsValid && unit.IsAlive && encounterAttrs.Any(attr => IsEncounterMatch(unit, attr)))
                .OrderBy(unit => unit.DistanceSqr)
                .FirstOrDefault();
        }

        private static bool IsEncounterMatch(WoWUnit unit, EncounterHandlerAttribute attr)
        {
            if ((long)attr.BossEntry != (long)unit.Entry)
                return false;

            if (attr.Mode == CallBehaviorMode.Combat && !unit.Combat)
                return false;

            if (attr.Mode == CallBehaviorMode.CurrentBoss)
            {
                var currentBoss = BossManager.CurrentBoss;
                if (currentBoss == null || currentBoss.Entry != (uint)attr.BossEntry)
                    return false;
            }

            return unit.DistanceSqr <= attr.BossRangeSqr;
        }

        private static bool ShouldRunCurrentBossHandler(List<EncounterHandlerAttribute> encounterAttrs)
        {
            var currentBoss = BossManager.CurrentBoss;
            if (currentBoss == null)
                return false;

            return encounterAttrs.Any(attr => attr.Mode == CallBehaviorMode.CurrentBoss && currentBoss.Entry == (uint)attr.BossEntry);
        }

        private static bool IsObjectSuppressed(WoWGameObject obj)
        {
            return IsObjectHandlerSuppressed?.Invoke(obj) == true;
        }

        private static WoWGameObject? FindNearestObject(List<ObjectHandlerAttribute> objectAttrs, bool respectSuppression = true)
        {
            return ObjectManager.GetObjectsOfType<WoWGameObject>(false, false)
                .Where(obj => obj.IsValid && (!respectSuppression || !IsObjectSuppressed(obj)) &&
                              objectAttrs.Any(attr => obj.Entry == attr.ObjectEntry && obj.DistanceSqr <= attr.ObjectRangeSqr))
                .OrderBy(obj => obj.DistanceSqr)
                .FirstOrDefault();
        }

        /// <summary>
        /// Charge les scripts de donjon depuis Dungeon Scripts\ (compilation dynamique, pattern HB 4.3.4),
        /// plus les scripts compilés dans l'assembly.
        /// </summary>
        internal static IReadOnlyDictionary<uint, Type> RegisteredDungeonTypes => _dungeonTypes;

        internal static void ClearRegisteredScriptsForTests()
        {
            Clear();
            ClearEntranceNavScripts();
            _dungeonTypes.Clear();
            _encounterHandlers.Clear();
            _objectHandlers.Clear();
        }

        public static void LoadDungeonScripts()
        {
            ClearEntranceNavScripts();
            _dungeonTypes.Clear();
            _encounterHandlers.Clear();
            _objectHandlers.Clear();

            string scriptDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Dungeon Scripts");
            LoadDungeonScriptsFromRoot(scriptDir, includeBuiltInTypes: true);
        }

        internal static bool IsSurfaceDiveActive =>
            _currentDungeon?.IsSurfaceDiveActive == true || _entranceNavScripts.Values.Any(script => script.IsSurfaceDiveActive);

        internal static void ReleaseEntranceMovement()
        {
            _currentDungeon?.ReleaseEntranceMovement();
            foreach (var script in _entranceNavScripts.Values)
                script.ReleaseEntranceMovement();
        }

        private static void ClearEntranceNavScripts()
        {
            foreach (var script in _entranceNavScripts.Values)
                DisposeEntranceNavScript(script);
            _entranceNavScripts.Clear();
        }

        private static void DisposeEntranceNavScript(Dungeon script)
        {
            try { script.ReleaseEntranceMovement(); } catch { }
            try { script.Dispose(); } catch { }
        }

        internal static int LoadDungeonScriptsFromRoot(string scriptDir, bool includeBuiltInTypes = false)
        {
            int errors = 0;

            if (Directory.Exists(scriptDir))
            {
                Logging.Write("[DungeonBuddy] Compiling dungeon scripts...");

                var scriptPaths = new List<string>();
                scriptPaths.AddRange(Directory.GetFiles(scriptDir, "*.cs", SearchOption.TopDirectoryOnly)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
                scriptPaths.AddRange(Directory.GetDirectories(scriptDir, "*", SearchOption.TopDirectoryOnly)
                    .Where(d => !Path.GetFileName(d).StartsWith(".", StringComparison.Ordinal))
                    .OrderBy(d => d, StringComparer.OrdinalIgnoreCase));

                foreach (string path in scriptPaths)
                {
                    if (TryCompileAndRegisterScriptPath(path, out var batchErrors, out var batchException))
                        continue;

                    if (Directory.Exists(path))
                    {
                        var childFiles = Directory.GetFiles(path, "*.cs", SearchOption.AllDirectories)
                            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        if (childFiles.Count > 1)
                        {
                            Logging.WriteDiagnostic("[DungeonBuddy] Batch compilation failed for {0}; compiling {1} scripts individually.", path, childFiles.Count);
                            foreach (string file in childFiles)
                            {
                                if (!TryCompileAndRegisterScriptPath(file, out var fileErrors, out var fileException))
                                {
                                    errors++;
                                    LogScriptCompileFailure(file, fileErrors, fileException);
                                }
                            }
                            continue;
                        }
                    }

                    errors++;
                    LogScriptCompileFailure(path, batchErrors, batchException);
                }

                if (errors > 0)
                    Logging.Write("[DungeonBuddy] Compiling failed for {0} dungeon scripts. Check log for details.", errors);
            }

            if (includeBuiltInTypes)
                LoadDungeonTypes();

            if (_dungeonTypes.Count == 0)
                Logging.Write("[DungeonBuddy] No dungeon scripts found.");
            else
                Logging.Write("[DungeonBuddy] Loaded {0} dungeon scripts.", _dungeonTypes.Count);

            return errors;
        }

        private static bool TryCompileAndRegisterScriptPath(
            string path,
            out List<CompilerError> compileErrors,
            out Exception? loadException)
        {
            compileErrors = new List<CompilerError>();
            loadException = null;

            try
            {
                var loader = new DynamicLoader<Dungeon>(path, true);
                if (loader.CompilerResults != null)
                {
                    foreach (CompilerError err in loader.CompilerResults.Errors)
                    {
                        if (!err.IsWarning)
                            compileErrors.Add(err);
                    }
                }

                if (compileErrors.Count > 0)
                    return false;

                foreach (var dungeon in loader)
                    RegisterInstance(dungeon);
                return true;
            }
            catch (Exception ex)
            {
                loadException = ex;
                return false;
            }
        }

        private static void LogScriptCompileFailure(
            string path,
            IReadOnlyList<CompilerError> compileErrors,
            Exception? loadException)
        {
            if (compileErrors.Count > 0)
            {
                Logging.Write("[DungeonBuddy] Could not compile dungeon script from {0}", path);
                foreach (var err in compileErrors)
                    Logging.Write($"File: {err.FileName} Line: {err.Line} Error: {err.ErrorText}");
            }
            else if (loadException != null)
            {
                Logging.WriteDiagnostic("[DungeonBuddy] Error loading {0}: {1}", path, loadException.Message);
            }
        }

        /// <summary>
        /// Registers a dungeon instance: stores its Type and indexes its handlers.
        /// The instance is disposed after registration.
        /// </summary>
        private static void RegisterInstance(Dungeon dungeon)
        {
            var dungeonId = dungeon.DungeonId;
            if (!_dungeonTypes.ContainsKey(dungeonId))
            {
                _dungeonTypes[dungeonId] = dungeon.GetType();
                IndexHandlers(dungeon.GetType(), dungeonId);
            }
            dungeon.Dispose();
        }

        /// <summary>
        /// Scanne l'assembly compilée pour les types héritant de Dungeon.
        /// </summary>
        private static void LoadDungeonTypes()
        {
            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                var dungeonTypes = assembly.GetTypes()
                    .Where(t => t.IsSubclassOf(typeof(Dungeon)) && !t.IsAbstract);

                foreach (var type in dungeonTypes)
                {
                    try
                    {
if (Activator.CreateInstance(type) is not Dungeon instance)
                    continue;

                        var dungeonId = instance.DungeonId;
                        instance.Dispose();

                        if (!_dungeonTypes.ContainsKey(dungeonId))
                        {
                            _dungeonTypes[dungeonId] = type;
                            IndexHandlers(type, dungeonId);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logging.WriteDiagnostic($"[DungeonBuddy] Error loading {type.Name}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Logging.WriteDiagnostic($"[DungeonBuddy] Error scanning dungeon types: {ex.Message}");
            }
        }

        private static void IndexHandlers(Type dungeonType, uint dungeonId)
        {
            _encounterHandlers[dungeonId] = new Dictionary<int, MethodInfo>();
            _objectHandlers[dungeonId] = new Dictionary<int, MethodInfo>();

            foreach (var method in dungeonType.GetMethods())
            {
                // Index encounter handlers
                var encounterAttrs = method.GetCustomAttributes<EncounterHandlerAttribute>();
                foreach (var attr in encounterAttrs)
                {
                    _encounterHandlers[dungeonId][attr.BossEntry] = method;
                }

                // Index object handlers
                var objectAttrs = method.GetCustomAttributes<ObjectHandlerAttribute>();
                foreach (var attr in objectAttrs)
                {
                    _objectHandlers[dungeonId][attr.ObjectEntry] = method;
                }
            }
        }

        /// <summary>
        /// Active le script de donjon approprié.
        /// HB 4.3.4: utilise LfgManager.CurrentLfgDungeonId quand on est en groupe LFG,
        /// sinon GetLfgDungeonIdFromMapId pour faire la correspondance MapId → LFG DungeonId.
        /// </summary>
        public static void SetDungeon(uint mapId)
        {
            uint dungeonId;
            if (LfgManager.CurrentLfgDungeonId > 0)
            {
                dungeonId = LfgManager.CurrentLfgDungeonId;
            }
            else
            {
                try
                {
                    dungeonId = ProfileManager.GetLfgDungeonIdFromMapId(mapId);
                }
                catch (InstanceNotFoundException ex)
                {
                    // Race condition: OnMapChanged fires before LfgManager.CurrentLfgDungeonId
                    // is updated (e.g. SM mapId 189 shared across all 4 wings, or solo entry).
                    // Log a warning and bail — the next pulse will retry with the correct dungeonId.
                    Logging.Write("[DungeonBuddy] Warning: {0}", ex.Message);
                    return;
                }
            }

            SetDungeonById(dungeonId);
        }

        /// <summary>
        /// Active un script de donjon à partir de son ID.
        /// Ce flux est le même que HB 4.3.4 method_43.
        /// </summary>
        public static void SetDungeonById(uint dungeonId)
        {
            if (_currentDungeon?.DungeonId == dungeonId)
            {
                return;
            }

            _currentDungeon?.Detach();
            _currentDungeon?.Dispose();
            _currentDungeon = null;
            ResetCachedBehaviors();

            if (_entranceNavScripts.Remove(dungeonId, out var cachedScript))
                DisposeEntranceNavScript(cachedScript);

            if (_dungeonTypes.TryGetValue(dungeonId, out var dungeonType))
            {
                if (Activator.CreateInstance(dungeonType) is not Dungeon dungeon)
                {
                    Logging.Write("[DungeonBuddy] Failed to instantiate dungeon script type {0}", dungeonType.Name);
                    return;
                }

                _currentDungeon = dungeon;
                _currentDungeon.Attach();
                if (ProfileManager.CurrentProfile == null || ProfileManager.CurrentProfile.DungeonId != dungeonId)
                {
                    ProfileManager.LoadProfileForDungeon(dungeonId);
                }
                BossManager.Initialize(_currentDungeon);
                Logging.Write("Entered dungeon: {0}", _currentDungeon.Name);
            }
            else
            {
                Logging.Write($"[DungeonBuddy] No script found for dungeon {dungeonId}");
            }
        }

        /// <summary>
        /// Obtient le behavior pour un boss spécifique
        /// </summary>
        public static Composite? GetEncounterBehavior(int bossEntryId)
        {
            if (_currentDungeon == null)
                return null;

            var dungeonId = _currentDungeon.DungeonId;
            
            if (_encounterHandlers.TryGetValue(dungeonId, out var handlers) &&
                handlers.TryGetValue(bossEntryId, out var method))
            {
                return method.Invoke(_currentDungeon, null) as Composite;
            }

            return null;
        }

        /// <summary>
        /// Obtient le behavior pour un objet spécifique
        /// </summary>
        public static Composite? GetObjectBehavior(int objectEntryId)
        {
            if (_currentDungeon == null)
                return null;

            var dungeonId = _currentDungeon.DungeonId;
            
            if (_objectHandlers.TryGetValue(dungeonId, out var handlers) &&
                handlers.TryGetValue(objectEntryId, out var method))
            {
                return method.Invoke(_currentDungeon, null) as Composite;
            }

            return null;
        }

        public static bool HasObjectHandlerForEntry(uint objectEntry)
        {
            var dungeon = _currentDungeon;
            if (dungeon == null)
                return false;

            return _objectHandlers.TryGetValue(dungeon.DungeonId, out var handlers) &&
                   handlers.ContainsKey((int)objectEntry);
        }

        public static IReadOnlyList<uint> GetObjectHandlerEntries()
        {
            var dungeon = _currentDungeon;
            if (dungeon == null || !_objectHandlers.TryGetValue(dungeon.DungeonId, out var handlers) || handlers.Count == 0)
                return Array.Empty<uint>();

            var entries = new List<uint>(handlers.Count);
            foreach (var entry in handlers.Keys)
                entries.Add((uint)entry);
            return entries;
        }

        public static void Clear()
        {
            _currentDungeon?.Detach();
            _currentDungeon?.Dispose();
            LfgManager.DungeonCompletedReason = CompleteReason.None;
            _currentDungeon = null;
            ResetCachedBehaviors();
            ClearEntranceNavScripts();
            ProfileManager.UnloadProfile();
        }

        internal static Dungeon? GetDungeonScriptForEntrance(uint dungeonId)
        {
            if (_currentDungeon != null && _currentDungeon.DungeonId == dungeonId)
                return _currentDungeon;

            if (dungeonId == 0)
                return null;

            if (_entranceNavScripts.TryGetValue(dungeonId, out var cached))
                return cached;

            if (!_dungeonTypes.TryGetValue(dungeonId, out var dungeonType))
                return null;

            try
            {
                if (Activator.CreateInstance(dungeonType) is not Dungeon dungeon)
                    return null;

                _entranceNavScripts[dungeonId] = dungeon;
                return dungeon;
            }
            catch
            {
                return null;
            }
        }

        internal static MoveResult MoveToDungeonEntrance(uint dungeonId, WoWPoint destination, string? reason = null)
        {
            var script = GetDungeonScriptForEntrance(dungeonId);
            if (script != null && script.HandlesEntranceApproach(destination))
                return script.MoveTo(destination);

            if (script != null)
            {
                MoveResult customResult = script.MoveTo(destination);
                if (customResult != MoveResult.Failed)
                    return customResult;
            }

            return string.IsNullOrEmpty(reason)
                ? Navigator.MoveTo(destination)
                : Navigator.MoveTo(destination, reason);
        }

        internal static WoWPoint ResolveEntranceApproachWaypoint(uint dungeonId, WoWPoint currentLocation, WoWPoint destination)
        {
            var script = GetDungeonScriptForEntrance(dungeonId);
            return script != null ? script.GetEntranceApproachWaypoint(currentLocation, destination) : destination;
        }

        /// <summary>
        /// Retourne la position d'entrée d'un donjon depuis son script, SANS activer ce script.
        /// Utilisé par SoloFarm pour naviguer vers l'entrée avant d'entrer dans l'instance.
        /// Évite d'appeler SetDungeonById (qui déclenche Attach/BossManager/Profile) hors instance.
        /// </summary>
        public static WoWPoint GetEntranceForDungeon(uint dungeonId)
        {
            if (!_dungeonTypes.TryGetValue(dungeonId, out var dungeonType))
                return WoWPoint.Zero;

            try
            {
                if (Activator.CreateInstance(dungeonType) is not Dungeon dungeon)
                    return WoWPoint.Zero;

                var entrance = dungeon.Entrance;
                dungeon.Dispose();
                return entrance;
            }
            catch
            {
                return WoWPoint.Zero;
            }
        }

        /// <summary>
        /// Reload dungeon scripts at runtime (HB 4.3.4: DungeonManager.ReloadDungeons()).
        /// </summary>
        public static void ReloadDungeons()
        {
            Logging.Write("[DungeonBuddy] Reloading dungeon scripts...");
            _currentDungeon?.Detach();
            _currentDungeon = null;
            ResetCachedBehaviors();
            ClearEntranceNavScripts();
            LoadDungeonScripts();
        }
    }
}