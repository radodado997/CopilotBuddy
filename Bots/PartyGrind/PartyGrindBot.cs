using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Windows;
using Bots.Grind;
using CopilotBuddy.Bots.PartyGrind.Forms;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.CommonBot;
using Styx.Helpers;
using Styx.Logic;
using Styx.Logic.BehaviorTree;
using Styx.Logic.Combat;
using Styx.Logic.Common;
using Styx.Logic.Inventory;
using Styx.Logic.Inventory.Frames.LootFrame;
using Styx.Logic.Pathing;
using Styx.Logic.POI;
using Styx.Logic.Profiles;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;
using TreeSharp;

using Action = TreeSharp.Action;

namespace CopilotBuddy.Bots.PartyGrind
{
    /// <summary>
    /// Coordinated 3–5 client party grinding BotBase ("Party Grind").
    /// Synchronizes profiles, level-gating, phases, formation, tank/heal/DPS bridges,
    /// Mage/Warlock provisioning, TownRuns, and corpse recovery over TCP loopback NDJSON IPC.
    /// </summary>
    public sealed class PartyGrindBot : BotBase
    {
        private readonly SquadCoordinatorService _coordinator = new SquadCoordinatorService();
        private readonly SquadProvisioningService _provisioning = new SquadProvisioningService();
        private readonly SquadTownRunService _townRun = new SquadTownRunService();
        private readonly SquadDungeonService _dungeon = new SquadDungeonService();
        private readonly SquadPartySyncService _partySync;

        private SquadIpcServer? _ipcServer;
        private SquadIpcClient? _ipcClient;
        private Composite? _root;

        private long _lastIpcSendUtcMs;
        private long _lastIdleSnapshotUtcMs;
        private readonly DiagnosticThrottle _dungeonTickDiagnostic = new(5000L);
        private readonly DiagnosticThrottle _gatherDiagnostic = new(10000L);
        private readonly DiagnosticThrottle _dungeonFollowBlockDiagnostic = new(5000L);
        private static readonly DiagnosticThrottle RestDiagnostic = new(5000L);
        private static readonly DiagnosticThrottle RestGateDiagnostic = new(5000L);
        private static readonly DiagnosticThrottle RestNpcDiagnostic = new(10000L);
        private string _diagnosticBranch = "not-reached";
        private RunStatus? _diagnosticTickResult;
        private long _lastTownRallySearchUtcMs;
        private uint _cachedTownRallyMapId;
        private WoWPoint _cachedTownRallyPoint;
        private bool _cachedTownRallyIsOutside;
        private string _cachedProfilePath = string.Empty;
        private string _cachedProfileHash = string.Empty;
        private string _lastAttemptedLeaderProfilePath = string.Empty;
        private string _missingLeaderProfileHash = string.Empty;
        private long _nextLeaderProfileLookupUtcMs;
        private int _lastAppliedEffectiveLevel;
        private ulong _currentFocusGuid;
        private uint _currentFocusEntry;
        private bool _currentFocusWasEngaged;
        private ulong _currentSecondaryGuid;
        private WoWPoint _failedBacktrackPrefixPoint;
        private long _failedBacktrackPrefixUntilMs;
        private WoWPoint _failedBacktrackFallbackDest;
        private long _failedBacktrackFallbackUntilMs;
        private long _focusChangedUtcMs;
        private long _pullStartedUtcMs;
        private ulong _pullCommittedGuid;
        private long _pullCommittedUntilMs;
        private bool _pullCommittedIsBacktrack;
        private WoWPoint _latchedBacklinePos;
        private WoWPoint _latchedBacklineTankPos;
        private ulong _latchedBacklineTargetGuid;
        private long _latchedBacklineUntilMs;
        private bool _latchedBacklineHasLos;
        private long _backlineComputeBlockedUntilMs;
        private static long _lastBacklineSnapDiagMs;
        private long _reachedBacklineAtMs;
        private bool _wasMovingToBackline;
        private bool _wasRetreatingFromCloseTarget;
        private bool _wasClosingRangeToTank;
        private bool _wasRejoiningTank;
        private long _lastPeelArrivedUtcMs;
        private long _lastPeelMoveUtcMs;
        private bool _needsEntranceRegroup;
        private string _entranceRegroupReason = string.Empty;
        private WoWPoint _entranceRegroupProgressPos;
        private long _entranceRegroupProgressUtcMs;
        private long _lastWalkInRegroupAlertUtcMs;
        private const long EntranceRegroupStuckTimeoutMs = 20000L;

        private void ResetEntranceRegroupTracking()
        {
            _needsEntranceRegroup = false;
            _entranceRegroupReason = string.Empty;
            _entranceRegroupProgressPos = WoWPoint.Zero;
            _entranceRegroupProgressUtcMs = 0L;
        }

        private void ReportEntranceRegroupProgressOrRequest(
            WoWPoint currentPos,
            SquadLeaderState? leader,
            SquadSettings settings,
            string reason,
            long nowUtcMs)
        {
            if (_entranceRegroupProgressUtcMs == 0L || currentPos.Distance(_entranceRegroupProgressPos) > 5f)
            {
                _entranceRegroupProgressPos = currentPos;
                _entranceRegroupProgressUtcMs = nowUtcMs;
                _needsEntranceRegroup = false;
                _entranceRegroupReason = string.Empty;
                return;
            }

            if (nowUtcMs - _entranceRegroupProgressUtcMs < EntranceRegroupStuckTimeoutMs)
                return;

            SquadDungeonEntryMode entryMode = leader?.DungeonEntryMode ?? settings.DungeonEntryMode;
            if (entryMode == SquadDungeonEntryMode.WalkInPortalFarm)
            {
                if (nowUtcMs - _lastWalkInRegroupAlertUtcMs >= 15000L)
                {
                    _lastWalkInRegroupAlertUtcMs = nowUtcMs;
                    Logging.Write("[PartyGrind Regroup] unavailable (WalkInPortalFarm) reason={0}", reason);
                }
                return;
            }

            if (!_needsEntranceRegroup)
                Logging.Write("[PartyGrind Regroup] Requesting squad regroup at entrance reason={0}", reason);
            _needsEntranceRegroup = true;
            _entranceRegroupReason = reason;
        }

        private const float BacklineEnterDistance = 8.0f;
        private const float BacklineExitDistance = 3.0f;
        private const long BacklineLatchMs = 8000L;
        private const long BacklineReachDebounceMs = 500L;
        private const float BacklineLatchTankDrift = 10.0f;
        private const float BacklineCombatRangeRanged = 34.0f;
        private const float BacklineCombatRangeHealer = 35.0f;
        private const long PullCommitTimeoutMs = 10000L;
        private const float PullGatherDistanceHysteresis = SquadCoordinatorService.PullGatherDistanceHysteresis;
        private const long PullGatherMinimumHoldMs = 3000L;
        private long _pullGatherReadySinceUtcMs;
        private const float PullCommitMaxTargetDistance = 60.0f;
        private const float VioletHoldPullCommitMaxTargetDistance = 100.0f;
        private const float PullCandidateMaxDistance = 55.0f;
        private const float VioletHoldPullCandidateMaxDistance = 95.0f;
        private const long CombatFocusStickyMs = 2500L;
        internal const float DungeonTrashScanRadius = 35f;
        internal const long DungeonAdvanceBlockMaxMs = 8000L;
        internal const long DungeonCorridorInactivityResetMs = 5000L;
        private const long DungeonForcedStepMaxMs = 8000L;
        private const long DungeonForcedStepFallingMaxMs = 20000L;
        internal const float DeepVerticalDropMaxDelta = 450f;
        private const long DungeonAdvancePathRefreshMs = 500L;
        private const float RestThreatRadius = 15f;
        private const float RestMeleeThreatRadius = 10f;
        private const uint UtgardeKeepMapId = 574;
        private const uint DarkRangerMarrahEntry = 24137;
        private const long WorldTransitionGraceMs = 3000L;
        private const float DungeonForcedStepArrivalDistance = 2f;
        private const long GhostPortalStallWindowMs = 10000L;
        private const long GhostPortalTrustedDistantMaxStallMs = 30000L;
        private const float GhostPortalProgressMinYards = 2.0f;
        private const int GhostPortalMaxFailedMoves = 3;
        private const long IdleSnapshotIntervalMs = 5000L;
        internal const float CompletionChestRadius = 60f;
        private const long CompletionLootScanIntervalMs = 5000L;
        private long _lastCompletionLootScanUtcMs;
        private const int TerminalStateDeliveryTimeoutMs = 1000;
        private bool _wasInCombat;
        private bool _townTasksCompleteLocal;
        private bool _townRunRequestPending;
        private long _townRunRequestAcknowledgedUtcMs;
        private string _townRunRequestReason = string.Empty;
        private long _townRunRequestUtcMs;
        private long _deathStartedUtcMs;
        private bool? _diedInsideDungeon;
        private WoWPoint _lastGhostPosition = WoWPoint.Empty;
        private float _ghostBestEntranceDistance = float.MaxValue;
        private long _lastGhostProgressUtcMs;
        private long _nextGhostPortalAttemptUtcMs;
        private long _nextGhostApproachLogUtcMs;
        private long _nextGhostNoEntranceLogUtcMs;
        private long _nextGhostEntranceResolveUtcMs;
        private WoWPoint _ghostEntrance;
        private uint _ghostEntranceDungeonId;
        private string _ghostEntranceSource = string.Empty;
        private WoWPoint _ghostApproachStageTarget = WoWPoint.Empty;
        private uint _deathDungeonId;
        private WoWPoint _deathDungeonEntrance;
        private int _ghostPortalAttempts;
        private int _ghostPortalInteractAttempts;
        private int _ghostPortalSweepAttempts;
        private int _ghostApproachAttempts;
        private WoWPoint _ghostPortalApproach = WoWPoint.Empty;
        private WoWPoint _ghostPortalInitialApproach = WoWPoint.Empty;
        private WoWPoint _ghostPortalStepTarget = WoWPoint.Empty;
        private long _ghostPortalStepActiveUntilUtcMs;
        private const int GhostPortalMaxAttemptsPerSource = 8;
        private const int GhostPortalMaxInteractAttemptsPerSource = 3;
        private const long GhostPortalStepCommitMs = 3500L;
        private int _ghostPathFailures;
        private int _ghostBestRouteGeneration;
        private float _ghostBestRouteDistance = float.MaxValue;
        private readonly Dictionary<string, long> _rejectedGhostEntranceUntilUtcMs = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(WoWPoint Point, long UntilUtcMs)> _rejectedGhostEntrancePoints = new();
        private bool IsGhostSourceRejected(string source, WoWPoint candidate, long nowUtcMs)
        {
            if (_rejectedGhostEntranceUntilUtcMs.TryGetValue(source, out long until) && nowUtcMs < until)
                return true;
            return _rejectedGhostEntrancePoints.Any(p => nowUtcMs < p.UntilUtcMs && candidate.Distance2D(p.Point) <= 2f);
        }
        private ulong _lastObservedDungeonTankTargetGuid;
        private bool _lastGauntletPushThroughActive;
        private WoWPoint _lastGauntletAdvanceDestination = WoWPoint.Zero;
        private long _lastFocusRetainDiagnosticUtcMs;
        private bool _dungeonScriptTicked;
        private bool _dungeonObjectScriptTicked;
        private bool _dungeonObjectAvoidanceTicked;
        private int _lootResetGeneration;
        private bool _localWasNeedingRest;
        private long _dungeonAdvanceBlockedSinceUtcMs;
        private uint _dungeonAdvanceBlockedMapId;
        private WoWPoint _dungeonAdvanceBlockedObjective = WoWPoint.Zero;
        private long _dungeonAdvanceLastHoldEvalUtcMs;
        private long _dungeonAdvanceSafeMoveBlockedSinceUtcMs;
        private long _dungeonAdvanceSafeMoveLastEvalUtcMs;
        private WoWPoint _dungeonAdvanceSafeMoveBlockedObjective = WoWPoint.Zero;
        private WoWPoint _dungeonAdvanceForcedSafetyBlockedStep = WoWPoint.Zero;
        private long _dungeonAdvanceForcedSafetyBlockedSinceUtcMs;
        private WoWPoint _dungeonForcedStep = WoWPoint.Zero;
        private WoWPoint _dungeonForcedStepObjective = WoWPoint.Zero;
        private ulong _dungeonForcedStepLeaderGuid;
        private long _dungeonForcedStepIssuedUtcMs;
        private float _dungeonForcedStepBestDist = float.MaxValue;
        private float _dungeonForcedObjectiveBestDist = float.MaxValue;
        private long _dungeonForcedStepLastProgressUtcMs;
        private bool _dungeonForcedStepBypassTrashGrace;
        private bool _dungeonForcedStepBypassIdleHostileVeto;
        private bool _dungeonForcedStepWasHeldForTrash;
        private float _dungeonForcedStepMovePrecision;
        private WoWPoint _dungeonStepFailureObjective = WoWPoint.Zero;
        private int _dungeonStepConsecutiveFailures;
        private long _lastDungeonStepFailureUtcMs;
        private WoWPoint _doorDetourFailureObjective = WoWPoint.Zero;
        private uint _doorDetourMapId;
        private SquadDungeonService.ClosedDoorObstacleCandidate? _doorDetourDoor;
        private int _doorDetourConsecutiveFailures;
        private long _lastDoorDetourFailureUtcMs;
        private const long DoorProbeCooldownMs = 500L;
        private bool _lastDoorProbeAttempted;
        private uint _lastDoorProbeMapId;
        private WoWPoint _lastDoorProbeOrigin = WoWPoint.Zero;
        private long _lastDoorProbeUtcMs;
        private WoWPoint _lastDoorProbeObjective = WoWPoint.Zero;
        private WoWPoint _lastDoorProbeStep = WoWPoint.Zero;
        private SquadDungeonService.ClosedDoorObstacleCandidate? _lastDoorProbeResult;
        private bool _lastDoorProbeDetourAvailable;
        private long _lastDungeonAdvancePathUtcMs;
        private WoWPoint _cachedDungeonAdvanceObjective = WoWPoint.Zero;
        private WoWPoint[] _cachedDungeonAdvancePath = Array.Empty<WoWPoint>();
        private uint _recentAdvanceOriginsMapId;
        private readonly List<WoWPoint> _recentAdvanceOrigins = new();
        private uint _lastUnreachableBlacklistMapId;
        private long _lastUnreachableBlacklistUtcMs;
        private long _lastUnreachableRecoveryUtcMs;
        private long _unreachableRecoveryLastProgressUtcMs;
        private float _unreachableRecoveryBestDist = float.MaxValue;
        private WoWPoint _unreachableRecoveryDestination = WoWPoint.Zero;
        private WoWPoint _activeDropJumpTarget = WoWPoint.Zero;
        private WoWPoint _activeDropJumpOrigin = WoWPoint.Zero;
        private long _activeDropJumpStartedUtcMs;
        private long _activeDropJumpLaunchedUtcMs;
        private bool _activeDropJumpLaunched;
        private bool _activeDropJumpReleaseAscend;
        private WoWPoint _lastFailedDropJumpStep = WoWPoint.Zero;
        private long _lastDropJumpAttemptUtcMs;
        private WoWPoint _lastDropJumpSkipLogTarget = WoWPoint.Zero;
        private string _lastDropJumpSkipLogReason = string.Empty;
        private long _lastDropJumpSkipLogUtcMs;
        private uint _lastFailedAdvanceMapId;
        private long _lastFailedAdvanceUtcMs;
        private WoWPoint _lastFailedAdvanceLocation = WoWPoint.Zero;
        private uint _lastIssuedDungeonStepMapId;
        private WoWPoint _lastIssuedDungeonStep = WoWPoint.Zero;
        private WoWPoint _lastIssuedDungeonStepObjective = WoWPoint.Zero;
        private long _lastIssuedDungeonStepUtcMs;
        private WoWPoint _activeDownhillRecoveryTarget = WoWPoint.Zero;
        private long _activeDownhillRecoveryStartedUtcMs;
        private long _activeDownhillRecoveryLastProgressUtcMs;
        private float _activeDownhillRecoveryBestDist = float.MaxValue;
        private long _lastDownhillRecoveryAttemptUtcMs;
        private string _lastMidDropRejectLogReason = string.Empty;
        private long _lastMidDropRejectLogUtcMs;
        private string _lastDownhillRejectLogReason = string.Empty;
        private long _lastDownhillRejectLogUtcMs;
        private string _lastFollowerDownhillRejectLogReason = string.Empty;
        private long _lastFollowerDownhillRejectLogUtcMs;
        private long _lastPreserveDropStepLogUtcMs;
        private float? _previousCtmTurnSpeed;
        private bool _hasSavedCtmTurnSpeed;
        private static readonly DiagnosticThrottle DeadBossLootDiagnostic = new(10000L);
        private ulong _failedDungeonMeleeTargetGuid;
        private ulong _dungeonFollowHoldBlockerGuid;
        private WoWPoint _dungeonFollowHoldDestination = WoWPoint.Zero;
        private long _dungeonFollowHoldSinceUtcMs;
        private long _dungeonFollowHoldLastEvalUtcMs;
        internal const long DungeonFollowHoldEscalationMs = 10000L;
        internal const long DungeonFollowHoldInactivityResetMs = 4000L;
        internal const float DungeonFollowHoldObjectiveDriftYards = 12f;
        internal const long ClearedCorridorBreadcrumbMaxAgeMs = 60000L;
        internal const float ClearedCorridorBreadcrumbMaxOffsetYards = 5f;
        private long _failedDungeonMeleeUntilUtcMs;
        private WoWPoint _failedDungeonMeleeDest = WoWPoint.Zero;
        private bool _failedDungeonMeleeDirect;
        private long _packPullHoldSinceUtcMs;
        private bool _hasObservedMapId;
        private uint _lastObservedMapId;
        private long _lastMapChangeUtcMs;
        private bool _lootFilterAttached;
        private bool _levelCapStopRequested;
        private SquadLeaderStateDelivery? _terminalStateDelivery;
        private long _terminalStateDeliveryDeadlineMs;
        private SquadTravelProgress _travelProgress = new();
        private static Composite? _activeCombatRoutine, _activeCombatBuffRoutine, _activePreCombatBuffRoutine, _activeRestRoutine;
        private static bool _combatTicked, _combatBuffTicked, _preCombatBuffTicked, _restTicked, _healTicked;
        private bool _dropJumpTicked;

        private sealed class RoutineAwareRoot : PrioritySelector
        {
            private readonly PartyGrindBot _bot;

            public RoutineAwareRoot(PartyGrindBot bot, params Composite[] children) : base(children)
            {
                _bot = bot;
            }
            public override RunStatus Tick(object context)
            {
                if (IsRunning) { base.Stop(context); base.Start(context); }
                _combatTicked = _combatBuffTicked = _preCombatBuffTicked = _restTicked = _healTicked = false;
                _bot._dungeonScriptTicked = false;
                _bot._dungeonObjectScriptTicked = false;
                _bot._dungeonObjectAvoidanceTicked = false;
                _bot._dropJumpTicked = false;
                _bot._diagnosticBranch = "unattributed";
                _bot._diagnosticTickResult = null;
                try
                {
                    if (!IsTransientWorldTransition(StyxWoW.IsInWorld, _bot._lastMapChangeUtcMs,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), AreLocalDescriptorsStable()) &&
                        !IsSpiritOfRedemption(StyxWoW.Me))
                    {
                        if (StyxWoW.Me is { Combat: false })
                            SquadHealBridge.ResetCombatManaPotionState();
                        SquadPetGuard.Pulse();
                    }
                    RunStatus result = base.Tick(context);
                    _bot._diagnosticTickResult = result;
                    return result;
                }
                finally
                {
                    if (!_combatTicked) StopRoutine(ref _activeCombatRoutine);
                    if (!_combatBuffTicked) StopRoutine(ref _activeCombatBuffRoutine);
                    if (!_preCombatBuffTicked) StopRoutine(ref _activePreCombatBuffRoutine);
                    // Healing has its own ownership flag: a healer tick that is actively
                    // handling a target must not be mistaken for a finished combat branch.
                    if (!_healTicked) SquadHealBridge.StopActiveHealBehavior();
                    if (!_restTicked) StopRoutine(ref _activeRestRoutine);
                    if (!_bot._dungeonScriptTicked) _bot._dungeon.StopActiveEncounterScriptBehavior();
                    if (!_bot._dungeonObjectScriptTicked) _bot._dungeon.StopActiveObjectBehavior();
                    if (!_bot._dungeonObjectAvoidanceTicked) _bot._dungeon.StopActiveObjectAvoidanceBehavior();
                    if (!_bot._dropJumpTicked)
                        _bot.StopActiveDropJump(stopMovement: _bot._diagnosticBranch != "ground-avoidance" && _bot._diagnosticBranch != "object-avoidance");
                    _bot.LogDungeonTickDiagnostic();
                }
            }
        }

        private RunStatus TraceDungeonBranch(string branch, Func<RunStatus> action)
        {
            RunStatus result = action();
            if (result != RunStatus.Failure && _diagnosticBranch == "unattributed")
                _diagnosticBranch = branch;
            return result;
        }

        private readonly Queue<string> _recentDungeonSnapshots = new();
        private double _lastSnapshotHealthPct = 100.0;
        private long _lastSnapshotUtcMs;

        private void RecordDungeonSnapshot(LocalPlayer me, SquadLeaderState? leader, float tankDist, bool force = false)
        {
            long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            double hp = me.HealthPercent;
            bool significantDrop = hp + 10.0 <= _lastSnapshotHealthPct;
            if (!force && !significantDrop && nowUtcMs - _lastSnapshotUtcMs < 2000L)
                return;
            _lastSnapshotHealthPct = hp;
            _lastSnapshotUtcMs = nowUtcMs;
            WoWUnit? target = me.CurrentTarget;
            string entry =
                $"t={nowUtcMs} hp={hp:F0} mana={me.PowerPercent:F0} combat={me.Combat} pos={me.Location} tankDist={tankDist:F1} " +
                $"cast={me.NonChanneledCastingSpellId} ch={me.ChanneledCastingSpellId} " +
                $"tgt={target?.Name ?? "-"}:{(target != null && target.IsValid ? target.HealthPercent : 0.0):F0}% " +
                $"tgtCast={target?.CurrentCastingSpell?.Name ?? "-"} focus={leader?.FocusTargetGuid ?? 0UL}";
            _recentDungeonSnapshots.Enqueue(entry);
            while (_recentDungeonSnapshots.Count > 16)
                _recentDungeonSnapshots.Dequeue();
        }

        private void LogDungeonTickDiagnostic()
        {
            if (!StyxWoW.IsInWorld || !SquadContext.IsDungeonModeActive || !_dungeonTickDiagnostic.TryAcquire(Environment.TickCount64))
                return;
            try
            {
                var me = StyxWoW.Me;
                if (me == null || !SquadDungeonService.IsInDungeonMap(me))
                    return;
                var leader = SquadContext.GetLeaderStateSnapshot();
                var boss = global::Bots.DungeonBuddy.BossManager.CurrentBoss;
                var (tankKnown, tankPos) = TryGetEffectiveTankPosition(leader, me.MapId);
                float tankDist = tankKnown ? (float)me.Location.Distance(tankPos) : -1f;
                WoWUnit? target = me.CurrentTarget;
                if (me.IsAlive)
                    RecordDungeonSnapshot(me, leader, tankDist, force: me.Combat);
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] tick: utcMs={0} character={1} map={2} position={3} moving={4} combat={5} casting={6} phase={7} branch={8} focus={9} boss={10}:{11} tankGuid={12} poi={13}:{14} navDestination={15} encounterTicked={16} objectTicked={17} provisioner={18} tradeTarget={19} needsRest={20} ipcConnected={21} tickResult={22} stunned={23} castId={24} channelId={25} hp={26:F0} mana={27:F0} tankDist={28:F1} target={29}:{30:F0}% targetCast={31}",
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), me.Name, me.MapId, me.Location, me.IsMoving,
                    me.Combat, me.IsCasting || me.IsChanneling, leader?.Phase.ToString() ?? "unknown", _diagnosticBranch,
                    leader?.FocusTargetGuid ?? 0UL, boss?.Entry ?? 0U, boss?.Name ?? "-", leader?.EffectiveTankGuid ?? 0UL,
                    BotPoi.Current.Type, BotPoi.Current.Location, Navigator.Destination, _dungeonScriptTicked,
                    _dungeonObjectScriptTicked, leader?.ActiveProvisionerName ?? "-", leader?.ActiveTradeTargetName ?? "-",
                    SquadContext.GetLocalMemberStateSnapshot()?.NeedsRest ?? false, SquadContext.IsIpcConnected, _diagnosticTickResult?.ToString() ?? "exception", me.Stunned,
                    me.NonChanneledCastingSpellId, me.ChanneledCastingSpellId,
                    me.HealthPercent, me.PowerPercent, tankDist,
                    target?.Name ?? "-", target != null && target.IsValid ? target.HealthPercent : 0.0,
                    target?.CurrentCastingSpell?.Name ?? "-"));
            }
            catch (Exception ex)
            {
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] tick snapshot unavailable: {0}", ex.GetType().Name));
            }
        }

        private void LogDungeonGatherDiagnostic(string reason, SquadLeaderState? leader, SquadSettings settings)
        {
            if (!_gatherDiagnostic.TryAcquire(Environment.TickCount64) || leader == null)
                return;
            try
            {
                var leaderPosition = new WoWPoint(leader.X, leader.Y, leader.Z);
                string members = leader.Members == null ? "unknown" : string.Join("; ", leader.Members.Select(m =>
                    $"{m.CharacterName}[connected={m.IsConnected},telemetry={m.HasTelemetry},map={m.MapId},distance={leaderPosition.Distance(new WoWPoint(m.X, m.Y, m.Z)):F1},dead={m.IsDead},ghost={m.IsGhost},combat={m.IsInCombat},rest={m.NeedsRest},role={m.Role},power={m.PowerPercent:F0},powerType={m.PowerType}]"));
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] readiness hold: reason={0} phase={1} map={2} gatherLimit={3:F1} bossManaThreshold={4} lootWindow={5} provisioner={6} members={7}",
                    reason, leader.Phase, leader.MapId, settings.MaxPullGatherDistance,
                    SquadDungeonService.GetBossReadinessManaPercent(settings), leader.IsLootWindowActive,
                    leader.ActiveProvisionerName, members));
            }
            catch (Exception ex)
            {
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] readiness snapshot unavailable: {0}", ex.GetType().Name));
            }
        }

        private static void StopRoutine(ref Composite? active)
        {
            var routine = active;
            active = null;
            try { routine?.Stop(null); }
            catch (Exception ex) { Logging.WriteException(ex); }
        }

        private static RunStatus TickRoutine(ref Composite? active, Composite behavior)
        {
            if (!ReferenceEquals(active, behavior))
            {
                StopRoutine(ref active);
                active = behavior;
                active.Start(null);
            }
            var status = active.Tick(null);
            if (status != RunStatus.Running) StopRoutine(ref active);
            return status;
        }

        public PartyGrindBot()
        {
            _partySync = new SquadPartySyncService(_provisioning);
        }

        public override string Name => "Party Grind";

        public override bool RequiresProfile =>
            SquadSettings.Instance.BotMode != SquadBotMode.Dungeon &&
            (SquadSettings.Instance.IsCoordinator ||
             !SquadSettings.Instance.AutoLoadCoordinatorProfile ||
             ProfileManager.CurrentOuterProfile != null);

        public override PulseFlags PulseFlags => PulseFlags.All;

        public override Window ConfigurationWindow => new PartyGrindConfigWindow();

        public override Composite Root => _root ??= BuildRootBehavior();

        public override void Initialize()
        {
            SquadSettings.Initialize();
        }

        public override void Start()
        {
            SquadSettings settings = SquadSettings.Instance;
            settings.ApplyCliOverrides();
            _travelProgress = new SquadTravelProgress();
            SquadPartySyncService.ResetActionLog();

            _coordinator.Reset();
            _townRun.Reset();
            _lastIpcSendUtcMs = 0;
            _lastIdleSnapshotUtcMs = 0;
            _lastAppliedEffectiveLevel = StyxWoW.IsInGame ? StyxWoW.Me?.Level ?? 0 : 0;
            if (_lastAppliedEffectiveLevel is <= 0 or > byte.MaxValue)
                throw new HonorbuddyUnableToStartException("[PartyGrind Level] Cannot start until the local character is in world with a readable level.");
            _lastAttemptedLeaderProfilePath = string.Empty;
            _currentFocusGuid = 0;
            _currentSecondaryGuid = 0;
            _lastObservedDungeonTankTargetGuid = 0;
            _lastGauntletPushThroughActive = false;
            _lastGauntletAdvanceDestination = WoWPoint.Zero;
            _lastFocusRetainDiagnosticUtcMs = 0;
            _focusChangedUtcMs = 0;
            _pullStartedUtcMs = 0;
            ClearPullCommit();
            ResetBacklineState();
            ResetEntranceRegroupTracking();
            _wasInCombat = false;
            _lastTownRallySearchUtcMs = 0;
            _cachedTownRallyMapId = 0;
            _cachedTownRallyPoint = WoWPoint.Zero;
            _cachedTownRallyIsOutside = false;
            _townTasksCompleteLocal = false;
            _townRunRequestPending = false;
            _townRunRequestAcknowledgedUtcMs = 0;
            _townRunRequestReason = string.Empty;
            _townRunRequestUtcMs = 0;
            _levelCapStopRequested = false;
            _terminalStateDelivery = null;
            _deathStartedUtcMs = 0;
            _diedInsideDungeon = null;
            _lastGhostPosition = WoWPoint.Empty;
            _nextGhostNoEntranceLogUtcMs = 0;
            _nextGhostEntranceResolveUtcMs = 0;
            _ghostEntrance = WoWPoint.Empty;
            _ghostEntranceDungeonId = 0;
            _ghostEntranceSource = string.Empty;
            _deathDungeonId = 0;
            _deathDungeonEntrance = WoWPoint.Empty;
            _ghostPortalApproach = WoWPoint.Empty;
            ResetGhostPortalProgressState();
            _rejectedGhostEntranceUntilUtcMs.Clear();
            _rejectedGhostEntrancePoints.Clear();
            _localWasNeedingRest = false;
            _hasObservedMapId = false;
            _lastObservedMapId = 0;
            _lastMapChangeUtcMs = 0;
            ResetDungeonCorridorBlock();
            ClearDungeonForcedStep();
            ResetDungeonDownhillRecovery(clearLastStep: true);
            ResetDungeonStepFailures();
            ClearDungeonAdvanceCache();
            ResetDungeonFollowHold();
            _packPullHoldSinceUtcMs = 0;
            SquadPrePullCrowdControl.Reset();
            SquadCombatCrowdControl.Reset();
            SquadTankBridge.Reset();
            SquadPetGuard.Reset();
            GroundCastSafety.Shared.Reset();
            LootRetry.Clear();
            ClearPendingLootState();
            _lootResetGeneration = _dungeon.SyncedResetGeneration;

            try
            {
                SquadContext.Reset();
                SquadContext.IsActive = true;
                SquadContext.ActiveSettings = settings;
                SquadContext.EffectiveLevelOverride = _lastAppliedEffectiveLevel;

                ProfileManager.LevelOverrideSelector = () => _lastAppliedEffectiveLevel;
                ProfileManager.KeepProfileAboveLevelRange = true;
                BotEvents.Profile.OnNewProfileLoaded += OnProfileRevisionLoaded;

                SquadTankBridge.AttachTargetingFilters();
                if (!_lootFilterAttached)
                {
                    LootTargeting.Instance.IncludeTargetsFilter += SquadIncludeLootsFilter;
                    _lootFilterAttached = true;
                }

                Mount.OnMountUp += SquadFormationService.HandleMountUpEvent;
                _partySync.AttachEvents();

                StartIpc(settings);
                if (!SquadContext.IsActive) return;
                _dungeon.InitializeRuntime(settings);
                if (ProfileManager.CurrentOuterProfile != null)
                    ProfileManager.RefreshProfileForLevel();
                SquadOverlay.Attach();
                if (!_hasSavedCtmTurnSpeed)
                {
                    _previousCtmTurnSpeed = WoWMovement.CtmTurnSpeed;
                    _hasSavedCtmTurnSpeed = true;
                }
                WoWMovement.CtmTurnSpeed = 4f * MathF.PI;

                Logging.Write("[PartyGrind] Started as {0} (Mode={1}, Coordinator={2}, Team={3}, Port={4}).",
                    settings.Role, settings.BotMode, settings.IsCoordinator, settings.TeamId, settings.IpcPort);
            }
            catch
            {
                Stop();
                throw;
            }
        }

        private static void Cleanup(System.Action action)
        {
            try { action(); }
            catch (Exception ex) { Logging.WriteException(ex); }
        }

        public override void Stop()
        {
            Cleanup(() => { BotEvents.Profile.OnNewProfileLoaded -= OnProfileRevisionLoaded; });
            Cleanup(() => { ProfileManager.LevelOverrideSelector = null; });
            Cleanup(() => { ProfileManager.KeepProfileAboveLevelRange = false; });
            Cleanup(() => { ProfileManager.RefreshProfileForLevel(); });
            Cleanup(() => { Mount.OnMountUp -= SquadFormationService.HandleMountUpEvent; });
            Cleanup(() => { SquadTankBridge.DetachTargetingFilters(); });

            if (_lootFilterAttached)
            {
                Cleanup(() => { LootTargeting.Instance.IncludeTargetsFilter -= SquadIncludeLootsFilter; });
                _lootFilterAttached = false;
            }

            Cleanup(() => { StopRoutine(ref _activeCombatRoutine); });
            Cleanup(() => { StopRoutine(ref _activeCombatBuffRoutine); });
            Cleanup(() => { StopRoutine(ref _activePreCombatBuffRoutine); });
            Cleanup(() => { StopRoutine(ref _activeRestRoutine); });
            Cleanup(() => { SquadHealBridge.StopActiveHealBehavior(); });
            Cleanup(() => { SquadPartyBuffService.ResetBuffCastThrottles(); });
            Cleanup(() => { _dungeon.ShutdownRuntime(); });
            Cleanup(() => { ClearPullCommit(); });
            Cleanup(() => { ResetBacklineState(); });
            Cleanup(() => { ResetEntranceRegroupTracking(); });
            Cleanup(() => { ResetDungeonFollowHold(); });
            Cleanup(() => { _provisioning.Stop(); });
            Cleanup(() => { _partySync.DetachEvents(); });
            Cleanup(() => { StopIpc(); });
            Cleanup(() => { StopActiveDropJump(); });
            Cleanup(() => { ResetDungeonDownhillRecovery(clearLastStep: true); });
            Cleanup(() => { SquadOverlay.Detach(); });
            Cleanup(() =>
            {
                if (_hasSavedCtmTurnSpeed)
                {
                    WoWMovement.CtmTurnSpeed = _previousCtmTurnSpeed;
                    _previousCtmTurnSpeed = null;
                    _hasSavedCtmTurnSpeed = false;
                }
            });
            Cleanup(() => { SquadPrePullCrowdControl.Reset(); });
            Cleanup(() => { SquadCombatCrowdControl.Reset(); });
            Cleanup(() => { SquadTankBridge.Reset(); });
            Cleanup(() => { SquadPetGuard.Reset(); });
            Cleanup(() => { GroundCastSafety.Shared.Reset(); });
            Cleanup(() => { SquadContext.Reset(); });
            Cleanup(() => { _coordinator.Reset(); });
            Cleanup(() => { _townRun.Reset(); });
            ClearPendingLootState();
        }

        public override void OnPaused()
        {
            StopActiveDropJump();
            ResetDungeonDownhillRecovery(clearLastStep: true);
            ClearPendingLootState();
            _dungeon.ClearExitProgressTracking();
            SquadContext.IsManuallyPaused = true;
            StopRoutine(ref _activeCombatRoutine);
            StopRoutine(ref _activeCombatBuffRoutine);
            StopRoutine(ref _activePreCombatBuffRoutine);
            StopRoutine(ref _activeRestRoutine);
            SquadHealBridge.StopActiveHealBehavior();
            ClearPullCommit();
            ResetBacklineState();
            ResetEntranceRegroupTracking();
            _dungeon.StopActiveEncounterScriptBehavior();
            _dungeon.StopActiveObjectBehavior();
            _dungeon.StopActiveObjectAvoidanceBehavior();
            global::Bots.DungeonBuddy.DungeonManager.ReleaseEntranceMovement();
            _coordinator.IsPausedManually = true;
            _coordinator.ManualPauseReason = "Bot paused";
            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            if (settings.IsCoordinator && _ipcServer != null && StyxWoW.Me != null)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var localState = CaptureLocalMemberState(settings, now);
                var leaderState = _coordinator.EvaluateTick(
                    settings,
                    localState,
                    _ipcServer.GetMemberSnapshots(),
                    CaptureProfileSnapshot(now),
                    _currentFocusGuid,
                    _currentSecondaryGuid,
                    _pullStartedUtcMs,
                    StyxWoW.Me.Rotation,
                    now,
                    localTownRunRequest: GetLocalTownRunRequest(),
                    instanceResetGeneration: _dungeon.InstanceResetGeneration,
                    leaderIsFalling: StyxWoW.Me.IsFalling);
                SquadContext.UpdateLeaderState(leaderState);
                _ipcServer.BroadcastLeaderState(leaderState, populateRoster: false);
            }
        }

        public override void OnResumed()
        {
            SquadContext.IsManuallyPaused = false;
            _coordinator.IsPausedManually = false;
            _coordinator.ManualPauseReason = string.Empty;
        }

        /// <summary>
        /// Announces to the squad that this character is heading to town. The coordinator
        /// converts the announcement into a synchronized TownRun, so every member can do
        /// its own sell/repair/buy/mail/train and then waits at the rally point together.
        /// The announcement is also raised automatically when local town needs appear.
        /// </summary>
        public void RequestTownRun(string reason)
        {
            // An explicit announcement is a deliberate group action, so it works even when
            // the automatic SyncTownRuns trigger is disabled.
            _townRunRequestPending = true;
            _townRunRequestAcknowledgedUtcMs = 0;
            _townRunRequestReason = string.IsNullOrWhiteSpace(reason) ? "Manual" : reason.Trim();
            // A repeated manual request must produce a fresh, strictly increasing
            // timestamp so the coordinator does not treat it as the previous one.
            _townRunRequestUtcMs = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _townRunRequestUtcMs + 1);
            Logging.Write("[PartyGrind Sync {0}] Town run requested: {1}",
                StyxWoW.Me?.Name ?? "?", _townRunRequestReason);
        }

        private SquadTownRunRequest? GetLocalTownRunRequest()
        {
            if (!_townRunRequestPending || _townRunRequestUtcMs <= 0)
                return null;
            var me = StyxWoW.Me;
            if (me == null || string.IsNullOrWhiteSpace(me.Name))
                return null;
            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            return new SquadTownRunRequest
            {
                CharacterName = me.Name,
                Guid = me.Guid,
                Role = settings.Role,
                Reason = _townRunRequestReason,
                RequestedUtcMs = _townRunRequestUtcMs
            };
        }

        private static string BuildTownRequestReason(TownNeedsEvaluation needs)
        {
            var reasons = new List<string>(5);
            if (needs.NeedsSell) reasons.Add("Sell");
            if (needs.NeedsRepair) reasons.Add("Repair");
            if (needs.NeedsBuy) reasons.Add("Buy");
            if (needs.NeedsTrain) reasons.Add("Train");
            if (needs.NeedsMail) reasons.Add("Mail");
            return string.Join(",", reasons);
        }

        public override void Pulse()
        {
            if (!SquadContext.IsActive || !StyxWoW.IsInWorld || StyxWoW.Me == null)
                return;

            Navigator.PathPrecision = Math.Clamp(StyxWoW.Me.MovementInfo.CurrentSpeed * 0.15f, 1.5f, 10f);

            SquadSettings settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            _dungeon.PulseEnvironment(settings, SquadContext.GetLeaderStateSnapshot(), now);
            if (ResetTransientLootOnGenerationChange(ref _lootResetGeneration, _dungeon.SyncedResetGeneration,
                    LootRetry, ClearPendingLootState))
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] reset transient loot state: generation={0}", _lootResetGeneration));

            SquadMemberState localState = CaptureLocalMemberState(settings, now);
            SquadContext.UpdateLocalMemberState(localState);

            if (settings.IsCoordinator)
            {
                PulseCoordinator(settings, localState, now);
            }
            else
            {
                PulseFollower(settings, localState, now);
            }

            if (settings.IsCoordinator && SquadContext.GetLeaderStateSnapshot()?.AwaitingCompletionLoot == true)
                LogCompletionLootScan(now);

            EmitIdleSnapshot(now);
        }

        private void EmitIdleSnapshot(long now)
        {
            long lastLogUtcMs = Math.Max(SquadPartySyncService.LastActionUtcMs, _lastIdleSnapshotUtcMs);
            if (lastLogUtcMs != 0 && now - lastLogUtcMs < IdleSnapshotIntervalMs)
                return;
            var me = StyxWoW.Me;
            var name = me?.Name;
            if (me == null || string.IsNullOrWhiteSpace(name))
                return;
            var leader = SquadContext.GetLeaderStateSnapshot();
            var local = SquadContext.GetLocalMemberStateSnapshot();
            ulong focusGuid = leader is { FocusTargetGuid: not 0 } ? leader.FocusTargetGuid : _currentFocusGuid;
            string focusName = focusGuid != 0
                ? ObjectManager.GetObjectByGuid<WoWUnit>(focusGuid)?.Name ?? "?"
                : "-";
            long commitRemainingMs = _pullCommittedGuid != 0 ? Math.Max(0L, _pullCommittedUntilMs - now) : 0L;
            Logging.WriteDebug(
                "[PartyGrind Sync {0}] Idle@{1} phase={2} focus={3}:{4} commit={5}ms wait={6} dist={7:F0} prov='{8}' tgt='{9}' rest={10} casting={11} pos=({12:F0},{13:F0},{14:F0})",
                name,
                now,
                leader?.Phase.ToString() ?? "-",
                focusGuid,
                focusName,
                commitRemainingMs,
                _coordinator.IsWaitingForFollowerDebounced,
                _coordinator.MaxFollowerDistance,
                leader?.ActiveProvisionerName ?? string.Empty,
                leader?.ActiveTradeTargetName ?? string.Empty,
                local?.NeedsRest ?? false,
                me.IsCasting || me.ChanneledCastingSpellId != 0,
                me.Location.X, me.Location.Y, me.Location.Z);
            _lastIdleSnapshotUtcMs = now;
        }

        private static Dictionary<string, string> LoadMemberSecrets(SquadSettings settings)
        {
            if (string.IsNullOrWhiteSpace(settings.IpcMemberSecretsPath))
                throw new InvalidOperationException("Configure IpcMemberSecretsPath with per-member random base64 secrets (at least 32 bytes each).");
            return new Dictionary<string, string>(System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(settings.IpcMemberSecretsPath)) ?? throw new InvalidOperationException("Invalid member secrets file."), StringComparer.OrdinalIgnoreCase);
        }

        private static void ValidateIpcSecret(string secret)
        {
            byte[] decoded;
            try
            {
                decoded = Convert.FromBase64String(secret);
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException("IPC secret for this character is not valid Base64.", ex);
            }
            if (decoded.Length < 32)
                throw new InvalidOperationException("IPC secret for this character must decode to at least 32 bytes.");
        }

        private void StartIpc(SquadSettings settings)
        {
            StopIpc();
            try
            {
                if (settings.IsCoordinator)
                {
                    var secrets = LoadMemberSecrets(settings);
                    var expected = new HashSet<string>(settings.GetExpectedMemberNames(), StringComparer.OrdinalIgnoreCase);
                    secrets = secrets.Where(kv => expected.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                    _ipcServer = new SquadIpcServer(settings.IpcPort, settings.TeamId, memberSecrets: secrets);
                    _ipcServer.Start();
                    SquadContext.IsIpcConnected = true;
                }
                else
                {
                    var secrets = LoadMemberSecrets(settings);
                    if (!secrets.TryGetValue(StyxWoW.Me!.Name, out string? secret)) throw new InvalidOperationException("No IPC secret configured for this character.");
                    ValidateIpcSecret(secret);
                    _ipcClient = new SquadIpcClient(settings.IpcPort, settings.TeamId, memberSecret: secret);
                    _ipcClient.Start(BuildLocalHandshake);
                    SquadContext.IsIpcConnected = false;
                }
            }
            catch (Exception ex)
            {
                StopIpc();
                Stop();
                Logging.Write("[PartyGrind IPC] Startup failed: {0}", ex.Message);
                // TreeRoot.Start() handles HonorbuddyUnableToStartException by restoring
                // the stopped state and letting the UI recover; do not swallow the failure.
                throw new HonorbuddyUnableToStartException("[PartyGrind IPC] Startup failed: " + ex.Message, ex);
            }
        }

        private void OnProfileRevisionLoaded(BotEvents.Profile.NewProfileLoadedEventArgs args)
        {
            // A sub-profile revision can load without changing XmlLocation; record
            // the digest of the revision that is actually active.
            string path = ProfileManager.XmlLocation ?? string.Empty;
            if (string.IsNullOrEmpty(path))
                return;
            _cachedProfilePath = path;
            _cachedProfileHash = ComputeFileHash(path);
        }

        private void StopIpc()
        {
            AwaitTerminalStateDelivered();
            try { _ipcServer?.Dispose(); } catch { }
            _ipcServer = null;
            try { _ipcClient?.Dispose(); } catch { }
            _ipcClient = null;
        }

        /// <summary>
        /// Holds the IPC shutdown until the terminal leader state reached every session's
        /// socket. The wait is bounded: a peer that stopped reading must not stall the bot.
        /// </summary>
        private void AwaitTerminalStateDelivered()
        {
            SquadLeaderStateDelivery? delivery = _terminalStateDelivery;
            _terminalStateDelivery = null;
            if (delivery == null || delivery.IsDelivered)
                return;

            int remainingMs = (int)Math.Max(0, _terminalStateDeliveryDeadlineMs - Environment.TickCount64);
            if (!delivery.Wait(remainingMs))
                Logging.Write("[PartyGrind Level] Terminal leader state was still unsent after {0} ms; closing IPC anyway.",
                    TerminalStateDeliveryTimeoutMs);
        }

        private SquadHandshake BuildLocalHandshake()
        {
            var me = StyxWoW.Me;
            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            return new SquadHandshake
            {
                CharacterName = me?.Name ?? "Unknown",
                Guid = me?.Guid ?? 0UL,
                Class = me?.Class ?? WoWClass.None,
                Role = settings.Role,
                Level = StyxWoW.IsInGame ? me?.Level ?? 0 : 0
            };
        }

        private void PulseCoordinator(SquadSettings settings, SquadMemberState localState, long now)
        {
            var snapshots = _ipcServer?.GetMemberSnapshots() ?? new List<SquadConnectedMemberSnapshot>();

            SquadProfileSnapshot profileSnap = CaptureProfileSnapshot(now);
            int hourlyResets = settings.BotMode == SquadBotMode.Dungeon ? _dungeon.GetHourlyResetCount(now) : 0;
            int lockoutRem = settings.BotMode == SquadBotMode.Dungeon ? _dungeon.GetWalkInEntryLockoutRemainingSeconds(now, settings.MaxInstancesPerHour) : 0;

            bool? combatTickGauntletOnly = settings.BotMode == SquadBotMode.Dungeon
                ? ObserveGauntletOnlyCombatTick(localState, snapshots)
                : false;

            SquadLeaderState leaderState = _coordinator.EvaluateTick(
                settings,
                localState,
                snapshots,
                profileSnap,
                _currentFocusGuid,
                _currentSecondaryGuid,
                _pullStartedUtcMs,
                StyxWoW.Me?.Rotation ?? 0f,
                now,
                localTownRunRequest: GetLocalTownRunRequest(),
                resolveProfile: level =>
                {
                    if (_lastAppliedEffectiveLevel != level)
                    {
                        _lastAppliedEffectiveLevel = level;
                        if (ProfileManager.CurrentOuterProfile != null) ProfileManager.RefreshProfileForLevel();
                    }
                    return CaptureProfileSnapshot(now);
                },
                instanceResetGeneration: _dungeon.InstanceResetGeneration,
                hourlyInstancesRunCount: hourlyResets,
                lockoutRemainingSeconds: lockoutRem,
                resolveDungeon: level => _dungeon.CaptureSnapshot(settings, snapshots, level, now),
                combatTickGauntletOnly: combatTickGauntletOnly,
                leaderIsFalling: StyxWoW.Me?.IsFalling == true);

            UpdateCoordinatorTargets(now, leaderState);
            leaderState.FocusTargetGuid = _currentFocusGuid;
            leaderState.SecondaryTargetGuid = _currentSecondaryGuid;
            leaderState.PullStartedUtcMs = _pullStartedUtcMs;
            SquadContext.IsIpcConnected = _ipcServer?.IsListening == true;
            SquadContext.UpdateLeaderState(leaderState);
            _partySync.PulseCoordinatorPartySync(settings, snapshots, leaderState);

            if (leaderState.EffectiveSquadMinLevel > 0 && leaderState.EffectiveSquadMinLevel != _lastAppliedEffectiveLevel)
            {
                _lastAppliedEffectiveLevel = leaderState.EffectiveSquadMinLevel;
                if (ProfileManager.CurrentOuterProfile != null)
                    ProfileManager.RefreshProfileForLevel();
            }

            SquadPartyBuffService.UpdateRaidTargetMarkers(settings, leaderState);

            // The terminal state must reach the squad before the IPC server goes away, so the
            // first level-cap tick bypasses the throttle. Later ticks keep the normal cadence.
            bool terminalStatePending = leaderState.LevelCapReached && !_levelCapStopRequested &&
                _terminalStateDelivery == null;
            if (_ipcServer != null && (terminalStatePending || (now - _lastIpcSendUtcMs) >= 100))
            {
                SquadLeaderStateDelivery delivery = _ipcServer.BroadcastLeaderState(leaderState, populateRoster: false);
                _lastIpcSendUtcMs = now;
                if (terminalStatePending)
                {
                    _terminalStateDeliveryDeadlineMs = Environment.TickCount64 + TerminalStateDeliveryTimeoutMs;
                    _terminalStateDelivery = delivery;
                }
            }

            StopAtLevelCap(leaderState);
        }

        private void PulseFollower(SquadSettings settings, SquadMemberState localState, long now)
        {
            bool connected = _ipcClient != null && _ipcClient.IsConnected;
            if (SquadContext.IsIpcConnected != connected)
                Logging.WriteDebug("[PartyGrind IPC] Coordinator connection {0} member={1}", connected ? "restored" : "lost", localState.CharacterName);
            SquadContext.IsIpcConnected = connected;

            var leaderState = connected ? _ipcClient?.LatestLeaderState : null;
            if (leaderState == null) SquadContext.UpdateLeaderState(null);
            if (leaderState != null)
            {
                if (leaderState.EffectiveSquadMinLevel > 0 && leaderState.EffectiveSquadMinLevel != _lastAppliedEffectiveLevel)
                    Logging.WriteDebug("[PartyGrind Level] Received minimum {0} -> {1} from={2} lowest={3} subProfile={4}",
                        _lastAppliedEffectiveLevel, leaderState.EffectiveSquadMinLevel, leaderState.LeaderName, leaderState.LowestMemberName, leaderState.ActiveSubProfileName);
                if (leaderState.BotMode != SquadBotMode.Dungeon &&
                    settings.AutoLoadCoordinatorProfile &&
                    !EnsureLeaderProfile(leaderState))
                {
                    SquadContext.UpdateLeaderState(null);
                }
                else
                    SquadContext.UpdateLeaderState(leaderState);

                if (leaderState.EffectiveSquadMinLevel > 0 && leaderState.EffectiveSquadMinLevel != _lastAppliedEffectiveLevel)
                {
                    _lastAppliedEffectiveLevel = leaderState.EffectiveSquadMinLevel;
                    if (ProfileManager.CurrentOuterProfile != null)
                        ProfileManager.RefreshProfileForLevel();
                }

                StopAtLevelCap(leaderState);
            }

            if (_ipcClient != null && ((now - _lastIpcSendUtcMs) >= 120 || localState.IsInCombat != _wasInCombat))
            {
                _lastIpcSendUtcMs = now;
                _ipcClient.SendMemberState(localState);
            }
            _wasInCombat = localState.IsInCombat;
        }

        /// <summary>
        /// Ends the session once the lowest squad member passes the highest level range of the
        /// loaded profile. Every member keeps grinding until then, including a member (or the
        /// leader) that already outleveled the profile, so the squad never loses a client.
        /// </summary>
        private void StopAtLevelCap(SquadLeaderState leaderState)
        {
            if (!leaderState.LevelCapReached)
            {
                _levelCapStopRequested = false;
                _terminalStateDelivery = null;
                return;
            }

            SquadLeaderStateDelivery? delivery = _terminalStateDelivery;
            if (delivery != null && !delivery.IsDelivered && Environment.TickCount64 < _terminalStateDeliveryDeadlineMs)
                return;

            if (_levelCapStopRequested)
                return;

            _levelCapStopRequested = true;
            Logging.Write("[PartyGrind Level] Lowest member {0} (L{1}) passed the profile maximum L{2}. Stopping the squad.",
                leaderState.LowestMemberName, leaderState.EffectiveSquadMinLevel, leaderState.ProfileMaxLevel);
            TreeRoot.Stop("PartyGrind level cap reached");
        }

        private bool EnsureLeaderProfile(SquadLeaderState leader)
        {
            if (string.IsNullOrWhiteSpace(leader.ProfileXmlHash)) return false;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!string.IsNullOrEmpty(_missingLeaderProfileHash) &&
                string.Equals(_missingLeaderProfileHash, leader.ProfileXmlHash, StringComparison.OrdinalIgnoreCase) &&
                now < _nextLeaderProfileLookupUtcMs)
                return false; // cached miss; retry periodically for a newly installed profile

            string loadedHash = string.Empty;
            if (!string.IsNullOrEmpty(ProfileManager.XmlLocation))
            {
                // Compare against the digest of the loaded revision, not bytes that may
                // have changed on disk after the profile was loaded.
                loadedHash = string.Equals(ProfileManager.XmlLocation, _cachedProfilePath, StringComparison.OrdinalIgnoreCase)
                    ? _cachedProfileHash
                    : ComputeFileHash(ProfileManager.XmlLocation);
            }
            if (!string.IsNullOrEmpty(loadedHash) &&
                string.Equals(loadedHash, leader.ProfileXmlHash, StringComparison.OrdinalIgnoreCase))
            {
                _missingLeaderProfileHash = string.Empty;
                return true;
            }
            string root = Path.Combine(AppContext.BaseDirectory, "Profiles");
            var candidates = Directory.Exists(root) ? Directory.EnumerateFiles(root, "*.xml", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint
            }) : Enumerable.Empty<string>();
            string? local = candidates.FirstOrDefault(p => string.Equals(ComputeFileHash(p), leader.ProfileXmlHash, StringComparison.OrdinalIgnoreCase));
            if (local == null)
            {
                if (_lastAttemptedLeaderProfilePath != leader.ProfileXmlPath)
                    Logging.Write("[PartyGrind] Missing trusted local profile: {0}. Place the matching XML under Profiles.", leader.ProfileXmlPath);
                _lastAttemptedLeaderProfilePath = leader.ProfileXmlPath;
                _missingLeaderProfileHash = leader.ProfileXmlHash;
                _nextLeaderProfileLookupUtcMs = now + 10000L;
                return false;
            }
            _missingLeaderProfileHash = string.Empty;
            try { ProfileManager.LoadNew(local, rememberMe: false); }
            catch (FileNotFoundException)
            {
                _missingLeaderProfileHash = leader.ProfileXmlHash;
                _nextLeaderProfileLookupUtcMs = now + 10000L;
                return false;
            }
            if (leader.EffectiveSquadMinLevel > 0) _lastAppliedEffectiveLevel = leader.EffectiveSquadMinLevel;
            ProfileManager.RefreshProfileForLevel();
            return true;
        }

        internal static WoWUnit? SelectStickyEnemyHealer(
            IEnumerable<WoWUnit> candidates,
            ulong preferredGuid,
            Func<WoWUnit, float> distanceSelector)
        {
            if (preferredGuid != 0UL)
            {
                var preferred = candidates.FirstOrDefault(u => u.Guid == preferredGuid);
                if (preferred != null)
                    return preferred;
            }

            return candidates
                .OrderBy(u => u.HealthPercent)
                .ThenBy(distanceSelector)
                .ThenBy(u => u.Guid)
                .FirstOrDefault();
        }

        private bool IsEligiblePullTarget(WoWUnit? unit) =>
            IsEligiblePullTarget(unit, Environment.TickCount64);

        private bool IsEligiblePullTarget(WoWUnit? unit, long monotonicNowMs) =>
            unit != null && unit.IsValid && !unit.Dead && unit.Attackable && !unit.IsFriendly &&
            !unit.IsPlayer && !unit.IsPet && !unit.IsNonCombatPet && !unit.IsCritter &&
            unit.ControllingPlayer == null &&
            !_dungeon.IsBossManuallySkipped(unit.Entry) &&
            !SquadTankBridge.IsExcludedNexusFrayerUnit(unit) &&
            !SquadTankBridge.IsTrivialDungeonSwarmUnit(unit) &&
            !(SquadTankBridge.IsRespawningGauntletMobUnit(unit) && !unit.Combat && !unit.IsTargetingMyPartyMember && !unit.IsTargetingMeOrPet) &&
            !(SquadTankBridge.IsTemporarilyPullBlacklisted(unit.Guid, monotonicNowMs) && !unit.Combat && !unit.IsTargetingMyPartyMember && !unit.IsTargetingMeOrPet) &&
            !SquadTankBridge.IsUnitTemporarilyUnattackable(unit);

        private void UpdateCoordinatorTargets(long now, SquadLeaderState decision)
        {
            var me = StyxWoW.Me;
            if (me == null)
                return;

            bool allyInCombat = HasLivingAllyInCombat(decision, me.Guid);
            if (_pullCommittedGuid != 0 && (allyInCombat || IsPullCommitReleased(now)))
                ClearPullCommit();

            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            bool bossPullBlocked = IsBossPullBlocked(settings, decision, me);
            bool anotherTankDrives = decision.BotMode == SquadBotMode.Dungeon &&
                decision.EffectiveTankGuid != 0 && decision.EffectiveTankGuid != me.Guid;
            if (bossPullBlocked || anotherTankDrives)
                ClearIdlePullCommit();

            if (anotherTankDrives)
            {
                var pugTank = ObjectManager.GetObjectByGuid<WoWPlayer>(decision.EffectiveTankGuid);
                WoWUnit? pugTarget = pugTank?.CurrentTarget;
                if (pugTank != null && pugTank.IsValid && pugTank.Combat &&
                    IsEligiblePullTarget(pugTarget) && !SquadCcSafety.IsCrowdControlDisqualifyingTarget(pugTarget) &&
                    ((!bossPullBlocked && !allyInCombat) || pugTarget!.Combat || pugTarget.IsTargetingMyPartyMember || pugTarget.IsTargetingMeOrPet))
                {
                    if (_currentFocusGuid != pugTarget!.Guid)
                    {
                        RecordDroppedNexusFrayerIfNeeded(me, _currentFocusGuid, null, Environment.TickCount64);
                        _pullStartedUtcMs = now;
                    }
                    SetCoordinatorFocus(pugTarget.Guid, pugTarget);
                    _currentSecondaryGuid = 0UL;
                    return;
                }
            }

            if (ShouldClearCoordinatorTargetsWhenDead(me.Dead, me.IsGhost))
            {
                SetCoordinatorFocus(0UL);
                _currentSecondaryGuid = 0UL;
                _pullStartedUtcMs = 0L;
                ClearPullCommit();
                return;
            }

            long monotonicNowMs = Environment.TickCount64;
            uint skippedBossEntry = _dungeon.ConsumeLastSkippedBossEntry();
            if (skippedBossEntry != 0U)
            {
                if (_currentFocusEntry == skippedBossEntry)
                {
                    SetCoordinatorFocus(0UL);
                    _currentSecondaryGuid = 0UL;
                    ClearPullCommit();
                }
                if (me.CurrentTarget?.Entry == skippedBossEntry)
                    me.ClearTarget();
            }
            uint mapId = me.MapId;
            var targetListGuids = new HashSet<ulong>(
                Targeting.Instance.TargetList.Where(u => u != null && u.IsValid).Select(u => u.Guid));

            WoWUnit? engagedIchorGlobule = Targeting.Instance.TargetList.FirstOrDefault(unit =>
                IsEligiblePullTarget(unit, monotonicNowMs) && !SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit) &&
                !IsTargetProtectedForPullFocus(unit!.Guid, _currentFocusGuid) &&
                SquadTankBridge.ShouldPrioritizeIchorGlobule(mapId, unit.Entry, unit.Combat, me.Combat || allyInCombat));

            WoWUnit? engagedTrap = Targeting.Instance.TargetList.FirstOrDefault(unit =>
                IsEligiblePullTarget(unit, monotonicNowMs) && !SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit) &&
                !IsTargetProtectedForPullFocus(unit!.Guid, _currentFocusGuid) &&
                unit.Combat &&
                SquadTankBridge.IsPriorityEncounterTrapUnit(unit));

            var engagedEnemyHealers = Targeting.Instance.TargetList.Where(unit =>
                IsEligiblePullTarget(unit, monotonicNowMs) &&
                !IsTargetProtectedForPullFocus(unit!.Guid, _currentFocusGuid) &&
                SquadTankBridge.IsPriorityEnemyHealerAddUnit(unit) &&
                SquadTankBridge.ShouldPrioritizeEnemyHealerForTank(
                    SquadDungeonService.IsKnownBossUnit(unit),
                    unit.Combat,
                    SquadTankBridge.IsEnemyHealerUnitName(unit.Name),
                    SquadTankBridge.IsEnemyCastingHealSpell(unit.CurrentCastingSpell?.Name),
                    (float)unit.Location.Distance(me.Location),
                    me.Combat,
                    unit.Guid == _currentFocusGuid)).ToList();
            WoWUnit? engagedEnemyHealer = SelectStickyEnemyHealer(
                engagedEnemyHealers,
                _currentFocusGuid,
                unit => (float)unit.Location.Distance(me.Location));

            WoWUnit? engagedBoss = Targeting.Instance.TargetList.FirstOrDefault(unit =>
                IsEligiblePullTarget(unit, monotonicNowMs) && !SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit) &&
                !IsTargetProtectedForPullFocus(unit!.Guid, _currentFocusGuid) &&
                unit.Combat &&
                SquadDungeonService.IsKnownBossUnit(unit));

            WoWUnit? engagedPortalMob = Targeting.Instance.TargetList.FirstOrDefault(unit =>
                IsEligiblePullTarget(unit, monotonicNowMs) && !SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit) &&
                !IsTargetProtectedForPullFocus(unit!.Guid, _currentFocusGuid) &&
                SquadTankBridge.ShouldPrioritizeVioletHoldPortalMob(mapId, unit.Entry, unit.Combat, me.Combat || allyInCombat));

            WoWUnit? engagedNonFrayer = Targeting.Instance.TargetList.FirstOrDefault(unit =>
                IsEligiblePullTarget(unit, monotonicNowMs) &&
                !IsTargetProtectedForPullFocus(unit!.Guid, _currentFocusGuid) &&
                SquadTankBridge.IsEngagedNonFrayerUnit(unit, mapId))
                ?? ObjectManager.CachedUnits
                    .Where(unit =>
                        IsEligiblePullTarget(unit, monotonicNowMs) &&
                        !Blacklist.Contains(unit!.Guid) &&
                        !global::Bots.DungeonBuddy.Profiles.ProfileManager.IsNpcInPullBlackspot(unit) &&
                        !IsTargetProtectedForPullFocus(unit.Guid, _currentFocusGuid) &&
                        SquadTankBridge.IsEngagedNonFrayerUnit(unit, mapId))
                    .OrderBy(unit => unit!.Location.Distance(me.Location))
                    .FirstOrDefault();

            WoWUnit? focus = me.CurrentTarget;
            if (!IsEligiblePullTarget(focus, monotonicNowMs) || SquadCcSafety.IsCrowdControlDisqualifyingTarget(focus) ||
                IsTargetProtectedForPullFocus(focus!.Guid, _currentFocusGuid) ||
                SquadTankBridge.IsIdleDeprioritizedFrayerUnit(focus, monotonicNowMs) ||
                SquadTankBridge.ShouldSkipRegeneratingNexusFrayerUnit(focus) ||
                !IsUnitAllowedByTargetingFilter(focus.Guid, me.Combat || focus.Combat, targetListGuids))
            {
                focus = engagedIchorGlobule ?? engagedEnemyHealer ?? engagedBoss ?? engagedTrap ?? engagedPortalMob ?? engagedNonFrayer ?? Targeting.Instance.TargetList.FirstOrDefault(unit =>
                    IsEligiblePullTarget(unit, monotonicNowMs) && !SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit) &&
                    !IsTargetProtectedForPullFocus(unit!.Guid, _currentFocusGuid) &&
                    !SquadTankBridge.IsIdleDeprioritizedFrayerUnit(unit, monotonicNowMs) &&
                    !SquadTankBridge.ShouldSkipRegeneratingNexusFrayerUnit(unit));
            }
            else if (engagedIchorGlobule != null &&
                     !SquadTankBridge.ShouldPrioritizeIchorGlobule(mapId, focus!.Entry, focus.Combat, me.Combat || allyInCombat))
            {
                focus = engagedIchorGlobule;
            }
            else if (engagedIchorGlobule == null && engagedEnemyHealer != null &&
                     !SquadTankBridge.IsPriorityEnemyHealerAddUnit(focus))
            {
                focus = engagedEnemyHealer;
            }
            else if (engagedIchorGlobule == null && engagedEnemyHealer == null && engagedBoss != null && !SquadDungeonService.IsKnownBossUnit(focus))
            {
                focus = engagedBoss;
            }
            else if (engagedIchorGlobule == null && engagedEnemyHealer == null && engagedBoss == null && engagedTrap != null && !SquadTankBridge.IsPriorityEncounterTrapUnit(focus))
            {
                focus = engagedTrap;
            }
            else if (engagedIchorGlobule == null && engagedEnemyHealer == null && engagedBoss == null && engagedTrap == null && engagedPortalMob != null &&
                     !SquadTankBridge.IsVioletHoldPriorityUnit(focus) &&
                     (!(focus != null && focus.CurrentTargetGuid != 0 &&
                        SquadContext.IsMemberRole(focus.CurrentTargetGuid, SquadRole.Healer)) ||
                      (engagedPortalMob.CurrentTargetGuid != 0 &&
                       SquadContext.IsMemberRole(engagedPortalMob.CurrentTargetGuid, SquadRole.Healer))))
            {
                focus = engagedPortalMob;
            }
            else if (engagedNonFrayer != null && SquadTankBridge.IsRegeneratingNexusFrayerUnit(focus))
            {
                focus = engagedNonFrayer;
            }

            if (focus != null && !focus.Combat && !focus.IsTargetingMyPartyMember && !focus.IsTargetingMeOrPet &&
                !SquadTankBridge.ShouldPrioritizeVioletHoldPortalMob(mapId, focus.Entry, focus.Combat, me.Combat || allyInCombat) &&
                !IsEligiblePullCandidateDistance(me.Location.Distance(focus.Location), mapId))
            {
                focus = Targeting.Instance.TargetList.FirstOrDefault(u =>
                    IsEligiblePullTarget(u, monotonicNowMs) && !SquadCcSafety.IsCrowdControlDisqualifyingTarget(u) &&
                    !IsTargetProtectedForPullFocus(u!.Guid, _currentFocusGuid) &&
                    !SquadTankBridge.IsIdleDeprioritizedFrayerUnit(u, monotonicNowMs) &&
                    !SquadTankBridge.ShouldSkipRegeneratingNexusFrayerUnit(u) &&
                    (u.Combat || u.IsTargetingMyPartyMember || u.IsTargetingMeOrPet || IsEligiblePullCandidateDistance(me.Location.Distance(u.Location), mapId)));
            }

            if (focus == null && (me.Combat || allyInCombat))
            {
                focus = engagedIchorGlobule ?? engagedBoss ?? engagedTrap ?? engagedPortalMob ?? engagedNonFrayer ?? Targeting.Instance.TargetList.FirstOrDefault(unit =>
                    IsEligiblePullTarget(unit, monotonicNowMs) &&
                    !SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit) &&
                    !IsTargetProtectedForPullFocus(unit!.Guid, _currentFocusGuid) &&
                    (unit.Combat || unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet));
            }

            ulong resolvedFocusGuid = IsEligiblePullTarget(focus, monotonicNowMs) ? focus!.Guid : 0UL;
            var local = SquadContext.GetLocalMemberStateSnapshot();
            bool localCannotPull = local == null || local.IsDead || local.IsGhost ||
                                   SquadPrePullCrowdControl.CountsAsActiveCombat(local.IsInCombat, local.PrePullCcTargetGuid) ||
                                   local.NeedsRest || local.IsLooting || allyInCombat;
            bool commitActive = _pullCommittedGuid != 0 && now < _pullCommittedUntilMs;
            bool canInitiatePull = !bossPullBlocked && !anotherTankDrives && !allyInCombat &&
                SquadTankBridge.CanInitiatePull(decision, settings.MaxPullGatherDistance);
            bool focusIdle = focus != null && !focus.Combat && !focus.IsTargetingMyPartyMember && !focus.IsTargetingMeOrPet;
            bool focusIsPriorityPortalMob = focus != null &&
                SquadTankBridge.ShouldPrioritizeVioletHoldPortalMob(mapId, focus.Entry, focus.Combat, me.Combat || allyInCombat);

            ulong newFocusGuid = ResolveCoordinatorFocusGuid(
                resolvedFocusGuid,
                focusIdle,
                localCannotPull,
                decision.Phase == SquadPhase.Grinding || decision.Phase == SquadPhase.DungeonClearing,
                _coordinator.IsWaitingForFollowerDebounced,
                canInitiatePull,
                _pullCommittedGuid,
                commitActive,
                focusIsPriorityPortalMob);

            var prevUnitForHold = _currentFocusGuid != 0 ? ObjectManager.GetObjectByGuid<WoWUnit>(_currentFocusGuid) : null;
            bool prevHoldEligible = IsEligiblePullTarget(prevUnitForHold, monotonicNowMs) &&
                !SquadCcSafety.IsCrowdControlDisqualifyingTarget(prevUnitForHold) &&
                !IsTargetProtectedForPullFocus(prevUnitForHold!.Guid) &&
                !SquadTankBridge.IsIdleDeprioritizedFrayerUnit(prevUnitForHold, monotonicNowMs);
            bool retainIdlePrePullFocus = prevHoldEligible &&
                decision.BotMode == SquadBotMode.Dungeon &&
                (focus == null || (!focus.Combat && !focus.IsTargetingMyPartyMember && !focus.IsTargetingMeOrPet)) &&
                SquadPrePullCrowdControl.ShouldHoldPull(_currentFocusGuid, now);

            if (retainIdlePrePullFocus && newFocusGuid != _currentFocusGuid && !commitActive)
            {
                newFocusGuid = _currentFocusGuid;
                focus = prevUnitForHold;
                resolvedFocusGuid = _currentFocusGuid;
                focusIdle = prevUnitForHold != null && !prevUnitForHold.Combat &&
                            !prevUnitForHold.IsTargetingMyPartyMember && !prevUnitForHold.IsTargetingMeOrPet;
            }
            else if (newFocusGuid != 0 && _currentFocusGuid != 0 && newFocusGuid != _currentFocusGuid && !commitActive)
            {
                var prevUnit = prevUnitForHold;
                bool prevStillActiveInCombat = IsEligiblePullTarget(prevUnit, monotonicNowMs) &&
                                               !SquadCcSafety.IsCrowdControlDisqualifyingTarget(prevUnit) &&
                                               (prevUnit!.Combat || prevUnit.IsTargetingMyPartyMember || prevUnit.IsTargetingMeOrPet) &&
                                               IsUnitAllowedByTargetingFilter(prevUnit.Guid, me.Combat || prevUnit.Combat, targetListGuids);
                bool newTargetsHealer = focus != null && focus.CurrentTargetGuid != 0 &&
                                        SquadContext.IsMemberRole(focus.CurrentTargetGuid, SquadRole.Healer);
                bool prevTargetsHealer = prevUnit != null && prevUnit.CurrentTargetGuid != 0 &&
                                         SquadContext.IsMemberRole(prevUnit.CurrentTargetGuid, SquadRole.Healer);
                bool candidateIsGlobule = focus != null &&
                    SquadTankBridge.ShouldPrioritizeIchorGlobule(mapId, focus.Entry, focus.Combat, me.Combat || allyInCombat);
                bool prevIsGlobule = prevUnit != null &&
                    SquadTankBridge.ShouldPrioritizeIchorGlobule(mapId, prevUnit.Entry, prevUnit.Combat, me.Combat || allyInCombat);
                bool candidateIsTrap = candidateIsGlobule || (focus != null && focus.Combat && SquadTankBridge.IsPriorityEncounterTrapUnit(focus));
                bool candidateIsEnemyHealer = focus != null && !candidateIsTrap &&
                    SquadTankBridge.IsPriorityEnemyHealerAddUnit(focus) &&
                    SquadTankBridge.ShouldPrioritizeEnemyHealerForTank(
                        SquadDungeonService.IsKnownBossUnit(focus),
                        focus.Combat,
                        SquadTankBridge.IsEnemyHealerUnitName(focus.Name),
                        SquadTankBridge.IsEnemyCastingHealSpell(focus.CurrentCastingSpell?.Name),
                        (float)focus.Location.Distance(me.Location),
                        me.Combat);
                bool prevIsEnemyHealer = prevUnit != null && !prevIsGlobule && !candidateIsTrap &&
                    SquadTankBridge.IsPriorityEnemyHealerAddUnit(prevUnit) &&
                    SquadTankBridge.ShouldPrioritizeEnemyHealerForTank(
                        SquadDungeonService.IsKnownBossUnit(prevUnit),
                        prevUnit.Combat,
                        SquadTankBridge.IsEnemyHealerUnitName(prevUnit.Name),
                        SquadTankBridge.IsEnemyCastingHealSpell(prevUnit.CurrentCastingSpell?.Name),
                        (float)prevUnit.Location.Distance(me.Location),
                        me.Combat,
                        isCurrentFocus: true);
                bool candidateIsBoss = SquadDungeonService.IsKnownBossUnit(focus) || candidateIsTrap;
                bool prevIsBoss = !prevIsGlobule && SquadDungeonService.IsKnownBossUnit(prevUnit) && !candidateIsTrap;
                bool candidateIsDeprioritizedFrayer = SquadTankBridge.IsRegeneratingNexusFrayerUnit(focus);
                bool prevIsDeprioritizedFrayer = SquadTankBridge.IsRegeneratingNexusFrayerUnit(prevUnit);
                bool candidateIsPriorityTarget = focus != null &&
                    SquadTankBridge.ShouldPrioritizeVioletHoldPortalMob(mapId, focus.Entry, focus.Combat, me.Combat || allyInCombat);
                bool prevIsPriorityTarget = prevUnit != null &&
                    SquadTankBridge.ShouldPrioritizeVioletHoldPortalMob(mapId, prevUnit.Entry, prevUnit.Combat, me.Combat || allyInCombat);
                bool candidateIsNamedEnemyHealer = focus != null &&
                    SquadTankBridge.IsEnemyHealerUnitName(focus.Name);
                bool retainFocus = ShouldRetainCombatFocus(
                        _currentFocusGuid,
                        newFocusGuid,
                        prevStillActiveInCombat,
                        newTargetsHealer,
                        prevTargetsHealer,
                        candidateIsBoss,
                        prevIsBoss,
                        _focusChangedUtcMs,
                        now,
                        candidateIsDeprioritizedFrayer,
                        prevIsDeprioritizedFrayer,
                        candidateIsPriorityTarget,
                        prevIsPriorityTarget,
                        candidateIsEnemyHealer,
                        prevIsEnemyHealer,
                        candidateIsNamedEnemyHealer);
                if (decision.BotMode == SquadBotMode.Dungeon &&
                    (!retainFocus || now - _lastFocusRetainDiagnosticUtcMs >= 2000L))
                {
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Tank Decision] focus-choice old={0} candidate={1} retain={2} previousActive={3} candidateTargetsHealer={4} previousTargetsHealer={5} focusAgeMs={6} candidateIsEnemyHealer={7} previousIsEnemyHealer={8}",
                        _currentFocusGuid, newFocusGuid, retainFocus, prevStillActiveInCombat, newTargetsHealer, prevTargetsHealer, now - _focusChangedUtcMs, candidateIsEnemyHealer, prevIsEnemyHealer));
                    _lastFocusRetainDiagnosticUtcMs = now;
                }
                if (retainFocus)
                    newFocusGuid = _currentFocusGuid;
            }

            if (newFocusGuid != 0 && newFocusGuid != _currentFocusGuid && !commitActive)
            {
                _pullStartedUtcMs = now;
                if (focus != null && focus.Guid == newFocusGuid && focusIdle &&
                    IsEligiblePullCandidateDistance(me.Location.Distance(focus.Location), mapId))
                {
                    bool prepullCcHold = decision.BotMode == SquadBotMode.Dungeon &&
                        SquadPrePullCrowdControl.ShouldHoldPull(newFocusGuid, now);
                    if (!prepullCcHold)
                        BeginPullCommit(newFocusGuid, now);
                }
            }
            else if (newFocusGuid == 0)
            {
                _pullStartedUtcMs = 0;
            }

            if (newFocusGuid != _currentFocusGuid)
            {
                RecordDroppedNexusFrayerIfNeeded(me, _currentFocusGuid, prevUnitForHold, monotonicNowMs);
                Logging.WriteDebug("[PartyGrind Focus] {0} -> {1}", _currentFocusGuid, newFocusGuid);
                if (decision.BotMode == SquadBotMode.Dungeon)
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Tank Decision] focus old={0} new={1} candidate={2}:{3} candidateCombat={4} candidateTarget={5} commit={6} commitActive={7} allyCombat={8} canPull={9} waitingFollower={10}",
                        _currentFocusGuid, newFocusGuid, focus?.Name ?? "none", resolvedFocusGuid, focus?.Combat ?? false,
                        focus?.CurrentTargetGuid ?? 0UL, _pullCommittedGuid, commitActive, allyInCombat, canInitiatePull, _coordinator.IsWaitingForFollowerDebounced));
                _focusChangedUtcMs = now;
                SquadPartySyncService.MarkActivity();
            }
            SetCoordinatorFocus(
                newFocusGuid,
                focus != null && focus.Guid == newFocusGuid ? focus : prevUnitForHold);

            var memberGuids = SquadContext.GetKnownMemberGuids();
            WoWUnit? secondary = Targeting.Instance.TargetList
                .Where(u => IsEligiblePullTarget(u, monotonicNowMs) && u!.CanSelect && u.Guid != _currentFocusGuid &&
                    !SquadCcSafety.IsCrowdControlDisqualifyingTarget(u) &&
                    !IsTargetProtectedForPullFocus(u.Guid, _currentFocusGuid) &&
                    u.Combat &&
                    (u.IsTargetingMyPartyMember || u.IsTargetingMeOrPet || u.TaggedByMe ||
                     SquadDungeonService.IsKnownBossUnit(u) || SquadTankBridge.IsPriorityEncounterTrapUnit(u) ||
                     SquadTankBridge.ShouldPrioritizeIchorGlobule(mapId, u.Entry, u.Combat, me.Combat || allyInCombat) ||
                     (u.CurrentTargetGuid != 0 && memberGuids.Contains(u.CurrentTargetGuid))))
                .OrderByDescending(u => SquadTankBridge.ShouldPrioritizeIchorGlobule(mapId, u.Entry, u.Combat, me.Combat || allyInCombat) ? 1 : 0)
                .ThenByDescending(u => SquadTankBridge.IsPriorityEncounterTrapUnit(u) ? 1 : 0)
                .ThenByDescending(u => SquadDungeonService.IsKnownBossUnit(u) ? 1 : 0)
                .ThenByDescending(u => SquadTankBridge.IsVioletHoldPriorityUnit(u) ? 1 : 0)
                .ThenBy(u => SquadTankBridge.IsRegeneratingNexusFrayerUnit(u) ? 1 : 0)
                .FirstOrDefault();
            _currentSecondaryGuid = secondary?.Guid ?? 0UL;
        }

        private static bool HasLivingAllyInCombat(SquadLeaderState? leader, ulong localGuid)
        {
            return leader?.Members?.Any(m => m.Guid != localGuid && m.IsConnected && !m.IsDead && !m.IsGhost &&
                SquadPrePullCrowdControl.CountsAsActiveCombat(m.IsInCombat, m.PrePullCcTargetGuid)) == true;
        }

        /// <summary>
        /// Live hostile trash positions around the leader, used to decide whether the next dungeon
        /// breadcrumb step is safe. Hostiles already locked in a fight with the squad are included
        /// on purpose: the tank must finish that pack before walking deeper into the corridor.
        /// </summary>
        internal static bool IsEligibleDungeonTrashUnit(
            bool isValid,
            bool isDead,
            bool canSelect,
            bool attackable,
            bool isHostile,
            bool inCombat,
            bool isFriendly,
            bool isPlayer,
            bool isCritter,
            bool isNonCombatPet,
            bool hasControllingPlayer,
            bool inPullBlackspot,
            float distance,
            float scanRadius,
            bool isIdleRegeneratingFrayer = false)
        {
            if (!isValid || isDead || !canSelect || !attackable)
                return false;
            if (isIdleRegeneratingFrayer)
                return false;
            if (!isHostile && !inCombat)
                return false;
            if (isFriendly || isPlayer || isCritter || isNonCombatPet || hasControllingPlayer)
                return false;
            if (!inCombat && inPullBlackspot)
                return false;
            return distance <= scanRadius;
        }

        private static List<WoWPoint> CollectDungeonTrashPoints(WoWPoint from, float radius)
        {
            var points = new List<WoWPoint>();
            foreach (var unit in ObjectManager.CachedUnits)
            {
                if (unit == null || !unit.IsValid || unit.Dead ||
                    SquadTankBridge.IsUnitTemporarilyUnattackable(unit) ||
                    SquadTankBridge.IsRespawningGauntletMobUnit(unit))
                    continue;
                bool isIdleFrayer = SquadTankBridge.IsExcludedNexusFrayerUnit(unit) ||
                    SquadTankBridge.ShouldSkipRegeneratingNexusFrayerUnit(unit);
                if (!IsEligibleDungeonTrashUnit(
                        isValid: true,
                        isDead: false,
                        unit.CanSelect,
                        unit.Attackable,
                        unit.IsHostile,
                        unit.Combat,
                        unit.IsFriendly,
                        unit.IsPlayer,
                        unit.IsCritter,
                        unit.IsNonCombatPet,
                        unit.ControllingPlayer != null,
                        global::Bots.DungeonBuddy.Profiles.ProfileManager.IsNpcInPullBlackspot(unit),
                        unit.Location.Distance(from),
                        radius,
                        isIdleFrayer))
                {
                    continue;
                }
                points.Add(unit.Location);
            }
            return points;
        }

        private void ClearDungeonForcedStep()
        {
            _dungeonForcedStep = WoWPoint.Zero;
            _dungeonForcedStepObjective = WoWPoint.Zero;
            _dungeonForcedStepLeaderGuid = 0;
            _dungeonForcedStepIssuedUtcMs = 0;
            _dungeonForcedStepBestDist = float.MaxValue;
            _dungeonForcedObjectiveBestDist = float.MaxValue;
            _dungeonForcedStepLastProgressUtcMs = 0;
            _dungeonForcedStepBypassTrashGrace = false;
            _dungeonForcedStepBypassIdleHostileVeto = false;
            _dungeonForcedStepWasHeldForTrash = false;
            _dungeonForcedStepMovePrecision = 0f;
            _dungeonAdvanceForcedSafetyBlockedStep = WoWPoint.Zero;
            _dungeonAdvanceForcedSafetyBlockedSinceUtcMs = 0;
        }

        private void ResetDungeonCorridorBlock()
        {
            _dungeonAdvanceBlockedSinceUtcMs = 0;
            _dungeonAdvanceBlockedMapId = 0;
            _dungeonAdvanceBlockedObjective = WoWPoint.Zero;
            _dungeonAdvanceLastHoldEvalUtcMs = 0;
            _dungeonAdvanceSafeMoveBlockedSinceUtcMs = 0;
            _dungeonAdvanceSafeMoveLastEvalUtcMs = 0;
            _dungeonAdvanceSafeMoveBlockedObjective = WoWPoint.Zero;
        }

        internal static bool IsPostGraceAdvanceHoldStalled(
            ref long holdStartedUtcMs,
            long nowUtcMs,
            long stallTimeoutMs = SquadDungeonService.DungeonStepStallTimeoutMs)
        {
            if (holdStartedUtcMs <= 0)
            {
                holdStartedUtcMs = nowUtcMs;
                return false;
            }

            if (nowUtcMs < holdStartedUtcMs || nowUtcMs - holdStartedUtcMs < stallTimeoutMs)
                return false;

            holdStartedUtcMs = 0;
            return true;
        }

        internal static bool ShouldForcePastPostGraceIdleHostileBlock(
            bool hasPullFocus,
            bool inCombat,
            bool canNavigateStep,
            SquadTankBridge.TankMoveBlockReason blockReason,
            ref long holdStartedUtcMs,
            long nowUtcMs,
            long stallTimeoutMs = SquadDungeonService.DungeonStepStallTimeoutMs)
        {
            if (hasPullFocus || inCombat || !canNavigateStep ||
                blockReason != SquadTankBridge.TankMoveBlockReason.IdleHostileOnPath)
            {
                holdStartedUtcMs = 0;
                return false;
            }

            return IsPostGraceAdvanceHoldStalled(ref holdStartedUtcMs, nowUtcMs, stallTimeoutMs);
        }

        internal static bool EvaluateDungeonCorridorBlock(
            bool bypassTrashGrace,
            bool hasTrashOnSegment,
            uint mapId,
            WoWPoint corridorObjective,
            ref uint blockedMapId,
            ref WoWPoint blockedObjective,
            ref long lastHoldEvalUtcMs,
            ref long blockedSinceUtcMs,
            long nowUtcMs,
            out bool newlyBlocked,
            out bool graceExpired,
            long blockGraceMs = DungeonAdvanceBlockMaxMs,
            long continuousEvalGapMs = DungeonCorridorInactivityResetMs)
        {
            newlyBlocked = false;
            graceExpired = false;

            if (bypassTrashGrace || !hasTrashOnSegment)
            {
                blockedSinceUtcMs = 0;
                blockedMapId = 0;
                blockedObjective = WoWPoint.Zero;
                lastHoldEvalUtcMs = 0;
                return false;
            }

            if (blockedSinceUtcMs > 0 &&
                (blockedMapId != mapId ||
                 blockedObjective.Distance(corridorObjective) > SquadDungeonService.HotspotArrivalDistance ||
                 (lastHoldEvalUtcMs > 0 && nowUtcMs - lastHoldEvalUtcMs >= continuousEvalGapMs)))
            {
                blockedSinceUtcMs = 0;
            }

            lastHoldEvalUtcMs = nowUtcMs;
            if (blockedSinceUtcMs == 0)
            {
                blockedSinceUtcMs = nowUtcMs;
                blockedMapId = mapId;
                blockedObjective = corridorObjective;
                newlyBlocked = true;
            }

            if (nowUtcMs - blockedSinceUtcMs < blockGraceMs)
                return true;

            blockedSinceUtcMs = 0;
            blockedMapId = 0;
            blockedObjective = WoWPoint.Zero;
            lastHoldEvalUtcMs = 0;
            graceExpired = true;
            return false;
        }

        private void ResetDungeonStepFailures(bool resetDoorDetour = true)
        {
            _dungeonStepFailureObjective = WoWPoint.Zero;
            _dungeonStepConsecutiveFailures = 0;
            _lastDungeonStepFailureUtcMs = 0;
            if (resetDoorDetour)
                ResetDoorDetourFailures();
        }

        private void ResetDoorDetourFailures(bool resetProbeCache = true)
        {
            _doorDetourFailureObjective = WoWPoint.Zero;
            _doorDetourMapId = 0;
            _doorDetourDoor = null;
            _doorDetourConsecutiveFailures = 0;
            _lastDoorDetourFailureUtcMs = 0;
            if (resetProbeCache)
            {
                _lastDoorProbeAttempted = false;
                _lastDoorProbeMapId = 0;
                _lastDoorProbeOrigin = WoWPoint.Zero;
                _lastDoorProbeUtcMs = 0;
                _lastDoorProbeObjective = WoWPoint.Zero;
                _lastDoorProbeStep = WoWPoint.Zero;
                _lastDoorProbeResult = null;
                _lastDoorProbeDetourAvailable = false;
            }
        }

        private void ClearDungeonAdvanceCache()
        {
            _cachedDungeonAdvanceObjective = WoWPoint.Zero;
            _cachedDungeonAdvancePath = Array.Empty<WoWPoint>();
            _lastDungeonAdvancePathUtcMs = 0;
            _lastFailedAdvanceLocation = WoWPoint.Zero;
            _lastFailedAdvanceMapId = 0;
            _lastFailedAdvanceUtcMs = 0;
            StopActiveDropJump();
        }

        private void StopActiveDropJump(bool stopMovement = true)
        {
            if (stopMovement && _activeDropJumpLaunched)
            {
                try
                {
                    WoWMovement.MoveStop(WoWMovement.MovementDirection.Forward | WoWMovement.MovementDirection.JumpAscend);
                }
                catch { }
            }
            _activeDropJumpTarget = WoWPoint.Zero;
            _activeDropJumpOrigin = WoWPoint.Zero;
            _activeDropJumpStartedUtcMs = 0;
            _activeDropJumpLaunchedUtcMs = 0;
            _activeDropJumpLaunched = false;
            _activeDropJumpReleaseAscend = false;
        }

        internal static bool ShouldRetryDropJump(WoWPoint candidateStep, WoWPoint lastFailedStep, long lastAttemptUtcMs, long nowUtcMs, long cooldownMs = 5000L)
        {
            if (lastFailedStep == WoWPoint.Zero || lastAttemptUtcMs == 0)
                return true;
            if (candidateStep.Distance(lastFailedStep) > 3.0f)
                return true;
            return nowUtcMs - lastAttemptUtcMs >= cooldownMs;
        }

        internal static bool IsDropJumpLandingNearTarget(
            WoWPoint origin,
            WoWPoint currentLocation,
            WoWPoint target,
            float minDropDelta = 3.5f,
            float maxVerticalMismatch = 3.5f,
            float maxHorizontalDistance = 10.0f)
        {
            return currentLocation.Z <= origin.Z - minDropDelta &&
                   Math.Abs(currentLocation.Z - target.Z) <= maxVerticalMismatch &&
                   currentLocation.Distance2D(target) <= maxHorizontalDistance;
        }

        private void LogSkippedDropJump(string reason, string skipReason, WoWPoint origin, WoWPoint target, long nowUtcMs)
        {
            if (skipReason == _lastDropJumpSkipLogReason &&
                target.Distance(_lastDropJumpSkipLogTarget) <= 1.0f &&
                nowUtcMs - _lastDropJumpSkipLogUtcMs < 2000L)
                return;

            _lastDropJumpSkipLogReason = skipReason;
            _lastDropJumpSkipLogTarget = target;
            _lastDropJumpSkipLogUtcMs = nowUtcMs;
            Logging.WriteDebug("[PartyGrind Dungeon] Skipped drop jump ({0}): reason={1} from={2} target={3} dz={4:F1}",
                reason, skipReason, origin, target, target.Z - origin.Z);
        }

        internal static bool HasMinimumDropDelta(WoWPoint origin, WoWPoint target, float minDropDelta = 3.5f)
        {
            return origin.Z - target.Z >= minDropDelta;
        }

        private bool TryStartValidatedDropJump(LocalPlayer me, WoWPoint advanceStep, string reason = "leader-advance")
        {
            long now = Environment.TickCount64;
            WoWPoint origin = me.Location;
            if (!HasMinimumDropDelta(origin, advanceStep))
                return false;
            if (me.Combat)
            {
                LogSkippedDropJump(reason, "combat", origin, advanceStep, now);
                return false;
            }
            if (!me.IsAlive || me.IsGhost)
            {
                LogSkippedDropJump(reason, "dead-or-ghost", origin, advanceStep, now);
                return false;
            }
            if (me.IsFalling)
            {
                LogSkippedDropJump(reason, "falling", origin, advanceStep, now);
                return false;
            }
            if (me.IsSwimming)
            {
                LogSkippedDropJump(reason, "swimming", origin, advanceStep, now);
                return false;
            }
            if (!ShouldRetryDropJump(advanceStep, _lastFailedDropJumpStep, _lastDropJumpAttemptUtcMs, now))
            {
                LogSkippedDropJump(reason, "retry-cooldown", origin, advanceStep, now);
                return false;
            }
            if (!global::Styx.Logic.Pathing.DefaultStuckHandler.TryVerifyDropLanding(origin, advanceStep, out string verifyReason))
            {
                LogSkippedDropJump(reason, verifyReason, origin, advanceStep, now);
                return false;
            }
            if (me.IsMoving)
                WoWMovement.MoveStop();
            me.SetFacing(advanceStep);
            _activeDropJumpOrigin = origin;
            _activeDropJumpTarget = advanceStep;
            _activeDropJumpStartedUtcMs = now;
            _activeDropJumpLaunchedUtcMs = 0;
            _activeDropJumpLaunched = false;
            _activeDropJumpReleaseAscend = false;
            _lastDropJumpAttemptUtcMs = now;
            _lastDropJumpSkipLogReason = string.Empty;
            _lastDropJumpSkipLogTarget = WoWPoint.Zero;
            _lastDropJumpSkipLogUtcMs = 0;
            _dropJumpTicked = true;
            Logging.WriteDebug("[PartyGrind Dungeon] Executing validated drop jump ({0}) from {1} to {2} (dz={3:F1})",
                reason, origin, advanceStep, advanceStep.Z - origin.Z);
            return true;
        }

        private bool TryTickActiveDropJump(LocalPlayer me)
        {
            if (_activeDropJumpTarget == WoWPoint.Zero)
                return false;

            if (me.Combat || !me.IsAlive || me.IsGhost)
            {
                StopActiveDropJump();
                return false;
            }

            long now = Environment.TickCount64;
            if (!_activeDropJumpLaunched)
            {
                if (WoWMathHelper.IsFacing(me.Location, me.Rotation, _activeDropJumpTarget, WoWMathHelper.DegreesToRadians(30f)))
                {
                    _activeDropJumpLaunched = true;
                    _activeDropJumpLaunchedUtcMs = now;
                    _activeDropJumpOrigin = me.Location;
                    _dropJumpTicked = true;
                    WoWMovement.Move(WoWMovement.MovementDirection.Forward | WoWMovement.MovementDirection.JumpAscend);
                    return true;
                }
                if (now - _activeDropJumpStartedUtcMs >= 750L)
                {
                    Logging.WriteDebug("[PartyGrind Dungeon] Drop jump turn timed out toward {0}", _activeDropJumpTarget);
                    _lastFailedDropJumpStep = _activeDropJumpTarget;
                    _lastDropJumpAttemptUtcMs = now;
                    StopActiveDropJump();
                    return false;
                }
                me.SetFacing(_activeDropJumpTarget);
                _dropJumpTicked = true;
                return true;
            }

            long elapsed = now - _activeDropJumpLaunchedUtcMs;
            if (elapsed >= 150L && !_activeDropJumpReleaseAscend)
            {
                WoWMovement.MoveStop(WoWMovement.MovementDirection.JumpAscend);
                _activeDropJumpReleaseAscend = true;
            }

            if (!me.IsFalling && me.Location.Z <= _activeDropJumpOrigin.Z - 3.5f)
            {
                if (IsDropJumpLandingNearTarget(_activeDropJumpOrigin, me.Location, _activeDropJumpTarget))
                {
                    Logging.WriteDebug("[PartyGrind Dungeon] Drop jump completed from {0} to {1}", _activeDropJumpOrigin, me.Location);
                    _lastFailedDropJumpStep = WoWPoint.Zero;
                    ClearDungeonAdvanceCache();
                    return true;
                }

                Logging.WriteDebug("[PartyGrind Dungeon] Drop jump missed landing target {0} (landed={1})",
                    _activeDropJumpTarget, me.Location);
                _lastFailedDropJumpStep = _activeDropJumpTarget;
                _lastDropJumpAttemptUtcMs = now;
                StopActiveDropJump();
                return false;
            }

            if (elapsed >= 1800L)
            {
                Logging.WriteDebug("[PartyGrind Dungeon] Drop jump timed out from {0} toward {1} (current={2})",
                    _activeDropJumpOrigin, _activeDropJumpTarget, me.Location);
                _lastFailedDropJumpStep = _activeDropJumpTarget;
                _lastDropJumpAttemptUtcMs = now;
                StopActiveDropJump();
                return false;
            }

            WoWMovement.Move(WoWMovement.MovementDirection.Forward);
            _dropJumpTicked = true;
            return true;
        }

        internal const float DungeonStepArrivalMaxVerticalDelta = 6.0f;

        internal static bool HasReachedDungeonStep(WoWPoint current, WoWPoint step, float precision, WoWPoint objective = default)
        {
            if (step == WoWPoint.Zero)
                return false;
            if (objective != WoWPoint.Zero && step.Distance(objective) <= SquadDungeonService.HotspotArrivalDistance)
                return current.Distance(step) <= precision;
            return current.Distance2D(step) <= precision &&
                   MathF.Abs(current.Z - step.Z) <= DungeonStepArrivalMaxVerticalDelta;
        }

        internal static float ComputeDungeonStepDistance(WoWPoint current, WoWPoint step, WoWPoint objective = default)
        {
            if (step == WoWPoint.Zero)
                return float.MaxValue;
            if (objective != WoWPoint.Zero && step.Distance(objective) <= SquadDungeonService.HotspotArrivalDistance)
                return current.Distance(step);
            return MathF.Abs(current.Z - step.Z) <= DungeonStepArrivalMaxVerticalDelta
                ? current.Distance2D(step)
                : current.Distance(step);
        }

        internal static bool EvaluateDungeonStepProgress(
            float currentStepDistance,
            float currentObjectiveDistance,
            ref float bestStepDistance,
            ref float bestObjectiveDistance,
            ref long lastProgressUtcMs,
            long nowUtcMs,
            long stallTimeoutMs = SquadDungeonService.DungeonStepStallTimeoutMs,
            float minProgressYards = SquadDungeonService.DungeonStepMinProgressYards)
        {
            bool progressed = bestStepDistance == float.MaxValue ||
                              currentStepDistance <= bestStepDistance - minProgressYards ||
                              (currentObjectiveDistance < float.MaxValue && bestObjectiveDistance == float.MaxValue) ||
                              (currentObjectiveDistance < float.MaxValue &&
                               currentObjectiveDistance <= bestObjectiveDistance - minProgressYards);
            if (progressed)
            {
                if (currentStepDistance < bestStepDistance)
                    bestStepDistance = currentStepDistance;
                if (currentObjectiveDistance < bestObjectiveDistance)
                    bestObjectiveDistance = currentObjectiveDistance;
                lastProgressUtcMs = nowUtcMs;
                return false;
            }

            return lastProgressUtcMs > 0 && nowUtcMs - lastProgressUtcMs >= stallTimeoutMs;
        }

        internal static bool RecordDungeonStepFailure(
            WoWPoint objective,
            ref WoWPoint failureObjective,
            ref int consecutiveFailures,
            ref long lastFailureUtcMs,
            long nowUtcMs,
            int maxFailures = SquadDungeonService.DungeonStepMaxConsecutiveFailures,
            long failureCooldownMs = 500L)
        {
            if (objective == WoWPoint.Zero)
                return false;

            if (failureObjective == WoWPoint.Zero ||
                failureObjective.Distance(objective) > SquadDungeonService.HotspotArrivalDistance)
            {
                failureObjective = objective;
                consecutiveFailures = 0;
                lastFailureUtcMs = 0;
            }

            if (lastFailureUtcMs > 0 && nowUtcMs - lastFailureUtcMs < failureCooldownMs)
                return false;

            lastFailureUtcMs = nowUtcMs;
            consecutiveFailures++;
            if (consecutiveFailures < maxFailures)
                return false;

            consecutiveFailures = 0;
            lastFailureUtcMs = 0;
            failureObjective = WoWPoint.Zero;
            return true;
        }

        internal static bool ShouldEscalateDoorDetourFailure(
            uint mapId,
            SquadDungeonService.ClosedDoorObstacleCandidate door,
            WoWPoint objective,
            ref uint trackedMapId,
            ref SquadDungeonService.ClosedDoorObstacleCandidate? trackedDoor,
            ref WoWPoint failureObjective,
            ref int consecutiveFailures,
            ref long lastFailureUtcMs,
            long nowUtcMs,
            ref bool detourAvailable)
        {
            if (!detourAvailable)
                return false;

            bool sameDoor = trackedMapId == mapId &&
                trackedDoor.HasValue &&
                trackedDoor.Value.Entry == door.Entry &&
                trackedDoor.Value.Location.Distance(door.Location) <= 1.0f;
            bool sameObjectiveCell = failureObjective != WoWPoint.Zero &&
                objective != WoWPoint.Zero &&
                SquadDungeonService.QuantizeNavPoint(mapId, failureObjective) ==
                SquadDungeonService.QuantizeNavPoint(mapId, objective);
            if (!sameDoor || !sameObjectiveCell)
            {
                trackedMapId = mapId;
                trackedDoor = door;
                failureObjective = objective;
                consecutiveFailures = 0;
                lastFailureUtcMs = 0;
                return false;
            }

            if (!RecordDungeonStepFailure(
                    objective,
                    ref failureObjective,
                    ref consecutiveFailures,
                    ref lastFailureUtcMs,
                    nowUtcMs))
            {
                return false;
            }

            detourAvailable = false;
            return true;
        }

        private void SyncDungeonForcedStepObjective(WoWPoint objective)
        {
            if (_dungeonForcedStep == WoWPoint.Zero)
                return;
            if (objective == WoWPoint.Zero || objective != _dungeonForcedStepObjective)
                ClearDungeonForcedStep();
        }

        private void HandleFailedDungeonStep(WoWPoint step, WoWPoint objective, uint mapId, long nowUtcMs)
        {
            WoWPoint cachedObjective = _cachedDungeonAdvanceObjective;
            WoWPoint[] cachedPath = _cachedDungeonAdvancePath;
            ClearDungeonForcedStep();
            _cachedDungeonAdvanceObjective = objective;
            _cachedDungeonAdvancePath = Array.Empty<WoWPoint>();
            _lastDungeonAdvancePathUtcMs = nowUtcMs;
            if (StyxWoW.Me?.IsMoving == true)
                WoWMovement.MoveStop();
            Navigator.Clear();

            WoWPoint meLocation = StyxWoW.Me?.Location ?? WoWPoint.Zero;
            var blockingDoor = default(SquadDungeonService.ClosedDoorObstacleCandidate?);
            bool detourAvailable = false;
            bool ranDoorProbe = false;
            if (meLocation != WoWPoint.Zero && (step != WoWPoint.Zero || objective != WoWPoint.Zero))
            {
                bool probeOnCooldown = _lastDoorProbeAttempted &&
                    _lastDoorProbeUtcMs > 0 &&
                    nowUtcMs - _lastDoorProbeUtcMs < DoorProbeCooldownMs &&
                    _lastDoorProbeMapId == mapId &&
                    _lastDoorProbeOrigin != WoWPoint.Zero &&
                    _lastDoorProbeOrigin.Distance(meLocation) <= 1.5f &&
                    _lastDoorProbeObjective == objective &&
                    (_lastDoorProbeStep == step ||
                     (_lastDoorProbeStep != WoWPoint.Zero && step != WoWPoint.Zero && _lastDoorProbeStep.Distance(step) <= 0.25f)) &&
                    (!_lastDoorProbeResult.HasValue ||
                     _dungeon.IsObservedClosedDoorActive(mapId, _lastDoorProbeResult.Value, nowUtcMs));
                if (probeOnCooldown)
                {
                    blockingDoor = _lastDoorProbeResult;
                    detourAvailable = _lastDoorProbeDetourAvailable;
                }
                else
                {
                    ranDoorProbe = true;
                    _lastDoorProbeAttempted = true;
                    _lastDoorProbeMapId = mapId;
                    _lastDoorProbeOrigin = meLocation;
                    _lastDoorProbeUtcMs = nowUtcMs;
                    _lastDoorProbeObjective = objective;
                    _lastDoorProbeStep = step;
                    var candidateDoors = SquadDungeonService.CollectClosedNonOpenableDoors(meLocation);
                    if (SquadDungeonService.HasCandidateClosedDoorWithinReach(meLocation, candidateDoors))
                    {
                        WoWPoint[] remainingPath = Array.Empty<WoWPoint>();
                        if (step != WoWPoint.Zero && meLocation.Distance(step) > 0.25f)
                        {
                            remainingPath = Navigator.GeneratePath(meLocation, step);
                            if (remainingPath.Length == 0 || remainingPath[^1].Distance(step) > 0.25f)
                                remainingPath = SquadDungeonService.GetRemainingCachedPathToStep(meLocation, step, cachedPath);
                        }

                        WoWPoint[]? remainingObjectivePath = null;
                        WoWPoint[]? fallbackObjectivePath = null;
                        if (objective != WoWPoint.Zero)
                        {
                            WoWPoint[] generatedObjectivePath = Navigator.GeneratePath(meLocation, objective);
                            if (generatedObjectivePath.Length > 0 &&
                                (generatedObjectivePath[^1].Distance(objective) <= SquadDungeonService.HotspotArrivalDistance ||
                                 SquadDungeonService.HasUsablePathDirection(meLocation, generatedObjectivePath)))
                            {
                                remainingObjectivePath = generatedObjectivePath;
                                if (generatedObjectivePath[^1].Distance(objective) > SquadDungeonService.HotspotArrivalDistance &&
                                    cachedObjective == objective &&
                                    cachedPath.Length >= 2)
                                {
                                    fallbackObjectivePath = SquadDungeonService.GetRemainingCachedPathToObjective(meLocation, objective, cachedPath);
                                }
                            }
                            else if (cachedObjective == objective && cachedPath.Length >= 2)
                            {
                                remainingObjectivePath = SquadDungeonService.GetRemainingCachedPathToObjective(meLocation, objective, cachedPath);
                            }
                        }

                        blockingDoor = _dungeon.TryRecordBlockingClosedDoor(
                            mapId,
                            meLocation,
                            step,
                            objective,
                            remainingPath,
                            nowUtcMs,
                            out detourAvailable,
                            objectivePathPoints: remainingObjectivePath,
                            precollectedDoors: candidateDoors,
                            fallbackObjectivePathPoints: fallbackObjectivePath);
                    }
                    _lastDoorProbeResult = blockingDoor;
                    _lastDoorProbeDetourAvailable = detourAvailable;
                }
            }

            if (blockingDoor.HasValue)
            {
                bool escalatedToBlacklist = ShouldEscalateDoorDetourFailure(
                    mapId,
                    blockingDoor.Value,
                    objective,
                    ref _doorDetourMapId,
                    ref _doorDetourDoor,
                    ref _doorDetourFailureObjective,
                    ref _doorDetourConsecutiveFailures,
                    ref _lastDoorDetourFailureUtcMs,
                    nowUtcMs,
                    ref detourAvailable);
                if (escalatedToBlacklist)
                    _dungeon.RecordClosedDoorObjectiveBlacklist(mapId, blockingDoor.Value, objective, step, nowUtcMs);

                ResetDungeonStepFailures(resetDoorDetour: !detourAvailable);
                _cachedDungeonAdvanceObjective = WoWPoint.Zero;
                _lastDungeonAdvancePathUtcMs = 0;

                if (!detourAvailable &&
                    (SquadDungeonService.ShouldClearBlacklistedHotspotPoi(BotPoi.Current.Type, BotPoi.Current.Location, objective) ||
                     SquadDungeonService.ShouldClearBlacklistedHotspotPoi(BotPoi.Current.Type, BotPoi.Current.Location, step)))
                {
                    BotPoi.Clear("Blacklisted unreachable dungeon hotspot");
                }

                if (ranDoorProbe || escalatedToBlacklist)
                {
                    string doorName = string.IsNullOrWhiteSpace(blockingDoor.Value.Name) ? "Door" : blockingDoor.Value.Name;
                    if (detourAvailable)
                    {
                        Logging.Write("[PartyGrind Dungeon] Blocked by closed door {0} (entry {1}) near ({2:F1},{3:F1},{4:F1}); rerouting around obstacle toward ({5:F1},{6:F1},{7:F1}) on map {8}",
                            doorName,
                            blockingDoor.Value.Entry,
                            blockingDoor.Value.Location.X,
                            blockingDoor.Value.Location.Y,
                            blockingDoor.Value.Location.Z,
                            objective.X,
                            objective.Y,
                            objective.Z,
                            mapId);
                    }
                    else
                    {
                        Logging.Write("[PartyGrind Dungeon] Blocked by closed door {0} (entry {1}) near ({2:F1},{3:F1},{4:F1}); blacklisted advance target ({5:F1},{6:F1},{7:F1}) on map {8} for {9}s",
                            doorName,
                            blockingDoor.Value.Entry,
                            blockingDoor.Value.Location.X,
                            blockingDoor.Value.Location.Y,
                            blockingDoor.Value.Location.Z,
                            objective.X,
                            objective.Y,
                            objective.Z,
                            mapId,
                            SquadDungeonService.DoorBlockedStepBlacklistCooldownMs / 1000L);
                    }
                }
                return;
            }

            if (_doorDetourMapId == mapId &&
                _doorDetourDoor.HasValue &&
                _doorDetourFailureObjective != WoWPoint.Zero &&
                objective != WoWPoint.Zero &&
                SquadDungeonService.QuantizeNavPoint(mapId, _doorDetourFailureObjective) ==
                SquadDungeonService.QuantizeNavPoint(mapId, objective) &&
                _dungeon.IsObservedClosedDoorActive(mapId, _doorDetourDoor.Value, nowUtcMs))
            {
                bool activeDetour = true;
                var ownedDoor = _doorDetourDoor.Value;
                if (ShouldEscalateDoorDetourFailure(
                    mapId,
                    ownedDoor,
                    objective,
                    ref _doorDetourMapId,
                    ref _doorDetourDoor,
                    ref _doorDetourFailureObjective,
                    ref _doorDetourConsecutiveFailures,
                    ref _lastDoorDetourFailureUtcMs,
                    nowUtcMs,
                    ref activeDetour))
                {
                    _dungeon.RecordClosedDoorObjectiveBlacklist(mapId, ownedDoor, objective, step, nowUtcMs);
                    ResetDungeonStepFailures();
                    _cachedDungeonAdvanceObjective = WoWPoint.Zero;
                    _lastDungeonAdvancePathUtcMs = 0;

                    if (SquadDungeonService.ShouldClearBlacklistedHotspotPoi(BotPoi.Current.Type, BotPoi.Current.Location, objective) ||
                        SquadDungeonService.ShouldClearBlacklistedHotspotPoi(BotPoi.Current.Type, BotPoi.Current.Location, step))
                    {
                        BotPoi.Clear("Blacklisted unreachable dungeon hotspot");
                    }

                    string doorName = string.IsNullOrWhiteSpace(ownedDoor.Name) ? "Door" : ownedDoor.Name;
                    Logging.Write("[PartyGrind Dungeon] Blocked by closed door {0} (entry {1}) near ({2:F1},{3:F1},{4:F1}); blacklisted advance target ({5:F1},{6:F1},{7:F1}) on map {8} for {9}s",
                        doorName,
                        ownedDoor.Entry,
                        ownedDoor.Location.X,
                        ownedDoor.Location.Y,
                        ownedDoor.Location.Z,
                        objective.X,
                        objective.Y,
                        objective.Z,
                        mapId,
                        SquadDungeonService.DoorBlockedStepBlacklistCooldownMs / 1000L);
                    return;
                }
            }
            else
            {
                ResetDoorDetourFailures(resetProbeCache: false);
            }

            bool shouldBlacklist = RecordDungeonStepFailure(
                objective,
                ref _dungeonStepFailureObjective,
                ref _dungeonStepConsecutiveFailures,
                ref _lastDungeonStepFailureUtcMs,
                nowUtcMs);
            if (shouldBlacklist)
            {
                if (objective != WoWPoint.Zero)
                    _dungeon.BlacklistDungeonNavigationPoint(mapId, objective, nowUtcMs);
                if (step != WoWPoint.Zero &&
                    step.Distance(objective) > SquadDungeonService.HotspotArrivalDistance &&
                    (meLocation == WoWPoint.Zero || step.Distance(meLocation) > 3.0f))
                    _dungeon.BlacklistDungeonNavigationPoint(mapId, step, nowUtcMs);

                _lastUnreachableBlacklistMapId = mapId;
                _lastUnreachableBlacklistUtcMs = nowUtcMs;
                if (meLocation != WoWPoint.Zero)
                {
                    _lastFailedAdvanceLocation = meLocation;
                    _lastFailedAdvanceMapId = mapId;
                    _lastFailedAdvanceUtcMs = nowUtcMs;
                }

                if (SquadDungeonService.ShouldClearBlacklistedHotspotPoi(BotPoi.Current.Type, BotPoi.Current.Location, objective) ||
                    SquadDungeonService.ShouldClearBlacklistedHotspotPoi(BotPoi.Current.Type, BotPoi.Current.Location, step))
                {
                    BotPoi.Clear("Blacklisted unreachable dungeon hotspot");
                }

                if (meLocation != WoWPoint.Zero && StyxWoW.IsInWorld)
                    LogNearbyDoorsForFailedStep(meLocation);

                float stepDist = meLocation != WoWPoint.Zero && step != WoWPoint.Zero ? meLocation.Distance(step) : -1f;
                float stepDz = meLocation != WoWPoint.Zero && step != WoWPoint.Zero ? step.Z - meLocation.Z : 0f;
                Logging.WriteDebug("[PartyGrind Dungeon] Blacklisted unreachable advance target ({0:F1},{1:F1},{2:F1}) on map {3} for {4}s (from=({5:F1},{6:F1},{7:F1}) step=({8:F1},{9:F1},{10:F1}) stepDist={11:F1} dz={12:F1})",
                    objective.X, objective.Y, objective.Z, mapId, SquadDungeonService.DungeonStepBlacklistCooldownMs / 1000L,
                    meLocation.X, meLocation.Y, meLocation.Z, step.X, step.Y, step.Z, stepDist, stepDz);
            }
        }

        private static void LogNearbyDoorsForFailedStep(WoWPoint meLocation)
        {
            try
            {
                foreach (var go in ObjectManager.GetObjectsOfType<WoWGameObject>())
                {
                    if (go == null || !go.IsValid || go.SubType != WoWGameObjectType.Door)
                        continue;
                    if (meLocation.Distance2D(go.Location) > SquadDungeonService.DoorPlayerMaxDistance ||
                        MathF.Abs(meLocation.Z - go.Location.Z) > SquadDungeonService.DoorCorridorHeightTolerance)
                        continue;

                    bool canUse = false;
                    bool canUseNow = false;
                    try { canUse = go.CanUse(); } catch { }
                    try { canUseNow = go.CanUseNow(); } catch { }
                    Logging.WriteDebug(
                        "[PartyGrind Dungeon] Nearby door on failed step: entry={0} name={1} dist={2:F2} dist2D={3:F2} dz={4:F2} state={5} flags={6} inRange={7} canUse={8} canUseNow={9}",
                        go.Entry,
                        go.Name ?? string.Empty,
                        meLocation.Distance(go.Location),
                        meLocation.Distance2D(go.Location),
                        MathF.Abs(meLocation.Z - go.Location.Z),
                        go.State,
                        go.Flags,
                        go.WithinInteractRange,
                        canUse,
                        canUseNow);
                }
            }
            catch
            {
            }
        }

        private MoveResult IssueDungeonForcedStep(
            WoWPoint step,
            WoWPoint objective,
            ulong leaderGuid,
            long nowUtcMs,
            bool bypassTrashGrace = false,
            bool bypassIdleHostileVeto = false)
        {
            var me = StyxWoW.Me;
            if (me == null)
                return MoveResult.Failed;

            float stepPrecision = Math.Min(Navigator.PathPrecision, DungeonForcedStepArrivalDistance);
            if (HasReachedDungeonStep(me.Location, step, stepPrecision, objective))
            {
                ClearDungeonForcedStep();
                ResetDungeonStepFailures();
                return MoveResult.ReachedDestination;
            }

            MoveResult result = Navigator.MoveTo(step, stepPrecision, "Advancing through dungeon");
            if (result == MoveResult.ReachedDestination &&
                objective != WoWPoint.Zero &&
                me.Location.Distance(objective) > SquadDungeonService.HotspotArrivalDistance &&
                ComputeDungeonStepDistance(me.Location, step, objective) > 0.75f)
            {
                stepPrecision = 0.75f;
                result = Navigator.MoveTo(step, stepPrecision, "Advancing through dungeon");
            }
            if (result == MoveResult.PathGenerationFailed || result == MoveResult.Failed)
            {
                HandleFailedDungeonStep(step, objective, me.MapId, nowUtcMs);
                return result;
            }

            if (result == MoveResult.ReachedDestination)
            {
                if (objective != WoWPoint.Zero &&
                    me.Location.Distance(objective) > SquadDungeonService.HotspotArrivalDistance &&
                    !HasReachedDungeonStep(me.Location, step, stepPrecision, objective))
                {
                    HandleFailedDungeonStep(step, objective, me.MapId, nowUtcMs);
                    return MoveResult.Failed;
                }

                ClearDungeonForcedStep();
                ResetDungeonStepFailures();
                return result;
            }

            _dungeonForcedStep = step;
            _dungeonForcedStepObjective = objective;
            _dungeonForcedStepLeaderGuid = leaderGuid;
            _dungeonForcedStepIssuedUtcMs = nowUtcMs;
            _dungeonForcedStepBestDist = ComputeDungeonStepDistance(me.Location, step, objective);
            _dungeonForcedObjectiveBestDist = objective != WoWPoint.Zero ? me.Location.Distance(objective) : float.MaxValue;
            _dungeonForcedStepLastProgressUtcMs = nowUtcMs;
            _dungeonForcedStepBypassTrashGrace = bypassTrashGrace;
            _dungeonForcedStepBypassIdleHostileVeto = bypassIdleHostileVeto;
            _dungeonForcedStepMovePrecision = stepPrecision;
            _lastIssuedDungeonStepMapId = me.MapId;
            _lastIssuedDungeonStep = step;
            _lastIssuedDungeonStepObjective = objective;
            _lastIssuedDungeonStepUtcMs = nowUtcMs;
            return result;
        }

        private void ResetDungeonDownhillRecovery(bool clearLastStep)
        {
            _activeDownhillRecoveryTarget = WoWPoint.Zero;
            _activeDownhillRecoveryStartedUtcMs = 0L;
            _activeDownhillRecoveryLastProgressUtcMs = 0L;
            _activeDownhillRecoveryBestDist = float.MaxValue;
            if (clearLastStep)
            {
                _lastIssuedDungeonStepMapId = 0U;
                _lastIssuedDungeonStep = WoWPoint.Zero;
                _lastIssuedDungeonStepObjective = WoWPoint.Zero;
                _lastIssuedDungeonStepUtcMs = 0L;
            }
        }

        internal static bool ShouldAllowForcedStepPathUnavailableMidDrop(
            WoWPoint currentLocation,
            WoWPoint activeStep,
            SquadTankBridge.TankMoveBlockReason blockReason,
            bool hasActivePath,
            bool remainingPathSafeFromIdleHostiles,
            bool isFalling = false)
        {
            if (blockReason != SquadTankBridge.TankMoveBlockReason.PathUnavailable ||
                !hasActivePath ||
                !remainingPathSafeFromIdleHostiles)
                return false;
            float minDrop = isFalling ? 1.5f : 3.5f;
            float maxDrop = isFalling ? DeepVerticalDropMaxDelta : 15f;
            float drop = currentLocation.Z - activeStep.Z;
            return drop >= minDrop && drop <= maxDrop && currentLocation.Distance2D(activeStep) <= 20f;
        }

        internal static bool ShouldPreserveForcedStepObjectiveDuringUnreachableDrop(
            WoWPoint nextDungeonPt,
            WoWPoint forcedStep,
            WoWPoint forcedStepObjective,
            WoWPoint unreachableBossObjective,
            WoWPoint currentLocation,
            bool isFalling,
            bool hasRecentBlacklist)
        {
            if (hasRecentBlacklist ||
                nextDungeonPt != WoWPoint.Zero ||
                unreachableBossObjective == WoWPoint.Zero ||
                forcedStep == WoWPoint.Zero ||
                forcedStepObjective == WoWPoint.Zero)
                return false;
            if (forcedStepObjective.Distance(unreachableBossObjective) > 1.0f)
                return false;
            float drop = currentLocation.Z - forcedStep.Z;
            if (isFalling)
                return drop <= DeepVerticalDropMaxDelta;
            return drop >= 1.5f && drop <= 15f && currentLocation.Distance2D(forcedStep) <= 20f;
        }

        internal static WoWPoint TrySelectVerticalDropVertex(
            WoWPoint origin,
            IReadOnlyList<WoWPoint> path,
            int firstOverBudgetIndex,
            Func<WoWPoint, bool> isEligible,
            float minDropDelta = 3.5f,
            float maxDropDelta = DeepVerticalDropMaxDelta,
            float maxHorizontalDistance = 20f)
        {
            if (origin == WoWPoint.Zero || path == null || path.Count == 0 || firstOverBudgetIndex < 0)
                return WoWPoint.Zero;

            int checkedVertices = 0;
            for (int i = firstOverBudgetIndex; i < path.Count && checkedVertices < 2; i++)
            {
                WoWPoint wp = path[i];
                if (wp == WoWPoint.Zero)
                    continue;
                checkedVertices++;
                float drop = origin.Z - wp.Z;
                if (drop < minDropDelta || drop > maxDropDelta)
                    continue;
                if (origin.Distance2D(wp) > maxHorizontalDistance)
                    continue;
                if (isEligible(wp))
                    return wp;
            }
            return WoWPoint.Zero;
        }

        internal static WoWPoint SelectFollowerDownhillBreadcrumb(
            WoWPoint meLocation,
            WoWPoint targetLocation,
            IReadOnlyList<SquadBreadcrumb>? breadcrumbs,
            uint mapId,
            long nowUtcMs,
            Func<WoWPoint, bool> isEligible,
            long maxAgeMs = ClearedCorridorBreadcrumbMaxAgeMs,
            float minDropDelta = 1.5f,
            float maxDropDelta = 15f,
            float maxHorizontalDistance = 20f)
        {
            if (meLocation == WoWPoint.Zero || targetLocation == WoWPoint.Zero || breadcrumbs == null || breadcrumbs.Count == 0)
                return WoWPoint.Zero;

            int latestGeneration = int.MinValue;
            for (int i = 0; i < breadcrumbs.Count; i++)
            {
                SquadBreadcrumb bc = breadcrumbs[i];
                if (bc.MapId == mapId && bc.RouteGeneration > latestGeneration)
                    latestGeneration = bc.RouteGeneration;
            }
            if (latestGeneration == int.MinValue)
                return WoWPoint.Zero;

            float meToTarget = meLocation.Distance(targetLocation);
            var candidates = new List<(WoWPoint Point, float Dist)>();
            for (int i = 0; i < breadcrumbs.Count; i++)
            {
                SquadBreadcrumb bc = breadcrumbs[i];
                if (bc.MapId != mapId || bc.RouteGeneration != latestGeneration)
                    continue;
                if (bc.TimestampUtcMs > 0L && nowUtcMs > bc.TimestampUtcMs &&
                    nowUtcMs - bc.TimestampUtcMs > maxAgeMs)
                    continue;
                var pt = new WoWPoint(bc.X, bc.Y, bc.Z);
                float drop = meLocation.Z - pt.Z;
                if (drop < minDropDelta || drop > maxDropDelta)
                    continue;
                if (meLocation.Distance2D(pt) > maxHorizontalDistance)
                    continue;
                float dist = meLocation.Distance(pt);
                if (dist <= 2.0f)
                    continue;
                if (pt.Distance(targetLocation) >= meToTarget)
                    continue;
                candidates.Add((pt, dist));
            }

            candidates.Sort((a, b) => a.Dist.CompareTo(b.Dist));
            for (int i = 0; i < candidates.Count; i++)
            {
                if (isEligible(candidates[i].Point))
                    return candidates[i].Point;
            }
            return WoWPoint.Zero;
        }

        internal static bool CanFallBackToClickToMoveDownhill(float dropDelta) =>
            dropDelta >= 1.5f && dropDelta < 3.5f;

        private static bool IsRecoveryLegSafeFromIdleHostiles(
            WoWPoint from,
            IReadOnlyList<WoWPoint> path,
            WoWPoint? landingPoint = null) =>
            IsRecoveryLegSafeFromIdleHostiles(from, path, out _, landingPoint);

        private static bool IsRecoveryLegSafeFromIdleHostiles(
            WoWPoint from,
            IReadOnlyList<WoWPoint> path,
            out string? blockerDiag,
            WoWPoint? landingPoint = null)
        {
            blockerDiag = null;
            if (path.Count == 0)
            {
                blockerDiag = "empty-path";
                return false;
            }
            var idleUnits = SquadTankBridge.GetIdleHostileUnits(
                0UL,
                0UL,
                SquadTankBridge.ShouldExcludeIdleUnitFromTankMoveSafety("advance", isRegeneratingFrayer: true));
            float clearance = SquadTankBridge.GetTankMoveClearance("advance");
            foreach (var unit in idleUnits)
            {
                if (!SquadTankBridge.IsPathSafeFromSingleHostile(from, path, unit.Location, clearance))
                {
                    blockerDiag = $"{unit.Name}:{unit.Entry}@{unit.Location} dist2d={from.Distance2D(unit.Location):F1} dz={unit.Location.Z - from.Z:F1} mode=path";
                    return false;
                }
                if (landingPoint.HasValue &&
                    !SquadTankBridge.IsPointSafeFromSingleHostile(landingPoint.Value, unit.Location, clearance, from))
                {
                    blockerDiag = $"{unit.Name}:{unit.Entry}@{unit.Location} dist2d={landingPoint.Value.Distance2D(unit.Location):F1} dz={unit.Location.Z - landingPoint.Value.Z:F1} mode=landing";
                    return false;
                }
            }
            return true;
        }

        internal static bool EvaluateStrandedDownhillEligibility(
            uint mapId,
            WoWPoint currentLocation,
            uint lastStepMapId,
            WoWPoint lastStep,
            WoWPoint lastStepObjective,
            WoWPoint unreachableObjective,
            long lastStepIssuedUtcMs,
            long nowUtcMs,
            long lastAttemptUtcMs,
            out string rejectReason,
            long maxAgeMs = 60000L,
            long cooldownMs = 8000L)
        {
            if (lastStep == WoWPoint.Zero)
            {
                rejectReason = "no-last-step";
                return false;
            }
            if (lastStepMapId != mapId || unreachableObjective == WoWPoint.Zero)
            {
                rejectReason = "wrong-map";
                return false;
            }
            if (lastStepObjective == WoWPoint.Zero || lastStepObjective.Distance(unreachableObjective) > 1.0f)
            {
                rejectReason = "objective-mismatch";
                return false;
            }
            if (lastStepIssuedUtcMs <= 0L || nowUtcMs < lastStepIssuedUtcMs || nowUtcMs - lastStepIssuedUtcMs > maxAgeMs)
            {
                rejectReason = "expired";
                return false;
            }
            if (lastAttemptUtcMs > 0L && nowUtcMs - lastAttemptUtcMs < cooldownMs)
            {
                rejectReason = "cooldown";
                return false;
            }
            float drop = currentLocation.Z - lastStep.Z;
            if (drop < 1.5f || drop > 15f)
            {
                rejectReason = "dz-out-of-range";
                return false;
            }
            if (currentLocation.Distance2D(lastStep) > 20f)
            {
                rejectReason = "dist2d-too-far";
                return false;
            }
            if (currentLocation.Distance(lastStep) <= 2.0f)
            {
                rejectReason = "too-close";
                return false;
            }
            rejectReason = "ok";
            return true;
        }

        internal static bool CanAttemptStrandedDownhillStepRecovery(
            uint mapId,
            WoWPoint currentLocation,
            uint lastStepMapId,
            WoWPoint lastStep,
            WoWPoint lastStepObjective,
            WoWPoint unreachableObjective,
            long lastStepIssuedUtcMs,
            long nowUtcMs,
            long lastAttemptUtcMs,
            long maxAgeMs = 60000L,
            long cooldownMs = 8000L) =>
            EvaluateStrandedDownhillEligibility(
                mapId,
                currentLocation,
                lastStepMapId,
                lastStep,
                lastStepObjective,
                unreachableObjective,
                lastStepIssuedUtcMs,
                nowUtcMs,
                lastAttemptUtcMs,
                out _,
                maxAgeMs,
                cooldownMs);

        private void LogThrottledMidDropReject(string reason, long nowUtcMs, string format, params object[] args)
        {
            if (reason == _lastMidDropRejectLogReason && nowUtcMs - _lastMidDropRejectLogUtcMs < 2000L)
                return;
            _lastMidDropRejectLogReason = reason;
            _lastMidDropRejectLogUtcMs = nowUtcMs;
            DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(format, args));
        }

        private void LogThrottledDownhillReject(string reason, long nowUtcMs, string format, params object[] args)
        {
            if (reason == _lastDownhillRejectLogReason && nowUtcMs - _lastDownhillRejectLogUtcMs < 2000L)
                return;
            _lastDownhillRejectLogReason = reason;
            _lastDownhillRejectLogUtcMs = nowUtcMs;
            DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(format, args));
        }

        private void LogThrottledFollowerDownhillReject(string reason, long nowUtcMs, string format, params object[] args)
        {
            if (reason == _lastFollowerDownhillRejectLogReason && nowUtcMs - _lastFollowerDownhillRejectLogUtcMs < 2000L)
                return;
            _lastFollowerDownhillRejectLogReason = reason;
            _lastFollowerDownhillRejectLogUtcMs = nowUtcMs;
            DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(format, args));
        }

        private bool TryTickActiveDownhillRecovery(LocalPlayer me, long now)
        {
            if (_activeDownhillRecoveryTarget == WoWPoint.Zero)
                return false;

            if (me.Combat || !me.IsAlive || me.IsGhost)
            {
                ResetDungeonDownhillRecovery(clearLastStep: false);
                return false;
            }

            float downDist = me.Location.Distance(_activeDownhillRecoveryTarget);
            if (downDist <= 2.5f || me.Location.Z <= _activeDownhillRecoveryTarget.Z + 1.0f)
            {
                if (me.IsMoving)
                    WoWMovement.MoveStop();
                ResetDungeonDownhillRecovery(clearLastStep: true);
                return true;
            }
            if (now - _activeDownhillRecoveryStartedUtcMs >= 4000L ||
                now - _activeDownhillRecoveryLastProgressUtcMs >= 3000L)
            {
                if (me.IsMoving)
                    WoWMovement.MoveStop();
                ResetDungeonDownhillRecovery(clearLastStep: true);
                return true;
            }
            if (downDist <= _activeDownhillRecoveryBestDist - 0.5f)
            {
                _activeDownhillRecoveryBestDist = downDist;
                _activeDownhillRecoveryLastProgressUtcMs = now;
            }
            if (!me.IsMoving)
                WoWMovement.ClickToMove(_activeDownhillRecoveryTarget);
            return true;
        }

        private bool TryAttemptFollowerBreadcrumbDownhillRecovery(
            LocalPlayer me,
            WoWPoint tankLocation,
            IReadOnlyList<SquadBreadcrumb>? breadcrumbs,
            Func<WoWPoint, bool> isSafePoint,
            long wallClockNowUtcMs,
            long now)
        {
            if (_lastDownhillRecoveryAttemptUtcMs > 0L && now - _lastDownhillRecoveryAttemptUtcMs < 8000L)
                return false;

            WoWPoint resolvedTarget = WoWPoint.Zero;
            string lastSnapDiag = "-";
            string lastBlockerDiag = "-";
            string lastRejectReason = "no-breadcrumb-candidate";
            WoWPoint picked = SelectFollowerDownhillBreadcrumb(
                me.Location,
                tankLocation,
                breadcrumbs,
                me.MapId,
                wallClockNowUtcMs,
                bc =>
                {
                    if (!global::Styx.Logic.Pathing.DefaultStuckHandler.TrySnapPointToMesh(
                            bc, 0.5f, 3.5f, 1.5f, out WoWPoint snapped, out string snapDiag))
                    {
                        lastSnapDiag = snapDiag;
                        lastRejectReason = "snap-failed";
                        return false;
                    }
                    lastSnapDiag = snapDiag;
                    float snappedDz = me.Location.Z - snapped.Z;
                    if (snappedDz < 1.5f || snappedDz > 15f)
                    {
                        lastRejectReason = "snapped-dz-out-of-range";
                        return false;
                    }
                    if (me.Location.Distance2D(snapped) > 20f || me.Location.Distance(snapped) <= 2.0f)
                    {
                        lastRejectReason = "snapped-dist-out-of-range";
                        return false;
                    }
                    if (!Navigator.CanNavigateFully(snapped, tankLocation))
                    {
                        lastRejectReason = "tank-not-navigable";
                        return false;
                    }
                    if (!isSafePoint(snapped))
                    {
                        lastRejectReason = "unsafe-point";
                        return false;
                    }
                    if (!IsRecoveryLegSafeFromIdleHostiles(me.Location, new[] { snapped }, out string? blockerDiag, snapped))
                    {
                        lastBlockerDiag = blockerDiag ?? "-";
                        lastRejectReason = "idle-hostile";
                        return false;
                    }
                    resolvedTarget = snapped;
                    return true;
                });

            if (picked == WoWPoint.Zero || resolvedTarget == WoWPoint.Zero)
            {
                LogThrottledFollowerDownhillReject(
                    lastRejectReason,
                    now,
                    "[Dungeon Diagnostic] follower-downhill-reject character={0} reason={1} pos={2} tank={3} snapDiag={4} blocker={5}",
                    me.Name ?? string.Empty, lastRejectReason, me.Location, tankLocation, lastSnapDiag, lastBlockerDiag);
                return false;
            }

            float resolvedDz = me.Location.Z - resolvedTarget.Z;
            if (resolvedDz >= 3.5f)
            {
                if (!me.IsFalling && !me.IsSwimming)
                    _lastDownhillRecoveryAttemptUtcMs = now;
                return TryStartValidatedDropJump(me, resolvedTarget, "follower-breadcrumb-drop");
            }
            if (CanFallBackToClickToMoveDownhill(resolvedDz))
            {
                _lastDownhillRecoveryAttemptUtcMs = now;
                _activeDownhillRecoveryTarget = resolvedTarget;
                _activeDownhillRecoveryStartedUtcMs = now;
                _activeDownhillRecoveryLastProgressUtcMs = now;
                _activeDownhillRecoveryBestDist = me.Location.Distance(resolvedTarget);
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                    "[Dungeon Diagnostic] follower-downhill-recovery character={0} pos={1} target={2} dz={3:F1} dist2d={4:F1} snapDiag={5}",
                    me.Name ?? string.Empty, me.Location, resolvedTarget, resolvedDz, me.Location.Distance2D(resolvedTarget), lastSnapDiag));
                WoWMovement.ClickToMove(resolvedTarget);
                return true;
            }
            return false;
        }

        private bool DungeonForcedStepActive(ulong leaderGuid, long nowUtcMs)
        {
            if (_dungeonForcedStep == WoWPoint.Zero)
                return false;

            var me = StyxWoW.Me;
            float arrivalDist = _dungeonForcedStepMovePrecision > 0f
                ? _dungeonForcedStepMovePrecision
                : DungeonForcedStepArrivalDistance;
            bool arrived = me != null && HasReachedDungeonStep(me.Location, _dungeonForcedStep, arrivalDist, _dungeonForcedStepObjective);
            long maxStepMs = me != null && me.IsFalling ? DungeonForcedStepFallingMaxMs : DungeonForcedStepMaxMs;
            bool stale = me == null ||
                         leaderGuid != _dungeonForcedStepLeaderGuid ||
                         nowUtcMs - _dungeonForcedStepIssuedUtcMs > maxStepMs ||
                         arrived;
            if (!stale)
                return true;

            ClearDungeonForcedStep();
            if (arrived)
                ResetDungeonStepFailures();
            return false;
        }

        internal static bool HasStablePlayerDescriptors(bool isInGame, bool isInWorld, int level, WoWPowerType powerType) =>
            isInGame && isInWorld && level > 0 && level <= 255 && WoWUnit.IsSupportedPowerType(powerType);

        private static bool AreLocalDescriptorsStable()
        {
            if (!StyxWoW.IsInGame || !StyxWoW.IsInWorld)
                return false;
            var me = StyxWoW.Me;
            if (me == null)
                return false;
            return HasStablePlayerDescriptors(true, true, me.Level, me.PowerType);
        }

        internal static bool IsTransientWorldTransition(bool isInWorld, long mapChangeUtcMs, long nowUtcMs) =>
            !isInWorld || (mapChangeUtcMs > 0 && nowUtcMs - mapChangeUtcMs < WorldTransitionGraceMs);

        internal static bool IsTransientWorldTransition(bool isInWorld, long mapChangeUtcMs, long nowUtcMs, bool descriptorsStable) =>
            IsTransientWorldTransition(isInWorld, mapChangeUtcMs, nowUtcMs) || !descriptorsStable;

        internal static bool CanReadLiveUnitAuras(bool isInWorld, bool inWorldTransition) =>
            isInWorld && !inWorldTransition;

        internal static bool IsSameMapForNavigation(uint localMapId, uint targetMapId) =>
            localMapId == targetMapId;

        internal static float ComputeGhostPortalProgressDistance(
            WoWPoint currentLocation,
            WoWPoint entranceLocation,
            IReadOnlyList<WoWPoint>? remainingPath)
        {
            if (remainingPath == null || remainingPath.Count == 0)
                return currentLocation.Distance(entranceLocation);

            float total = 0f;
            WoWPoint prev = currentLocation;
            bool visitedWaypoint = false;
            for (int i = 0; i < remainingPath.Count; i++)
            {
                WoWPoint wp = remainingPath[i];
                if (wp == WoWPoint.Zero)
                    continue;
                total += prev.Distance(wp);
                prev = wp;
                visitedWaypoint = true;
            }

            return visitedWaypoint ? total + prev.Distance(entranceLocation) : currentLocation.Distance(entranceLocation);
        }

        internal static bool ShouldResetGhostApproachProgress(WoWPoint previousStageTarget, WoWPoint nextStageTarget) =>
            previousStageTarget != WoWPoint.Empty &&
            previousStageTarget != WoWPoint.Zero &&
            nextStageTarget.Distance(previousStageTarget) > 2f;

        internal static bool ShouldUseFlyingGhostApproach(
            bool isFlyingCorpseRun,
            bool isGhost,
            bool canFly,
            bool isAirborne,
            uint mapId)
        {
            return isFlyingCorpseRun &&
                   isGhost &&
                   (isAirborne || canFly) &&
                   (mapId == 530U || mapId == 571U);
        }

        internal static bool EvaluateGhostPortalProgress(
            float progressDistance,
            bool hasRoutePath,
            int routeGeneration,
            ref int bestRouteGeneration,
            ref float bestRouteDistance,
            ref float bestStraightDistance,
            ref long lastProgressUtcMs,
            long nowUtcMs,
            long stallWindowMs = GhostPortalStallWindowMs,
            float minProgressYards = GhostPortalProgressMinYards)
        {
            if (hasRoutePath)
            {
                if (routeGeneration != bestRouteGeneration)
                {
                    bool improvedAcrossReplan = bestRouteDistance != float.MaxValue &&
                                                progressDistance <= bestRouteDistance - minProgressYards;
                    bestRouteGeneration = routeGeneration;
                    bestRouteDistance = progressDistance;
                    if (lastProgressUtcMs == 0 || improvedAcrossReplan)
                    {
                        lastProgressUtcMs = nowUtcMs;
                        return false;
                    }

                    return nowUtcMs - lastProgressUtcMs >= stallWindowMs;
                }

                return EvaluateGhostPortalProgress(
                    progressDistance,
                    ref bestRouteDistance,
                    ref lastProgressUtcMs,
                    nowUtcMs,
                    stallWindowMs,
                    minProgressYards);
            }

            if (bestStraightDistance == float.MaxValue && bestRouteDistance != float.MaxValue)
            {
                bestStraightDistance = progressDistance;
                return lastProgressUtcMs > 0 && nowUtcMs - lastProgressUtcMs >= stallWindowMs;
            }

            return EvaluateGhostPortalProgress(
                progressDistance,
                ref bestStraightDistance,
                ref lastProgressUtcMs,
                nowUtcMs,
                stallWindowMs,
                minProgressYards);
        }

        internal static bool EvaluateGhostPortalProgress(
            float entranceDistance,
            ref float bestEntranceDistance,
            ref long lastProgressUtcMs,
            long nowUtcMs,
            long stallWindowMs = GhostPortalStallWindowMs,
            float minProgressYards = GhostPortalProgressMinYards)
        {
            if (bestEntranceDistance == float.MaxValue ||
                entranceDistance <= bestEntranceDistance - minProgressYards)
            {
                bestEntranceDistance = entranceDistance;
                lastProgressUtcMs = nowUtcMs;
                return false;
            }

            if (lastProgressUtcMs == 0)
            {
                lastProgressUtcMs = nowUtcMs;
                return false;
            }

            return nowUtcMs - lastProgressUtcMs >= stallWindowMs;
        }

        internal static bool IsUnitAllowedByTargetingFilter(
            ulong unitGuid,
            bool unitInCombat,
            IReadOnlyCollection<ulong>? activeTargetListGuids)
        {
            if (unitGuid == 0UL)
                return false;
            if (!unitInCombat || activeTargetListGuids == null || activeTargetListGuids.Count == 0)
                return true;
            return activeTargetListGuids.Contains(unitGuid);
        }

        internal static bool ShouldDeferRest(bool hostileAggroNearby, bool hostileInMeleeRange, bool partyMemberInCombat) =>
            partyMemberInCombat || hostileAggroNearby || hostileInMeleeRange;

        private static bool IsTargetProtectedForPullFocus(ulong unitGuid, ulong existingFocusGuid = 0UL) =>
            unitGuid != 0 &&
            (SquadPrePullCrowdControl.IsTargetReservedForPrePullCc(unitGuid, existingFocusGuid) ||
             SquadCombatCrowdControl.IsTargetReservedForCombatCc(unitGuid, existingFocusGuid));

        internal static bool IsNonThreateningDungeonRestNpc(bool dungeonMode, uint mapId, uint entry,
            bool isHorde, bool inCombat, bool targetingSquad) =>
            dungeonMode && mapId == UtgardeKeepMapId && entry == DarkRangerMarrahEntry && isHorde &&
            !inCombat && !targetingSquad;

        internal static bool IsNonThreateningDungeonRestNpc(bool dungeonMode, uint mapId, uint entry,
            bool isHorde, bool inCombat, bool targetingSquad, NpcFlags npcFlags, WoWUnitReaction myReaction)
        {
            if (!dungeonMode || inCombat || targetingSquad)
                return false;
            if (IsNonThreateningDungeonRestNpc(dungeonMode, mapId, entry, isHorde, inCombat, targetingSquad))
                return true;

            const NpcFlags nonCombatNpcFlags =
                NpcFlags.Gossip | NpcFlags.QuestGiver | NpcFlags.Trainer | NpcFlags.TrainerClass |
                NpcFlags.TrainerProfession | NpcFlags.Vendor | NpcFlags.VendorAmmo | NpcFlags.VendorFood |
                NpcFlags.VendorPoison | NpcFlags.VendorReagent | NpcFlags.Repair | NpcFlags.FlightMaster |
                NpcFlags.Innkeeper | NpcFlags.Banker;
            return (npcFlags & nonCombatNpcFlags) != 0 && myReaction >= WoWUnitReaction.Neutral;
        }

        private static float LowestPartyManaPercent(SquadLeaderState? leader)
        {
            if (leader?.Members == null)
                return 100f;

            float healerLowest = 100f;
            float anyLowest = 100f;
            bool sawHealer = false;

            foreach (var member in leader.Members)
            {
                if (!member.IsConnected || member.IsDead || member.IsGhost)
                    continue;
                bool usesMana = member.PowerType == WoWPowerType.Mana || member.Class == WoWClass.Druid;
                if (!usesMana)
                    continue;

                float percent = member.Class == WoWClass.Druid && member.ManaPercent > 0f ? member.ManaPercent : member.PowerPercent;
                if (percent < anyLowest)
                    anyLowest = percent;

                if (member.Role == SquadRole.Healer || member.Role == SquadRole.HybridOffHeal)
                {
                    sawHealer = true;
                    if (percent < healerLowest)
                        healerLowest = percent;
                }
            }

            return sawHealer ? healerLowest : anyLowest;
        }

        internal static void RecordRecentAdvanceOrigin(
            List<WoWPoint> origins,
            WoWPoint origin,
            int maxCount = 8,
            float minSpacingYards = 12f)
        {
            if (origin == WoWPoint.Zero)
                return;
            if (origins.Count > 0 && origins[origins.Count - 1].Distance(origin) < minSpacingYards)
                return;
            origins.Add(origin);
            while (origins.Count > maxCount)
                origins.RemoveAt(0);
        }

        internal static bool ShouldKeepUnreachableRecovery(
            float currentDistance,
            ref float bestDistance,
            ref long lastProgressUtcMs,
            long recoveryStartedUtcMs,
            long nowUtcMs,
            float arrivalDistance = 3.0f,
            float minProgressYards = 1.5f,
            long stallTimeoutMs = 8000L,
            long maxTotalMs = 30000L)
        {
            if (currentDistance <= arrivalDistance)
                return false;
            if (nowUtcMs - recoveryStartedUtcMs >= maxTotalMs)
                return false;
            if (bestDistance == float.MaxValue || currentDistance <= bestDistance - minProgressYards)
            {
                bestDistance = currentDistance;
                lastProgressUtcMs = nowUtcMs;
                return true;
            }
            return nowUtcMs - lastProgressUtcMs < stallTimeoutMs;
        }

        internal static WoWPoint TrySelectUnreachableRecoveryPoint(
            WoWPoint meLocation,
            IReadOnlyList<WoWPoint> recentOrigins,
            long lastRecoveryUtcMs,
            long nowUtcMs,
            Func<WoWPoint, bool> canNavigate,
            long cooldownMs = 8000L,
            float minDistanceYards = 10f,
            WoWPoint? failedLocation = null,
            bool preferClosest = false)
        {
            if (meLocation == WoWPoint.Zero || recentOrigins == null || recentOrigins.Count == 0)
                return WoWPoint.Zero;
            if (lastRecoveryUtcMs > 0 && nowUtcMs - lastRecoveryUtcMs < cooldownMs)
                return WoWPoint.Zero;

            WoWPoint anchor = failedLocation.HasValue && failedLocation.Value != WoWPoint.Zero
                ? failedLocation.Value
                : meLocation;
            WoWPoint best = WoWPoint.Zero;
            float bestDist = preferClosest ? float.MaxValue : -1f;
            for (int i = 0; i < recentOrigins.Count; i++)
            {
                WoWPoint candidate = recentOrigins[i];
                if (candidate == WoWPoint.Zero || meLocation.Distance(candidate) < minDistanceYards)
                    continue;
                float distFromAnchor = anchor.Distance(candidate);
                if (distFromAnchor < minDistanceYards)
                    continue;
                if (preferClosest ? distFromAnchor >= bestDist : distFromAnchor <= bestDist)
                    continue;
                if (canNavigate(candidate))
                {
                    best = candidate;
                    bestDist = distFromAnchor;
                }
            }

            return best;
        }

        internal static bool ShouldIgnoreUnitForRestGate(
            bool isExcludedNexusFrayer,
            bool isTrivialDungeonSwarm,
            bool inCombat,
            bool targetingSquad) =>
            isExcludedNexusFrayer || (isTrivialDungeonSwarm && !inCombat && !targetingSquad);

        private static void HostilesNearbyForRest(out bool aggro, out bool inMeleeRange,
            out WoWUnit? nearestThreat, out float nearestDistance)
        {
            aggro = false;
            inMeleeRange = false;
            nearestThreat = null;
            nearestDistance = float.MaxValue;
            var me = StyxWoW.Me;
            if (me == null)
                return;

            foreach (var unit in ObjectManager.CachedUnits)
            {
                if (unit == null || !unit.IsValid || unit.Dead ||
                    ShouldIgnoreUnitForRestGate(
                        SquadTankBridge.IsExcludedNexusFrayerUnit(unit),
                        SquadTankBridge.IsTrivialDungeonSwarmUnit(unit),
                        unit.Combat,
                        unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet))
                    continue;
                if (!unit.Attackable || unit.IsFriendly || unit.IsPlayer || unit.IsCritter || unit.IsNonCombatPet)
                    continue;
                if (unit.ControllingPlayer != null)
                    continue;

                float distance = unit.Location.Distance(me.Location);
                if (distance > RestThreatRadius)
                    continue;
                bool unitCombat = unit.Combat;
                bool targetingParty = unit.IsTargetingMyPartyMember || (unitCombat && unit.CurrentTargetGuid == me.Guid);
                if (IsNonThreateningDungeonRestNpc(
                        SquadContext.IsDungeonModeActive, me.MapId, unit.Entry, me.IsHorde, unitCombat,
                        targetingParty || unit.IsTargetingMeOrPet, (NpcFlags)unit.NpcFlags, unit.MyReaction))
                {
                    if (RestNpcDiagnostic.TryAcquire(Environment.TickCount64))
                        DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                            "[Dungeon Rest Gate] ignored-quest-npc owner={0} map={1} npc={2}:{3} entry={4} distance={5:F1} combat={6} target={7} npcFlags={8} faction={9} myReaction={10} otherReaction={11}",
                            me.Name, me.MapId, unit.Name, unit.Guid, unit.Entry, distance, unitCombat, unit.CurrentTargetGuid,
                            unit.NpcFlags, unit.FactionId, unit.MyReaction, unit.OtherReaction));
                    continue;
                }
                bool melee = distance <= RestMeleeThreatRadius;
                inMeleeRange |= melee;
                aggro |= targetingParty;
                if ((melee || targetingParty) && distance < nearestDistance)
                {
                    nearestThreat = unit;
                    nearestDistance = distance;
                }
            }
        }

        private void StopMovementUnlessDungeonForcedStep(ulong leaderGuid, long nowUtcMs)
        {
            if (DungeonForcedStepActive(leaderGuid, nowUtcMs))
                return;

            var me = StyxWoW.Me;
            if (me != null && me.IsMoving)
                WoWMovement.MoveStop();
        }

        internal const float BossReadinessMaxVerticalDelta = 15f;

        internal static bool IsWithinBossReadinessDistance(WoWPoint point, WoWPoint bossLocation) =>
            MathF.Abs(point.Z - bossLocation.Z) <= BossReadinessMaxVerticalDelta &&
            point.Distance(bossLocation) <= 40f;

        internal static bool AreLivingMembersHealthyAndGathered(
            float localTankHpPercent,
            WoWPoint localTankPos,
            uint localMapId,
            IReadOnlyList<SquadMemberSummary>? members,
            float maxGatherDistance)
        {
            if (localTankHpPercent < SquadTankBridge.SlagPushThroughMinMemberHpPercent ||
                members == null ||
                members.Count == 0)
                return false;

            foreach (var member in members)
            {
                if (!member.IsConnected || member.IsDead || member.IsGhost)
                    continue;
                if (!member.HasTelemetry || member.MapId != localMapId)
                    return false;
                if (member.HealthPercent < SquadTankBridge.SlagPushThroughMinMemberHpPercent)
                    return false;
                if (localTankPos.Distance(new WoWPoint(member.X, member.Y, member.Z)) > maxGatherDistance)
                    return false;
            }

            return true;
        }

        internal static bool ShouldPushThroughRespawningGauntlet(
            bool isDungeon,
            bool isTankLeader,
            uint mapId,
            uint? currentBossEntry,
            float meZ,
            int engagedEnemyCount,
            bool allEngagedAreGauntletMobs,
            bool allLivingMembersHealthyAndGathered) =>
            SquadTankBridge.IsRespawningGauntletCorridor(isDungeon, mapId, meZ, currentBossEntry) &&
            isTankLeader &&
            engagedEnemyCount > 0 &&
            engagedEnemyCount < SquadTankBridge.SlagPushThroughMaxEngagedEnemies &&
            allEngagedAreGauntletMobs &&
            allLivingMembersHealthyAndGathered;

        private static void ScanEngagedEnemiesForGauntlet(
            HashSet<ulong> memberGuids,
            out int engagedCount,
            out bool allSlag)
        {
            engagedCount = 0;
            allSlag = true;
            foreach (var unit in ObjectManager.CachedUnits)
            {
                if (unit == null || !unit.IsValid || unit.Dead || !unit.Attackable || unit.IsFriendly ||
                    unit.IsPlayer || unit.IsPet || unit.IsCritter || unit.IsNonCombatPet || unit.ControllingPlayer != null)
                    continue;

                bool engaged = unit.Combat || unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet ||
                               (unit.CurrentTargetGuid != 0UL && memberGuids.Contains(unit.CurrentTargetGuid));
                if (!engaged)
                    continue;

                engagedCount++;
                if (unit.Entry != SquadTankBridge.SlagEntry)
                {
                    allSlag = false;
                    return;
                }
            }
        }

        private static bool? ObserveGauntletOnlyCombatTick(
            SquadMemberState leaderLocal,
            IReadOnlyList<SquadConnectedMemberSnapshot> connectedClients)
        {
            if (!StyxWoW.IsInWorld || StyxWoW.Me == null)
                return false;

            uint? currentBossEntry = global::Bots.DungeonBuddy.BossManager.CurrentBoss?.Entry;
            if (!SquadTankBridge.IsRespawningGauntletCorridor(true, leaderLocal.MapId, leaderLocal.Z, currentBossEntry))
                return false;

            var memberGuids = new HashSet<ulong>(SquadContext.GetKnownMemberGuids());
            if (leaderLocal.Guid != 0UL)
                memberGuids.Add(leaderLocal.Guid);

            var leaderPos = new WoWPoint(leaderLocal.X, leaderLocal.Y, leaderLocal.Z);
            foreach (var snap in connectedClients)
            {
                if (!snap.IsConnected || snap.LatestState == null)
                    continue;

                var state = snap.LatestState;
                if (state.Guid != 0UL)
                    memberGuids.Add(state.Guid);

                if (SquadPrePullCrowdControl.CountsAsActiveCombat(state.IsInCombat, state.PrePullCcTargetGuid) &&
                    (state.MapId != leaderLocal.MapId ||
                     leaderPos.Distance(new WoWPoint(state.X, state.Y, state.Z)) > 60f))
                {
                    return false;
                }
            }

            ScanEngagedEnemiesForGauntlet(memberGuids, out int engagedCount, out bool allSlag);
            if (!allSlag)
                return false;
            return engagedCount == 0 ? null : true;
        }

        private static bool IsRespawningGauntletPushThroughActive(
            LocalPlayer me,
            SquadSettings settings,
            SquadLeaderState? leader)
        {
            if (!SquadContext.IsDungeonModeActive ||
                !SquadDungeonService.IsInDungeonMap(me) ||
                settings.Role != SquadRole.TankLeader ||
                (leader != null && leader.EffectiveTankGuid != 0 && leader.EffectiveTankGuid != me.Guid))
                return false;

            uint? currentBossEntry = global::Bots.DungeonBuddy.BossManager.CurrentBoss?.Entry;
            if (!SquadTankBridge.IsRespawningGauntletCorridor(true, me.MapId, me.Z, currentBossEntry))
                return false;

            float maxGatherDistance = settings.MaxPullGatherDistance + PullGatherDistanceHysteresis;
            bool healthyAndGathered = AreLivingMembersHealthyAndGathered(
                (float)me.HealthPercent,
                me.Location,
                me.MapId,
                leader?.Members,
                maxGatherDistance);
            if (!healthyAndGathered)
                return false;

            var memberGuids = new HashSet<ulong>(SquadContext.GetKnownMemberGuids());
            memberGuids.Add(me.Guid);
            ScanEngagedEnemiesForGauntlet(memberGuids, out int engagedCount, out bool allSlag);

            return ShouldPushThroughRespawningGauntlet(
                isDungeon: true,
                isTankLeader: true,
                me.MapId,
                currentBossEntry,
                me.Z,
                engagedCount,
                allSlag,
                healthyAndGathered);
        }

        internal static WoWPoint ResolveAcceptedGauntletDestination(
            WoWPoint requestedStep,
            float pathPrecision,
            bool hasActivePathAfter,
            WoWPoint navDestAfter,
            bool ctmIsMoveAfter,
            WoWPoint ctmClickPosAfter,
            WoWPoint previousActiveDestination,
            WoWPoint previousOwnedDestination)
        {
            float matchTolerance = Math.Max(pathPrecision, 1f);
            WoWPoint activeDest = hasActivePathAfter && navDestAfter != WoWPoint.Zero
                ? navDestAfter
                : (ctmIsMoveAfter && ctmClickPosAfter != WoWPoint.Zero ? ctmClickPosAfter : WoWPoint.Zero);
            if (activeDest == WoWPoint.Zero)
                return previousOwnedDestination;

            bool alreadyOwned = previousOwnedDestination != WoWPoint.Zero &&
                                activeDest.Distance(previousOwnedDestination) <= 1f;
            bool matchesRequest = activeDest.Distance(requestedStep) <= matchTolerance;
            bool replacedOtherPath = previousActiveDestination == WoWPoint.Zero ||
                                     activeDest.Distance(previousActiveDestination) > 0.05f;
            if (alreadyOwned || (matchesRequest && (replacedOtherPath || activeDest.Distance(requestedStep) <= 0.05f)))
                return activeDest;

            return previousOwnedDestination;
        }

        private void CancelOwnedGauntletAdvance(LocalPlayer me)
        {
            if (_lastGauntletAdvanceDestination == WoWPoint.Zero)
                return;

            WoWPoint ownedDestination = _lastGauntletAdvanceDestination;
            _lastGauntletAdvanceDestination = WoWPoint.Zero;

            bool navMatches = Navigator.HasActivePath && Navigator.Destination.Distance(ownedDestination) <= 1f;
            var ctm = WoWMovement.ClickToMoveInfo;
            bool ctmMatches = ctm.Type == WoWMovement.ClickToMoveType.Move && ctm.ClickPos.Distance(ownedDestination) <= 1f;
            if (!navMatches && !ctmMatches)
                return;

            if (Navigator.HasActivePath)
                Navigator.Clear();
            if (me.IsMoving)
                WoWMovement.MoveStop();
        }

        private bool TryAdvanceThroughRespawningGauntlet(LocalPlayer me, long now)
        {
            WoWPoint nextDungeonPt = _dungeon.ComputeLeaderNextDungeonPoint();
            if (nextDungeonPt == WoWPoint.Zero || me.Location.Distance(nextDungeonPt) <= SquadDungeonService.HotspotArrivalDistance)
            {
                CancelOwnedGauntletAdvance(me);
                return false;
            }

            if (_cachedDungeonAdvanceObjective != nextDungeonPt ||
                _cachedDungeonAdvancePath.Length == 0 ||
                now - _lastDungeonAdvancePathUtcMs >= DungeonAdvancePathRefreshMs)
            {
                _cachedDungeonAdvanceObjective = nextDungeonPt;
                _cachedDungeonAdvancePath = Navigator.GeneratePath(me.Location, nextDungeonPt);
                _lastDungeonAdvancePathUtcMs = now;
            }

            var trashPoints = CollectDungeonTrashPoints(me.Location, DungeonTrashScanRadius);
            WoWPoint advanceStep = SquadDungeonService.ResolvePolylineAdvanceStep(
                me.Location,
                _cachedDungeonAdvancePath,
                nextDungeonPt,
                trashPoints);
            if (advanceStep == WoWPoint.Zero ||
                !SquadTankBridge.EvaluateSafeTankMove(advanceStep, 0UL, "advance", out _))
            {
                CancelOwnedGauntletAdvance(me);
                return false;
            }

            var ctmBefore = WoWMovement.ClickToMoveInfo;
            WoWPoint previousActiveDestination = Navigator.HasActivePath && Navigator.Destination != WoWPoint.Zero
                ? Navigator.Destination
                : (ctmBefore.Type == WoWMovement.ClickToMoveType.Move && ctmBefore.ClickPos != WoWPoint.Zero
                    ? ctmBefore.ClickPos
                    : WoWPoint.Zero);
            WoWPoint previousOwnedDestination = _lastGauntletAdvanceDestination;
            float precision = Math.Min(Navigator.PathPrecision, DungeonForcedStepArrivalDistance);
            MoveResult result = Navigator.MoveTo(advanceStep, precision, "Pushing through respawning gauntlet");
            if (result == MoveResult.Failed || result == MoveResult.PathGenerationFailed)
            {
                CancelOwnedGauntletAdvance(me);
                _cachedDungeonAdvancePath = Array.Empty<WoWPoint>();
                _lastDungeonAdvancePathUtcMs = 0L;
                return false;
            }

            if (result == MoveResult.ReachedDestination)
            {
                CancelOwnedGauntletAdvance(me);
                _lastDungeonAdvancePathUtcMs = 0L;
                return false;
            }

            var ctmAfter = WoWMovement.ClickToMoveInfo;
            WoWPoint activeDestAfter = Navigator.HasActivePath && Navigator.Destination != WoWPoint.Zero
                ? Navigator.Destination
                : (ctmAfter.Type == WoWMovement.ClickToMoveType.Move && ctmAfter.ClickPos != WoWPoint.Zero
                    ? ctmAfter.ClickPos
                    : WoWPoint.Zero);
            _lastGauntletAdvanceDestination = ResolveAcceptedGauntletDestination(
                advanceStep,
                Navigator.PathPrecision,
                Navigator.HasActivePath,
                Navigator.Destination,
                ctmAfter.Type == WoWMovement.ClickToMoveType.Move,
                ctmAfter.ClickPos,
                previousActiveDestination,
                previousOwnedDestination);
            if (_lastGauntletAdvanceDestination == WoWPoint.Zero || activeDestAfter != _lastGauntletAdvanceDestination)
            {
                bool reusedMatchingPath = activeDestAfter != WoWPoint.Zero &&
                                          activeDestAfter.Distance(advanceStep) <= Math.Max(Navigator.PathPrecision, 1f) &&
                                          SquadTankBridge.EvaluateSafeTankMove(activeDestAfter, 0UL, "advance", out _);
                if (!reusedMatchingPath)
                    return false;
                _lastGauntletAdvanceDestination = activeDestAfter;
            }

            SquadPartySyncService.LogAction("Dungeon: pushing through respawning Slag");
            return true;
        }

        internal static bool ShouldSkipBossPrePullBarrier(uint mapId) =>
            mapId == SquadTankBridge.VioletHoldMapId;

        private static bool IsBossPullBlocked(SquadSettings settings, SquadLeaderState? leader, LocalPlayer me)
        {
            if (leader?.BotMode != SquadBotMode.Dungeon || !SquadDungeonService.IsInDungeonMap(me) ||
                ShouldSkipBossPrePullBarrier(me.MapId))
                return false;

            var currentBoss = global::Bots.DungeonBuddy.BossManager.CurrentBoss;
            if (currentBoss == null || currentBoss.IsDead)
                return false;

            var bossUnit = currentBoss.ToWoWUnit();
            WoWPoint bossLocation = bossUnit is { IsValid: true, IsAlive: true }
                ? bossUnit.Location
                : (global::Bots.DungeonBuddy.Profiles.ProfileManager.CurrentProfile?.BossEncounters
                    .FirstOrDefault(b => b.Entry == currentBoss.Entry)?.Location ?? WoWPoint.Zero);

            if (bossLocation == WoWPoint.Zero)
                return false;

            var pullPosition = me.Location;
            if (leader.EffectiveTankGuid != 0 && leader.EffectiveTankGuid != me.Guid &&
                ObjectManager.GetObjectByGuid<WoWPlayer>(leader.EffectiveTankGuid) is { IsValid: true, IsAlive: true } tank)
                pullPosition = tank.Location;

            float distToBoss = float.MaxValue;
            if (IsWithinBossReadinessDistance(pullPosition, bossLocation))
                distToBoss = pullPosition.Distance(bossLocation);
            WoWUnit? firstTarget = Targeting.Instance.FirstUnit;
            if (firstTarget is { IsValid: true, IsAlive: true } &&
                IsWithinBossReadinessDistance(firstTarget.Location, bossLocation))
            {
                distToBoss = Math.Min(distToBoss, firstTarget.Location.Distance(bossLocation));
            }
            if (distToBoss > 40f)
                return false;

            return SquadDungeonService.IsBossPrePullBarrierBlocking(settings, leader, distToBoss);
        }

        private void ClearIdlePullCommit()
        {
            if (_pullCommittedGuid == 0)
                return;

            var committed = ObjectManager.GetObjectByGuid<WoWUnit>(_pullCommittedGuid);
            if (committed == null || !committed.IsValid || (!committed.Combat && !committed.IsTargetingMyPartyMember))
                ClearPullCommit();
        }

        internal static bool IsEligiblePullCandidateDistance(double distance)
        {
            return distance <= PullCandidateMaxDistance;
        }

        internal static bool IsEligiblePullCandidateDistance(double distance, uint mapId)
        {
            float limit = mapId == SquadTankBridge.VioletHoldMapId
                ? VioletHoldPullCandidateMaxDistance
                : PullCandidateMaxDistance;
            return distance <= limit;
        }

        internal static bool ShouldRetainCombatFocus(
            ulong currentFocusGuid,
            ulong candidateFocusGuid,
            bool currentFocusActiveInCombat,
            bool candidateTargetsHealer,
            bool currentTargetsHealer,
            long focusChangedUtcMs,
            long nowUtcMs)
        {
            return ShouldRetainCombatFocus(
                currentFocusGuid,
                candidateFocusGuid,
                currentFocusActiveInCombat,
                candidateTargetsHealer,
                currentTargetsHealer,
                candidateIsBoss: false,
                currentIsBoss: false,
                focusChangedUtcMs,
                nowUtcMs);
        }

        internal static bool ShouldRetainCombatFocus(
            ulong currentFocusGuid,
            ulong candidateFocusGuid,
            bool currentFocusActiveInCombat,
            bool candidateTargetsHealer,
            bool currentTargetsHealer,
            bool candidateIsBoss,
            bool currentIsBoss,
            long focusChangedUtcMs,
            long nowUtcMs) =>
            ShouldRetainCombatFocus(
                currentFocusGuid,
                candidateFocusGuid,
                currentFocusActiveInCombat,
                candidateTargetsHealer,
                currentTargetsHealer,
                candidateIsBoss,
                currentIsBoss,
                focusChangedUtcMs,
                nowUtcMs,
                candidateIsDeprioritizedFrayer: false,
                currentIsDeprioritizedFrayer: false);

        internal static bool ShouldRetainCombatFocus(
            ulong currentFocusGuid,
            ulong candidateFocusGuid,
            bool currentFocusActiveInCombat,
            bool candidateTargetsHealer,
            bool currentTargetsHealer,
            bool candidateIsBoss,
            bool currentIsBoss,
            long focusChangedUtcMs,
            long nowUtcMs,
            bool candidateIsDeprioritizedFrayer,
            bool currentIsDeprioritizedFrayer) =>
            ShouldRetainCombatFocus(
                currentFocusGuid,
                candidateFocusGuid,
                currentFocusActiveInCombat,
                candidateTargetsHealer,
                currentTargetsHealer,
                candidateIsBoss,
                currentIsBoss,
                focusChangedUtcMs,
                nowUtcMs,
                candidateIsDeprioritizedFrayer,
                currentIsDeprioritizedFrayer,
                candidateIsPriorityTarget: false,
                currentIsPriorityTarget: false);

        internal static bool ShouldRetainCombatFocus(
            ulong currentFocusGuid,
            ulong candidateFocusGuid,
            bool currentFocusActiveInCombat,
            bool candidateTargetsHealer,
            bool currentTargetsHealer,
            bool candidateIsBoss,
            bool currentIsBoss,
            long focusChangedUtcMs,
            long nowUtcMs,
            bool candidateIsDeprioritizedFrayer,
            bool currentIsDeprioritizedFrayer,
            bool candidateIsPriorityTarget,
            bool currentIsPriorityTarget) =>
            ShouldRetainCombatFocus(
                currentFocusGuid,
                candidateFocusGuid,
                currentFocusActiveInCombat,
                candidateTargetsHealer,
                currentTargetsHealer,
                candidateIsBoss,
                currentIsBoss,
                focusChangedUtcMs,
                nowUtcMs,
                candidateIsDeprioritizedFrayer,
                currentIsDeprioritizedFrayer,
                candidateIsPriorityTarget,
                currentIsPriorityTarget,
                candidateIsEnemyHealer: false,
                currentIsEnemyHealer: false);

        internal static bool ShouldRetainCombatFocus(
            ulong currentFocusGuid,
            ulong candidateFocusGuid,
            bool currentFocusActiveInCombat,
            bool candidateTargetsHealer,
            bool currentTargetsHealer,
            bool candidateIsBoss,
            bool currentIsBoss,
            long focusChangedUtcMs,
            long nowUtcMs,
            bool candidateIsDeprioritizedFrayer,
            bool currentIsDeprioritizedFrayer,
            bool candidateIsPriorityTarget,
            bool currentIsPriorityTarget,
            bool candidateIsEnemyHealer,
            bool currentIsEnemyHealer,
            bool candidateIsNamedEnemyHealer = true)
        {
            if (currentFocusGuid == 0 || candidateFocusGuid == 0 || currentFocusGuid == candidateFocusGuid)
                return false;
            if (!currentFocusActiveInCombat)
                return false;
            if (candidateIsBoss && !currentIsBoss && !currentIsEnemyHealer)
                return false;
            if (candidateIsEnemyHealer && !currentIsEnemyHealer)
            {
                if (!candidateIsNamedEnemyHealer && focusChangedUtcMs > 0 && nowUtcMs - focusChangedUtcMs < 5000L)
                    return true;
                return false;
            }
            if (currentIsEnemyHealer && candidateIsEnemyHealer)
                return true;
            if (currentIsEnemyHealer && !candidateIsEnemyHealer)
                return true;
            if (currentIsBoss && !candidateIsBoss)
                return true;
            if (currentIsDeprioritizedFrayer && !candidateIsDeprioritizedFrayer)
                return false;
            if (candidateIsDeprioritizedFrayer && !currentIsDeprioritizedFrayer)
                return true;
            if (candidateTargetsHealer && !currentTargetsHealer)
                return false;
            if (candidateIsPriorityTarget && !currentIsPriorityTarget)
                return false;
            if (currentIsPriorityTarget && !candidateIsPriorityTarget)
                return true;
            return focusChangedUtcMs > 0 && (nowUtcMs - focusChangedUtcMs) < CombatFocusStickyMs;
        }

        private void RecordDroppedNexusFrayerIfNeeded(
            LocalPlayer me,
            ulong previousFocusGuid,
            WoWUnit? previousUnit,
            long monotonicNowMs)
        {
            if (previousFocusGuid == 0 ||
                !SquadContext.IsDungeonModeActive ||
                me.MapId != SquadTankBridge.NexusMapId ||
                global::Bots.DungeonBuddy.BossManager.IsBossDead(SquadTankBridge.OrmorokBossEntry))
            {
                return;
            }

            WoWUnit? droppedUnit = previousUnit ?? ObjectManager.GetObjectByGuid<WoWUnit>(previousFocusGuid);
            bool wasNexusFrayer = _currentFocusEntry == SquadTankBridge.CrystallineFrayerEntry ||
                (droppedUnit != null && droppedUnit.IsValid && droppedUnit.Entry == SquadTankBridge.CrystallineFrayerEntry);
            bool wasEngagedFrayer = wasNexusFrayer &&
                (_currentFocusWasEngaged || SquadTankBridge.WasObservedEngagedNexusFrayer(previousFocusGuid));
            bool droppedOrDowned = droppedUnit == null || !droppedUnit.IsValid || !droppedUnit.IsAlive || !droppedUnit.Combat ||
                SquadTankBridge.IsNexusSeedPodUnit(droppedUnit);
            if (wasEngagedFrayer && droppedOrDowned)
                SquadTankBridge.RecordDownedFrayerPullCooldown(previousFocusGuid, monotonicNowMs);
        }

        private bool CanCommitBacktrackBlockerUnit(WoWUnit unit, long monotonicNowMs) =>
            unit.IsHostile &&
            unit.Attackable &&
            !unit.IsFriendly &&
            !SquadTankBridge.IsExcludedNexusFrayerUnit(unit) &&
            !SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit) &&
            !SquadTankBridge.IsUnitTemporarilyUnattackable(unit) &&
            !SquadTankBridge.ShouldSkipRegeneratingNexusFrayerUnit(unit) &&
            !unit.HasAura("Frozen Prison") &&
            !IsTargetProtectedForPullFocus(unit.Guid, _currentFocusGuid) &&
            !global::Bots.DungeonBuddy.Profiles.ProfileManager.IsNpcInPullBlackspot(unit) &&
            !Blacklist.Contains(unit.Guid) &&
            !SquadTankBridge.IsTemporarilyPullBlacklisted(unit.Guid, monotonicNowMs);

        private bool IsCommittedBacktrackPullStillReady(
            LocalPlayer me,
            SquadSettings settings,
            SquadLeaderState? leader,
            WoWUnit committed,
            bool bossPullBlocked)
        {
            var trailingMember = leader?.Members?
                .Where(m => m.IsConnected && !m.IsDead && !m.IsGhost && m.MapId == me.MapId)
                .OrderByDescending(m => m.DistanceToLeader)
                .FirstOrDefault();
            long nowMs = Environment.TickCount64;
            return trailingMember != null &&
                CanCommitBacktrackBlockerUnit(committed, nowMs) &&
                SquadTankBridge.CanClearBacktrackPathBlocker(
                    leader,
                    settings.MaxPullGatherDistance,
                    trailingMember.CharacterName,
                    blockerFound: true,
                    SquadTankBridge.CountPullPackSize(committed),
                    blockerIsBoss: SquadDungeonService.IsKnownBossUnit(committed),
                    bossPullBlocked: bossPullBlocked,
                    blockerIsDeprioritizedFrayer: SquadTankBridge.IsRegeneratingNexusFrayerUnit(committed));
        }

        private void SetCoordinatorFocus(ulong guid, WoWUnit? preferredUnit = null)
        {
            bool sameGuid = guid != 0UL && guid == _currentFocusGuid;
            _currentFocusGuid = guid;
            if (guid == 0UL)
            {
                _currentFocusEntry = 0U;
                _currentFocusWasEngaged = false;
                return;
            }

            WoWUnit? resolved = preferredUnit != null && preferredUnit.IsValid && preferredUnit.Guid == guid
                ? preferredUnit
                : ObjectManager.GetObjectByGuid<WoWUnit>(guid);
            if (resolved != null && resolved.IsValid)
            {
                _currentFocusEntry = resolved.Entry;
                bool engagedNow = resolved.Combat || resolved.IsTargetingMyPartyMember || resolved.IsTargetingMeOrPet;
                _currentFocusWasEngaged = sameGuid ? (_currentFocusWasEngaged || engagedNow) : engagedNow;
            }
            else
            {
                _currentFocusEntry = 0U;
                if (!sameGuid)
                    _currentFocusWasEngaged = false;
            }
        }

        private void BeginPullCommit(ulong targetGuid, long nowUtcMs, bool isBacktrack = false)
        {
            _pullCommittedGuid = targetGuid;
            _pullCommittedUntilMs = nowUtcMs + PullCommitTimeoutMs;
            _pullCommittedIsBacktrack = isBacktrack;
            _pullStartedUtcMs = nowUtcMs;
            _pullGatherReadySinceUtcMs = 0L;
            SquadContext.ActivePullCommitUntilMs = _pullCommittedUntilMs;
            SquadContext.ActivePullCommitGuid = targetGuid;
            Logging.WriteDebug("[PartyGrind Commit] Started {0} ({1}s)", targetGuid, PullCommitTimeoutMs / 1000L);
            SquadPartySyncService.MarkActivity();
        }

        private void ClearPullCommit()
        {
            bool wasActive = _pullCommittedGuid != 0;
            _pullCommittedGuid = 0;
            _pullCommittedUntilMs = 0;
            _pullCommittedIsBacktrack = false;
            _pullGatherReadySinceUtcMs = 0L;
            SquadContext.ActivePullCommitGuid = 0;
            SquadContext.ActivePullCommitUntilMs = 0;
            if (wasActive)
            {
                Logging.WriteDebug("[PartyGrind Commit] Released");
                SquadPartySyncService.MarkActivity();
            }
        }

        private void ResetBacklineState()
        {
            _latchedBacklinePos = WoWPoint.Zero;
            _latchedBacklineTankPos = WoWPoint.Zero;
            _latchedBacklineTargetGuid = 0;
            _latchedBacklineUntilMs = 0;
            _latchedBacklineHasLos = false;
            _reachedBacklineAtMs = 0;
            _wasMovingToBackline = false;
            _wasRetreatingFromCloseTarget = false;
        }

        private bool IsPullCommitReleased(long nowUtcMs)
        {
            if (_pullCommittedGuid == 0)
                return true;

            var unit = ObjectManager.GetObjectByGuid<WoWUnit>(_pullCommittedGuid);
            var me = StyxWoW.Me;
            bool resolvable = unit != null && unit.IsValid;
            bool deadOrFriendly = !resolvable || unit!.Dead || unit.IsFriendly;
            float tankToTarget = resolvable && me != null ? me.Location.Distance(unit!.Location) : 0f;
            bool pullEngaged = resolvable && !deadOrFriendly && me != null && me.Combat && unit!.Combat &&
                               me.CurrentTargetGuid == _pullCommittedGuid;
            bool thirdPartyEngaged = resolvable && !deadOrFriendly && unit!.HealthPercent < 100f &&
                                     unit.IsTargetingMyPartyMember;
            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            bool followerTooFar = !_pullCommittedIsBacktrack &&
                                  _coordinator.IsHardBacktracking &&
                                  _coordinator.MaxFollowerDistance > settings.HardBacktrackDistance + 10f;

            float maxTargetDistance = me?.MapId == SquadTankBridge.VioletHoldMapId
                ? VioletHoldPullCommitMaxTargetDistance
                : PullCommitMaxTargetDistance;
            return EvaluatePullCommitRelease(resolvable, deadOrFriendly, tankToTarget,
                pullEngaged, thirdPartyEngaged, followerTooFar, nowUtcMs, _pullCommittedUntilMs, maxTargetDistance);
        }

        internal static bool EvaluatePullCommitRelease(
            bool targetResolvable,
            bool targetDeadOrFriendly,
            float tankToTargetDistance,
            bool pullEngaged,
            bool thirdPartyEngaged,
            bool followerTooFar,
            long nowUtcMs,
            long committedUntilUtcMs,
            float maxTargetDistance = PullCommitMaxTargetDistance)
        {
            if (!targetResolvable || targetDeadOrFriendly)
                return true;
            if (nowUtcMs >= committedUntilUtcMs)
                return true;
            if (tankToTargetDistance > maxTargetDistance)
                return true;
            if (pullEngaged || thirdPartyEngaged || followerTooFar)
                return true;
            return false;
        }

        internal static ulong ResolveCoordinatorFocusGuid(
            ulong resolvedFocusGuid,
            bool focusIdle,
            bool localCannotPull,
            bool phaseGrinding,
            bool waitingForFollower,
            bool canInitiatePull,
            ulong committedGuid,
            bool commitActive,
            bool focusIsPriorityPortalMob = false)
        {
            if (commitActive && committedGuid != 0)
            {
                bool hostileThreatTakesPrecedence = resolvedFocusGuid != 0 &&
                                                    resolvedFocusGuid != committedGuid &&
                                                    (!focusIdle || focusIsPriorityPortalMob);
                if (!hostileThreatTakesPrecedence)
                    return committedGuid;
            }
            if (resolvedFocusGuid != 0 && focusIdle && !focusIsPriorityPortalMob &&
                (localCannotPull || !phaseGrinding || waitingForFollower || !canInitiatePull))
                return 0UL;
            return resolvedFocusGuid;
        }

        private SquadProfileSnapshot CaptureProfileSnapshot(long now)
        {
            var outer = ProfileManager.CurrentOuterProfile;
            var current = outer != null ? ProfileManager.CurrentProfile : null;
            string xmlPath = ProfileManager.XmlLocation ?? string.Empty;

            if (!string.IsNullOrEmpty(xmlPath) && !string.Equals(xmlPath, _cachedProfilePath, StringComparison.OrdinalIgnoreCase))
            {
                _cachedProfilePath = xmlPath;
                _cachedProfileHash = ComputeFileHash(xmlPath);
            }

            var grindArea = current?.GrindArea ?? StyxWoW.AreaManager?.CurrentGrindArea;
            WoWPoint hotspot = (grindArea != null && grindArea.Hotspots.Count > 0)
                ? grindArea.CurrentHotSpot.Position
                : (StyxWoW.Me?.Location ?? WoWPoint.Zero);

            bool inDungeonMap = StyxWoW.Me != null && StyxWoW.IsInWorld && SquadDungeonService.IsInDungeonMap(StyxWoW.Me);
            if (StyxWoW.Me != null && StyxWoW.IsInWorld && !inDungeonMap &&
                ((now - _lastTownRallySearchUtcMs) > 10000L || !_cachedTownRallyIsOutside || _cachedTownRallyPoint == WoWPoint.Zero))
            {
                _lastTownRallySearchUtcMs = now;
                (_cachedTownRallyMapId, _cachedTownRallyPoint) = SquadTownRunService.ResolveTownRallyPoint();
                _cachedTownRallyIsOutside = _cachedTownRallyPoint != WoWPoint.Zero;
            }

            WoWPoint safeRes = StyxWoW.Me != null && (StyxWoW.Me.Dead || StyxWoW.Me.IsGhost)
                ? StyxWoW.Me.CorpsePoint
                : (StyxWoW.Me?.Location ?? WoWPoint.Zero);

            return new SquadProfileSnapshot
            {
                HasProfile = current != null || outer != null,
                ProfileXmlPath = xmlPath,
                ProfileXmlHash = _cachedProfileHash,
                SubProfileName = current?.Name ?? outer?.Name ?? string.Empty,
                SubProfileMinLevel = current?.MinLevel ?? 1,
                SubProfileMaxLevel = current?.MaxLevel ?? 85,
                ProfileMaxLevel = ProfileManager.TopProfileMaxLevel,
                MapId = StyxWoW.Me != null && StyxWoW.IsInWorld ? StyxWoW.Me.MapId : null,
                HotspotX = hotspot.X,
                HotspotY = hotspot.Y,
                HotspotZ = hotspot.Z,
                TownRallyMapId = _cachedTownRallyIsOutside ? _cachedTownRallyMapId : null,
                TownRallyX = _cachedTownRallyIsOutside ? _cachedTownRallyPoint.X : 0f,
                TownRallyY = _cachedTownRallyIsOutside ? _cachedTownRallyPoint.Y : 0f,
                TownRallyZ = _cachedTownRallyIsOutside ? _cachedTownRallyPoint.Z : 0f,
                SafeCorpseRallyX = safeRes.X,
                SafeCorpseRallyY = safeRes.Y,
                SafeCorpseRallyZ = safeRes.Z
            };
        }

        private SquadMemberState CaptureLocalMemberState(SquadSettings settings, long now)
        {
            var me = StyxWoW.Me!;
            var leader = SquadContext.GetLeaderStateSnapshot();

            if (!_hasObservedMapId || me.MapId != _lastObservedMapId)
            {
                bool changedFromKnownMap = _hasObservedMapId;
                _hasObservedMapId = true;
                _lastObservedMapId = me.MapId;
                if (changedFromKnownMap)
                {
                    global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ResetNexusSphereInteractionTracking();
                    _lastMapChangeUtcMs = now;
                    ClearDungeonForcedStep();
                    ResetDungeonStepFailures();
                    ClearDungeonAdvanceCache();
                    ResetDungeonCorridorBlock();
                    ResetDungeonFollowHold();
                    _pullGatherReadySinceUtcMs = 0L;
                    Navigator.Clear();
                }
            }
            bool canReadBasicDescriptors = StyxWoW.IsInGame && StyxWoW.IsInWorld;
            int rawLevel = canReadBasicDescriptors ? me.Level : 0;
            WoWPowerType rawPowerType = canReadBasicDescriptors ? me.PowerType : WoWPowerType.Mana;
            bool descriptorsStable = HasStablePlayerDescriptors(StyxWoW.IsInGame, StyxWoW.IsInWorld, rawLevel, rawPowerType);
            int safeLevel = descriptorsStable ? rawLevel : 0;
            WoWPowerType safePowerType = WoWUnit.IsSupportedPowerType(rawPowerType) ? rawPowerType : WoWPowerType.Mana;
            bool inWorldTransition = IsTransientWorldTransition(StyxWoW.IsInWorld, _lastMapChangeUtcMs, now, descriptorsStable);
            bool canReadAuras = CanReadLiveUnitAuras(StyxWoW.IsInWorld, inWorldTransition);
            bool spiritOfRedemption = canReadAuras && IsSpiritOfRedemption(me);
            var (isDead, isGhost) = GetMemberLifeState(me.Dead, me.IsGhost, spiritOfRedemption, inWorldTransition);
            bool insideDungeon = SquadDungeonService.IsInDungeonMap(me);
            if (isDead)
            {
                global::Bots.DungeonBuddy.DungeonManager.ReleaseEntranceMovement();
                _diedInsideDungeon ??= insideDungeon;
            }
            else if (!inWorldTransition && !me.Dead && !me.IsGhost)
            {
                _deathStartedUtcMs = 0;
                _diedInsideDungeon = null;
                _deathDungeonId = 0;
                _deathDungeonEntrance = WoWPoint.Empty;
                _ghostEntrance = WoWPoint.Empty;
                _ghostEntranceDungeonId = 0;
                _ghostEntranceSource = string.Empty;
                _ghostPortalApproach = WoWPoint.Empty;
                ResetGhostPortalProgressState();
                _rejectedGhostEntranceUntilUtcMs.Clear();
                _rejectedGhostEntrancePoints.Clear();
                _lastGhostPosition = WoWPoint.Empty;
                _lastGhostProgressUtcMs = 0;
                if (!global::Bots.DungeonBuddy.DungeonManager.IsSurfaceDiveActive &&
                    !me.IsSwimming && !me.IsFlying &&
                    (me.MovementInfo.IsDescending ||
                     (WoWMovement.ActiveInputControl.Flags & (WoWMovement.MovementDirection.PitchDown | WoWMovement.MovementDirection.Descend)) != WoWMovement.MovementDirection.None))
                {
                    WoWMovement.MoveStop(WoWMovement.MovementDirection.PitchDown | WoWMovement.MovementDirection.Descend);
                }
            }
            bool usesMana = me.PowerType == WoWPowerType.Mana;
            // Druids need water even while shapeshifted into a non-mana form; use the
            // same class-aware predicate as the town-run need evaluation for requests.
            bool isDruid = me.Class == WoWClass.Druid;
            bool usesManaForDrinks = usesMana || isDruid;
            float restPowerPercent = isDruid && me.MaxMana > 0 ? (float)me.ManaPercent : (float)me.PowerPercent;

            _localWasNeedingRest = !me.Combat && !isDead && !isGhost && !me.IsSwimming &&
                SquadCoordinatorService.EvaluateRestHysteresis(
                    _localWasNeedingRest,
                    (float)me.HealthPercent,
                    restPowerPercent,
                    usesManaForDrinks,
                    settings);

            ulong aggroGuid = 0UL;
            bool needsPeel = false;
            if (settings.Role != SquadRole.TankLeader && me.Combat)
            {
                var attacker = ObjectManager.CachedUnits.FirstOrDefault(u =>
                    u != null && u.IsValid && !u.Dead && u.Combat && u.Attackable && !u.IsFriendly &&
                    !SquadTankBridge.IsExcludedNexusFrayerUnit(u) && u.CurrentTargetGuid == me.Guid);
                if (attacker != null)
                {
                    aggroGuid = attacker.Guid;
                    needsPeel = true;
                }
            }

            int foodCount = SquadProvisioningService.CountFoodInBags();
            int drinkCount = SquadProvisioningService.CountDrinksInBags();
            bool hasHs = SquadProvisioningService.HasHealthstoneInBags();
            int? healthstoneMinReceiverLevel = me.Class == WoWClass.Warlock && settings.EnableWarlockHealthstones
                ? SquadProvisioningService.GetHealthstoneMinReceiverLevel(me)
                : null;
            bool squadHasWarlock = me.Class == WoWClass.Warlock ||
                (leader?.Members?.Any(m => m.IsConnected && m.Class == WoWClass.Warlock) ?? false);

            var provNeeds = SquadProvisioningService.EvaluateConsumableNeeds(
                me.Combat,
                (int)me.FreeNormalBagSlots,
                foodCount,
                drinkCount,
                usesManaForDrinks,
                hasHs,
                squadHasWarlock,
                settings);

            _townRun.ObservePhase(leader?.Phase, leader?.TownRunInterrupted == true);
            _townRun.RecheckBlocked(settings, leader);
            var townNeeds = SquadTownRunService.EvaluateLiveLocalNeeds(settings, leader);
            if (leader == null || leader.Phase != SquadPhase.TownRun ||
                townNeeds.NeedsSell || townNeeds.NeedsRepair || townNeeds.NeedsBuy || townNeeds.NeedsTrain || townNeeds.NeedsMail)
                _townTasksCompleteLocal = false;

            // Raise the "idę do miasta" announcement on the periodic telemetry. It is
            // repeated until the local needs are resolved, so a lost IPC frame can never
            // swallow the signal; the coordinator acknowledges it by timestamp.
            if (_townRunRequestPending && leader?.TownRunRequestAcknowledgements != null)
            {
                foreach (var acknowledgement in leader.TownRunRequestAcknowledgements)
                {
                    if (string.Equals(acknowledgement.Key, me.Name, StringComparison.OrdinalIgnoreCase))
                        _townRunRequestAcknowledgedUtcMs = Math.Max(
                            _townRunRequestAcknowledgedUtcMs, acknowledgement.Value);
                }
            }

            if (settings.SyncTownRuns && townNeeds.Any && (!insideDungeon || townNeeds.NeedsRepair))
            {
                if (!_townRunRequestPending)
                {
                    _townRunRequestPending = true;
                    _townRunRequestAcknowledgedUtcMs = 0;
                    _townRunRequestReason = BuildTownRequestReason(townNeeds);
                    _townRunRequestUtcMs = Math.Max(now, _townRunRequestUtcMs + 1);
                    Logging.Write("[PartyGrind Sync {0}] Announcing town run: {1}", me.Name, _townRunRequestReason);
                }
            }
            else if (_townRunRequestPending)
            {
                if (_townRunRequestUtcMs > 0 &&
                    _townRunRequestAcknowledgedUtcMs >= _townRunRequestUtcMs &&
                    leader != null && leader.AllTownTasksComplete &&
                    leader.Phase != SquadPhase.TownRun)
                {
                    _townRunRequestPending = false;
                    _townRunRequestAcknowledgedUtcMs = 0;
                }
            }

            string xmlPath = ProfileManager.XmlLocation ?? string.Empty;
            if (!string.IsNullOrEmpty(xmlPath) && !string.Equals(xmlPath, _cachedProfilePath, StringComparison.OrdinalIgnoreCase))
            {
                _cachedProfilePath = xmlPath;
                _cachedProfileHash = ComputeFileHash(xmlPath);
            }

            var currentSub = ProfileManager.CurrentOuterProfile != null ? ProfileManager.CurrentProfile : null;
            bool isResting = !isDead && !isGhost && !me.Combat &&
                (_localWasNeedingRest || (canReadAuras && (me.HasAura("Food") || me.HasAura("Drink"))));
            bool isLooting = canReadAuras && me.FreeNormalBagSlots > 0 && !me.Combat && !isDead && !isGhost &&
                (LootFrame.Instance.IsVisible || FindEligibleLoot() != null);
            bool hasPendingDungeonLoot = canReadAuras && insideDungeon && !me.Combat && !isDead && !isGhost &&
                me.FreeNormalBagSlots > 0 && HasPendingLocalDungeonLoot(me);
            uint telemetryDungeonId = SquadContext.IsDungeonModeActive
                ? (leader != null && leader.ActiveDungeonId != 0U
                    ? leader.ActiveDungeonId
                    : (global::Bots.DungeonBuddy.DungeonManager.CurrentDungeon?.DungeonId ?? 0U))
                : 0U;
            SquadProvisioningService.CaptureDungeonItemTelemetry(me, telemetryDungeonId, out var heldDungeonItems, out var tradableDungeonItems);

            bool locationValid = float.IsFinite(me.Location.X) && float.IsFinite(me.Location.Y) && float.IsFinite(me.Location.Z);
            return new SquadMemberState
            {
                CharacterName = me.Name ?? "Unknown",
                Guid = me.Guid,
                Role = settings.Role,
                Class = me.Class,
                Level = safeLevel,
                CurrentXp = me.XP,
                NextLevelXp = me.NextLevelXP,
                XpPerHour = double.IsFinite(GameStats.XPPerHour) ? (float)GameStats.XPPerHour : 0f,
                MapId = me.MapId,
                HasValidMap = StyxWoW.IsInWorld && descriptorsStable && locationValid,
                ZoneId = me.ZoneId,
                X = locationValid ? me.Location.X : 0f,
                Y = locationValid ? me.Location.Y : 0f,
                Z = locationValid ? me.Location.Z : 0f,
                HealthPercent = descriptorsStable && double.IsFinite(me.HealthPercent) ? (float)me.HealthPercent : 0f,
                PowerPercent = descriptorsStable && double.IsFinite(me.PowerPercent) ? (float)me.PowerPercent : 0f,
                ManaPercent = descriptorsStable && double.IsFinite(me.ManaPercent) ? (float)me.ManaPercent : 0f,
                PowerType = safePowerType,
                IsDead = isDead,
                IsGhost = isGhost,
                CorpseMapId = me.MapId,
                CorpseX = me.CorpsePoint.X,
                CorpseY = me.CorpsePoint.Y,
                CorpseZ = me.CorpsePoint.Z,
                IsInCombat = me.Combat,
                AggroAttackerGuid = aggroGuid,
                NeedsPeel = needsPeel,
                NeedsRest = _localWasNeedingRest,
                IsResting = isResting,
                TownBlockedReason = _townRun.BlockedReason,
                IsLooting = isLooting,
                HasPendingDungeonLoot = hasPendingDungeonLoot,
                KnownBlessings = new[] { "Blessing of Sanctuary", "Blessing of Kings", "Blessing of Might", "Blessing of Wisdom" }.Where(SpellManager.HasSpell).ToList(),
                KnownCrowdControlSpells = new[] { "Polymorph", "Hibernate", "Banish", "Repentance", "Shackle Undead" }.Where(SquadPrePullCrowdControl.ShouldAdvertiseLocalCrowdControlSpell).ToList(),
                PrePullCcTargetGuid = SquadPrePullCrowdControl.GetLocalControlledTargetGuid(),
                CombatCcTargetGuid = SquadCombatCrowdControl.GetLocalControlledTargetGuid(),
                CanResurrect = SquadHealBridge.GetResurrectionSpell(me.Class) is string resSpell && SpellManager.HasSpell(resSpell),
                CanMount = safeLevel >= 20,
                CanFly = safeLevel >= 60,
                MaxMountSpeed = safeLevel >= 40 ? 100f : (safeLevel >= 20 ? 60f : 0f),
                IsMounted = me.Mounted,
                FoodCount = foodCount,
                DrinkCount = drinkCount,
                HasHealthstone = hasHs,
                WantsFood = provNeeds.WantsFood,
                WantsDrink = provNeeds.WantsDrink,
                WantsHealthstone = provNeeds.WantsHealthstone,
                HeldDungeonItems = heldDungeonItems,
                TradableDungeonItems = tradableDungeonItems,
                IsProvisioningBusy = _provisioning.IsTradeBusy || _provisioning.IsRitualOrTableBusy(now),
                CanProvideMageFood = me.Class == WoWClass.Mage && settings.EnableMageProvisioning && SpellManager.HasSpell("Conjure Food"),
                CanProvideMageDrink = me.Class == WoWClass.Mage && settings.EnableMageProvisioning && SpellManager.HasSpell("Conjure Water"),
                CanProvideRefreshmentRitual = SquadProvisioningService.CanMageCastRefreshmentRitual(me, settings),
                CanProvideHealthstone = healthstoneMinReceiverLevel.HasValue,
                HealthstoneMinReceiverLevel = healthstoneMinReceiverLevel,
                IsHealthstoneRitualPending = _provisioning.IsSoulwellPending(now),
                IsRefreshmentRitualPending = _provisioning.IsRefreshmentRitualPending(now),
                NeedsSell = townNeeds.NeedsSell,
                NeedsRepair = townNeeds.NeedsRepair,
                NeedsBuy = townNeeds.NeedsBuy,
                NeedsTrain = townNeeds.NeedsTrain,
                NeedsMail = townNeeds.NeedsMail,
                TownTasksComplete = _townTasksCompleteLocal,
                FreeBagSlots = (int)me.FreeNormalBagSlots,
                LowestDurabilityPct = (float)me.LowestDurabilityPercent,
                TownRunRequested = _townRunRequestPending,
                TownRunRequestReason = _townRunRequestReason,
                TownRunRequestedUtcMs = _townRunRequestUtcMs,
                LoadedProfileHash = _cachedProfileHash,
                ActiveSubProfileMinLevel = currentSub?.MinLevel ?? 1,
                ActiveSubProfileMaxLevel = currentSub?.MaxLevel ?? 85,
                IsInsideDungeon = insideDungeon,
                HasDungeonTelemetry = true,
                CurrentLfgDungeonId = SquadContext.IsDungeonModeActive ? global::Bots.DungeonBuddy.LfgManager.CurrentLfgDungeonId : 0U,
                LfgMode = SquadContext.IsDungeonModeActive ? SquadDungeonService.SafeGetLfgMode() : string.Empty,
                LfgRoleCheckPending = SquadContext.IsDungeonModeActive && global::Bots.DungeonBuddy.LfgManager.RoleCheckPending,
                LfgProposalPending = SquadContext.IsDungeonModeActive && global::Bots.DungeonBuddy.LfgManager.ProposalPending,
                HasDungeonDeserter = SquadContext.IsDungeonModeActive && SquadDungeonService.HasDeserterOrRandomCooldown(),
                ObservedResetGeneration = !insideDungeon
                    ? (leader?.InstanceResetGeneration ?? _dungeon.InstanceResetGeneration)
                    : (SquadContext.GetLocalMemberStateSnapshot()?.ObservedResetGeneration ?? 0),
                NeedsEntranceRegroup = insideDungeon && !me.Combat &&
                    leader?.DungeonRegroupPhase == SquadDungeonRegroupPhase.Idle &&
                    _needsEntranceRegroup,
                EntranceRegroupReason = _needsEntranceRegroup ? _entranceRegroupReason : string.Empty
            };
        }

        internal static bool ShouldWaitForOutOfCombatCast(bool inCombat, bool casting, bool channeling) =>
            !inCombat && (casting || channeling);

        private Composite BuildRootBehavior()
        {
            return new RoutineAwareRoot(this,
                new Decorator(
                    ctx => IsTransientWorldTransition(
                        StyxWoW.IsInWorld,
                        _lastMapChangeUtcMs,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        AreLocalDescriptorsStable()),
                    new Action(ctx =>
                    {
                        _pullGatherReadySinceUtcMs = 0L;
                        _diagnosticBranch = "world-transition";
                        SquadPartySyncService.LogAction("Waiting: world transition");
                        return RunStatus.Success;
                    })
                ),

                // 1. Paused or follower disconnected safety pause
                new Decorator(
                    ctx => ShouldPauseMovement(),
                    new Action(ctx =>
                    {
                        _pullGatherReadySinceUtcMs = 0L;
                        _diagnosticBranch = "paused-or-disconnected";
                        SquadPartySyncService.LogAction("Waiting: squad paused or disconnected");
                        if (StyxWoW.Me?.IsMoving == true)
                            WoWMovement.MoveStop();
                        return RunStatus.Success;
                    })
                ),

                new Decorator(
                    ctx => IsSpiritOfRedemption(StyxWoW.Me),
                    new Action(ctx =>
                    {
                        _pullGatherReadySinceUtcMs = 0L;
                        _diagnosticBranch = "spirit-of-redemption";
                        if (Navigator.HasActivePath)
                            Navigator.Clear();
                        if (StyxWoW.Me?.IsMoving == true)
                            WoWMovement.MoveStop();
                        SquadHealBridge.RunSpiritOfRedemptionTick(SquadContext.GetLeaderStateSnapshot());
                        return RunStatus.Success;
                    })
                ),

                // 2. Death / WaitingResurrection / CorpseRun
                new Decorator(
                    ctx => StyxWoW.Me != null && (StyxWoW.Me.Dead || StyxWoW.Me.IsGhost),
                    new Action(ctx =>
                    {
                        _pullGatherReadySinceUtcMs = 0L;
                        return TraceDungeonBranch("death-or-corpse", RunDeathAndCorpseBehavior);
                    })
                ),

                // 3. Synchronized TownRun
                new Decorator(
                    ctx => SquadContext.GetLeaderStateSnapshot()?.Phase == SquadPhase.TownRun &&
                           SquadContext.GetLocalMemberStateSnapshot()?.IsInCombat != true,
                    new Action(ctx =>
                    {
                        _pullGatherReadySinceUtcMs = 0L;
                        var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
                        var leader = SquadContext.GetLeaderStateSnapshot();
                        if (SquadContext.IsDungeonModeActive &&
                            SquadDungeonService.IsInDungeonMap(StyxWoW.Me) &&
                            _dungeon.RunTownTeleportOutTick(settings, leader, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                        {
                            _townTasksCompleteLocal = false;
                            _diagnosticBranch = "town-teleport-out";
                            SquadPartySyncService.LogAction("Dungeon: teleporting out for town run");
                            return RunStatus.Success;
                        }
                        if (_townRun.RunTownTick(settings, leader, out bool complete))
                        {
                            _townTasksCompleteLocal = complete;
                            _diagnosticBranch = "town-tasks";
                            SquadPartySyncService.LogAction(complete ? "Town tasks complete" : "Performing town tasks");
                            return RunStatus.Success;
                        }
                        _townTasksCompleteLocal = false;
                        return RunStatus.Failure;
                    })
                ),

                new Decorator(
                    ctx => SquadContext.IsDungeonModeActive && _dungeon.TryRunAvoidanceStep(),
                    new Action(ctx => { _diagnosticBranch = "ground-avoidance"; return RunStatus.Success; })
                ),

                new Decorator(
                    ctx => SquadContext.IsDungeonModeActive,
                    new Action(ctx =>
                    {
                        _dungeonObjectAvoidanceTicked = true;
                        return TraceDungeonBranch("object-avoidance", () => _dungeon.TryRunObjectAvoidanceBehaviors()
                            ? RunStatus.Success : RunStatus.Failure);
                    })
                ),

                new Decorator(
                    ctx => SquadContext.IsDungeonModeActive &&
                           SquadContext.GetLeaderStateSnapshot()?.DungeonRegroupPhase is SquadDungeonRegroupPhase.TeleportingOut or SquadDungeonRegroupPhase.TeleportingIn &&
                           StyxWoW.Me?.Combat != true,
                    new Action(ctx =>
                    {
                        ResetEntranceRegroupTracking();
                        _diagnosticBranch = "entrance-regroup";
                        return _dungeon.RunEntranceRegroupTick(
                            SquadContext.ActiveSettings ?? SquadSettings.Instance,
                            SquadContext.GetLeaderStateSnapshot(),
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                            ? RunStatus.Success
                            : RunStatus.Failure;
                    })
                ),

                new Decorator(
                    ctx => SquadContext.IsDungeonModeActive &&
                           (SquadContext.GetLeaderStateSnapshot()?.Phase == SquadPhase.DungeonCompleteExit ||
                            SquadContext.GetLeaderStateSnapshot()?.TeleportOutOrder == true) &&
                           SquadContext.GetLeaderStateSnapshot()?.AwaitingCompletionLoot != true &&
                           StyxWoW.Me?.Combat != true,
                    new Action(ctx => _dungeon.RunCompleteExitTick(
                        SquadContext.ActiveSettings ?? SquadSettings.Instance,
                        SquadContext.GetLeaderStateSnapshot(),
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                        ? RunStatus.Success
                        : RunStatus.Failure)
                ),

                new Decorator(
                    ctx => SquadContext.IsDungeonModeActive &&
                           !SquadDungeonService.IsInDungeonMap(StyxWoW.Me) &&
                           StyxWoW.Me?.Combat != true &&
                           (SquadContext.GetLeaderStateSnapshot() == null ||
                            SquadContext.GetLeaderStateSnapshot()!.Phase == SquadPhase.DungeonQueueing ||
                            SquadContext.GetLeaderStateSnapshot()!.Phase == SquadPhase.DungeonTravelToPortal ||
                            SquadContext.GetLeaderStateSnapshot()!.Phase == SquadPhase.DungeonLockoutWait ||
                            (SquadContext.GetLeaderStateSnapshot()!.DungeonResetPhase >= SquadDungeonResetPhase.Exiting &&
                             SquadContext.GetLeaderStateSnapshot()!.Phase != SquadPhase.WaitingResurrection &&
                             SquadContext.GetLeaderStateSnapshot()!.Phase != SquadPhase.CorpseRun &&
                             !SquadContext.GetLeaderStateSnapshot()!.InCombat) ||
                            (SquadContext.GetLeaderStateSnapshot()!.Phase == SquadPhase.DungeonClearing &&
                             (SquadContext.GetLeaderStateSnapshot()!.DungeonEntryMode != SquadDungeonEntryMode.WalkInPortalFarm ||
                              (SquadContext.IsCoordinator && _dungeon.CanReenterCurrentWalkInRun))) ||
                            SquadContext.GetLeaderStateSnapshot()!.AcceptLfgProposalOrder),
                    new Action(ctx => _dungeon.RunQueueingOrEntryTick(
                        SquadContext.ActiveSettings ?? SquadSettings.Instance,
                        SquadContext.GetLeaderStateSnapshot(),
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                        ? RunStatus.Success
                        : RunStatus.Failure)
                ),

                new Decorator(
                    ctx =>
                    {
                        var me = StyxWoW.Me;
                        if (!SquadContext.IsDungeonModeActive || !SquadDungeonService.IsInDungeonMap(me))
                            return false;
                        var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
                        if (settings.Role != SquadRole.Healer)
                            return true;
                        var leader = SquadContext.GetLeaderStateSnapshot();
                        var currentBoss = global::Bots.DungeonBuddy.BossManager.CurrentBoss;
                        var bossUnit = currentBoss?.ToWoWUnit();
                        bool bossCastingNova = currentBoss?.Entry == SquadTankBridge.LokenEntry &&
                            bossUnit is { IsValid: true, IsAlive: true } &&
                            (bossUnit.CastingSpellId == SquadTankBridge.LokenLightningNovaNormalSpellId ||
                             bossUnit.CastingSpellId == SquadTankBridge.LokenLightningNovaHeroicSpellId);
                        bool isStackBoss = IsStackOnBossEncounter(true, me!.MapId, currentBoss?.Entry);
                        float distanceToBoss = bossUnit is { IsValid: true, IsAlive: true } ? (float)bossUnit.Distance : 0f;
                        bool healerNeedsBossMechanic = false;
                        if (IsFrontalBreathBoss(true, me.MapId, currentBoss?.Entry) &&
                            bossUnit is { IsValid: true, IsAlive: true, Combat: true })
                        {
                            if (!SquadFormationService.IsPlayerImmobilized(me, out _))
                            {
                                int coldStacks = SquadFormationService.GetIntenseColdStacks(me, out _, out _);
                                string bossCast = bossUnit.IsCasting ? (bossUnit.CurrentCastingSpell?.Name ?? string.Empty) : string.Empty;
                                bool bossCastingBreath = bossCast.IndexOf("Crystalfire Breath", StringComparison.OrdinalIgnoreCase) >= 0;
                                float angleToBoss = -1f;
                                if (bossUnit.CurrentTarget is WoWPlayer bossTank && bossTank.IsValid && !bossTank.Dead && !bossTank.IsMe)
                                    angleToBoss = SquadFormationService.ComputeAngleFromTankAxisDegrees(me.Location, bossUnit.Location, bossTank.Location);
                                bool inFrontalCone = angleToBoss >= 0f && angleToBoss <= 50f && distanceToBoss <= 32f;
                                healerNeedsBossMechanic = coldStacks >= 2 || bossCastingBreath || inFrontalCone || me.IsMoving;
                            }
                            else
                            {
                                WoWMovement.MoveStop(WoWMovement.MovementDirection.JumpAscend);
                            }
                        }
                        if (!healerNeedsBossMechanic &&
                            me.MapId == SquadTankBridge.VioletHoldMapId &&
                            ObjectManager.CachedUnits.Any(u => u != null && u.IsValid && !u.Dead && u.Combat &&
                                                               u.Entry == SquadTankBridge.VioletHoldXevozzEntry))
                        {
                            healerNeedsBossMechanic = true;
                        }
                        bool hasAnyHeal = !isStackBoss && SquadHealBridge.HasHealCandidate(leader);
                        bool hasEmergencyHeal = isStackBoss && !bossCastingNova && distanceToBoss <= 22f && SquadHealBridge.HasHealCandidate(leader, emergencyOnly: true);
                        return !ShouldSuppressEncounterScriptForHealer(
                            settings.Role, true, me.MapId, currentBoss?.Entry, bossCastingNova, hasAnyHeal, hasEmergencyHeal, distanceToBoss, healerNeedsBossMechanic);
                    },
                    new Action(ctx =>
                    {
                        var me = StyxWoW.Me;
                        if (me != null && !me.Combat &&
                            (SquadContext.GetLeaderStateSnapshot()?.Phase == SquadPhase.Provisioning ||
                             IsProvisioningTickNeeded()))
                        {
                            _dungeon.ResetEncounterScriptStallTracking();
                            return RunStatus.Failure;
                        }
                        _dungeonScriptTicked = true;
                        return TraceDungeonBranch("encounter-script", () => _dungeon.TryRunDungeonEncounterBehaviors() ? RunStatus.Success : RunStatus.Failure);
                    })
                ),

                // Let the encounter script keep driving the sphere approach and retries, but
                // suppress later role/pull/navigation branches if that handler cannot claim this pulse.
                new Decorator(
                    ctx => global::Bots.DungeonBuddy.Helpers.ScriptHelpers.IsNexusSphereInteractionActive &&
                           !((SquadContext.ActiveSettings ?? SquadSettings.Instance).Role == SquadRole.Healer &&
                             SquadHealBridge.HasHealCandidate(SquadContext.GetLeaderStateSnapshot())),
                    new Action(ctx =>
                    {
                        _diagnosticBranch = "nexus-sphere-interaction";
                        return RunStatus.Success;
                    })
                ),

                new Decorator(
                    ctx => !((SquadContext.ActiveSettings ?? SquadSettings.Instance).Role == SquadRole.Healer &&
                             SquadHealBridge.HasHealCandidate(SquadContext.GetLeaderStateSnapshot(), emergencyOnly: true)) &&
                           SquadPrePullCrowdControl.TryRunLocalTick(SquadContext.GetLeaderStateSnapshot()?.FocusTargetGuid ?? 0UL),
                    new Action(ctx => { _diagnosticBranch = "prepull-crowd-control"; return RunStatus.Success; })
                ),

                // 4. Combat & Role Bridges (Healing, Tank Peel/Combat, DPS Focus & Positioning)
                new Decorator(
                    ctx => IsCombatOrHealNeeded(),
                    new Action(ctx =>
                    {
                        _pullGatherReadySinceUtcMs = 0L;
                        return TraceDungeonBranch("combat-or-role", RunCombatAndRoleBehavior);
                    })
                ),

                // 5. Post-combat Resurrection (Healer / Hybrid / Res classes)
                new Decorator(
                    ctx => StyxWoW.Me != null && !StyxWoW.Me.Combat && SquadHealBridge.RunPostCombatResurrectionTick(),
                    new Action(ctx => { _diagnosticBranch = "resurrection"; return RunStatus.Success; })
                ),

                new Decorator(
                    ctx =>
                    {
                        var me = StyxWoW.Me;
                        return me != null && ShouldWaitForOutOfCombatCast(
                            me.Combat, me.IsCasting, me.ChanneledCastingSpellId != 0);
                    },
                    new Action(ctx => { _diagnosticBranch = "out-of-combat-cast"; return RunStatus.Success; })
                ),

                new Decorator(
                    ctx =>
                    {
                        var me = StyxWoW.Me;
                        var phase = SquadContext.GetLeaderStateSnapshot()?.Phase;
                        return me != null && !me.IsCasting && !me.HasAura("Drink") && !me.HasAura("Food") &&
                            (phase == SquadPhase.Grinding ||
                             phase == SquadPhase.DungeonClearing ||
                             phase == SquadPhase.Resting) &&
                            _provisioning.TryUseSoulwellWhileGrinding(SquadContext.ActiveSettings ?? SquadSettings.Instance);
                    },
                    new Action(ctx => { _diagnosticBranch = "soulwell"; return RunStatus.Success; })
                ),

                // 6. Synchronized Resting (Food / Drink / Routine Rest)
                new Decorator(
                    ctx => IsRestingPhaseActive() && !IsProvisioningTickNeeded(),
                    new Action(ctx =>
                    {
                        _pullGatherReadySinceUtcMs = 0L;
                        return TraceDungeonBranch("rest", RunRestBehavior);
                    })
                ),

                // 7. Provisioning (Mage food/water/tables & Warlock stones)
                new Decorator(
                    ctx => IsProvisioningTickNeeded(),
                    new Action(ctx =>
                    {
                        _pullGatherReadySinceUtcMs = 0L;
                        var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
                        var provisionLeader = SquadContext.GetLeaderStateSnapshot();
                        var me = StyxWoW.Me;
                        bool iAmPairMember = me != null && provisionLeader != null &&
                            (string.Equals(me.Name, provisionLeader.ActiveProvisionerName, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(me.Name, provisionLeader.ActiveTradeTargetName, StringComparison.OrdinalIgnoreCase));
                        if (me != null && me.Mounted && iAmPairMember)
                        {
                            Mount.Dismount("Squad provisioning");
                            SquadPartySyncService.LogAction("Provision: dismounting");
                            _diagnosticBranch = "provisioning-dismount";
                            return RunStatus.Success;
                        }
                        if (iAmPairMember)
                        {
                            var mountedPartner = provisionLeader!.Members?.FirstOrDefault(m => m.IsMounted &&
                                (string.Equals(m.CharacterName, provisionLeader.ActiveProvisionerName, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(m.CharacterName, provisionLeader.ActiveTradeTargetName, StringComparison.OrdinalIgnoreCase)));
                            if (mountedPartner != null)
                            {
                                SquadPartySyncService.LogAction("Provision: waiting for " + mountedPartner.CharacterName + " to dismount");
                                _diagnosticBranch = "provisioning-wait-dismount";
                                return RunStatus.Success;
                            }
                        }
                        return TraceDungeonBranch("provisioning", () => _provisioning.RunProvisioningTick(settings, provisionLeader)
                            ? RunStatus.Success
                            : RunStatus.Failure);
                    })
                ),

                // 8. Cross-party Buffs out of combat
                new Decorator(
                    ctx => RunPreCombatBuffBehavior(),
                    new Action(ctx => { _diagnosticBranch = "routine-precombat-buff"; return RunStatus.Success; })
                ),

                new Decorator(
                    ctx => SquadPartyBuffService.RunOutOfCombatPartyBuffTick(
                        SquadContext.ActiveSettings ?? SquadSettings.Instance,
                        SquadContext.GetLeaderStateSnapshot()),
                    new Action(ctx => { _diagnosticBranch = "party-buff"; return RunStatus.Success; })
                ),

                // 9. Looting
                new Decorator(
                    ctx => IsLootNeeded(),
                    new Action(ctx =>
                    {
                        _pullGatherReadySinceUtcMs = 0L;
                        return TraceDungeonBranch("loot", RunLootBehavior);
                    })
                ),

                new Decorator(
                    ctx => SquadContext.IsDungeonModeActive &&
                           SquadDungeonService.IsInDungeonMap(StyxWoW.Me) &&
                           _provisioning.TryCraftDungeonConsolidationItems(
                               SquadContext.ActiveSettings ?? SquadSettings.Instance,
                               SquadContext.GetLeaderStateSnapshot()),
                    new Action(ctx => { _diagnosticBranch = "dungeon-item-craft"; return RunStatus.Success; })
                ),

                new Decorator(
                    ctx =>
                    {
                        var me = StyxWoW.Me;
                        if (!SquadContext.IsDungeonModeActive || me == null || !SquadDungeonService.IsInDungeonMap(me))
                            return false;
                        var leader = SquadContext.GetLeaderStateSnapshot();
                        return CanRunDungeonObjectScripts(
                            inDungeonMode: true,
                            meInCombat: me.Combat,
                            leaderInCombat: leader?.InCombat == true,
                            leaderFocusTargetGuid: leader?.FocusTargetGuid ?? 0UL,
                            combatOrHealNeeded: IsCombatOrHealNeeded(),
                            hasNearbyThreat: HasNearbySquadThreat(),
                            lootNeeded: IsLootNeeded(),
                            restOrProvisionNeeded: IsRestingPhaseActive() || IsProvisioningTickNeeded());
                    },
                    new Action(ctx =>
                    {
                        _dungeonObjectScriptTicked = true;
                        return TraceDungeonBranch("object-script", () => _dungeon.TryRunDungeonObjectBehaviors() ? RunStatus.Success : RunStatus.Failure);
                    })
                ),

                // 10. Zone Migration & Travel / Pull / Roam
                new Action(ctx => TraceDungeonBranch("travel-or-pull", RunTravelOrPullBehavior))
            );
        }

        private static bool ShouldPauseMovement()
        {
            var leader = SquadContext.GetLeaderStateSnapshot();
            if (leader != null && leader.Phase == SquadPhase.Paused)
                return true;

            var settings = SquadContext.ActiveSettings;
            if (settings != null && !settings.IsCoordinator)
            {
                if (!SquadContext.IsIpcConnected)
                    return true;

                var me = StyxWoW.Me;
                bool isDeadOrGhost = me != null && (me.Dead || me.IsGhost);
                if (leader == null && !isDeadOrGhost && (me == null || !me.Combat))
                    return true;
            }
            return false;
        }

        private RunStatus RunDeathAndCorpseBehavior()
        {
            var me = StyxWoW.Me;
            if (me == null)
                return RunStatus.Failure;

            if (IsTransientWorldTransition(StyxWoW.IsInWorld, _lastMapChangeUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), AreLocalDescriptorsStable()))
                return RunStatus.Success;

            if (_travelProgress.LastReachedSequence != 0)
                _travelProgress.LastReachedSequence = 0;

            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            var leader = SquadContext.GetLeaderStateSnapshot();

            if (!me.IsGhost)
            {
                _diedInsideDungeon ??= SquadDungeonService.IsInDungeonMap(me);
                if (_diedInsideDungeon == true && _deathDungeonId == 0)
                {
                    var deathDungeon = global::Bots.DungeonBuddy.DungeonManager.CurrentDungeon;
                    _deathDungeonId = deathDungeon?.DungeonId ?? leader?.ActiveDungeonId ?? 0U;
                    _deathDungeonEntrance = deathDungeon?.Entrance ?? WoWPoint.Empty;
                    Logging.WriteDebug("[PartyGrind CorpseRun {0}] Died in dungeonId={1} map={2} entrance=({3:F1},{4:F1},{5:F1})",
                        me.Name, _deathDungeonId, me.MapId, _deathDungeonEntrance.X, _deathDungeonEntrance.Y, _deathDungeonEntrance.Z);
                    if (_recentDungeonSnapshots.Count > 0)
                    {
                        Logging.WriteDebug("[PartyGrind DeathSnapshot {0}] {1}", me.Name, string.Join(" | ", _recentDungeonSnapshots));
                        _recentDungeonSnapshots.Clear();
                    }
                }
                if (_deathStartedUtcMs == 0)
                    _deathStartedUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long deadElapsed = nowUtcMs - _deathStartedUtcMs;
                bool releaseOrdered = leader?.ReleaseCorpseOrder == true;
                bool waitExpired = deadElapsed >= Math.Max(5, settings.WaitForPartyRessSeconds) * 1000L;

                if (releaseOrdered || waitExpired)
                {
                    SquadPartySyncService.LogAction("Releasing spirit");
                    Lua.DoString("RepopMe()");
                }
                else
                {
                    SquadPartySyncService.LogAction("Waiting for resurrection");
                    if (me.IsMoving) WoWMovement.MoveStop();
                }
                return RunStatus.Success;
            }

            _deathStartedUtcMs = 0;
            long ghostNowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            WoWPoint ghostPosition = me.Location;

            WoWPoint corpsePoint = me.CorpsePoint;
            if (SquadContext.IsDungeonModeActive && _diedInsideDungeon != false)
            {
                bool insideDungeon = SquadDungeonService.IsInDungeonMap(me);
                if (insideDungeon)
                {
                    _lastGhostPosition = WoWPoint.Empty;
                    _nextGhostEntranceResolveUtcMs = 0;
                    _ghostEntrance = WoWPoint.Empty;
                    _ghostEntranceDungeonId = 0;
                    _ghostPortalApproach = WoWPoint.Empty;
                    ResetGhostPortalProgressState();
                    _rejectedGhostEntranceUntilUtcMs.Clear();
                    _rejectedGhostEntrancePoints.Clear();
                    if (!me.IsSwimming && !me.IsFlying &&
                        (me.MovementInfo.IsDescending ||
                         (WoWMovement.ActiveInputControl.Flags & (WoWMovement.MovementDirection.PitchDown | WoWMovement.MovementDirection.Descend)) != WoWMovement.MovementDirection.None))
                    {
                        WoWMovement.MoveStop(WoWMovement.MovementDirection.PitchDown | WoWMovement.MovementDirection.Descend);
                    }
                }
                else
                {
                    WoWPoint dungeonEntrance = ResolveGhostDungeonEntrance(me, leader);
                    if (dungeonEntrance != WoWPoint.Zero)
                    {
                        float entranceDistance = me.Location.Distance(dungeonEntrance);
                        if (entranceDistance <= 25f && _ghostPortalInitialApproach == WoWPoint.Empty)
                            _ghostPortalInitialApproach = ghostPosition;

                        bool hasActivePortalStep = _ghostPortalStepTarget != WoWPoint.Empty &&
                                                   ghostNowUtcMs < _ghostPortalStepActiveUntilUtcMs &&
                                                   entranceDistance <= 25f;
                        if (entranceDistance > 6f && !hasActivePortalStep)
                        {
                            var currentDungeon = global::Bots.DungeonBuddy.DungeonManager.CurrentDungeon;
                            if (ShouldUseFlyingGhostApproach(
                                    currentDungeon?.IsFlyingCorpseRun == true,
                                    me.IsGhost,
                                    Flightor.CanFly,
                                    me.MovementInfo.IsFlying,
                                    me.MapId))
                            {
                                WoWPoint flyTarget = dungeonEntrance;
                                var crumbs = currentDungeon?.CorpseRunBreadCrumb;
                                if (crumbs != null && crumbs.Count > 0)
                                {
                                    flyTarget = crumbs.Peek();
                                    if (flyTarget != WoWPoint.Zero && me.Location.Distance2DSqr(flyTarget) < 225f && crumbs.Count > 1)
                                    {
                                        crumbs.Dequeue();
                                        flyTarget = crumbs.Peek();
                                    }
                                }
                                if (flyTarget == WoWPoint.Zero)
                                    flyTarget = dungeonEntrance;

                                _ghostPortalApproach = ghostPosition;
                                _lastGhostPosition = ghostPosition;
                                _ghostApproachStageTarget = flyTarget;
                                Flightor.MoveTo(flyTarget);
                                bool flyStalled = EvaluateGhostPortalProgress(
                                    entranceDistance,
                                    ref _ghostBestEntranceDistance,
                                    ref _lastGhostProgressUtcMs,
                                    ghostNowUtcMs);
                                if (flyStalled)
                                    RejectCurrentGhostEntranceSource(ghostNowUtcMs);
                                if (flyStalled || ghostNowUtcMs >= _nextGhostApproachLogUtcMs)
                                {
                                    _nextGhostApproachLogUtcMs = ghostNowUtcMs + 5000L;
                                    Logging.WriteDebug("[PartyGrind CorpseRun {0}] Flying portal approach distance={1:F1} stalled={2} pos=({3:F1},{4:F1},{5:F1}) target=({6:F1},{7:F1},{8:F1})",
                                        me.Name, entranceDistance, flyStalled, me.Location.X, me.Location.Y, me.Location.Z,
                                        flyTarget.X, flyTarget.Y, flyTarget.Z);
                                }
                                return RunStatus.Success;
                            }

                            _ghostPortalApproach = ghostPosition;
                            _lastGhostPosition = ghostPosition;
                            uint entranceDungeonId = _ghostEntranceDungeonId != 0
                                ? _ghostEntranceDungeonId
                                : ResolveGhostDungeonId(leader);
                            WoWPoint approachTarget = entranceDungeonId != 0
                                ? global::Bots.DungeonBuddy.DungeonManager.ResolveEntranceApproachWaypoint(entranceDungeonId, me.Location, dungeonEntrance)
                                : dungeonEntrance;
                            if (ShouldResetGhostApproachProgress(_ghostApproachStageTarget, approachTarget))
                            {
                                _ghostBestRouteGeneration = 0;
                                _ghostBestRouteDistance = float.MaxValue;
                                _ghostBestEntranceDistance = float.MaxValue;
                                _lastGhostProgressUtcMs = 0;
                            }
                            _ghostApproachStageTarget = approachTarget;

                            MoveResult result = entranceDungeonId != 0
                                ? global::Bots.DungeonBuddy.DungeonManager.MoveToDungeonEntrance(
                                    entranceDungeonId,
                                    dungeonEntrance,
                                    "Dungeon CorpseRun: returning to portal")
                                : Navigator.MoveTo(dungeonEntrance, "Dungeon CorpseRun: returning to portal");
                            bool routeMatchesEntrance = Navigator.Destination != WoWPoint.Zero &&
                                                        Navigator.Destination.Distance(approachTarget) <= 2f;
                            WoWPoint[] remainingPath = result == MoveResult.Moved && routeMatchesEntrance
                                ? Navigator.GetRemainingNavPath()
                                : Array.Empty<WoWPoint>();
                            bool hasRoutePath = result == MoveResult.Moved && routeMatchesEntrance && remainingPath.Length > 0;
                            float progressMetric = ComputeGhostPortalProgressDistance(
                                me.Location,
                                approachTarget,
                                hasRoutePath ? remainingPath : null);
                            bool stalled = EvaluateGhostPortalProgress(
                                progressMetric,
                                hasRoutePath,
                                Navigator.CurrentPathGeneration,
                                ref _ghostBestRouteGeneration,
                                ref _ghostBestRouteDistance,
                                ref _ghostBestEntranceDistance,
                                ref _lastGhostProgressUtcMs,
                                ghostNowUtcMs);

                            if (result != MoveResult.ReachedDestination && (stalled || ghostNowUtcMs >= _nextGhostApproachLogUtcMs))
                            {
                                _nextGhostApproachLogUtcMs = ghostNowUtcMs + 5000L;
                                Logging.WriteDebug("[PartyGrind CorpseRun {0}] Portal approach distance={1:F1} result={2} stalled={3} pos=({4:F1},{5:F1},{6:F1}) portal=({7:F1},{8:F1},{9:F1}) step=({10:F1},{11:F1},{12:F1}) attempt={13}",
                                    me.Name, entranceDistance, result, stalled, me.Location.X, me.Location.Y, me.Location.Z,
                                    dungeonEntrance.X, dungeonEntrance.Y, dungeonEntrance.Z,
                                    approachTarget.X, approachTarget.Y, approachTarget.Z, ++_ghostApproachAttempts);
                            }

                            bool failedMove = result == MoveResult.PathGenerationFailed || result == MoveResult.Failed;
                            if (failedMove)
                                _ghostPathFailures++;
                            long stallElapsedMs = stalled && _lastGhostProgressUtcMs > 0
                                ? Math.Max(0L, ghostNowUtcMs - _lastGhostProgressUtcMs)
                                : 0L;
                            if (ShouldRejectGhostSourceOnApproachFailure(
                                    _ghostEntranceSource, stalled, failedMove, (float)entranceDistance, _ghostPathFailures, GhostPortalMaxFailedMoves, stallElapsedMs))
                                RejectCurrentGhostEntranceSource(ghostNowUtcMs);
                            else if (result is MoveResult.Moved or MoveResult.ReachedDestination)
                                _ghostPathFailures = 0;

                            return RunStatus.Success;
                        }

                        global::Bots.DungeonBuddy.DungeonManager.ReleaseEntranceMovement();
                        if (hasActivePortalStep)
                        {
                            if (me.Location.Distance(_ghostPortalStepTarget) <= 1.5f ||
                                !MoveAlongGhostPortalStep(_ghostPortalStepTarget, portalPoint: dungeonEntrance))
                            {
                                _ghostPortalStepActiveUntilUtcMs = 0;
                            }
                        }
                        else if (ghostNowUtcMs >= _nextGhostPortalAttemptUtcMs)
                        {
                            if (ShouldRejectGhostEntranceSource(_ghostPortalAttempts, GhostPortalMaxAttemptsPerSource))
                            {
                                Logging.WriteDebug("[PartyGrind CorpseRun {0}] Exhausted {1} portal crossing attempts on source={2}; switching source.",
                                    me.Name, _ghostPortalAttempts, _ghostEntranceSource);
                                RejectCurrentGhostEntranceSource(ghostNowUtcMs);
                                return RunStatus.Success;
                            }

                            var portalObject = ObjectManager.GetObjectsOfType<WoWGameObject>()
                                .FirstOrDefault(o => o != null && o.IsValid && IsDungeonPortalEntry(o.Entry) &&
                                                     o.Location.Distance(me.Location) <= 40f);
                            bool preferInteract = ShouldPreferGhostPortalInteract(
                                portalObject != null,
                                _ghostPortalInteractAttempts,
                                _ghostPortalSweepAttempts);
                            if (preferInteract && portalObject != null)
                            {
                                SquadPartySyncService.LogAction("Dungeon CorpseRun: interacting with entrance portal");
                                int interactAttempt = ++_ghostPortalInteractAttempts;
                                _nextGhostPortalAttemptUtcMs = ghostNowUtcMs + GhostPortalStepCommitMs;
                                TryInteractWithGhostPortal(portalObject, interactAttempt);
                            }
                            else
                            {
                                _nextGhostPortalAttemptUtcMs = ghostNowUtcMs + GhostPortalStepCommitMs;
                                WoWPoint approachOrigin = IsUsablePoint(_ghostPortalInitialApproach)
                                    ? _ghostPortalInitialApproach
                                    : (_ghostPortalApproach != WoWPoint.Empty ? _ghostPortalApproach : me.Location);
                                IReadOnlyList<WoWPoint> triggerCandidates = Styx.WoWInternals.DBC.AreaTrigger.FindTriggerPointsNear(me.MapId, dungeonEntrance, 45f, 20f);
                                WoWPoint rawStep = SelectGhostPortalSweepTarget(
                                    approachOrigin,
                                    me.Location,
                                    dungeonEntrance,
                                    _ghostPortalSweepAttempts++,
                                    triggerCandidates);
                                WoWPoint stepThrough = global::Bots.DungeonBuddy.Avoidance.Helpers.SnapToNavHeight(rawStep);
                                if (dungeonEntrance != WoWPoint.Zero && MathF.Abs(stepThrough.Z - dungeonEntrance.Z) > 6f)
                                    stepThrough = new WoWPoint(stepThrough.X, stepThrough.Y, dungeonEntrance.Z);
                                _ghostPortalStepTarget = stepThrough;
                                _ghostPortalStepActiveUntilUtcMs = ghostNowUtcMs + GhostPortalStepCommitMs;
                                SquadPartySyncService.LogAction("Dungeon CorpseRun: stepping through entrance portal");
                                int stepAttempt = ++_ghostPortalAttempts;
                                if (!MoveAlongGhostPortalStep(stepThrough, stepAttempt, _ghostEntranceSource, dungeonEntrance))
                                    _ghostPortalStepActiveUntilUtcMs = 0;
                            }
                        }
                        return RunStatus.Success;
                    }

                    if (ghostNowUtcMs >= _nextGhostNoEntranceLogUtcMs)
                    {
                        Logging.WriteDebug("[PartyGrind CorpseRun {0}] No dungeon entrance target; falling back to corpse run. dungeonId={1} map={2} corpse=({3:F1},{4:F1},{5:F1})",
                            me.Name, leader?.ActiveDungeonId ?? 0U, me.MapId, corpsePoint.X, corpsePoint.Y, corpsePoint.Z);
                        _nextGhostNoEntranceLogUtcMs = ghostNowUtcMs + 10000L;
                    }
                }
            }

            WoWPoint targetPoint = corpsePoint;
            if (leader != null && leader.SquadCorpseRallyX != 0 && leader.SquadCorpseRallyY != 0)
            {
                var rally = new WoWPoint(leader.SquadCorpseRallyX, leader.SquadCorpseRallyY, leader.SquadCorpseRallyZ);
                if (rally.Distance(corpsePoint) <= 40f)
                    targetPoint = rally;
            }

            // Navigate to within 30 yards of the actual corpse. The rally waypoint is
            // only an intermediate target when it leads toward the corpse area.
            if (me.Location.Distance(corpsePoint) > 30f)
            {
                WoWPoint moveTarget = me.Location.Distance(targetPoint) <= 30f ? corpsePoint : targetPoint;
                SquadPartySyncService.LogAction("Moving to corpse");
                Navigator.MoveTo(moveTarget, "CorpseRun: returning to squad corpse");
                return RunStatus.Success;
            }

            // Wait briefly for squadmate ghosts before retrieving corpse if others are also ghosts nearby.
            SquadPartySyncService.LogAction("Retrieving corpse");
            Lua.DoString("RetrieveCorpse()");
            return RunStatus.Success;
        }

        private static bool IsDungeonPortalEntry(uint entry) => entry is 192507U or 207896U;

        private static bool IsUsablePoint(WoWPoint point) =>
            point.IsValid && point != WoWPoint.Empty && point != WoWPoint.Zero;

        internal static bool IsUsableGhostEntrancePoint(WoWPoint point, WoWPoint referenceLocation)
        {
            if (!IsUsablePoint(point))
                return false;
            return !(MathF.Abs(point.Z) < 0.01f && MathF.Abs(referenceLocation.Z) > 25f);
        }

        internal static bool ShouldRejectGhostSourceOnApproachFailure(
            string source,
            bool stalled,
            bool failedMove,
            float entranceDistance,
            int pathFailures,
            int maxFailures = GhostPortalMaxFailedMoves,
            long stallElapsedMs = 0L,
            long trustedDistantMaxStallMs = GhostPortalTrustedDistantMaxStallMs)
        {
            if (failedMove && pathFailures >= maxFailures)
                return true;
            if (!stalled)
                return false;
            bool trustedEntrance = string.Equals(source, "death-script", StringComparison.Ordinal) ||
                                   string.Equals(source, "dungeon-script", StringComparison.Ordinal);
            if (trustedEntrance && entranceDistance > 25f)
                return stallElapsedMs >= trustedDistantMaxStallMs;
            return true;
        }

        internal static WoWPoint ComputePortalStepThrough(WoWPoint current, WoWPoint entrance)
        {
            float dx = entrance.X - current.X;
            float dy = entrance.Y - current.Y;
            float horizontalLength = MathF.Sqrt(dx * dx + dy * dy);
            return horizontalLength > 0.1f
                ? new WoWPoint(entrance.X + dx / horizontalLength * 4f, entrance.Y + dy / horizontalLength * 4f, entrance.Z)
                : entrance;
        }

        internal static bool ShouldRejectGhostEntranceSource(int attemptCount, int maxAttempts = GhostPortalMaxAttemptsPerSource) =>
            attemptCount >= maxAttempts;

        internal static bool ShouldPreferGhostPortalInteract(bool hasPortalObject, int interactAttempts, int sweepAttempts) =>
            hasPortalObject &&
            interactAttempts < GhostPortalMaxInteractAttemptsPerSource &&
            (interactAttempts + sweepAttempts) % 2 == 0;

        internal static WoWPoint SelectGhostPortalSweepTarget(
            WoWPoint initialApproach,
            WoWPoint current,
            WoWPoint entrance,
            int attemptIndex,
            IReadOnlyList<WoWPoint>? areaTriggerCandidates = null)
        {
            WoWPoint anchor = IsUsablePoint(initialApproach) && initialApproach.Distance2D(entrance) > 0.5f
                ? initialApproach
                : current;
            float dx = entrance.X - anchor.X;
            float dy = entrance.Y - anchor.Y;
            float len = MathF.Sqrt(dx * dx + dy * dy);
            float fx = len > 0.1f ? dx / len : 0f;
            float fy = len > 0.1f ? dy / len : 1f;

            var candidates = new List<WoWPoint>();
            void AddUnique(WoWPoint candidate)
            {
                if (IsUsablePoint(candidate) && !candidates.Any(existing => existing.Distance2D(candidate) <= 1.5f))
                    candidates.Add(candidate);
            }

            AddUnique(new WoWPoint(entrance.X + fx * 5f, entrance.Y + fy * 5f, entrance.Z));
            AddUnique(new WoWPoint(entrance.X + fx * 11f, entrance.Y + fy * 11f, entrance.Z));

            if (areaTriggerCandidates != null)
            {
                int addedTriggers = 0;
                for (int i = 0; i < areaTriggerCandidates.Count && addedTriggers < 4; i++)
                {
                    WoWPoint trigger = areaTriggerCandidates[i];
                    if (!IsUsablePoint(trigger) || trigger.Distance2D(entrance) <= 1.5f)
                        continue;

                    float tdx = trigger.X - anchor.X;
                    float tdy = trigger.Y - anchor.Y;
                    float tlen = MathF.Sqrt(tdx * tdx + tdy * tdy);
                    WoWPoint through = tlen > 0.1f
                        ? new WoWPoint(trigger.X + tdx / tlen * 2.5f, trigger.Y + tdy / tlen * 2.5f, trigger.Z)
                        : trigger;
                    AddUnique(through);
                    addedTriggers++;
                }
            }

            float baseAngle = MathF.Atan2(fy, fx);
            float[] sweepDegrees = { 35f, -35f, 75f, -75f, 120f, -120f, 180f };
            foreach (float deg in sweepDegrees)
            {
                float rad = baseAngle + deg * (MathF.PI / 180f);
                AddUnique(new WoWPoint(entrance.X + MathF.Cos(rad) * 9.5f, entrance.Y + MathF.Sin(rad) * 9.5f, entrance.Z));
            }

            int index = Math.Clamp(attemptIndex, 0, candidates.Count - 1);
            return candidates[index];
        }

        private void ResetGhostPortalProgressState()
        {
            _ghostApproachStageTarget = WoWPoint.Empty;
            _ghostPortalAttempts = 0;
            _ghostPortalInteractAttempts = 0;
            _ghostPortalSweepAttempts = 0;
            _ghostApproachAttempts = 0;
            _ghostPortalInitialApproach = WoWPoint.Empty;
            _ghostPortalStepTarget = WoWPoint.Empty;
            _ghostPortalStepActiveUntilUtcMs = 0;
            _nextGhostPortalAttemptUtcMs = 0;
            _nextGhostApproachLogUtcMs = 0;
            _ghostBestRouteGeneration = 0;
            _ghostBestRouteDistance = float.MaxValue;
            _ghostBestEntranceDistance = float.MaxValue;
            _lastGhostProgressUtcMs = 0;
            _ghostPathFailures = 0;
        }

        private void RejectCurrentGhostEntranceSource(long nowUtcMs)
        {
            global::Bots.DungeonBuddy.DungeonManager.ReleaseEntranceMovement();
            if (!string.IsNullOrEmpty(_ghostEntranceSource) &&
                !string.Equals(_ghostEntranceSource, "area-trigger", StringComparison.Ordinal))
                _rejectedGhostEntranceUntilUtcMs[_ghostEntranceSource] = nowUtcMs + 30000L;
            if (IsUsablePoint(_ghostEntrance))
                _rejectedGhostEntrancePoints.Add((_ghostEntrance, nowUtcMs + 30000L));
            _ghostEntrance = WoWPoint.Empty;
            _ghostEntranceSource = string.Empty;
            _nextGhostEntranceResolveUtcMs = 0;
            ResetGhostPortalProgressState();
            Navigator.Clear();
        }

        internal static bool IsPortalTransitionMemoryException(Exception? ex) =>
            ex is global::GreenMagic.InjectionSEHException ||
            ex is AccessViolationException ||
            ex is InvalidObjectPointerException;

        internal static bool ExecutePortalTransitionAction(bool inGameAndValid, System.Action action) =>
            ExecutePortalTransitionAction(inGameAndValid, () =>
            {
                action();
                return true;
            });

        internal static bool ExecutePortalTransitionAction(bool inGameAndValid, Func<bool> action)
        {
            if (!inGameAndValid || action == null)
                return false;

            try
            {
                return action();
            }
            catch (Exception ex) when (IsPortalTransitionMemoryException(ex))
            {
                Logging.WriteDebug("[PartyGrind CorpseRun] Ignoring transient portal transition error: {0}", ex.Message);
                return false;
            }
        }

        private static bool ExecutePortalTransitionAction(Func<bool> isValid, Func<bool> action)
        {
            if (isValid == null || action == null)
                return false;

            try
            {
                return isValid() && action();
            }
            catch (Exception ex) when (IsPortalTransitionMemoryException(ex))
            {
                Logging.WriteDebug("[PartyGrind CorpseRun] Ignoring transient portal transition error: {0}", ex.Message);
                return false;
            }
        }

        private static bool TryInteractWithGhostPortal(WoWGameObject portalObject, int attempt) =>
            ExecutePortalTransitionAction(
                () => StyxWoW.IsInGame && StyxWoW.IsInWorld && StyxWoW.Me is { IsValid: true } &&
                      AreLocalDescriptorsStable() && portalObject is { IsValid: true },
                () =>
                {
                    if (!StyxWoW.IsInGame || !StyxWoW.IsInWorld || StyxWoW.Me is not { IsValid: true } || !portalObject.IsValid)
                        return false;
                    var me = StyxWoW.Me!;
                    string playerName = me.Name;
                    uint entry = portalObject.Entry;
                    double distance = portalObject.Distance;
                    WoWPoint pos = me.Location;
                    portalObject.Interact();
                    Logging.WriteDebug("[PartyGrind CorpseRun {0}] Portal interact entry={1} distance={2:F1} pos=({3:F1},{4:F1},{5:F1}) attempt={6}",
                        playerName, entry, distance, pos.X, pos.Y, pos.Z, attempt);
                    return true;
                });

        private static bool MoveAlongGhostPortalStep(
            WoWPoint stepTarget,
            int stepAttempt = 0,
            string? source = null,
            WoWPoint portalPoint = default) =>
            ExecutePortalTransitionAction(
                () => StyxWoW.IsInGame && StyxWoW.IsInWorld && StyxWoW.Me is { IsValid: true } && AreLocalDescriptorsStable(),
                () =>
                {
                    var me = StyxWoW.Me!;
                    string playerName = me.Name;
                    uint mapId = me.MapId;
                    WoWPoint currentLocation = me.Location;
                    if (portalPoint != default && portalPoint != WoWPoint.Zero && MathF.Abs(stepTarget.Z - portalPoint.Z) > 6f)
                        stepTarget = new WoWPoint(stepTarget.X, stepTarget.Y, portalPoint.Z);
                    bool canNavigate = Navigator.NavigationProvider != null && Navigator.CanNavigateFully(currentLocation, stepTarget);
                    if (!StyxWoW.IsInGame || !StyxWoW.IsInWorld || StyxWoW.Me is not { IsValid: true })
                        return false;
                    bool ok;
                    if (canNavigate)
                    {
                        MoveResult moveResult = Navigator.MoveTo(stepTarget, "Dungeon CorpseRun: entering portal");
                        ok = moveResult != MoveResult.Failed && moveResult != MoveResult.PathGenerationFailed;
                    }
                    else
                    {
                        WoWMovement.ClickToMove(stepTarget);
                        ok = true;
                    }
                    if (stepAttempt > 0)
                    {
                        Logging.WriteDebug("[PartyGrind CorpseRun {0}] Portal step attempt={1} map={2} source={3} pos=({4:F1},{5:F1},{6:F1}) portal=({7:F1},{8:F1},{9:F1}) step=({10:F1},{11:F1},{12:F1})",
                            playerName, stepAttempt, mapId, source ?? string.Empty, currentLocation.X, currentLocation.Y, currentLocation.Z,
                            portalPoint.X, portalPoint.Y, portalPoint.Z, stepTarget.X, stepTarget.Y, stepTarget.Z);
                    }
                    return ok;
                });

        private static bool TryResolveGhostCorpseEntrance(WoWPoint ghostCorpse, WoWPoint meLocation, out WoWPoint resolved)
        {
            resolved = WoWPoint.Zero;
            if (!IsUsablePoint(ghostCorpse))
                return false;
            if (IsUsableGhostEntrancePoint(ghostCorpse, meLocation))
            {
                resolved = ghostCorpse;
                return true;
            }
            if (Navigator.IsNavigatorLoaded)
            {
                List<float>? heights = Navigator.FindHeights(ghostCorpse.X, ghostCorpse.Y);
                if (heights != null && heights.Count > 0)
                {
                    float bestZ = heights.OrderBy(h => MathF.Abs(h - meLocation.Z)).First();
                    if (MathF.Abs(bestZ - meLocation.Z) <= 25f)
                    {
                        resolved = new WoWPoint(ghostCorpse.X, ghostCorpse.Y, bestZ);
                        return true;
                    }
                }
            }
            return false;
        }

        private uint ResolveGhostDungeonId(SquadLeaderState? leader) =>
            _deathDungeonId != 0
                ? _deathDungeonId
                : leader is { ActiveDungeonId: not 0 }
                    ? leader.ActiveDungeonId
                    : global::Bots.DungeonBuddy.DungeonManager.CurrentDungeon?.DungeonId ?? 0U;

        private WoWPoint ResolveGhostDungeonEntrance(LocalPlayer me, SquadLeaderState? leader)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            uint dungeonId = ResolveGhostDungeonId(leader);
            if (now < _nextGhostEntranceResolveUtcMs && IsUsablePoint(_ghostEntrance) && _ghostEntranceDungeonId == dungeonId)
                return _ghostEntrance;

            _nextGhostEntranceResolveUtcMs = now + 5000L;
            _ghostEntranceDungeonId = dungeonId;
            _rejectedGhostEntrancePoints.RemoveAll(p => now >= p.UntilUtcMs);
            WoWPoint previousEntrance = _ghostEntrance;
            string previousSource = _ghostEntranceSource;
            string source = "none";
            WoWPoint selected = WoWPoint.Zero;

            WoWPoint dungeonScriptEntrance = dungeonId != 0
                ? global::Bots.DungeonBuddy.DungeonManager.GetEntranceForDungeon(dungeonId)
                : WoWPoint.Zero;
            WoWPoint recentOutside = dungeonId != 0 ? _dungeon.GetRecentOutsideEntrance(dungeonId, me.MapId) : WoWPoint.Zero;
            WoWPoint leaderPortal = _dungeon.GetGhostDungeonEntranceTarget();
            WoWPoint ghostCorpse = me.InstanceCorpseLocation;

            var portalObject = ObjectManager.GetObjectsOfType<WoWGameObject>()
                .FirstOrDefault(o => o != null && o.IsValid && IsDungeonPortalEntry(o.Entry) &&
                                     o.Location.Distance(me.Location) <= 60f);
            if (portalObject != null && !IsGhostSourceRejected("portal-object", portalObject.Location, now))
            {
                selected = portalObject.Location;
                source = "portal-object";
            }
            else if (IsUsablePoint(_deathDungeonEntrance) && !IsGhostSourceRejected("death-script", _deathDungeonEntrance, now))
            {
                selected = _deathDungeonEntrance;
                source = "death-script";
            }
            else if (IsUsablePoint(dungeonScriptEntrance) && !IsGhostSourceRejected("dungeon-script", dungeonScriptEntrance, now))
            {
                selected = dungeonScriptEntrance;
                source = "dungeon-script";
            }
            else if (IsUsablePoint(recentOutside) && !IsGhostSourceRejected("recent-outside", recentOutside, now))
            {
                selected = recentOutside;
                source = "recent-outside";
            }
            else if (IsUsablePoint(leaderPortal) && !IsGhostSourceRejected("leader-portal", leaderPortal, now))
            {
                selected = leaderPortal;
                source = "leader-portal";
            }
            else if (TryResolveGhostCorpseEntrance(ghostCorpse, me.Location, out WoWPoint resolvedGhostCorpse) &&
                     !IsGhostSourceRejected("ghost-entrance", resolvedGhostCorpse, now))
            {
                selected = resolvedGhostCorpse;
                source = "ghost-entrance";
            }
            else
            {
                WoWPoint anchor = IsUsablePoint(dungeonScriptEntrance)
                    ? dungeonScriptEntrance
                    : (IsUsablePoint(ghostCorpse) ? ghostCorpse : me.Location);
                foreach (WoWPoint trigger in Styx.WoWInternals.DBC.AreaTrigger.FindTriggerPointsNear(me.MapId, anchor, 50f, 20f))
                {
                    if (!IsGhostSourceRejected("area-trigger", trigger, now))
                    {
                        selected = trigger;
                        source = "area-trigger";
                        break;
                    }
                }
            }

            _ghostEntrance = selected;
            if (!string.Equals(source, previousSource, StringComparison.Ordinal) ||
                _ghostEntrance.Distance(previousEntrance) > 1f)
            {
                Logging.WriteDebug("[PartyGrind CorpseRun {0}] Entrance target source={1} dungeonId={2} target=({3:F1},{4:F1},{5:F1})",
                    me.Name, source, dungeonId, _ghostEntrance.X, _ghostEntrance.Y, _ghostEntrance.Z);
                _ghostEntranceSource = source;
                ResetGhostPortalProgressState();
            }

            return _ghostEntrance;
        }

        internal static (bool Known, WoWPoint Position) TryGetEffectiveTankPosition(SquadLeaderState? leader, uint myMapId)
        {
            if (leader == null)
                return (false, WoWPoint.Zero);

            if (leader.EffectiveTankGuid != 0)
            {
                if (leader.LeaderGuid == leader.EffectiveTankGuid && leader.MapId == myMapId && !leader.IsDead && !leader.IsGhost)
                    return (true, new WoWPoint(leader.X, leader.Y, leader.Z));

                var tankMember = leader.Members?.FirstOrDefault(m => m.Guid == leader.EffectiveTankGuid);
                if (tankMember != null && tankMember.IsConnected && !tankMember.IsDead && !tankMember.IsGhost && tankMember.MapId == myMapId)
                    return (true, new WoWPoint(tankMember.X, tankMember.Y, tankMember.Z));

                var pugTank = ObjectManager.GetObjectByGuid<WoWPlayer>(leader.EffectiveTankGuid);
                if (pugTank != null && pugTank.IsValid && !pugTank.Dead)
                    return (true, pugTank.Location);

                return (false, WoWPoint.Zero);
            }

            var designatedTank = leader.Members?.FirstOrDefault(m => m.Role == SquadRole.TankLeader);
            if (designatedTank != null && designatedTank.IsConnected && !designatedTank.IsDead && !designatedTank.IsGhost && designatedTank.MapId == myMapId)
                return (true, new WoWPoint(designatedTank.X, designatedTank.Y, designatedTank.Z));

            if (leader.MapId == myMapId && leader.EffectiveTankGuid == 0 && !leader.IsDead && !leader.IsGhost)
                return (true, new WoWPoint(leader.X, leader.Y, leader.Z));

            return (false, WoWPoint.Zero);
        }

        internal static bool ShouldClearCoordinatorTargetsWhenDead(bool isDead, bool isGhost)
        {
            return isDead || isGhost;
        }

        internal static float GetTrueDungeonMeleeReach(float selfCombatReach, float targetCombatReach, bool targetIsPlayer = false)
        {
            return targetIsPlayer ? 3.5f : MathF.Max(5f, selfCombatReach + 1.3333334f + targetCombatReach);
        }

        internal static bool IsDungeonMeleeInTrueSpellRange(float distanceToTarget, float selfCombatReach, float targetCombatReach, bool targetIsPlayer = false)
        {
            return distanceToTarget <= GetTrueDungeonMeleeReach(selfCombatReach, targetCombatReach, targetIsPlayer);
        }

        internal static bool CanSwitchDungeonMeleeToNearbyAdd(
            bool primaryInMeleeRange,
            bool tankKnown,
            float tankDistanceToPrimary,
            float primaryMeleeGateReach,
            float candidateDistanceToSelf,
            float candidateDistanceToTank,
            float candidateMeleeGateReach = 0f)
        {
            if (primaryInMeleeRange)
                return false;
            if (!tankKnown || tankDistanceToPrimary <= primaryMeleeGateReach)
                return false;
            float addGate = candidateMeleeGateReach > 0f ? candidateMeleeGateReach : primaryMeleeGateReach;
            return candidateDistanceToSelf <= addGate || candidateDistanceToTank <= addGate;
        }

        private static bool TrySelectNearbyEngagedDungeonAdd(
            LocalPlayer me,
            bool tankKnown,
            WoWPoint tankPos,
            SquadLeaderState? leader,
            ulong primaryGuid,
            float tankDistToPrimary,
            float primaryMeleeGateReach,
            out WoWUnit? selectedAdd)
        {
            selectedAdd = null;
            if (!tankKnown || tankDistToPrimary <= primaryMeleeGateReach)
                return false;

            WoWUnit? best = null;
            float bestDist = float.MaxValue;
            var memberGuids = SquadContext.GetKnownMemberGuids();

            void ConsiderCandidate(WoWUnit? candidate)
            {
                if (candidate == null || !candidate.IsValid || candidate.Dead || !candidate.CanSelect || candidate.Guid == primaryGuid)
                    return;
                if (!candidate.Attackable || candidate.IsFriendly || candidate.IsPlayer ||
                    SquadCcSafety.IsCrowdControlDisqualifyingTarget(candidate) ||
                    SquadTankBridge.ShouldDeprioritizeNexusFrayerOffTarget(candidate) ||
                    IsTargetProtectedForPullFocus(candidate.Guid, primaryGuid))
                    return;
                bool engagedWithSquad = candidate.Combat &&
                                        (candidate.IsTargetingMyPartyMember ||
                                         candidate.IsTargetingMeOrPet ||
                                         candidate.TaggedByMe ||
                                         (candidate.CurrentTargetGuid != 0 && memberGuids.Contains(candidate.CurrentTargetGuid)));
                if (!engagedWithSquad)
                    return;

                float distSelf = (float)candidate.Distance;
                float distTank = (float)candidate.Location.Distance(tankPos);
                float candidateGate = GetTrueDungeonMeleeReach(me.CombatReach, candidate.CombatReach, candidate.IsPlayer);
                if (!CanSwitchDungeonMeleeToNearbyAdd(false, tankKnown, tankDistToPrimary, primaryMeleeGateReach, distSelf, distTank, candidateGate))
                    return;
                if (distSelf >= bestDist)
                    return;
                if (global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(candidate.Location))
                    return;
                if (distSelf > candidateGate && !Navigator.CanNavigateFully(me.Location, candidate.Location))
                    return;

                best = candidate;
                bestDist = distSelf;
            }

            if (leader != null && leader.SecondaryTargetGuid != 0 && leader.SecondaryTargetGuid != primaryGuid)
                ConsiderCandidate(ObjectManager.GetObjectByGuid<WoWUnit>(leader.SecondaryTargetGuid));

            foreach (WoWUnit unit in Targeting.Instance.TargetList)
                ConsiderCandidate(unit);

            selectedAdd = best;
            return selectedAdd != null;
        }

        internal static bool ShouldBlockDungeonMeleeRoutineFromRange(bool inDungeon, bool isMelee, bool isWithinMeleeRange)
        {
            return inDungeon && isMelee && !isWithinMeleeRange;
        }

        internal static bool ResolveDungeonMeleeMoveTarget(
            WoWPoint myLocation,
            WoWPoint meleePos,
            bool safeMeleePos,
            WoWPoint targetLocation,
            bool safeTargetPos,
            bool tankKnown,
            WoWPoint tankLocation,
            float meleeGateReach,
            out WoWPoint moveTarget,
            out bool isTankSideMove)
        {
            const float ArrivalTolerance = 0.8f;
            const float TightArrivalTolerance = 0.05f;

            if (safeMeleePos && myLocation.Distance(meleePos) > ArrivalTolerance)
            {
                moveTarget = meleePos;
                isTankSideMove = true;
                return true;
            }

            bool holdBehindApproachingTank = tankKnown && tankLocation.Distance(targetLocation) > meleeGateReach;
            if (!holdBehindApproachingTank && safeTargetPos && myLocation.Distance(targetLocation) > ArrivalTolerance)
            {
                moveTarget = targetLocation;
                isTankSideMove = false;
                return true;
            }

            if (!holdBehindApproachingTank && safeMeleePos && myLocation.Distance(meleePos) > TightArrivalTolerance)
            {
                moveTarget = meleePos;
                isTankSideMove = true;
                return true;
            }

            moveTarget = WoWPoint.Empty;
            isTankSideMove = false;
            return false;
        }

        internal static bool HasUnreachableDungeonMeleeApproach(bool safeMeleePos, bool safeTargetPos, MoveResult lastMoveResult)
        {
            if (!safeMeleePos && !safeTargetPos)
                return true;

            return lastMoveResult == MoveResult.PathGenerationFailed || lastMoveResult == MoveResult.Failed;
        }

        internal static bool IsFailedDungeonMeleePrimaryActive(ulong failedTargetGuid, long failedUntilUtcMs, ulong targetGuid, long nowUtcMs)
        {
            return failedTargetGuid != 0UL && failedTargetGuid == targetGuid && nowUtcMs < failedUntilUtcMs;
        }

        private static bool TryResolveSafeDungeonMeleePosition(
            LocalPlayer me,
            WoWUnit combatTarget,
            bool tankKnown,
            WoWPoint tankPosForEngage,
            float meleeFlankRadius,
            float meleeGateReach,
            int slotIdx,
            int slotCount,
            bool bypassFailedDest,
            WoWPoint failedDest,
            out WoWPoint meleePos)
        {
            meleePos = tankKnown
                ? SquadFormationService.ComputeDungeonMeleePosition(
                    combatTarget.Location, tankPosForEngage, combatTarget.Rotation, meleeFlankRadius, slotIdx, slotCount, combatTarget.CombatReach)
                : combatTarget.Location;
            bool slotFailed = bypassFailedDest && meleePos.DistanceSqr(failedDest) <= 1.0f;
            bool withinGate = !tankKnown ||
                              combatTarget.Location.Distance(tankPosForEngage) > meleeGateReach ||
                              combatTarget.Location.Distance(meleePos) <= meleeGateReach;
            bool safePos = !slotFailed &&
                           withinGate &&
                           !global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(meleePos) &&
                           Navigator.CanNavigateFully(me.Location, meleePos);
            bool tankFailed = bypassFailedDest && tankPosForEngage.DistanceSqr(failedDest) <= 1.0f;
            if (!safePos && tankKnown && !tankFailed &&
                !global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(tankPosForEngage) &&
                Navigator.CanNavigateFully(me.Location, tankPosForEngage))
            {
                meleePos = tankPosForEngage;
                safePos = true;
            }
            return safePos;
        }

        internal const float MaxDungeonFollowerCombatJoinDistance = 55f;

        internal static bool ShouldFollowerDeferCombatForFollow(
            bool isDungeon,
            SquadRole role,
            bool meInCombat,
            bool hasSelfOrPetThreat,
            bool hasHealCandidateNearby,
            float distanceToTank,
            bool hasFocusTargetWithinJoinRange)
        {
            if (!isDungeon || role == SquadRole.TankLeader || meInCombat || hasSelfOrPetThreat || hasHealCandidateNearby)
                return false;

            if (hasFocusTargetWithinJoinRange)
                return false;

            return distanceToTank > MaxDungeonFollowerCombatJoinDistance;
        }

        private static bool HasLocalUnitOrPetThreat(LocalPlayer me)
        {
            ulong myGuid = me.Guid;
            ulong petGuid = me.GotAlivePet ? me.Pet?.Guid ?? 0UL : 0UL;
            return ObjectManager.CachedUnits.Any(u =>
                u != null && u.IsValid && !u.Dead && u.Combat && !u.IsFriendly &&
                !SquadTankBridge.IsExcludedNexusFrayerUnit(u) &&
                (u.IsTargetingMeOrPet ||
                 (myGuid != 0 && u.CurrentTargetGuid == myGuid) ||
                 (petGuid != 0 && u.CurrentTargetGuid == petGuid)));
        }

        private bool ShouldDeferFollowerCombatJoin(LocalPlayer me, SquadSettings settings, SquadLeaderState? leader)
        {
            if (!SquadContext.IsDungeonModeActive || !SquadDungeonService.IsInDungeonMap(me) ||
                settings.Role == SquadRole.TankLeader || me.Combat || leader == null ||
                !leader.HasValidMap || leader.MapId != me.MapId || leader.IsDead || leader.IsGhost)
                return false;

            if (HasLocalUnitOrPetThreat(me))
                return false;

            var (tankKnown, tankPos) = TryGetEffectiveTankPosition(leader, me.MapId);
            float distToTank = tankKnown ? (float)me.Location.Distance(tankPos) : float.MaxValue;
            bool IsJoinTargetNearby(ulong targetGuid)
            {
                if (targetGuid == 0UL)
                    return false;
                WoWUnit? unit = ObjectManager.GetObjectByGuid<WoWUnit>(targetGuid);
                return unit != null && unit.IsValid && !unit.Dead && unit.Location.Distance(me.Location) <= 45f;
            }
            bool focusNearby = IsJoinTargetNearby(leader.FocusTargetGuid) || IsJoinTargetNearby(leader.SecondaryTargetGuid);
            bool healNearby = settings.Role == SquadRole.Healer && SquadHealBridge.HasHealCandidate(leader);
            bool emergencyHealNearby = settings.Role == SquadRole.HybridOffHeal && SquadHealBridge.HasHealCandidate(leader, emergencyOnly: true);

            return ShouldFollowerDeferCombatForFollow(
                isDungeon: true,
                settings.Role,
                me.Combat,
                hasSelfOrPetThreat: false,
                healNearby || emergencyHealNearby,
                distToTank,
                focusNearby);
        }

        internal static bool CanFollowerEngageFocus(
            bool meInCombat,
            bool leaderInCombat,
            bool focusInCombat,
            bool focusTargetingParty,
            float tankDistanceToFocus)
        {
            return meInCombat || leaderInCombat || focusInCombat || focusTargetingParty || tankDistanceToFocus <= 12f;
        }

        internal static bool CanRunDungeonObjectScripts(
            bool inDungeonMode,
            bool meInCombat,
            bool leaderInCombat,
            ulong leaderFocusTargetGuid,
            bool combatOrHealNeeded,
            bool hasNearbyThreat,
            bool lootNeeded,
            bool restOrProvisionNeeded)
        {
            return inDungeonMode &&
                   !meInCombat &&
                   !leaderInCombat &&
                   leaderFocusTargetGuid == 0UL &&
                   !combatOrHealNeeded &&
                   !hasNearbyThreat &&
                   !lootNeeded &&
                   !restOrProvisionNeeded;
        }

        private bool IsCombatOrHealNeeded()
        {
            var me = StyxWoW.Me;
            if (me == null)
                return false;

            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            var leader = SquadContext.GetLeaderStateSnapshot();

            if (me.Combat)
                return true;

            if (settings.Role == SquadRole.Healer && SquadHealBridge.HasHealCandidate(leader))
                return true;
            if (settings.Role == SquadRole.HybridOffHeal &&
                SquadHealBridge.HasHealCandidate(leader, emergencyOnly: true))
                return true;

            if (ShouldDeferFollowerCombatJoin(me, settings, leader))
                return false;

            if (leader != null && leader.InCombat)
                return true;

            var restSource = SquadContext.GetLocalMemberStateSnapshot();
            bool restRequired = (leader != null && leader.Phase == SquadPhase.Resting) ||
                                restSource?.NeedsRest == true;
            if (leader != null && leader.FocusTargetGuid != 0 && !restRequired)
            {
                var focus = ObjectManager.GetObjectByGuid<WoWUnit>(leader.FocusTargetGuid);
                if (IsBossPullBlocked(settings, leader, me))
                {
                    if (focus is { IsValid: true, IsAlive: true } &&
                        (focus.Combat || focus.IsTargetingMyPartyMember || focus.IsTargetingMeOrPet))
                        return true;
                }
                else if (settings.Role == SquadRole.TankLeader)
                {
                    return true;
                }
                else if (focus is { IsValid: true, IsAlive: true })
                {
                    var (tankKnown, tankPos) = TryGetEffectiveTankPosition(leader, me.MapId);
                    float tankDist = tankKnown ? tankPos.Distance(focus.Location) : 999f;
                    if (CanFollowerEngageFocus(me.Combat, leader.InCombat, focus.Combat, focus.IsTargetingMyPartyMember || focus.IsTargetingMeOrPet, tankDist))
                        return true;
                }
            }

            return false;
        }

        private bool AbandonBlacklistedIdlePull(LocalPlayer me, ulong targetGuid)
        {
            long monotonicNowMs = Environment.TickCount64;
            bool blacklisted = targetGuid != 0UL &&
                               SquadTankBridge.IsTemporarilyPullBlacklisted(targetGuid, monotonicNowMs);
            var unit = targetGuid != 0UL ? ObjectManager.GetObjectByGuid<WoWUnit>(targetGuid) : null;
            bool frayerDeprioritized = unit != null && unit.IsValid && !unit.Dead &&
                (SquadTankBridge.IsExcludedNexusFrayerUnit(unit) ||
                 (SquadTankBridge.IsRegeneratingNexusFrayerUnit(unit) &&
                  SquadTankBridge.IsFrayerPullDeprioritized(targetGuid, monotonicNowMs)));
            if (!blacklisted && !frayerDeprioritized)
                return false;

            bool engaged = unit != null && unit.IsValid && !unit.Dead &&
                           (unit.Combat || unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet ||
                            (unit.CurrentTargetGuid != 0 && SquadContext.GetKnownMemberGuids().Contains(unit.CurrentTargetGuid)));
            if (!SquadTankBridge.ShouldRejectIdlePullTarget(blacklisted || frayerDeprioritized, engaged))
                return false;

            SetCoordinatorFocus(0UL);
            ClearPullCommit();
            if (me.CurrentTargetGuid == targetGuid)
                me.ClearTarget();
            return true;
        }

        private RunStatus EndCombatAndRoleTick(RunStatus status)
        {
            if (status != RunStatus.Failure)
                _dungeon.ClearEmptyBossArrival();
            return status;
        }

        private RunStatus RunCombatAndRoleBehavior()
        {
            var me = StyxWoW.Me;
            if (me == null)
                return RunStatus.Failure;

            if (SquadTankBridge.IsExcludedNexusFrayerUnit(me.CurrentTarget))
                me.ClearTarget();

            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            var leader = SquadContext.GetLeaderStateSnapshot();
            if (SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(me))
                _dungeon.RestoreSuspendedExitDoorBlackspots(me.MapId);
            _dungeon.StopActiveObjectBehavior();

            if (me.Mounted)
            {
                Mount.Dismount("Squad Combat");
            }

            switch (settings.Role)
            {
                case SquadRole.TankLeader:
                    bool pushThroughGauntlet = IsRespawningGauntletPushThroughActive(me, settings, leader);
                    bool xevozzTankMoveActive = SquadContext.IsDungeonModeActive &&
                        SquadDungeonService.IsInDungeonMap(me) &&
                        SquadTankBridge.IsXevozzTankMoveActive(me.MapId, Environment.TickCount64);
                    if (pushThroughGauntlet != _lastGauntletPushThroughActive)
                    {
                        if (!pushThroughGauntlet)
                            CancelOwnedGauntletAdvance(me);
                        _lastGauntletPushThroughActive = pushThroughGauntlet;
                        DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Tank Decision] gauntlet-push-through active={0} position={1} hp={2:0.0}",
                            pushThroughGauntlet, me.Location, me.HealthPercent));
                    }
                    if (SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(me))
                    {
                        ulong observedTarget = me.CurrentTargetGuid;
                        if (observedTarget != _lastObservedDungeonTankTargetGuid)
                        {
                            DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Tank Decision] observed-target old={0} new={1} name={2} coordinatorFocus={3} combat={4} position={5} navDestination={6}",
                                _lastObservedDungeonTankTargetGuid, observedTarget, me.CurrentTarget?.Name ?? "none", leader?.FocusTargetGuid ?? 0UL,
                                me.Combat, me.Location, Navigator.Destination));
                            _lastObservedDungeonTankTargetGuid = observedTarget;
                        }
                        if (!pushThroughGauntlet && !xevozzTankMoveActive)
                            SquadTankBridge.StopUnsafeTankCombatMove();
                    }
                    SquadTankBridge.EnsureTankDefensiveStanceOrAura(settings);
                    if (!pushThroughGauntlet && SquadTankBridge.TryTauntLooseMob())
                        return EndCombatAndRoleTick(RunStatus.Success);
                    ulong tankFocusGuid = leader?.FocusTargetGuid ?? 0UL;
                    if (tankFocusGuid != 0UL &&
                        SquadTankBridge.IsExcludedNexusFrayerUnit(ObjectManager.GetObjectByGuid<WoWUnit>(tankFocusGuid)))
                        tankFocusGuid = 0UL;
                    if (pushThroughGauntlet)
                    {
                        bool movedForGauntlet = TryAdvanceThroughRespawningGauntlet(me, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        return EndCombatAndRoleTick(RunRoutineCombat(tankFocusGuid, suppressRoutineMovement: movedForGauntlet));
                    }
                    if (tankFocusGuid == 0 && !me.Combat && HasLivingAllyInCombat(leader, me.Guid))
                        return RunStatus.Failure;
                    if (!me.Combat && SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(me) &&
                        (leader == null || leader.EffectiveTankGuid == 0 || leader.EffectiveTankGuid == me.Guid))
                    {
                        if (tankFocusGuid != 0 && SquadPrePullCrowdControl.ShouldHoldPull(
                            tankFocusGuid, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                        {
                            if (me.IsMoving || Navigator.HasActivePath)
                            {
                                Navigator.Clear();
                                WoWMovement.MoveStop();
                            }
                            return EndCombatAndRoleTick(RunStatus.Success);
                        }
                        if (_pullCommittedIsBacktrack && tankFocusGuid != 0 && tankFocusGuid == _pullCommittedGuid)
                        {
                            var committedTarget = ObjectManager.GetObjectByGuid<WoWUnit>(tankFocusGuid);
                            if (committedTarget != null && committedTarget.IsValid && !committedTarget.Dead &&
                                !committedTarget.Combat && !committedTarget.IsTargetingMyPartyMember && !committedTarget.IsTargetingMeOrPet &&
                                !IsCommittedBacktrackPullStillReady(me, settings, leader, committedTarget, IsBossPullBlocked(settings, leader, me)))
                            {
                                ClearPullCommit();
                                if (_currentFocusGuid == tankFocusGuid)
                                    SetCoordinatorFocus(0UL);
                                return RunStatus.Failure;
                            }
                        }
                        if (!xevozzTankMoveActive && SquadTankBridge.TryExecuteSafeDungeonPull(tankFocusGuid))
                            return EndCombatAndRoleTick(RunStatus.Success);
                        if (AbandonBlacklistedIdlePull(me, tankFocusGuid))
                            return RunStatus.Failure;
                    }
                    return EndCombatAndRoleTick(RunRoutineCombat(tankFocusGuid, suppressRoutineMovement: xevozzTankMoveActive));

                case SquadRole.Healer:
                    if (me.Combat && me.IsAlive && !me.IsGhost && !me.IsCasting && me.ChanneledCastingSpellId == 0)
                        SquadHealBridge.TryUseEmergencyConsumable(me);
                    if (SquadHealBridge.RunHealerTick(emergencyOnly: false, settings, leader))
                    {
                        _wasRejoiningTank = false;
                        _healTicked = true;
                        return RunStatus.Success;
                    }
                    if (PositionBackline(settings.HealerStandoffDistance, leader, me))
                    {
                        _wasRejoiningTank = false;
                        return RunStatus.Success;
                    }
                    if (SquadCombatCrowdControl.TryRunLocalTick(leader?.FocusTargetGuid ?? 0UL))
                    {
                        _wasRejoiningTank = false;
                        return RunStatus.Success;
                    }
                    if (SquadHealBridge.TryHealerAssistDps(settings, leader))
                    {
                        _wasRejoiningTank = false;
                        SquadPartySyncService.LogAction("Healer assisting attack");
                        return RunStatus.Success;
                    }
                    if (me.Combat || leader?.InCombat == true)
                    {
                        bool indoorDungeon = SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(me);
                        var (tankKnown, tankPosForRejoin) = TryGetEffectiveTankPosition(leader, me.MapId);
                        float distToTankForRejoin = tankKnown ? (float)me.Location.Distance(tankPosForRejoin) : 0f;
                        if (ShouldHealerRejoinTankInCombat(indoorDungeon, true, tankKnown, distToTankForRejoin) &&
                            global::Bots.DungeonBuddy.Helpers.ScriptHelpers.MovementEnabled &&
                            IsSafeDungeonHealerRejoinRoute(me, leader, tankPosForRejoin, tankPosForRejoin))
                        {
                            SquadPartySyncService.LogAction("Rejoining tank in combat");
                            MoveResult moveResult = Navigator.MoveTo(tankPosForRejoin, "Rejoining tank in combat");
                            if (moveResult != MoveResult.Failed && moveResult != MoveResult.PathGenerationFailed)
                            {
                                _wasRejoiningTank = true;
                                return RunStatus.Success;
                            }
                            _wasRejoiningTank = false;
                        }
                        _wasRejoiningTank = false;
                        if (me.IsMoving)
                            WoWMovement.MoveStop();
                        return EndCombatAndRoleTick(RunStatus.Success);
                    }
                    _wasRejoiningTank = false;
                    return RunStatus.Failure;

                case SquadRole.HybridOffHeal:
                    if (SquadHealBridge.RunHealerTick(emergencyOnly: true, settings, leader))
                    {
                        _healTicked = true;
                        return RunStatus.Success;
                    }
                    return RunDpsBehavior(settings, leader, isMelee: false);

                case SquadRole.DpsMelee:
                    return RunDpsBehavior(settings, leader, isMelee: true);

                case SquadRole.DpsRanged:
                default:
                    return RunDpsBehavior(settings, leader, isMelee: false);
            }
        }

        internal static bool TryResolveDungeonPeelTargetPosition(
            bool isDungeon,
            SquadLeaderState? leader,
            uint myMapId,
            ulong myGuid,
            WoWPoint? localTankLocation,
            out WoWPoint targetPosition)
        {
            targetPosition = WoWPoint.Zero;
            if (leader == null || leader.MapId != myMapId)
                return false;

            if (!isDungeon)
            {
                if (leader.IsDead || leader.IsGhost)
                    return false;
                targetPosition = new WoWPoint(leader.X, leader.Y, leader.Z);
                return true;
            }

            if (leader.EffectiveTankGuid == myGuid)
                return false;

            if (localTankLocation.HasValue && localTankLocation.Value != WoWPoint.Zero)
            {
                targetPosition = localTankLocation.Value;
                return true;
            }

            var (tankKnown, rosterTankPos) = TryGetEffectiveTankPosition(leader, myMapId);
            if (!tankKnown || rosterTankPos == WoWPoint.Zero)
                return false;

            targetPosition = rosterTankPos;
            return true;
        }

        internal static bool ShouldFollowerRunToTankWithAggro(
            bool isDungeon,
            float distanceToTank,
            bool pathSafeFromIdleHostiles)
        {
            if (!isDungeon)
                return true;
            return distanceToTank <= 65f && pathSafeFromIdleHostiles;
        }

        private static bool CanRetainFollowerOffTarget(LocalPlayer me, WoWUnit? currentTarget, ulong focusGuid, WoWUnit? focusTarget = null)
        {
            if (currentTarget == null || !currentTarget.IsValid || currentTarget.Dead ||
                !currentTarget.Combat || currentTarget.IsFriendly || currentTarget.IsPlayer)
                return false;
            if (SquadTankBridge.IsExcludedNexusFrayerUnit(currentTarget) ||
                SquadCcSafety.IsCrowdControlDisqualifyingTarget(currentTarget) ||
                SquadTankBridge.IsUnitTemporarilyUnattackable(currentTarget) ||
                IsTargetProtectedForPullFocus(currentTarget.Guid, focusGuid))
                return false;
            if (SquadTankBridge.IsRegeneratingNexusFrayerUnit(currentTarget))
            {
                if (focusTarget != null && focusTarget.IsValid && !focusTarget.Dead &&
                    !SquadTankBridge.IsRegeneratingNexusFrayerUnit(focusTarget))
                    return false;
                if (SquadTankBridge.HasEngagedNonFrayerInCombat(me.MapId))
                    return false;
            }
            WoWUnit? resolvedFocus = focusTarget ?? (focusGuid != 0UL ? ObjectManager.GetObjectByGuid<WoWUnit>(focusGuid) : null);
            if (SquadTankBridge.IsIchorGlobulePriorityUnit(resolvedFocus) &&
                !SquadTankBridge.IsIchorGlobulePriorityUnit(currentTarget))
                return false;
            return me.IsCasting || me.ChanneledCastingSpellId != 0 || _activeCombatRoutine != null;
        }

        private RunStatus RunDpsBehavior(SquadSettings settings, SquadLeaderState? leader, bool isMelee)
        {
            var me = StyxWoW.Me!;
            var local = SquadContext.GetLocalMemberStateSnapshot();
            bool inDungeon = SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(me);

            // 1. Aggro Peel Rule: if a non-tank pulled aggro and tank is alive nearby with a safe path, run within 12 yd of Tank.
            bool needsPeelNearTank = false;
            long peelNowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            bool peelTankAlive = false;
            float peelDistToTank = float.MaxValue;
            if (leader != null && leader.MapId == me.MapId)
            {
                WoWPlayer? peelTank = inDungeon && leader.EffectiveTankGuid != 0 && leader.EffectiveTankGuid != me.Guid
                    ? ObjectManager.GetObjectByGuid<WoWPlayer>(leader.EffectiveTankGuid)
                    : null;
                WoWPoint? effectiveTankLocation = peelTank != null && peelTank.IsValid && !peelTank.Dead && !peelTank.IsGhost
                    ? peelTank.Location
                    : null;
                if (TryResolveDungeonPeelTargetPosition(inDungeon, leader, me.MapId, me.Guid, effectiveTankLocation, out WoWPoint tankPos))
                {
                    peelTankAlive = true;
                    peelDistToTank = me.Location.Distance(tankPos);
                    if (local != null && local.NeedsPeel)
                    {
                        if (peelDistToTank > 12f)
                        {
                            if (peelNowUtcMs - _lastPeelArrivedUtcMs >= 3000L)
                            {
                                float dx = me.Location.X - tankPos.X;
                                float dy = me.Location.Y - tankPos.Y;
                                float len = MathF.Sqrt(dx * dx + dy * dy);
                                WoWPoint peelDest = len > 0.1f
                                    ? new WoWPoint(tankPos.X + dx / len * 8f, tankPos.Y + dy / len * 8f, tankPos.Z)
                                    : tankPos;
                                bool peelDestSafe = !inDungeon ||
                                    !global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(peelDest);
                                bool peelPathSafe = !inDungeon || IsDungeonPathSafeFromIdleHostiles(me.Location, peelDest, 20f);
                                if (ShouldFollowerRunToTankWithAggro(inDungeon, peelDistToTank, peelPathSafe && peelDestSafe))
                                {
                                    SquadPartySyncService.LogAction($"Moving to tank with aggro (hp={(int)me.HealthPercent})");
                                    MoveResult peelMove = Navigator.MoveTo(peelDest, "Bringing aggro to Tank");
                                    if (peelMove is not MoveResult.Failed and not MoveResult.PathGenerationFailed)
                                    {
                                        _lastPeelMoveUtcMs = peelNowUtcMs;
                                        return RunStatus.Success;
                                    }
                                }
                            }
                        }
                        else
                        {
                            _lastPeelArrivedUtcMs = peelNowUtcMs;
                            needsPeelNearTank = true;
                        }
                    }
                }
            }
            if (!needsPeelNearTank && ShouldHoldPeelNearTank(peelTankAlive, peelDistToTank, _lastPeelArrivedUtcMs, peelNowUtcMs))
                needsPeelNearTank = true;

            if (SquadCombatCrowdControl.TryRunLocalTick(leader?.FocusTargetGuid ?? 0UL))
                return RunStatus.Success;

            // 2. Respect DpsEngageDelayMs after tank starts pull (unless already fighting or mob targets squad).
            if (leader != null && leader.FocusTargetGuid != 0 && leader.PullStartedUtcMs > 0)
            {
                long elapsed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - leader.PullStartedUtcMs;
                if (elapsed < settings.DpsEngageDelayMs && !me.Combat)
                {
                    WoWPetControl.SetStance(WoWPetSpell.PetStance.Passive);
                    return RunStatus.Success;
                }
            }

            // Resolve the leader's focus first, then the secondary target when the
            // focus unit is missing, dead, unattackable or friendly; fall back to
            // ordinary targeting only when neither leader target is usable.
            var dpsEnemyHealers = Targeting.Instance.TargetList.Where(u =>
                u != null && u.IsValid && !u.Dead && u.Attackable && !u.IsFriendly &&
                SquadTankBridge.IsPriorityEnemyHealerAddUnit(u) &&
                u.Distance <= 40.0).ToList();
            WoWUnit? dpsEnemyHealerFocus = leader != null && leader.FocusTargetGuid != 0UL
                ? SelectStickyEnemyHealer(dpsEnemyHealers, leader.FocusTargetGuid, u => (float)u.Distance)
                : null;
            if (dpsEnemyHealerFocus == null || (leader != null && dpsEnemyHealerFocus.Guid != leader.FocusTargetGuid))
                dpsEnemyHealerFocus = SelectStickyEnemyHealer(dpsEnemyHealers, me.CurrentTargetGuid, u => (float)u.Distance);
            WoWUnit? focus = Targeting.Instance.TargetList.FirstOrDefault(u =>
                u != null && u.IsValid && !u.Dead && u.Attackable && !u.IsFriendly &&
                SquadTankBridge.ShouldPrioritizeIchorGlobule(me.MapId, u.Entry, u.Combat, me.Combat || leader?.InCombat == true) &&
                u.Distance <= 50.0)
                ?? dpsEnemyHealerFocus
                ?? Targeting.Instance.TargetList.FirstOrDefault(u =>
                u != null && u.IsValid && !u.Dead && u.Attackable && !u.IsFriendly &&
                SquadTankBridge.IsPriorityEncounterTrapUnit(u) &&
                (u.Combat || (u.Entry == 28619U && (me.Combat || leader?.InCombat == true))) &&
                u.Distance <= 40.0);
            if (focus == null && leader != null)
            {
                foreach (ulong guid in new[] { leader.FocusTargetGuid, leader.SecondaryTargetGuid })
                {
                    if (guid == 0)
                        continue;
                    var candidate = ObjectManager.GetObjectByGuid<WoWUnit>(guid);
                    if (candidate != null && candidate.IsValid && !candidate.Dead &&
                        candidate.Attackable && !candidate.IsFriendly &&
                        !SquadTankBridge.IsExcludedNexusFrayerUnit(candidate) &&
                        !SquadTankBridge.IsUnitTemporarilyUnattackable(candidate))
                    {
                        focus = candidate;
                        break;
                    }
                }
            }
            if (focus == null)
            {
                // Only fall back to an unit that is already hostile toward the squad;
                // an idle target must not trigger a pull or a pet attack.
                var fallback = Targeting.Instance.FirstUnit;
                if (fallback != null && fallback.IsValid && !fallback.Dead &&
                    fallback.Attackable && !fallback.IsFriendly &&
                    !SquadTankBridge.IsExcludedNexusFrayerUnit(fallback) &&
                    !SquadTankBridge.IsUnitTemporarilyUnattackable(fallback))
                {
                    ulong targetGuid = fallback.CurrentTargetGuid;
                    if (targetGuid == me.Guid || SquadContext.GetKnownMemberGuids().Contains(targetGuid))
                        focus = fallback;
                }
            }

            if (focus != null && focus.IsValid && !focus.Dead && focus.Attackable && !focus.IsFriendly &&
                !SquadTankBridge.IsExcludedNexusFrayerUnit(focus))
            {
                var (tankKnown, tankPosForEngage) = TryGetEffectiveTankPosition(leader, me.MapId);
                float tankDistToFocus = tankKnown ? tankPosForEngage.Distance(focus.Location) : 999f;
                bool targetEngaged = CanFollowerEngageFocus(
                    me.Combat,
                    leader?.InCombat == true,
                    focus.Combat,
                    focus.IsTargetingMyPartyMember,
                    tankDistToFocus);

                if (!targetEngaged)
                {
                    if (me.GotAlivePet)
                    {
                        WoWPetControl.SetStance(WoWPetSpell.PetStance.Passive);
                        WoWPetControl.Follow();
                    }
                    return RunStatus.Failure;
                }

                bool currentTargetIsValidAdd = CanRetainFollowerOffTarget(me, me.CurrentTarget, focus.Guid, focus);
                var (slotIdx, slotCount) = SquadFormationService.ResolveSubRoleSlot(me.Name ?? string.Empty, settings.Role, leader);
                ulong combatGuid = focus.Guid;
                WoWUnit petTarget = focus;
                if (isMelee)
                {
                    if (inDungeon)
                    {
                        var memberGuids = SquadContext.GetKnownMemberGuids();
                        WoWUnit? currentUnit = me.CurrentTarget;
                        bool keepCurrentEngagedAdd = !SquadTankBridge.IsPriorityEncounterTrapUnit(focus) &&
                                                     !SquadTankBridge.IsIchorGlobulePriorityUnit(focus) &&
                                                     !SquadTankBridge.IsPriorityEnemyHealerAddUnit(focus) &&
                                                     currentUnit != null &&
                                                     currentUnit.IsValid &&
                                                     !currentUnit.Dead &&
                                                     currentUnit.CanSelect &&
                                                     currentUnit.Attackable &&
                                                     !currentUnit.IsFriendly &&
                                                     !currentUnit.IsPlayer &&
                                                     currentUnit.Guid != focus.Guid &&
                                                     !SquadCcSafety.IsCrowdControlDisqualifyingTarget(currentUnit) &&
                                                     !SquadTankBridge.ShouldDeprioritizeNexusFrayerOffTarget(currentUnit) &&
                                                     !IsTargetProtectedForPullFocus(currentUnit.Guid, focus.Guid) &&
                                                     currentUnit.Combat &&
                                                     (currentUnit.IsTargetingMyPartyMember ||
                                                      currentUnit.IsTargetingMeOrPet ||
                                                      currentUnit.TaggedByMe ||
                                                      (currentUnit.CurrentTargetGuid != 0 && memberGuids.Contains(currentUnit.CurrentTargetGuid))) &&
                                                     (currentTargetIsValidAdd ||
                                                      (!IsDungeonMeleeInTrueSpellRange((float)focus.Distance, me.CombatReach, focus.CombatReach, focus.IsPlayer) &&
                                                       tankKnown &&
                                                       tankPosForEngage.Distance(focus.Location) > GetTrueDungeonMeleeReach(me.CombatReach, focus.CombatReach, focus.IsPlayer) &&
                                                       (IsDungeonMeleeInTrueSpellRange((float)currentUnit.Distance, me.CombatReach, currentUnit.CombatReach, currentUnit.IsPlayer) ||
                                                        ((currentUnit.Location.Distance(tankPosForEngage) <= GetTrueDungeonMeleeReach(me.CombatReach, currentUnit.CombatReach, currentUnit.IsPlayer)) &&
                                                         !global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(currentUnit.Location) &&
                                                         Navigator.CanNavigateFully(me.Location, currentUnit.Location)))));

                        WoWUnit combatTarget = keepCurrentEngagedAdd && currentUnit != null ? currentUnit : focus;
                        float meleeGateReach = GetTrueDungeonMeleeReach(me.CombatReach, combatTarget.CombatReach, combatTarget.IsPlayer);
                        bool inTrueMelee = IsDungeonMeleeInTrueSpellRange((float)combatTarget.Distance, me.CombatReach, combatTarget.CombatReach, combatTarget.IsPlayer);
                        if (!inTrueMelee && tankKnown && combatTarget.Guid == focus.Guid &&
                            !SquadTankBridge.IsPriorityEncounterTrapUnit(combatTarget) &&
                            TrySelectNearbyEngagedDungeonAdd(
                                me,
                                tankKnown,
                                tankPosForEngage,
                                leader,
                                combatTarget.Guid,
                                (float)tankPosForEngage.Distance(combatTarget.Location),
                                meleeGateReach,
                                out WoWUnit? nearbyAdd) &&
                            nearbyAdd != null)
                        {
                            combatTarget = nearbyAdd;
                        }

                        if (me.CurrentTargetGuid != combatTarget.Guid)
                            combatTarget.Target();

                        if (me.CurrentTargetGuid != combatTarget.Guid && combatTarget.Guid != focus.Guid)
                        {
                            combatTarget = focus;
                            if (me.CurrentTargetGuid != combatTarget.Guid)
                                combatTarget.Target();
                        }

                        combatGuid = combatTarget.Guid;
                        petTarget = combatTarget;
                        meleeGateReach = GetTrueDungeonMeleeReach(me.CombatReach, combatTarget.CombatReach, combatTarget.IsPlayer);
                        inTrueMelee = IsDungeonMeleeInTrueSpellRange((float)combatTarget.Distance, me.CombatReach, combatTarget.CombatReach, combatTarget.IsPlayer);

                        if (me.GotAlivePet)
                        {
                            WoWPetControl.Attack(petTarget);
                        }

                        bool canMove = global::Bots.DungeonBuddy.Helpers.ScriptHelpers.MovementEnabled;
                        if (ShouldBlockDungeonMeleeRoutineFromRange(inDungeon, isMelee, inTrueMelee))
                        {
                            if (canMove)
                            {
                                long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                bool bypassPrimary = IsFailedDungeonMeleePrimaryActive(
                                    _failedDungeonMeleeTargetGuid,
                                    _failedDungeonMeleeUntilUtcMs,
                                    combatTarget.Guid,
                                    nowUtcMs);
                                bool bypassSlot = bypassPrimary && !_failedDungeonMeleeDirect;
                                WoWPoint meleePos = combatTarget.Location;
                                bool safePos = TryResolveSafeDungeonMeleePosition(
                                    me,
                                    combatTarget,
                                    tankKnown,
                                    tankPosForEngage,
                                    settings.MeleeFlankRadius,
                                    meleeGateReach,
                                    slotIdx,
                                    slotCount,
                                    bypassSlot,
                                    _failedDungeonMeleeDest,
                                    out meleePos);
                                if (!safePos)
                                    meleePos = combatTarget.Location;

                                bool directFailed = bypassPrimary && _failedDungeonMeleeDirect;
                                bool safeTargetPos = !directFailed &&
                                                     !global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(combatTarget.Location) &&
                                                     Navigator.CanNavigateFully(me.Location, combatTarget.Location);
                                if (ResolveDungeonMeleeMoveTarget(
                                        me.Location,
                                        meleePos,
                                        safePos,
                                        combatTarget.Location,
                                        safeTargetPos,
                                        tankKnown,
                                        tankPosForEngage,
                                        meleeGateReach,
                                        out WoWPoint moveTarget,
                                        out bool isTankSideMove))
                                {
                                    float movePrecision = isTankSideMove && me.Location.Distance(meleePos) <= 0.8f ? 0.05f : 0.75f;
                                    SquadPartySyncService.LogAction(
                                        (isTankSideMove ? "Moving to tank-side melee position " : "Moving to melee ") + combatTarget.Name);
                                    MoveResult moveResult = Navigator.MoveTo(
                                        moveTarget,
                                        movePrecision,
                                        (isTankSideMove ? "Dungeon melee position " : "Moving to ") + combatTarget.Name);

                                    if (isTankSideMove && moveResult == MoveResult.ReachedDestination)
                                    {
                                        if (ResolveDungeonMeleeMoveTarget(
                                                me.Location,
                                                meleePos,
                                                safeMeleePos: false,
                                                combatTarget.Location,
                                                safeTargetPos,
                                                tankKnown,
                                                tankPosForEngage,
                                                meleeGateReach,
                                                out WoWPoint fallbackTarget,
                                                out _) &&
                                            me.Location.Distance(fallbackTarget) > 0.8f)
                                        {
                                            SquadPartySyncService.LogAction("Moving to melee " + combatTarget.Name);
                                            moveResult = Navigator.MoveTo(fallbackTarget, 0.75f, "Moving to " + combatTarget.Name);
                                            if (moveResult == MoveResult.PathGenerationFailed || moveResult == MoveResult.Failed)
                                            {
                                                _failedDungeonMeleeTargetGuid = combatTarget.Guid;
                                                _failedDungeonMeleeUntilUtcMs = nowUtcMs + 2500L;
                                                _failedDungeonMeleeDirect = true;
                                            }
                                        }
                                        else if (me.IsMoving)
                                        {
                                            WoWMovement.MoveStop();
                                        }
                                    }
                                    else if (moveResult == MoveResult.PathGenerationFailed || moveResult == MoveResult.Failed)
                                    {
                                        _failedDungeonMeleeTargetGuid = combatTarget.Guid;
                                        _failedDungeonMeleeUntilUtcMs = nowUtcMs + 2500L;
                                        if (isTankSideMove)
                                        {
                                            _failedDungeonMeleeDest = moveTarget;
                                            _failedDungeonMeleeDirect = false;
                                        }
                                        else
                                        {
                                            _failedDungeonMeleeDirect = true;
                                        }
                                    }
                                    else if (isTankSideMove || _failedDungeonMeleeTargetGuid != combatTarget.Guid)
                                    {
                                        _failedDungeonMeleeTargetGuid = 0UL;
                                        _failedDungeonMeleeDest = WoWPoint.Zero;
                                        _failedDungeonMeleeDirect = false;
                                    }

                                    if (HasUnreachableDungeonMeleeApproach(safePos, safeTargetPos, moveResult) && me.IsMoving)
                                    {
                                        WoWMovement.MoveStop();
                                    }
                                }
                                else if (me.IsMoving)
                                {
                                    WoWMovement.MoveStop();
                                }
                            }
                            return RunStatus.Success;
                        }

                        if (_activeCombatRoutine == null && canMove && tankKnown &&
                            SquadFormationService.IsPositionAheadOfTank(me.Location, combatTarget.Location, tankPosForEngage) &&
                            TryResolveSafeDungeonMeleePosition(
                                me,
                                combatTarget,
                                tankKnown,
                                tankPosForEngage,
                                settings.MeleeFlankRadius,
                                meleeGateReach,
                                slotIdx,
                                slotCount,
                                bypassFailedDest: false,
                                failedDest: WoWPoint.Zero,
                                out WoWPoint aheadMeleePos) &&
                            me.Location.Distance(aheadMeleePos) > 1.5f)
                        {
                            SquadPartySyncService.LogAction("Moving to tank-side melee position " + combatTarget.Name);
                            MoveResult repositionResult = Navigator.MoveTo(aheadMeleePos, 0.75f, "Dungeon melee position " + combatTarget.Name);
                            if (repositionResult != MoveResult.PathGenerationFailed && repositionResult != MoveResult.Failed)
                                return RunStatus.Success;
                        }
                    }
                    else
                    {
                        if (me.CurrentTargetGuid != focus.Guid && !currentTargetIsValidAdd)
                            focus.Target();

                        if (me.GotAlivePet)
                        {
                            WoWPetControl.Attack(petTarget);
                        }

                        bool canFlank = _activeCombatRoutine == null;
                        if (canFlank && focus.Distance <= 12f && !focus.IsWithinMeleeRange)
                        {
                            WoWPoint flankPos = SquadFormationService.ComputeMeleeFlankPosition(
                                focus.Location, focus.Rotation, settings.MeleeFlankRadius, slotIdx, slotCount, focus.CombatReach);
                            if (me.Location.Distance2D(flankPos) > 2.2f &&
                                Navigator.CanNavigateFully(me.Location, flankPos))
                            {
                                SquadPartySyncService.LogAction("Moving to flank " + focus.Name);
                                MoveResult flankMoveResult = Navigator.MoveTo(flankPos, "Flanking " + focus.Name);
                                if (flankMoveResult != MoveResult.PathGenerationFailed && flankMoveResult != MoveResult.Failed)
                                    return RunStatus.Success;
                            }
                        }
                    }
                }
                else
                {
                    if (me.CurrentTargetGuid != focus.Guid &&
                        (!currentTargetIsValidAdd ||
                         SquadTankBridge.IsPriorityEncounterTrapUnit(focus) ||
                         SquadTankBridge.IsIchorGlobulePriorityUnit(focus) ||
                         SquadTankBridge.IsPriorityEnemyHealerAddUnit(focus)))
                        focus.Target();

                    bool unsafeRangedPath = inDungeon && !me.Combat &&
                        !(leader?.InCombat == true && focus.Combat) &&
                        !IsDungeonPathSafeFromIdleHostiles(me.Location, focus.Location, 20f, focus.Guid);
                    if (unsafeRangedPath && (!focus.InLineOfSpellSight || focus.Distance > 36f))
                    {
                        if (PositionBackline(settings.RangedStandoffDistance, leader, me, focus, suppressCloseRetreat: needsPeelNearTank))
                            return RunStatus.Success;
                        if (me.IsMoving)
                            WoWMovement.MoveStop();
                        return RunStatus.Failure;
                    }

                    if (me.GotAlivePet && !unsafeRangedPath)
                    {
                        WoWPetControl.Attack(petTarget);
                    }

                    if (PositionBackline(settings.RangedStandoffDistance, leader, me, focus, suppressCloseRetreat: needsPeelNearTank))
                    {
                        _wasClosingRangeToTank = false;
                        return RunStatus.Success;
                    }

                    float closeStandoff = Math.Max(14f, Math.Min(settings.RangedStandoffDistance, 22f));
                    bool shouldCloseRange = inDungeon && global::Bots.DungeonBuddy.Helpers.ScriptHelpers.MovementEnabled &&
                        !IsScriptControlledPositionEncounter(inDungeon, me.MapId, focus.Entry) &&
                        !me.IsCasting && me.ChanneledCastingSpellId == 0 &&
                        tankKnown && focus.Combat && leader?.InCombat == true &&
                        !(focus.InLineOfSpellSight && focus.Distance <= 28f) &&
                        focus.Distance > 30f && focus.Location.Distance(tankPosForEngage) <= 30f &&
                        me.Location.Distance(tankPosForEngage) > closeStandoff + 1f;
                    if (shouldCloseRange)
                    {
                        WoWPoint closeDest = ResolveCloseRangeStandOffDestination(me.Location, tankPosForEngage, settings.RangedStandoffDistance);
                        var activeAvoids = global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.Avoids
                            .Where(a => a != null && a.IsValid && a.Radius > 0f && a.Location != WoWPoint.Zero)
                            .Select(a => new global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.AvoidZone(a.Location, a.Radius))
                            .ToArray();
                        bool closeRouteSafe = closeDest.Distance(me.Location) > 1f &&
                            !global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(closeDest) &&
                            IsDungeonPathSafeFromIdleHostiles(me.Location, closeDest, 20f) &&
                            Navigator.CanNavigateFully(me.Location, closeDest) &&
                            TryValidateDungeonNavigatedPath(me.Location, closeDest, tankPosForEngage, out WoWPoint[]? closeRouteWaypoints) &&
                            !DoesBacklinePathCrossBossOrHazard(
                                me.Location,
                                closeDest,
                                focus.Location,
                                focus.CombatReach,
                                activeAvoids,
                                closeRouteWaypoints);
                        if (closeRouteSafe)
                        {
                            var existingPath = Navigator.CurrentPath;
                            if (existingPath.Count > 0 &&
                                DoesBacklinePathCrossBossOrHazard(
                                    me.Location,
                                    closeDest,
                                    focus.Location,
                                    focus.CombatReach,
                                    activeAvoids,
                                    existingPath))
                                Navigator.Clear();
                            _wasClosingRangeToTank = true;
                            SquadPartySyncService.LogAction("Closing range to tank for " + focus.Name);
                            MoveResult rangeMoveResult = Navigator.MoveTo(closeDest, "Closing range for " + focus.Name);
                            if (rangeMoveResult != MoveResult.PathGenerationFailed && rangeMoveResult != MoveResult.Failed)
                                return RunStatus.Success;
                            _wasClosingRangeToTank = false;
                        }
                        else if (_wasClosingRangeToTank)
                        {
                            Navigator.Clear();
                            WoWMovement.MoveStop();
                            _wasClosingRangeToTank = false;
                        }
                    }
                    else if (_wasClosingRangeToTank)
                    {
                        Navigator.Clear();
                        WoWMovement.MoveStop();
                        _wasClosingRangeToTank = false;
                    }
                }

                return RunRoutineCombat(combatGuid);
            }

            return RunStatus.Failure;
        }

        internal static float GetRangedRetreatExitRange(float combatReach)
        {
            float enterRange = Math.Max(8.5f, combatReach + 5.0f);
            return Math.Max(14.0f, enterRange + 4.5f);
        }

        internal static bool IsSafeDungeonBacklinePoint(
            WoWPoint candidate,
            WoWPoint referencePos,
            float wallDistance,
            bool hasWallCheck,
            float maxHeightDiff = 6.0f,
            float minWallDistance = 1.85f)
        {
            if (candidate == WoWPoint.Zero)
                return false;
            if (MathF.Abs(candidate.Z - referencePos.Z) > maxHeightDiff)
                return false;
            if (hasWallCheck && wallDistance <= minWallDistance)
                return false;
            return true;
        }

        internal static bool IsSafeDungeonNavigatedPath(
            WoWPoint origin,
            WoWPoint destination,
            WoWPoint referencePos,
            IReadOnlyList<WoWPoint>? path,
            bool partial,
            Func<WoWPoint, float>? wallDistanceProvider = null,
            float maxEndpointDrift2D = 1.75f,
            float maxHeightDiff = 6.0f,
            float maxStepDropZ = 2.5f,
            float minWallDistance = 1.6f)
        {
            if (destination == WoWPoint.Zero || partial || path == null || path.Count == 0)
                return false;

            WoWPoint end = path[path.Count - 1];
            if (end.Distance2D(destination) > maxEndpointDrift2D)
                return false;
            if (MathF.Abs(end.Z - referencePos.Z) > maxHeightDiff)
                return false;
            if (MathF.Abs(end.Z - destination.Z) > maxHeightDiff)
                return false;

            float minAllowedZ = MathF.Min(origin.Z, referencePos.Z) - 4.0f;
            float maxAllowedZ = MathF.Max(origin.Z, referencePos.Z) + 4.0f;
            WoWPoint prev = origin;
            for (int i = 0; i < path.Count; i++)
            {
                WoWPoint step = path[i];
                float dropZ = prev.Z - step.Z;
                float riseZ = step.Z - prev.Z;
                float horizontalDist = prev.Distance2D(step);
                if (dropZ > 12.0f || (dropZ > maxStepDropZ && (horizontalDist < 0.5f || dropZ / horizontalDist > 0.85f)))
                    return false;
                if (riseZ > 12.0f || (riseZ > maxStepDropZ && (horizontalDist < 0.5f || riseZ / horizontalDist > 0.85f)))
                    return false;
                if (step.Z < minAllowedZ || step.Z > maxAllowedZ)
                    return false;

                if (wallDistanceProvider != null)
                {
                    float segLen = prev.Distance(step);
                    int samples = Math.Max(1, Math.Min(6, (int)MathF.Ceiling(segLen / 3.0f)));
                    for (int s = 1; s <= samples; s++)
                    {
                        float t = (float)s / samples;
                        var sample = new WoWPoint(
                            prev.X + (step.X - prev.X) * t,
                            prev.Y + (step.Y - prev.Y) * t,
                            prev.Z + (step.Z - prev.Z) * t);
                        if (wallDistanceProvider(sample) <= minWallDistance)
                            return false;
                    }
                }

                prev = step;
            }

            return true;
        }

        private static WoWPoint? ResolveGroundedBacklineCandidate(
            WoWPoint origin,
            WoWPoint candidate,
            WoWPoint referencePos,
            float maxHeightDiff,
            Func<WoWPoint, bool> isPointSafe,
            Func<WoWPoint, bool> canNavigate)
        {
            if (candidate == WoWPoint.Zero)
                return null;

            WoWPoint target = candidate;
            bool snapped = false;
            if (Navigator.IsNavigatorLoaded)
            {
                WoWPoint nearest = Navigator.FindNearestPoint(candidate);
                if (nearest == WoWPoint.Zero || nearest.Distance2D(candidate) > 1.75f)
                    return null;
                target = nearest;
                snapped = true;
            }

            if (!canNavigate(target) || !isPointSafe(target))
                return null;
            if (!TryValidateDungeonNavigatedPath(origin, target, referencePos, out WoWPoint[]? routeWaypoints, maxHeightDiff: maxHeightDiff))
                return null;

            WoWPoint routeEnd = routeWaypoints is { Length: > 0 } ? routeWaypoints[^1] : target;
            if (snapped && (MathF.Abs(candidate.Z - target.Z) > 1.5f || MathF.Abs(routeEnd.Z - target.Z) > 1.5f))
            {
                long nowMs = Environment.TickCount64;
                if (nowMs - _lastBacklineSnapDiagMs >= 5000L)
                {
                    _lastBacklineSnapDiagMs = nowMs;
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                        "[Dungeon Diagnostic] backline-snap: origin={0} candidate={1} nearest={2} routeEnd={3} ref={4}",
                        origin, candidate, target, routeEnd, referencePos));
                }
            }

            if (routeEnd != WoWPoint.Zero && MathF.Abs(routeEnd.Z - target.Z) <= 1.5f && isPointSafe(routeEnd))
                return routeEnd;
            return target;
        }

        private static bool TryValidateDungeonNavigatedPath(
            WoWPoint origin,
            WoWPoint destination,
            WoWPoint referencePos,
            out WoWPoint[]? routeWaypoints,
            float maxHeightDiff = 6.0f)
        {
            routeWaypoints = null;
            if (!Navigator.IsNavigatorLoaded)
                return true;

            WoWPoint[]? computed = Navigator.ComputeRawPath(origin, destination, out bool partial);
            routeWaypoints = computed;
            return IsSafeDungeonNavigatedPath(
                origin,
                destination,
                referencePos,
                computed,
                partial,
                pt => Navigator.FindDistanceToWall(pt, 5f),
                maxHeightDiff: maxHeightDiff);
        }

        internal const uint KeristraszaEntry = 26723U;

        internal static bool IsStackOnBossEncounter(bool isDungeon, uint mapId, uint? currentBossEntry) =>
            isDungeon &&
            mapId == SquadTankBridge.HallsOfLightningMapId &&
            currentBossEntry == SquadTankBridge.LokenEntry;

        internal static bool IsScriptControlledPositionEncounter(bool isDungeon, uint mapId, uint targetEntry) =>
            isDungeon &&
            mapId == SquadTankBridge.VioletHoldMapId &&
            targetEntry == SquadTankBridge.VioletHoldXevozzEntry;

        internal static bool IsFrontalBreathBoss(bool isDungeon, uint mapId, uint? currentBossEntry) =>
            isDungeon &&
            mapId == SquadTankBridge.NexusMapId &&
            currentBossEntry == KeristraszaEntry;

        internal static bool ShouldSuppressEncounterScriptForHealer(
            SquadRole role,
            bool isDungeon,
            uint mapId,
            uint? currentBossEntry,
            bool bossCastingLethalAoe,
            bool hasAnyHealCandidate,
            bool hasEmergencyHealCandidate,
            float distanceToBoss = 0f,
            bool healerNeedsBossMechanic = false)
        {
            if (role != SquadRole.Healer)
                return false;

            if (healerNeedsBossMechanic)
                return false;

            if (IsStackOnBossEncounter(isDungeon, mapId, currentBossEntry))
                return !bossCastingLethalAoe && distanceToBoss <= 22f && hasEmergencyHealCandidate;

            return hasAnyHealCandidate;
        }

        internal static WoWPoint ResolveCloseRangeStandOffDestination(
            WoWPoint playerPos,
            WoWPoint tankPos,
            float standoffDistance)
        {
            float desired = Math.Max(14f, Math.Min(standoffDistance, 22f));
            float dx = playerPos.X - tankPos.X;
            float dy = playerPos.Y - tankPos.Y;
            float len = MathF.Sqrt(dx * dx + dy * dy);
            if (len <= 0.1f || len <= desired + 1f)
                return playerPos;
            return new WoWPoint(tankPos.X + dx / len * desired, tankPos.Y + dy / len * desired, tankPos.Z);
        }

        internal static bool ShouldHoldPeelNearTank(
            bool tankAlive,
            float distToTank,
            long lastPeelArrivedUtcMs,
            long nowUtcMs,
            long holdWindowMs = 3000L,
            float holdDistance = 16f) =>
            tankAlive && lastPeelArrivedUtcMs > 0L && nowUtcMs - lastPeelArrivedUtcMs >= 0L &&
            nowUtcMs - lastPeelArrivedUtcMs < holdWindowMs && distToTank <= holdDistance;

        internal static bool ShouldSuppressNonUrgentCloseRetreat(
            bool suppressCloseRetreat,
            long lastPeelMoveUtcMs,
            long nowUtcMs,
            long cooldownMs = 1500L) =>
            suppressCloseRetreat ||
            (lastPeelMoveUtcMs > 0L && nowUtcMs - lastPeelMoveUtcMs >= 0L && nowUtcMs - lastPeelMoveUtcMs < cooldownMs);

        internal static bool ShouldRangedRetreatFromThreat(
            SquadRole role,
            bool engaged,
            bool inLineOfSpellSight,
            float targetDistance,
            float combatReach,
            bool targetCastingWhirlwind,
            bool isChanneling,
            float selfHealthPercent,
            bool wasRetreating)
        {
            if (role is not (SquadRole.DpsRanged or SquadRole.Healer) || !engaged)
                return false;

            if (role == SquadRole.DpsRanged && targetCastingWhirlwind && targetDistance <= (wasRetreating ? 16.0f : 12.0f))
                return true;

            if (role == SquadRole.DpsRanged && isChanneling)
                return selfHealthPercent < 55.0f && targetDistance <= (wasRetreating ? 14.0f : 8.5f);

            return ShouldRetreatRangedFromCloseTarget(
                role, engaged, inLineOfSpellSight, targetDistance, combatReach, wasRetreating);
        }

        internal static bool ShouldRetreatRangedFromCloseTarget(
            SquadRole role,
            bool engaged,
            bool inLineOfSpellSight,
            float targetDistance,
            float combatReach,
            bool wasRetreating)
        {
            if (role is not (SquadRole.DpsRanged or SquadRole.Healer) || !engaged || !inLineOfSpellSight)
                return false;

            float enterRange = Math.Max(8.5f, combatReach + 5.0f);
            float exitRange = GetRangedRetreatExitRange(combatReach);
            float threshold = wasRetreating ? exitRange : enterRange;
            return targetDistance <= threshold;
        }

        private bool IsSafeDungeonHealerRejoinRoute(LocalPlayer me, SquadLeaderState? leader, WoWPoint destination, WoWPoint tankPos)
        {
            if (global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(destination))
                return false;
            if (!TryValidateDungeonNavigatedPath(me.Location, destination, tankPos, out WoWPoint[]? routeWaypoints))
                return false;

            IReadOnlyList<WoWPoint> idleHostileLocations = SquadTankBridge.GetIdleHostileUnits().Select(u => u.Location).ToArray();
            if (!SquadTankBridge.IsPointSafeFromIdleHostiles(destination, idleHostileLocations, 22f, me.Location))
                return false;

            IReadOnlyList<WoWPoint> pathCheckPoints = routeWaypoints is { Length: > 0 }
                ? routeWaypoints
                : new[] { destination };
            if (!SquadTankBridge.IsTankChasePathSafe(me.Location, pathCheckPoints, idleHostileLocations, 20f))
                return false;

            WoWUnit? focusUnit = leader != null && leader.FocusTargetGuid != 0UL
                ? ObjectManager.GetObjectByGuid<WoWUnit>(leader.FocusTargetGuid)
                : null;
            bool hasValidFocus = focusUnit != null && focusUnit.IsValid && !focusUnit.Dead && !focusUnit.IsFriendly;
            var activeAvoids = global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.Avoids
                .Where(a => a != null && a.IsValid && a.Radius > 0f && a.Location != WoWPoint.Zero)
                .Select(a => new global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.AvoidZone(a.Location, a.Radius))
                .ToArray();
            return !DoesBacklinePathCrossBossOrHazard(
                me.Location,
                destination,
                hasValidFocus ? focusUnit!.Location : (WoWPoint?)null,
                hasValidFocus ? focusUnit!.CombatReach : 0f,
                activeAvoids,
                routeWaypoints);
        }

        private bool PositionBackline(float standoffDistance, SquadLeaderState? leader, LocalPlayer me, WoWUnit? selectedTarget = null, bool suppressCloseRetreat = false)
        {
            if (leader == null || !leader.HasValidMap || leader.MapId != me.MapId || leader.IsDead || leader.IsGhost)
            {
                _wasRetreatingFromCloseTarget = false;
                return false;
            }

            if (SquadContext.IsDungeonModeActive && !global::Bots.DungeonBuddy.Helpers.ScriptHelpers.MovementEnabled)
            {
                _wasRetreatingFromCloseTarget = false;
                return false;
            }

            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            bool isChanneling = me.ChanneledCastingSpellId != 0;
            bool isCastingOrChanneling = me.IsCasting || isChanneling;

            WoWUnit? nearestThreat = ObjectManager.CachedUnits
                .Where(u => u != null && u.IsValid && !u.Dead && u.Attackable && !u.IsFriendly &&
                            !u.IsPlayer && !u.IsCritter && !u.IsNonCombatPet && u.ControllingPlayer == null &&
                            (u.Combat || u.IsTargetingMyPartyMember || u.IsTargetingMeOrPet) &&
                            u.Distance <= 16.0 &&
                            (string.Equals(u.CurrentCastingSpell?.Name, "Whirlwind", StringComparison.OrdinalIgnoreCase) ||
                             SquadDungeonService.IsKnownBossUnit(u) ||
                             u.CurrentTargetGuid == me.Guid))
                .OrderByDescending(u => string.Equals(u.CurrentCastingSpell?.Name, "Whirlwind", StringComparison.OrdinalIgnoreCase) ? 2 : (SquadDungeonService.IsKnownBossUnit(u) ? 1 : 0))
                .ThenBy(u => u.Distance)
                .FirstOrDefault();

            bool nearestThreatWhirlwind = nearestThreat != null &&
                string.Equals(nearestThreat.CurrentCastingSpell?.Name, "Whirlwind", StringComparison.OrdinalIgnoreCase);
            bool indoorDungeon = SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(me);
            uint? activeBossEntry = global::Bots.DungeonBuddy.BossManager.CurrentBoss?.Entry;
            var (effectiveTankKnown, effectiveTankPos) = TryGetEffectiveTankPosition(leader, me.MapId);
            WoWUnit? prelimGuard = selectedTarget;
            if (prelimGuard == null || !prelimGuard.IsValid || prelimGuard.Dead || prelimGuard.IsFriendly)
            {
                prelimGuard = leader.FocusTargetGuid != 0
                    ? ObjectManager.GetObjectByGuid<WoWUnit>(leader.FocusTargetGuid)
                    : null;
            }
            bool isFrontalBreathBoss = IsFrontalBreathBoss(indoorDungeon, me.MapId, activeBossEntry) &&
                prelimGuard != null && prelimGuard.IsValid && !prelimGuard.Dead && prelimGuard.Entry == KeristraszaEntry;
            bool inFrontalCone = false;
            bool breathCasting = false;
            if (isFrontalBreathBoss && effectiveTankKnown && prelimGuard != null)
            {
                float frontalAngle = SquadFormationService.ComputeAngleFromTankAxisDegrees(
                    me.Location, prelimGuard.Location, effectiveTankPos);
                inFrontalCone = frontalAngle >= 0f && frontalAngle <= 45f && prelimGuard.Distance <= 32.0;
                breathCasting = prelimGuard.IsCasting &&
                    (prelimGuard.CurrentCastingSpell?.Name?.IndexOf("Crystalfire Breath", StringComparison.OrdinalIgnoreCase) >= 0);
            }
            int intenseColdStacks = SquadFormationService.GetIntenseColdStacks(me, out _, out _);
            bool urgentFrontalRetreat = isFrontalBreathBoss && inFrontalCone &&
                !SquadFormationService.IsPlayerImmobilized(me, out _) &&
                (breathCasting || intenseColdStacks >= 4);
            bool urgentThreatRetreat = urgentFrontalRetreat || (nearestThreat != null && settings.Role == SquadRole.DpsRanged &&
                (nearestThreatWhirlwind && nearestThreat.Distance <= (_wasRetreatingFromCloseTarget ? 16.0 : 12.0) ||
                 (isChanneling && me.HealthPercent < 55.0 && nearestThreat.Distance <= (_wasRetreatingFromCloseTarget ? 14.0 : 8.5))));

            if (isCastingOrChanneling && !urgentThreatRetreat)
                return false;

            WoWUnit? guardTarget = urgentFrontalRetreat
                ? prelimGuard
                : (urgentThreatRetreat || (nearestThreat != null && nearestThreat.Distance <= 12.0 && settings.Role == SquadRole.DpsRanged)
                    ? nearestThreat
                    : selectedTarget);
            if (guardTarget == null || !guardTarget.IsValid || guardTarget.Dead || guardTarget.IsFriendly)
            {
                guardTarget = leader.FocusTargetGuid != 0
                    ? ObjectManager.GetObjectByGuid<WoWUnit>(leader.FocusTargetGuid)
                    : null;
            }

            bool hasValidGuard = guardTarget != null && guardTarget.IsValid && !guardTarget.Dead && !guardTarget.IsFriendly;
            bool engaged = hasValidGuard && (me.Combat || guardTarget!.Combat || guardTarget.IsTargetingMyPartyMember);
            bool inLos = hasValidGuard && guardTarget!.InLineOfSpellSight;
            bool guardCastingWhirlwind = hasValidGuard &&
                string.Equals(guardTarget!.CurrentCastingSpell?.Name, "Whirlwind", StringComparison.OrdinalIgnoreCase);
            if (!urgentThreatRetreat &&
                hasValidGuard &&
                inLos &&
                (IsStackOnBossEncounter(indoorDungeon, me.MapId, activeBossEntry) ||
                 IsScriptControlledPositionEncounter(indoorDungeon, me.MapId, guardTarget!.Entry)))
            {
                _wasMovingToBackline = false;
                if (_wasRetreatingFromCloseTarget)
                {
                    _wasRetreatingFromCloseTarget = false;
                    Navigator.Clear();
                    WoWMovement.MoveStop();
                }
                return false;
            }

            long retreatNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            bool suppressNonUrgentRetreat = ShouldSuppressNonUrgentCloseRetreat(suppressCloseRetreat, _lastPeelMoveUtcMs, retreatNowMs);
            bool closeRetreatNeeded = hasValidGuard &&
                (urgentThreatRetreat || (isFrontalBreathBoss && inFrontalCone) || (!suppressNonUrgentRetreat && ShouldRangedRetreatFromThreat(
                    settings.Role, engaged, inLos, (float)guardTarget!.Distance, guardTarget.CombatReach,
                    guardCastingWhirlwind, isChanneling, (float)me.HealthPercent, _wasRetreatingFromCloseTarget)));

            if (!closeRetreatNeeded)
            {
                if (_wasRetreatingFromCloseTarget)
                {
                    _wasRetreatingFromCloseTarget = false;
                    Navigator.Clear();
                    WoWMovement.MoveStop();
                }

                if (_activeCombatRoutine != null)
                    return false;
            }

            var tankPos = effectiveTankKnown ? effectiveTankPos : new WoWPoint(leader.X, leader.Y, leader.Z);
            BacklineCornerAction cornerAction = BacklineCornerAction.None;

            if (hasValidGuard)
            {
                float engageRange = settings.Role == SquadRole.Healer ? BacklineCombatRangeHealer : BacklineCombatRangeRanged;
                if (!closeRetreatNeeded && ShouldYieldBacklineToCombat(engaged, (float)guardTarget!.Distance, inLos, engageRange))
                {
                    _wasMovingToBackline = false;
                    return false;
                }

                if (indoorDungeon && !closeRetreatNeeded)
                {
                    float distanceToTank = effectiveTankKnown ? (float)me.Location.Distance(effectiveTankPos) : 0f;
                    cornerAction = EvaluateEngagedNoLosBacklineAction(
                        engaged,
                        inLos,
                        distanceToTank,
                        hasTankPosition: effectiveTankKnown);
                    if (cornerAction == BacklineCornerAction.YieldToCombatRoutine && settings.Role != SquadRole.Healer)
                    {
                        _wasMovingToBackline = false;
                        return false;
                    }
                }
            }

            IReadOnlyList<WoWPoint> idleHostileLocations = indoorDungeon
                ? SquadTankBridge.GetIdleHostileUnits().Select(u => u.Location).ToArray()
                : Array.Empty<WoWPoint>();

            bool IsBacklineCandidateSafe(WoWPoint candidate) =>
                !global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(candidate) &&
                (!indoorDungeon || IsSafeDungeonBacklinePoint(
                    candidate,
                    tankPos,
                    Navigator.IsNavigatorLoaded ? Navigator.FindDistanceToWall(candidate, 5f) : 5f,
                    Navigator.IsNavigatorLoaded)) &&
                SquadTankBridge.IsPointSafeFromIdleHostiles(candidate, idleHostileLocations, 22f, me.Location);

            WoWPoint? focusPos = null;
            if (guardTarget != null && guardTarget.IsValid && !guardTarget.Dead)
            {
                focusPos = guardTarget.Location;
            }
            else if (leader.FocusTargetGuid != 0)
            {
                var focusUnit = ObjectManager.GetObjectByGuid<WoWUnit>(leader.FocusTargetGuid);
                if (focusUnit != null && focusUnit.IsValid && !focusUnit.Dead)
                    focusPos = focusUnit.Location;
            }

            ulong latchGuid = guardTarget != null && guardTarget.IsValid && !guardTarget.Dead
                ? guardTarget.Guid
                : 0UL;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            WoWPoint slotPos;
            if (_latchedBacklinePos != WoWPoint.Zero &&
                (!indoorDungeon || (IsBacklineCandidateSafe(_latchedBacklinePos) && (!focusPos.HasValue || (_latchedBacklinePos.Distance(focusPos.Value) >= 16f &&
                    (!isFrontalBreathBoss || !effectiveTankKnown || SquadFormationService.ComputeAngleFromTankAxisDegrees(_latchedBacklinePos, focusPos.Value, effectiveTankPos) > 45f) &&
                    (!_latchedBacklineHasLos || ObjectManager.Executor == null || Styx.WoWInternals.World.GameWorld.IsInLineOfSpellSight(
                        new WoWPoint(_latchedBacklinePos.X, _latchedBacklinePos.Y, _latchedBacklinePos.Z + 1.5f),
                        new WoWPoint(focusPos.Value.X, focusPos.Value.Y, focusPos.Value.Z + 1.5f))))))) &&
                IsBacklineLatchValid(_latchedBacklineTargetGuid, latchGuid, _latchedBacklineTankPos, tankPos, _latchedBacklineUntilMs, now))
            {
                slotPos = _latchedBacklinePos;
            }
            else if (now < _backlineComputeBlockedUntilMs)
            {
                slotPos = WoWPoint.Zero;
            }
            else
            {
                var (slotIdx, slotCount) = SquadFormationService.ResolveSubRoleSlot(me.Name ?? string.Empty, settings.Role, leader);
                if (indoorDungeon)
                {
                    Func<WoWPoint, WoWPoint, bool>? losCheck = ObjectManager.Executor != null
                        ? (from, to) => Styx.WoWInternals.World.GameWorld.IsInLineOfSpellSight(
                            new WoWPoint(from.X, from.Y, from.Z + 1.5f),
                            new WoWPoint(to.X, to.Y, to.Z + 1.5f))
                        : null;
                    Func<WoWPoint, WoWPoint?>? resolveReachablePoint = ObjectManager.Executor != null && Navigator.NavigationProvider != null
                        ? candidate => ResolveGroundedBacklineCandidate(
                            me.Location,
                            candidate,
                            tankPos,
                            maxHeightDiff: 6.0f,
                            IsBacklineCandidateSafe,
                            pt => Navigator.NavigationProvider != null && Navigator.CanNavigateFully(me.Location, pt))
                        : null;
                    slotPos = isFrontalBreathBoss && effectiveTankKnown && focusPos.HasValue
                        ? SquadFormationService.ComputeSideFlankStandoffPosition(
                            focusPos.Value,
                            effectiveTankPos,
                            leader.Facing,
                            standoffDistance,
                            slotIdx,
                            slotCount,
                            losCheck,
                            IsBacklineCandidateSafe,
                            resolveReachablePoint,
                            cand => IsBacklineRouteSafe(cand, focusPos))
                        : SquadFormationService.ComputeDungeonStandoffPositionResolved(
                            tankPos, leader.Facing, focusPos, leader.Breadcrumbs, leader.MapId, standoffDistance, slotIdx, slotCount, losCheck, null, IsBacklineCandidateSafe, resolveReachablePoint);
                }
                else
                {
                    slotPos = SquadFormationService.ComputeStandoffPosition(
                        tankPos, leader.Facing, focusPos, standoffDistance, slotIdx, slotCount);
                }
                if (slotPos == WoWPoint.Zero)
                    _backlineComputeBlockedUntilMs = now + 1000L;
                else
                    _backlineComputeBlockedUntilMs = 0L;
                bool slotHasLos = !indoorDungeon || !focusPos.HasValue || slotPos == WoWPoint.Zero || ObjectManager.Executor == null ||
                    Styx.WoWInternals.World.GameWorld.IsInLineOfSpellSight(
                        new WoWPoint(slotPos.X, slotPos.Y, slotPos.Z + 1.5f),
                        new WoWPoint(focusPos.Value.X, focusPos.Value.Y, focusPos.Value.Z + 1.5f));
                if (slotPos == WoWPoint.Zero || _latchedBacklinePos == WoWPoint.Zero || _latchedBacklinePos.Distance(slotPos) > 1.0f)
                    _reachedBacklineAtMs = 0;
                _latchedBacklinePos = slotPos;
                _latchedBacklineHasLos = slotHasLos;
                _latchedBacklineTankPos = tankPos;
                _latchedBacklineTargetGuid = latchGuid;
                _latchedBacklineUntilMs = slotHasLos ? now + BacklineLatchMs : now + 1500L;
            }

            bool IsBacklineRouteSafe(WoWPoint destination, WoWPoint? focusHazardCenter)
            {
                if (!IsBacklineCandidateSafe(destination))
                    return false;
                if (!indoorDungeon)
                    return true;

                if (!TryValidateDungeonNavigatedPath(me.Location, destination, tankPos, out WoWPoint[]? routeWaypoints))
                    return false;
                IReadOnlyList<WoWPoint> pathCheckPoints = routeWaypoints is { Length: > 0 }
                    ? routeWaypoints
                    : new[] { destination };

                if (!SquadTankBridge.IsTankChasePathSafe(me.Location, pathCheckPoints, idleHostileLocations, 20f))
                    return false;

                if (!engaged)
                    return true;

                var activeAvoids = global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.Avoids
                    .Where(a => a != null && a.IsValid && a.Radius > 0f && a.Location != WoWPoint.Zero)
                    .Select(a => new global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.AvoidZone(a.Location, a.Radius))
                    .ToArray();

                return !DoesBacklinePathCrossBossOrHazard(
                    me.Location,
                    destination,
                    focusHazardCenter,
                    hasValidGuard ? guardTarget!.CombatReach : 0f,
                    activeAvoids,
                    routeWaypoints);
            }

            if (cornerAction == BacklineCornerAction.MoveTowardTankForLos &&
                (slotPos == WoWPoint.Zero || !_latchedBacklineHasLos))
            {
                if (!IsBacklineRouteSafe(effectiveTankPos, focusPos))
                {
                    if (_wasMovingToBackline || _wasRetreatingFromCloseTarget || me.IsMoving)
                    {
                        Navigator.Clear();
                        WoWMovement.MoveStop();
                    }
                    _latchedBacklinePos = WoWPoint.Zero;
                    _wasMovingToBackline = false;
                    return false;
                }
                _latchedBacklinePos = WoWPoint.Zero;
                _wasMovingToBackline = true;
                SquadPartySyncService.LogAction("Moving around corner to Tank for line of sight");
                MoveResult moveResult = Navigator.MoveTo(effectiveTankPos, "Moving to Tank for line of sight");
                if (moveResult == MoveResult.PathGenerationFailed || moveResult == MoveResult.Failed)
                {
                    _wasMovingToBackline = false;
                    return false;
                }
                return true;
            }

            float requiredSafeDistance = guardCastingWhirlwind
                ? 14.0f
                : (hasValidGuard ? GetRangedRetreatExitRange(guardTarget!.CombatReach) : 14.0f);
            if (slotPos == WoWPoint.Zero ||
                (closeRetreatNeeded && focusPos.HasValue && slotPos.Distance(focusPos.Value) < requiredSafeDistance) ||
                (cornerAction == BacklineCornerAction.YieldToCombatRoutine && !_latchedBacklineHasLos))
            {
                if (slotPos == WoWPoint.Zero &&
                    (_wasMovingToBackline || _wasRetreatingFromCloseTarget ||
                     (me.IsMoving && !_wasClosingRangeToTank && !_wasRejoiningTank)))
                {
                    Navigator.Clear();
                    WoWMovement.MoveStop();
                }
                _wasMovingToBackline = false;
                _wasRetreatingFromCloseTarget = false;
                return false;
            }

            float distanceToSlot = indoorDungeon ? (float)me.Location.Distance(slotPos) : me.Location.Distance2D(slotPos);
            float closeRetreatStopDistance = MathF.Max(BacklineExitDistance, Navigator.PathPrecision + 0.25f);
            BacklineMovement movement = closeRetreatNeeded
                ? (distanceToSlot > closeRetreatStopDistance ? BacklineMovement.MoveToSlot : BacklineMovement.HoldPosition)
                : EvaluateBacklineMovement(distanceToSlot, _wasMovingToBackline, _reachedBacklineAtMs, now, out _reachedBacklineAtMs);
            if (movement == BacklineMovement.MoveToSlot)
            {
                WoWPoint? hazardCenter = closeRetreatNeeded && !isFrontalBreathBoss ? null : focusPos;
                if (indoorDungeon && !IsBacklineRouteSafe(slotPos, hazardCenter))
                {
                    if (_wasMovingToBackline || _wasRetreatingFromCloseTarget || me.IsMoving)
                    {
                        Navigator.Clear();
                        WoWMovement.MoveStop();
                    }
                    _latchedBacklinePos = WoWPoint.Zero;
                    _wasMovingToBackline = false;
                    _wasRetreatingFromCloseTarget = false;
                    return false;
                }

                _wasMovingToBackline = true;
                if (closeRetreatNeeded)
                    _wasRetreatingFromCloseTarget = true;
                if (closeRetreatNeeded && isCastingOrChanneling)
                    SpellManager.StopCasting();
                SquadPartySyncService.LogAction(closeRetreatNeeded ? "Retreating to ranged backline" : "Moving to backline position");
                MoveResult moveResult = Navigator.MoveTo(slotPos, "Holding backline standoff");
                if (moveResult == MoveResult.PathGenerationFailed || moveResult == MoveResult.Failed)
                {
                    _latchedBacklinePos = WoWPoint.Zero;
                    _wasMovingToBackline = false;
                    _wasRetreatingFromCloseTarget = false;
                    return false;
                }
                return true;
            }

            _wasMovingToBackline = false;
            if (_wasRetreatingFromCloseTarget)
            {
                _wasRetreatingFromCloseTarget = false;
                Navigator.Clear();
                WoWMovement.MoveStop();
            }
            return false;
        }

        internal const float BacklineCornerTankApproachDistance = 10.0f;

        internal enum BacklineCornerAction
        {
            None,
            MoveTowardTankForLos,
            YieldToCombatRoutine
        }

        internal static BacklineCornerAction EvaluateEngagedNoLosBacklineAction(
            bool engaged,
            bool inLineOfSpellSight,
            float distanceToTank,
            bool hasTankPosition)
        {
            if (!engaged || inLineOfSpellSight || !hasTankPosition)
                return BacklineCornerAction.None;

            return distanceToTank > BacklineCornerTankApproachDistance
                ? BacklineCornerAction.MoveTowardTankForLos
                : BacklineCornerAction.YieldToCombatRoutine;
        }

        internal static bool ShouldHealerRejoinTankInCombat(
            bool indoorDungeon,
            bool inCombat,
            bool tankKnown,
            float distanceToTank) =>
            indoorDungeon && inCombat && tankKnown && distanceToTank > 35.0f;

        internal static bool ShouldYieldBacklineToCombat(bool engaged, float targetDistance, bool inLineOfSpellSight, float engageRange)
        {
            return engaged && targetDistance <= engageRange && inLineOfSpellSight;
        }

        internal static bool IsBacklineLatchValid(ulong latchedTargetGuid, ulong currentTargetGuid, WoWPoint latchedTankPos, WoWPoint currentTankPos, long latchedUntilMs, long nowUtcMs)
        {
            return latchedTargetGuid == currentTargetGuid &&
                   nowUtcMs < latchedUntilMs &&
                   latchedTankPos.Distance(currentTankPos) <= BacklineLatchTankDrift;
        }

        internal static BacklineMovement EvaluateBacklineMovement(float distanceToSlot, bool wasMoving, long reachedAtMs, long nowUtcMs, out long newReachedAtMs)
        {
            newReachedAtMs = reachedAtMs;
            if (distanceToSlot > BacklineEnterDistance)
            {
                newReachedAtMs = 0;
                return BacklineMovement.MoveToSlot;
            }
            if (distanceToSlot >= BacklineExitDistance)
            {
                newReachedAtMs = 0;
            }
            else
            {
                if (newReachedAtMs == 0)
                    newReachedAtMs = nowUtcMs;
                if (nowUtcMs - newReachedAtMs >= BacklineReachDebounceMs)
                    return BacklineMovement.HoldPosition;
            }
            return wasMoving ? BacklineMovement.MoveToSlot : BacklineMovement.HoldPosition;
        }

        internal static bool DoesBacklinePathCrossBossOrHazard(
            WoWPoint from,
            WoWPoint destination,
            WoWPoint? bossLocation,
            float bossCombatReach,
            IReadOnlyList<global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.AvoidZone>? avoids,
            IReadOnlyList<WoWPoint>? routeWaypoints = null)
        {
            if (from == WoWPoint.Zero || destination == WoWPoint.Zero || from.Distance2D(destination) <= 0.5f)
                return false;

            float bossClearance = bossLocation.HasValue && bossLocation.Value != WoWPoint.Zero
                ? MathF.Max(10f, bossCombatReach + 7f)
                : 0f;
            bool checkBoss = bossClearance > 0f && from.Distance2D(bossLocation!.Value) >= bossClearance;

            bool SegmentCrossesObstacle(WoWPoint segStart, WoWPoint segEnd)
            {
                float segLength = segStart.Distance2D(segEnd);
                if (segLength <= 0.25f)
                    return false;

                if (checkBoss)
                {
                    float dist = SquadDungeonService.DistanceToCorridorSegment(
                        bossLocation!.Value, segStart, segEnd, out float alongTrack, out float projectedZ);
                    if (dist <= bossClearance && alongTrack > 0f && alongTrack <= segLength &&
                        MathF.Abs(bossLocation.Value.Z - projectedZ) <= 8f)
                        return true;
                }

                if (avoids != null)
                {
                    foreach (var avoid in avoids)
                    {
                        if (avoid.Location == WoWPoint.Zero || avoid.Radius <= 0f)
                            continue;
                        if (from.Distance2D(avoid.Location) <= avoid.Radius + 0.5f)
                            continue;

                        float dist = SquadDungeonService.DistanceToCorridorSegment(
                            avoid.Location, segStart, segEnd, out float alongTrack, out float projectedZ);
                        if (dist <= avoid.Radius + 1.5f && alongTrack > 0f && alongTrack <= segLength &&
                            MathF.Abs(avoid.Location.Z - projectedZ) <= 8f)
                            return true;
                    }
                }

                return false;
            }

            if (routeWaypoints != null && routeWaypoints.Count > 1)
            {
                WoWPoint cursor = from;
                for (int i = 0; i < routeWaypoints.Count; i++)
                {
                    WoWPoint wp = routeWaypoints[i];
                    if (wp == WoWPoint.Zero || cursor.Distance2D(wp) <= 0.25f)
                        continue;
                    if (SegmentCrossesObstacle(cursor, wp))
                        return true;
                    cursor = wp;
                }
                if (cursor.Distance2D(destination) > 0.25f && SegmentCrossesObstacle(cursor, destination))
                    return true;
                return false;
            }

            return SegmentCrossesObstacle(from, destination);
        }

        internal static bool CanPrepareMissingPetDuringPull(bool inDungeon, bool hasLivingPet, bool hasPetClass,
            bool leaderReady, bool idlePullTarget) =>
            inDungeon && !hasLivingPet && hasPetClass && leaderReady && idlePullTarget;

        private static bool RunPreCombatBuffBehavior()
        {
            var me = StyxWoW.Me;
            if (me == null || me.Combat || me.Dead || me.IsGhost || me.Mounted)
                return false;

            var leader = SquadContext.GetLeaderStateSnapshot();
            var pullTarget = leader?.FocusTargetGuid > 0
                ? ObjectManager.GetObjectByGuid<WoWUnit>(leader.FocusTargetGuid) : null;
            bool petPreparation = CanPrepareMissingPetDuringPull(
                SquadPetGuard.Active, me.GotAlivePet,
                me.Class == WoWClass.Hunter || me.Class == WoWClass.Warlock ||
                    (me.Class == WoWClass.Mage && SpellManager.HasSpell("Summon Water Elemental")),
                leader != null && !leader.InCombat && !leader.IsWaitingForFollower,
                pullTarget != null && pullTarget.IsValid && !pullTarget.Dead && pullTarget.Attackable &&
                    !pullTarget.IsFriendly && !pullTarget.Combat && !pullTarget.IsTargetingMeOrPet &&
                    !pullTarget.IsTargetingMyPartyMember);
            if (!petPreparation && (SquadContext.ActivePullCommitGuid != 0 ||
                (leader != null && (leader.InCombat || leader.FocusTargetGuid != 0 || leader.IsWaitingForFollower))))
                return false;

            var preBuff = RoutineManager.Current?.PreCombatBuffBehavior;
            if (preBuff == null)
                return false;

            _preCombatBuffTicked = true;
            RunStatus status = TickRoutine(ref _activePreCombatBuffRoutine, preBuff);
            return status != RunStatus.Failure;
        }

        private static RunStatus RunRoutineCombat(ulong focusGuid, bool suppressRoutineMovement = false)
        {
            var me = StyxWoW.Me;
            if (me == null)
                return RunStatus.Failure;

            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            bool localPrePullCcActive = SquadPrePullCrowdControl.GetLocalControlledTargetGuid() != 0;
            var leader = SquadContext.GetLeaderStateSnapshot();
            bool squadPrePullCcHoldActive = localPrePullCcActive ||
                (settings.Role != SquadRole.TankLeader &&
                 SquadContext.IsDungeonModeActive &&
                 leader?.Members?.Any(member => member.PrePullCcTargetGuid != 0) == true);
            if (squadPrePullCcHoldActive)
            {
                ulong activeFocusGuid = focusGuid != 0 ? focusGuid : leader?.FocusTargetGuid ?? 0UL;
                var activeFocus = activeFocusGuid != 0
                    ? ObjectManager.GetObjectByGuid<WoWUnit>(activeFocusGuid)
                    : null;
                bool focusReservedForCc = activeFocusGuid != 0 && leader?.Members?.Any(member =>
                    member.PrePullCcTargetGuid == activeFocusGuid) == true;
                if (localPrePullCcActive &&
                    (activeFocus == null || !activeFocus.IsValid || activeFocus.Dead || activeFocus.IsCrowdControlled || focusReservedForCc))
                    return RunStatus.Success;
                bool focusEngaged = activeFocus != null &&
                    (activeFocus.Combat || activeFocus.IsTargetingMyPartyMember || activeFocus.IsTargetingMeOrPet);
                bool onlyLocalPrePullCcCombat = localPrePullCcActive &&
                    !SquadPrePullCrowdControl.HasUnrelatedHostileTargetingMe(
                        me,
                        SquadPrePullCrowdControl.GetLocalControlledTargetGuid(),
                        activeFocusGuid);
                if (settings.Role != SquadRole.TankLeader && !focusEngaged && (!me.Combat || onlyLocalPrePullCcCombat))
                    return RunStatus.Success;
            }

            if (!me.Combat && IsBossPullBlocked(settings, SquadContext.GetLeaderStateSnapshot(), me))
            {
                var target = focusGuid == 0 ? me.CurrentTarget : ObjectManager.GetObjectByGuid<WoWUnit>(focusGuid);
                if (target == null || (!target.Combat && !target.IsTargetingMyPartyMember))
                    return RunStatus.Failure;
            }

            if (focusGuid != 0 && (me.CurrentTarget == null || me.CurrentTarget.Dead || me.CurrentTargetGuid != focusGuid))
            {
                bool keepOffTarget = settings.Role != SquadRole.TankLeader &&
                                     CanRetainFollowerOffTarget(me, me.CurrentTarget, focusGuid);
                if (!keepOffTarget)
                {
                    var unit = ObjectManager.GetObjectByGuid<WoWUnit>(focusGuid);
                    if (unit == null || !unit.IsValid || unit.Dead || unit.IsFriendly)
                    {
                        if (!me.Combat)
                            return RunStatus.Failure;
                    }
                    else
                    {
                        unit.Target();
                        if (!me.IsMoving && !me.IsSafelyFacing(unit, 70f))
                            unit.Face();
                    }
                }
            }

            if (!me.Combat && (me.CurrentTarget == null || !me.CurrentTarget.IsValid || me.CurrentTarget.Dead || me.CurrentTarget.IsFriendly))
                return RunStatus.Failure;

            var routine = RoutineManager.Current;
            if (routine == null)
                return RunStatus.Failure;

            bool treatAsCombat = me.Combat ||
                                 (settings.Role != SquadRole.TankLeader &&
                                  me.CurrentTarget != null &&
                                  (me.CurrentTarget.Combat || me.CurrentTarget.IsTargetingMyPartyMember || me.CurrentTarget.CurrentTargetGuid != 0));

            bool isDungeonInMap = SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(me);
            bool guardTankCombat = settings.Role == SquadRole.TankLeader && isDungeonInMap &&
                (me.Combat || me.CurrentTarget?.Combat == true || me.CurrentTarget?.IsTargetingMyPartyMember == true ||
                 me.CurrentTarget?.IsTargetingMeOrPet == true);
            bool guardFollowerCombat = settings.Role != SquadRole.TankLeader && isDungeonInMap;
            if (guardTankCombat && !suppressRoutineMovement)
                SquadTankBridge.StopUnsafeTankCombatMove();

            Composite? buffBehavior = treatAsCombat ? routine.CombatBuffBehavior : routine.PullBuffBehavior;
            if (buffBehavior != null)
            {
                _combatBuffTicked = true;
                RunStatus buffStatus = TickTankGuardedRoutine(ref _activeCombatBuffRoutine, buffBehavior, guardTankCombat, guardFollowerCombat, settings.Role, suppressRoutineMovement);
                if (buffStatus == RunStatus.Running)
                    return RunStatus.Running;
            }

            Composite? behavior = treatAsCombat ? routine.CombatBehavior : (routine.PullBehavior ?? routine.CombatBehavior);
            if (behavior == null)
                return RunStatus.Failure;

            if (me.CurrentTarget != null && !me.IsMoving && !me.IsSafelyFacing(me.CurrentTarget, 70f))
                me.CurrentTarget.Face();

            SquadPartySyncService.LogAction((treatAsCombat ? "Combat routine" : "Pull routine") +
                (me.CurrentTarget != null ? ": " + me.CurrentTarget.Name : string.Empty));
            _combatTicked = true;
            RunStatus status = TickTankGuardedRoutine(ref _activeCombatRoutine, behavior, guardTankCombat, guardFollowerCombat, settings.Role, suppressRoutineMovement);
            return status == RunStatus.Failure ? RunStatus.Success : status;
        }

        internal static bool ShouldHoldPullGatherRelease(bool canInitiatePull, ref long readySinceMs, long nowMs)
        {
            if (!canInitiatePull)
            {
                readySinceMs = 0L;
                return true;
            }

            if (readySinceMs == 0L)
            {
                readySinceMs = nowMs;
                return true;
            }

            if (nowMs - readySinceMs < PullGatherMinimumHoldMs)
                return true;

            return false;
        }

        internal static DungeonTankFollowAction EvaluateDungeonTankFollowAction(
            SquadRole role,
            float distanceToTank,
            bool tankInLineOfSight,
            float standoffDistance) =>
            EvaluateDungeonTankFollowAction(role, distanceToTank, tankInLineOfSight, standoffDistance, float.PositiveInfinity);

        internal static DungeonTankFollowAction EvaluateDungeonTankFollowAction(
            SquadRole role,
            float distanceToTank,
            bool tankInLineOfSight,
            float standoffDistance,
            float maxPullGatherDistance)
        {
            bool hasFiniteGatherLimit = maxPullGatherDistance > 0f && !float.IsPositiveInfinity(maxPullGatherDistance);
            if (role is SquadRole.DpsRanged or SquadRole.Healer)
            {
                float followStandoff = Math.Clamp(standoffDistance, 14f, 20f);
                float moveThreshold = followStandoff + 4.0f;
                float stopThreshold = followStandoff + 1.0f;
                if (hasFiniteGatherLimit)
                {
                    float gatherSafeMove = MathF.Max(10.0f, maxPullGatherDistance - PullGatherDistanceHysteresis);
                    moveThreshold = MathF.Min(moveThreshold, gatherSafeMove);
                    stopThreshold = MathF.Min(stopThreshold, MathF.Max(8.5f, moveThreshold - 2.0f));
                }
                bool shouldMove = tankInLineOfSight
                    ? distanceToTank > moveThreshold
                    : distanceToTank > 10.0f;
                if (shouldMove)
                    return DungeonTankFollowAction.Move;
                if (tankInLineOfSight && distanceToTank <= stopThreshold)
                    return DungeonTankFollowAction.Stop;
                return DungeonTankFollowAction.Keep;
            }

            float meleeMoveThreshold = hasFiniteGatherLimit
                ? MathF.Min(10.0f, MathF.Max(6.5f, maxPullGatherDistance - PullGatherDistanceHysteresis))
                : 10.0f;
            if (distanceToTank > meleeMoveThreshold)
                return DungeonTankFollowAction.Move;
            if (distanceToTank <= 5.5f)
                return DungeonTankFollowAction.Stop;
            return DungeonTankFollowAction.Keep;
        }

        internal static float? ResolveDungeonFollowStandoffDistance(float standoffDistance, float maxPullGatherDistance)
        {
            if (maxPullGatherDistance > 0f && !float.IsPositiveInfinity(maxPullGatherDistance))
            {
                float maxAllowedStandoff = maxPullGatherDistance - 5.5f;
                if (maxAllowedStandoff < 16.0f)
                    return null;
                return MathF.Min(standoffDistance, maxAllowedStandoff);
            }
            return standoffDistance;
        }

        private const float DungeonCorridorStepTriggerDistance = 45f;
        private const float DungeonCorridorLookaheadDistance = 50f;
        private const float DungeonCorridorGapLookaheadDistance = 75f;

        private static bool TrySelectDungeonFollowCorridorBreadcrumb(
            WoWPoint currentLocation,
            WoWPoint tankLocation,
            IReadOnlyList<SquadBreadcrumb>? breadcrumbs,
            uint mapId,
            float minStepFromMe,
            Func<WoWPoint, bool> isGoalUsable,
            out WoWPoint corridorStep)
        {
            corridorStep = WoWPoint.Zero;
            if (breadcrumbs == null || breadcrumbs.Count < 2 ||
                currentLocation.Distance(tankLocation) <= DungeonCorridorStepTriggerDistance)
            {
                return false;
            }

            int latestGeneration = -1;
            for (int i = breadcrumbs.Count - 1; i >= 0; i--)
            {
                if (breadcrumbs[i].MapId == mapId)
                {
                    latestGeneration = breadcrumbs[i].RouteGeneration;
                    break;
                }
            }
            if (latestGeneration < 0)
                return false;

            var route = new List<WoWPoint>();
            foreach (var bc in breadcrumbs)
            {
                if (bc.MapId == mapId && bc.RouteGeneration == latestGeneration)
                    route.Add(new WoWPoint(bc.X, bc.Y, bc.Z));
            }
            if (route.Count < 2)
                return false;

            int latestWithinClose = -1;
            int nearestIdx = -1;
            float nearestDist = float.MaxValue;
            for (int i = 0; i < route.Count; i++)
            {
                float d = route[i].Distance(currentLocation);
                if (d <= 35f)
                    latestWithinClose = i;
                if (d < nearestDist)
                {
                    nearestDist = d;
                    nearestIdx = i;
                }
            }

            int startIdx = latestWithinClose >= 0 ? latestWithinClose : (nearestDist <= 45f ? nearestIdx : -1);
            if (startIdx < 0 || startIdx >= route.Count - 1)
                return false;

            int tankIdx = -1;
            float tankBestDist = float.MaxValue;
            for (int i = startIdx; i < route.Count; i++)
            {
                float d = route[i].Distance(tankLocation);
                if (d < tankBestDist)
                {
                    tankBestDist = d;
                    tankIdx = i;
                }
            }

            if (tankIdx <= startIdx || tankBestDist >= currentLocation.Distance(tankLocation) - 4.0f)
                return false;

            for (int i = tankIdx; i > startIdx; i--)
            {
                float d = route[i].Distance(currentLocation);
                if (d < minStepFromMe || d > DungeonCorridorLookaheadDistance)
                    continue;
                if (isGoalUsable(route[i]))
                {
                    corridorStep = route[i];
                    return true;
                }
            }

            for (int i = startIdx + 1; i <= tankIdx; i++)
            {
                float d = route[i].Distance(currentLocation);
                if (d < minStepFromMe || d > DungeonCorridorGapLookaheadDistance)
                    continue;
                if (isGoalUsable(route[i]))
                {
                    corridorStep = route[i];
                    return true;
                }
            }

            // Stay anchored to the cleared corridor if multiple hops remain rather than cutting across unvisited rooms.
            if (tankIdx - startIdx >= 2)
            {
                for (int i = startIdx + 1; i <= tankIdx; i++)
                {
                    if (route[i].Distance(currentLocation) >= minStepFromMe && isGoalUsable(route[i]))
                    {
                        corridorStep = route[i];
                        return true;
                    }
                }
            }

            return false;
        }

        internal static WoWPoint ResolveFollowRouteReferencePos(WoWPoint candidate, WoWPoint leaderPos, WoWPoint offsetFollowPos)
        {
            return candidate == offsetFollowPos ? leaderPos : candidate;
        }

        internal static bool ShouldSkipHardBacktrackWhileFalling(bool isDungeon, bool isFalling) =>
            isDungeon && isFalling;

        internal static WoWPoint SelectSafePartialFollowDestination(
            WoWPoint origin,
            IReadOnlyList<WoWPoint> rawPath,
            WoWPoint tankLocation,
            float distanceToTank,
            float gatherLimit,
            Func<WoWPoint, bool> isCandidateUsable)
        {
            if (distanceToTank <= gatherLimit || rawPath == null || rawPath.Count < 2 || tankLocation == WoWPoint.Zero)
                return WoWPoint.Zero;

            return SquadDungeonService.ResolveSafePartialAdvanceStep(
                origin,
                rawPath as WoWPoint[] ?? rawPath.ToArray(),
                tankLocation,
                isCandidateUsable,
                minProgressYards: 2.0f,
                sampleIntervalYards: 2.0f);
        }

        internal static WoWPoint SelectDungeonTankFollowDestination(
            WoWPoint currentLocation,
            WoWPoint tankLocation,
            bool tankInLineOfSight,
            bool tankPointSafe,
            WoWPoint computedBackGoal,
            IReadOnlyList<SquadBreadcrumb>? breadcrumbs,
            uint mapId,
            float pathPrecision,
            Func<WoWPoint, bool> isPointSafe,
            Func<WoWPoint, bool>? isPathSafe = null)
        {
            bool IsGoalUsable(WoWPoint pt) =>
                pt != WoWPoint.Zero && isPointSafe(pt) && (isPathSafe == null || isPathSafe(pt));

            float minProgressDist = MathF.Max(3.5f, pathPrecision + 1.0f);
            float minStepFromMe = MathF.Max(2.5f, pathPrecision + 0.5f);
            if (TrySelectDungeonFollowCorridorBreadcrumb(
                    currentLocation,
                    tankLocation,
                    breadcrumbs,
                    mapId,
                    minStepFromMe,
                    IsGoalUsable,
                    out WoWPoint corridorStep))
            {
                return corridorStep;
            }

            if (IsGoalUsable(computedBackGoal) &&
                (tankInLineOfSight ||
                 computedBackGoal.Distance(currentLocation) > minProgressDist))
            {
                return computedBackGoal;
            }

            if (breadcrumbs != null && breadcrumbs.Count > 0)
            {
                float currentDistToTank = currentLocation.Distance(tankLocation);
                WoWPoint? bestCrumb = null;
                float bestCrumbTankDist = float.MaxValue;
                foreach (var bc in breadcrumbs)
                {
                    if (bc.MapId != mapId)
                        continue;
                    var bcPt = new WoWPoint(bc.X, bc.Y, bc.Z);
                    float distFromMe = bcPt.Distance(currentLocation);
                    if (distFromMe < minStepFromMe)
                        continue;
                    float distToTank = bcPt.Distance(tankLocation);
                    if (distToTank > currentDistToTank - 2.0f || distToTank < 4.0f)
                        continue;
                    if (distToTank >= bestCrumbTankDist)
                        continue;
                    if (IsGoalUsable(bcPt))
                    {
                        bestCrumb = bcPt;
                        bestCrumbTankDist = distToTank;
                    }
                }

                if (bestCrumb.HasValue)
                    return bestCrumb.Value;
            }

            return tankLocation;
        }

        private void ResetDungeonFollowHold()
        {
            _dungeonFollowHoldBlockerGuid = 0UL;
            _dungeonFollowHoldDestination = WoWPoint.Zero;
            _dungeonFollowHoldSinceUtcMs = 0L;
            _dungeonFollowHoldLastEvalUtcMs = 0L;
        }

        internal static bool IsPathWithinClearedTankCorridor(
            WoWPoint origin,
            IReadOnlyList<WoWPoint> path,
            IReadOnlyList<SquadBreadcrumb>? breadcrumbs,
            uint mapId,
            long nowUtcMs,
            float maxCorridorOffsetYards = ClearedCorridorBreadcrumbMaxOffsetYards,
            long maxBreadcrumbAgeMs = ClearedCorridorBreadcrumbMaxAgeMs)
        {
            if (path == null || path.Count == 0 || breadcrumbs == null || breadcrumbs.Count < 2)
                return false;

            int latestGeneration = -1;
            for (int i = breadcrumbs.Count - 1; i >= 0; i--)
            {
                if (breadcrumbs[i].MapId == mapId)
                {
                    latestGeneration = breadcrumbs[i].RouteGeneration;
                    break;
                }
            }
            if (latestGeneration < 0)
                return false;

            var corridor = new List<WoWPoint>();
            foreach (var bc in breadcrumbs)
            {
                if (bc.MapId != mapId || bc.RouteGeneration != latestGeneration)
                    continue;
                if (bc.TimestampUtcMs > 0L && nowUtcMs > bc.TimestampUtcMs &&
                    nowUtcMs - bc.TimestampUtcMs > maxBreadcrumbAgeMs)
                    continue;
                corridor.Add(new WoWPoint(bc.X, bc.Y, bc.Z));
            }
            if (corridor.Count < 2)
                return false;

            bool IsPointNearCorridor(WoWPoint pt)
            {
                for (int i = 0; i < corridor.Count - 1; i++)
                {
                    WoWPoint a = corridor[i];
                    WoWPoint b = corridor[i + 1];
                    float dist2D = SquadDungeonService.DistanceToCorridorSegment(pt, a, b, out _, out float projectedZ);
                    if (dist2D <= maxCorridorOffsetYards &&
                        MathF.Abs(pt.Z - projectedZ) <= SquadTankBridge.TankChaseHeight)
                        return true;
                }
                return false;
            }

            if (!IsPointNearCorridor(origin))
                return false;

            WoWPoint cursor = origin;
            foreach (WoWPoint step in path)
            {
                float segLen = cursor.Distance(step);
                int samples = Math.Max(2, (int)MathF.Ceiling(segLen / 1.5f));
                for (int s = 1; s <= samples; s++)
                {
                    float t = (float)s / samples;
                    var sample = new WoWPoint(
                        cursor.X + (step.X - cursor.X) * t,
                        cursor.Y + (step.Y - cursor.Y) * t,
                        cursor.Z + (step.Z - cursor.Z) * t);
                    if (!IsPointNearCorridor(sample))
                        return false;
                }
                cursor = step;
            }
            return true;
        }

        private bool HoldUnsafeTankFollow(
            LocalPlayer me,
            string tankName,
            float dTank,
            string reason,
            WoWPoint targetPos,
            IReadOnlyList<WoWUnit> idleUnitSnapshots,
            Func<WoWUnit, bool> matchBlocker,
            string fallbackBlocker)
        {
            if (_dungeonFollowBlockDiagnostic.TryAcquire(Environment.TickCount64))
            {
                WoWUnit? blocker = idleUnitSnapshots.FirstOrDefault(matchBlocker);
                string blockerInfo = blocker != null ? $"{blocker.Name ?? string.Empty}:{blocker.Entry}@{blocker.Location}" : fallbackBlocker;
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                    "[Dungeon Diagnostic] tank-follow-hold: character={0} tank={1} dTank={2:F1} moveGoal={3} reason={4} idleCount={5} blocker={6}",
                    me.Name ?? string.Empty, tankName, dTank, targetPos, reason, idleUnitSnapshots.Count, blockerInfo));
            }
            if (Navigator.HasActivePath)
                Navigator.Clear();
            if (me.IsMoving)
                WoWMovement.MoveStop();
            return true;
        }

        private static bool TryComputeFollowCheckPath(WoWPoint origin, WoWPoint destination, out IReadOnlyList<WoWPoint> waypoints)
        {
            if (!Navigator.IsNavigatorLoaded)
            {
                waypoints = new[] { destination };
                return true;
            }

            WoWPoint[]? computed = Navigator.ComputeRawPath(origin, destination, out bool partial);
            if (partial || computed == null || computed.Length == 0)
            {
                waypoints = Array.Empty<WoWPoint>();
                return false;
            }

            waypoints = computed;
            return true;
        }

        private static Func<WoWPoint, bool>? CreateFollowReachablePredicate(WoWPoint origin) =>
            ObjectManager.Executor != null && Navigator.NavigationProvider != null
                ? followCandidate => Navigator.NavigationProvider != null && Navigator.CanNavigateFully(origin, followCandidate)
                : null;

        internal static bool IsDungeonFollowPathSafeWithClearedCorridor(
            WoWPoint origin,
            IReadOnlyList<WoWPoint> path,
            IReadOnlyList<(WoWPoint Location, int Level)> idleHostiles,
            int playerLevel,
            IReadOnlyList<SquadBreadcrumb>? breadcrumbs,
            uint mapId,
            long nowUtcMs,
            bool allowCorridorTrust = true)
        {
            if (idleHostiles == null || idleHostiles.Count == 0)
                return true;

            bool pathInClearedCorridor = allowCorridorTrust &&
                IsPathWithinClearedTankCorridor(origin, path, breadcrumbs, mapId, nowUtcMs);

            foreach (var hostile in idleHostiles)
            {
                float baseClearance = pathInClearedCorridor
                    ? SquadDungeonService.DungeonAdvanceTrashClearance
                    : SquadTankBridge.DungeonFollowPathClearance;
                float effectiveClearance = SquadTankBridge.ResolveLevelAdjustedClearance(
                    baseClearance, playerLevel, hostile.Level);
                if (!SquadTankBridge.IsPathSafeFromSingleHostile(origin, path, hostile.Location, effectiveClearance))
                    return false;
            }
            return true;
        }

        internal static bool IsDungeonFollowPointSafeForHostiles(
            WoWPoint candidate,
            WoWPoint origin,
            IReadOnlyList<(WoWPoint Location, int Level)> idleHostiles,
            int playerLevel,
            bool inAvoidance = false)
        {
            if (inAvoidance || candidate == WoWPoint.Zero)
                return false;
            if (idleHostiles == null || idleHostiles.Count == 0)
                return true;

            foreach (var hostile in idleHostiles)
            {
                float clearance = SquadTankBridge.ResolveLevelAdjustedClearance(
                    SquadTankBridge.DungeonFollowPointClearance, playerLevel, hostile.Level);
                if (!SquadTankBridge.IsPointSafeFromSingleHostile(candidate, hostile.Location, clearance, origin))
                    return false;
            }
            return true;
        }

        private bool ShouldHoldUnsafeDungeonFollowPath(
            LocalPlayer me,
            string targetLabel,
            float distanceToTarget,
            float gatherLimit,
            WoWPoint destination,
            bool destinationPointSafe,
            IReadOnlyList<WoWPoint> followPathPoints,
            IReadOnlyList<WoWUnit> idleUnitSnapshots,
            IReadOnlyList<WoWPoint> idleHostiles,
            long nowUtcMs)
        {
            if (followPathPoints.Count == 0 && destination != WoWPoint.Zero &&
                !global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(destination))
            {
                TryComputeFollowCheckPath(me.Location, destination, out followPathPoints);
            }

            bool inAvoidance = destination != WoWPoint.Zero &&
                global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(destination);
            WoWUnit? pathBlocker = idleUnitSnapshots.FirstOrDefault(u =>
                followPathPoints.Count > 0 &&
                !SquadTankBridge.IsPathSafeFromSingleHostile(
                    me.Location,
                    followPathPoints,
                    u.Location,
                    SquadTankBridge.ResolveLevelAdjustedClearance(
                        SquadTankBridge.DungeonFollowPathClearance, (int)me.Level, (int)u.Level)));
            bool clearedAtAdvance = destinationPointSafe &&
                !inAvoidance &&
                followPathPoints.Count > 0 &&
                SquadTankBridge.IsTankChasePathSafe(
                    me.Location,
                    followPathPoints,
                    idleHostiles,
                    SquadDungeonService.DungeonAdvanceTrashClearance);
            bool escalateCorridor = ShouldEscalateDungeonFollowHold(
                pathBlocker?.Guid ?? 0UL,
                destination,
                distanceToTarget,
                gatherLimit,
                clearedAtAdvance,
                ref _dungeonFollowHoldBlockerGuid,
                ref _dungeonFollowHoldDestination,
                ref _dungeonFollowHoldSinceUtcMs,
                ref _dungeonFollowHoldLastEvalUtcMs,
                nowUtcMs);
            if (escalateCorridor)
            {
                if (Navigator.HasActivePath && Navigator.Destination.Distance(destination) < 1f)
                {
                    WoWPoint[] remaining = Navigator.GetRemainingNavPath();
                    if (remaining.Length > 0 &&
                        !SquadTankBridge.IsTankChasePathSafe(
                            me.Location,
                            remaining,
                            idleHostiles,
                            SquadDungeonService.DungeonAdvanceTrashClearance))
                    {
                        Navigator.Clear();
                    }
                }
                return false;
            }

            string fallbackBlocker = inAvoidance || idleHostiles.Count == 0
                ? "avoidance"
                : (followPathPoints.Count == 0 ? "partial-or-empty-path" : "unknown");
            return HoldUnsafeTankFollow(
                me,
                targetLabel,
                distanceToTarget,
                "unsafe-follow-path",
                destination,
                idleUnitSnapshots,
                u => pathBlocker != null && u.Guid == pathBlocker.Guid,
                fallbackBlocker);
        }

        internal static bool ShouldEscalateDungeonFollowHold(
            ulong blockerGuid,
            float distanceToTank,
            float gatherLimit,
            bool pathClearedAtAdvanceClearance,
            ref ulong trackedBlockerGuid,
            ref long holdSinceUtcMs,
            ref long lastEvalUtcMs,
            long nowUtcMs)
        {
            WoWPoint ignoredDestination = WoWPoint.Zero;
            return ShouldEscalateDungeonFollowHold(
                blockerGuid,
                WoWPoint.Zero,
                distanceToTank,
                gatherLimit,
                pathClearedAtAdvanceClearance,
                ref trackedBlockerGuid,
                ref ignoredDestination,
                ref holdSinceUtcMs,
                ref lastEvalUtcMs,
                nowUtcMs);
        }

        internal static bool ShouldEscalateDungeonFollowHold(
            ulong blockerGuid,
            WoWPoint destination,
            float distanceToTank,
            float gatherLimit,
            bool pathClearedAtAdvanceClearance,
            ref ulong trackedBlockerGuid,
            ref WoWPoint trackedDestination,
            ref long holdSinceUtcMs,
            ref long lastEvalUtcMs,
            long nowUtcMs)
        {
            if (distanceToTank <= gatherLimit || !pathClearedAtAdvanceClearance)
            {
                trackedBlockerGuid = 0UL;
                trackedDestination = WoWPoint.Zero;
                holdSinceUtcMs = 0L;
                lastEvalUtcMs = 0L;
                return false;
            }

            bool sameObjective = destination == WoWPoint.Zero ||
                trackedDestination == WoWPoint.Zero ||
                destination.Distance(trackedDestination) <= DungeonFollowHoldObjectiveDriftYards;
            bool sameBlocker = blockerGuid == trackedBlockerGuid &&
                sameObjective &&
                lastEvalUtcMs > 0L &&
                nowUtcMs >= lastEvalUtcMs &&
                nowUtcMs - lastEvalUtcMs <= DungeonFollowHoldInactivityResetMs;
            lastEvalUtcMs = nowUtcMs;
            if (!sameBlocker || holdSinceUtcMs == 0L)
            {
                trackedBlockerGuid = blockerGuid;
                trackedDestination = destination;
                holdSinceUtcMs = nowUtcMs;
                return false;
            }

            if (destination != WoWPoint.Zero)
                trackedDestination = destination;
            return nowUtcMs - holdSinceUtcMs >= DungeonFollowHoldEscalationMs;
        }

        private static bool IsSafeDungeonFollowPoint(
            WoWPoint candidate,
            WoWPoint origin,
            IReadOnlyList<(WoWPoint Location, int Level)> idleHostiles,
            int playerLevel) =>
            IsDungeonFollowPointSafeForHostiles(
                candidate,
                origin,
                idleHostiles,
                playerLevel,
                global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(candidate));

        private static bool IsBreadcrumbOwnerEffectiveTank(SquadLeaderState? leader) =>
            leader != null &&
            leader.LeaderGuid != 0UL &&
            (leader.EffectiveTankGuid == 0UL || leader.EffectiveTankGuid == leader.LeaderGuid);

        private static bool HasSafeDungeonFollowPathToDestination(
            WoWPoint origin,
            WoWPoint destination,
            IReadOnlyList<(WoWPoint Location, int Level)> idleHostiles,
            int playerLevel,
            IReadOnlyList<SquadBreadcrumb>? breadcrumbs,
            uint mapId,
            long nowUtcMs,
            bool allowCorridorTrust,
            out IReadOnlyList<WoWPoint> checkedPath)
        {
            if (idleHostiles.Count == 0)
            {
                checkedPath = Array.Empty<WoWPoint>();
                return true;
            }

            if (!TryComputeFollowCheckPath(origin, destination, out checkedPath) ||
                !IsDungeonFollowPathSafeWithClearedCorridor(
                    origin, checkedPath, idleHostiles, playerLevel, breadcrumbs, mapId, nowUtcMs, allowCorridorTrust))
            {
                return false;
            }

            if (Navigator.HasActivePath && Navigator.Destination.Distance(destination) < 1f)
            {
                WoWPoint[] remaining = Navigator.GetRemainingNavPath();
                if (remaining.Length > 0 &&
                    !IsDungeonFollowPathSafeWithClearedCorridor(
                        origin, remaining, idleHostiles, playerLevel, breadcrumbs, mapId, nowUtcMs, allowCorridorTrust))
                    Navigator.Clear();
            }

            return true;
        }

        private static bool HasSafeFollowPathToDestination(
            WoWPoint origin,
            WoWPoint destination,
            IReadOnlyList<WoWPoint> idleHostiles,
            float clearance,
            out IReadOnlyList<WoWPoint> checkedPath)
        {
            if (idleHostiles.Count == 0)
            {
                checkedPath = Array.Empty<WoWPoint>();
                return true;
            }

            if (!TryComputeFollowCheckPath(origin, destination, out checkedPath) ||
                !SquadTankBridge.IsTankChasePathSafe(origin, checkedPath, idleHostiles, clearance))
            {
                return false;
            }

            if (Navigator.HasActivePath && Navigator.Destination.Distance(destination) < 1f)
            {
                WoWPoint[] remaining = Navigator.GetRemainingNavPath();
                if (remaining.Length > 0 && !SquadTankBridge.IsTankChasePathSafe(origin, remaining, idleHostiles, clearance))
                    Navigator.Clear();
            }

            return true;
        }

        private static bool IsDungeonPathSafeFromIdleHostiles(
            WoWPoint origin,
            WoWPoint destination,
            float clearance,
            ulong excludedGuid = 0UL)
        {
            var idleHostiles = SquadTankBridge.GetIdleHostileUnits(excludedGuid).Select(u => u.Location).ToArray();
            return HasSafeFollowPathToDestination(origin, destination, idleHostiles, clearance, out _);
        }

        internal static bool ShouldBlockRangedRoutineMove(
            WoWPoint currentLocation,
            WoWPoint destination,
            WoWPoint? targetLocation,
            bool targetInLineOfSight,
            float currentTargetDistance,
            IReadOnlyList<WoWPoint> idleHostiles,
            bool destinationInAvoidance) =>
            ShouldBlockRangedRoutineMove(
                currentLocation,
                destination,
                targetLocation,
                targetInLineOfSight,
                currentTargetDistance,
                idleHostiles,
                destinationInAvoidance,
                routeWaypoints: null);

        internal static bool ShouldBlockRangedRoutineMove(
            WoWPoint currentLocation,
            WoWPoint destination,
            WoWPoint? targetLocation,
            bool targetInLineOfSight,
            float currentTargetDistance,
            IReadOnlyList<WoWPoint> idleHostiles,
            bool destinationInAvoidance,
            IReadOnlyList<WoWPoint>? routeWaypoints)
        {
            if (destinationInAvoidance)
                return true;

            if (!SquadTankBridge.IsPointSafeFromIdleHostiles(destination, idleHostiles, 22f, currentLocation))
                return true;

            if (routeWaypoints != null && routeWaypoints.Count > 0 &&
                !SquadTankBridge.IsTankChasePathSafe(currentLocation, routeWaypoints, idleHostiles, 20f))
                return true;

            if (targetLocation.HasValue && targetInLineOfSight && currentTargetDistance <= 29.5f &&
                destination.Distance(targetLocation.Value) < currentLocation.Distance(targetLocation.Value) - 0.5f)
                return true;

            return false;
        }

        private static RunStatus TickTankGuardedRoutine(
            ref Composite? active,
            Composite behavior,
            bool guardTank,
            bool guardFollower = false,
            SquadRole role = SquadRole.DpsMelee,
            bool suppressRoutineMovement = false)
        {
            if (!guardTank && !guardFollower && !suppressRoutineMovement)
                return TickRoutine(ref active, behavior);

            var previous = Navigator.ScopedMoveGuard;
            bool previousSuppressMoveStop = Navigator.SuppressMoveStop;
            Navigator.SuppressMoveStop = previousSuppressMoveStop || suppressRoutineMovement;
            Navigator.ScopedMoveGuard = destination =>
            {
                if (suppressRoutineMovement)
                    return false;
                if (previous != null && !previous(destination))
                    return false;
                if (guardTank)
                {
                    if (SquadTankBridge.IsSafeTankCombatMove(destination))
                        return true;
                }
                else if (guardFollower)
                {
                    var me = StyxWoW.Me;
                    if (me == null)
                        return true;
                    var idleHostiles = SquadTankBridge.GetIdleHostileUnits(me.CurrentTargetGuid).Select(u => u.Location).ToArray();
                    bool destInAvoid = global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(destination);
                    IReadOnlyList<WoWPoint> routeWaypoints = Array.Empty<WoWPoint>();
                    bool routeCheckValid = idleHostiles.Length == 0 || TryComputeFollowCheckPath(me.Location, destination, out routeWaypoints);
                    if (routeCheckValid && idleHostiles.Length > 0 && Navigator.HasActivePath && Navigator.Destination.Distance(destination) < 1f)
                    {
                        WoWPoint[] remaining = Navigator.GetRemainingNavPath();
                        if (remaining.Length > 0 && !SquadTankBridge.IsTankChasePathSafe(me.Location, remaining, idleHostiles, 20f))
                            routeCheckValid = false;
                    }
                    if (routeCheckValid)
                    {
                        if (role is SquadRole.DpsRanged or SquadRole.Healer)
                        {
                            var target = me.CurrentTarget;
                            WoWPoint? targetPos = target != null && target.IsValid && !target.Dead ? target.Location : null;
                            bool inLos = target != null && target.IsValid && target.InLineOfSpellSight;
                            float targetDist = target != null && target.IsValid ? (float)target.Distance : float.MaxValue;
                            if (!ShouldBlockRangedRoutineMove(
                                    me.Location, destination, targetPos, inLos, targetDist, idleHostiles, destInAvoid, routeWaypoints))
                                return true;
                        }
                        else if (!destInAvoid &&
                                 SquadTankBridge.IsPointSafeFromIdleHostiles(destination, idleHostiles, 20f, me.Location) &&
                                 (idleHostiles.Length == 0 || SquadTankBridge.IsTankChasePathSafe(me.Location, routeWaypoints, idleHostiles, 20f)))
                        {
                            return true;
                        }
                    }
                }
                if (Navigator.HasActivePath)
                    Navigator.Clear();
                if (StyxWoW.Me?.IsMoving == true)
                    WoWMovement.MoveStop();
                return false;
            };
            ulong oldTarget = 0UL;
            try
            {
                oldTarget = StyxWoW.Me?.CurrentTargetGuid ?? 0UL;
                return TickRoutine(ref active, behavior);
            }
            finally
            {
                Navigator.ScopedMoveGuard = previous;
                Navigator.SuppressMoveStop = previousSuppressMoveStop;
                DiagnosticLog.TryWrite(() =>
                {
                    ulong newTarget = StyxWoW.Me?.CurrentTargetGuid ?? 0UL;
                    if (oldTarget != newTarget)
                        Logging.WriteDiagnostic("[Dungeon Tank Decision] routine-target old={0} new={1} coordinatorFocus={2}",
                            oldTarget, newTarget, SquadContext.GetLeaderStateSnapshot()?.FocusTargetGuid ?? 0UL);
                });
            }
        }

        internal static (bool IsDead, bool IsGhost) GetMemberLifeState(
            bool dead, bool ghost, bool spiritOfRedemption, bool inWorldTransition) =>
            ((spiritOfRedemption || (dead && !ghost)) && !inWorldTransition,
             ghost && !spiritOfRedemption && !inWorldTransition);

        internal static bool IsSpiritOfRedemption(WoWClass playerClass, ShapeshiftForm form, bool hasSpiritAura) =>
            playerClass == WoWClass.Priest && (form == ShapeshiftForm.SpiritOfRedemption || hasSpiritAura);

        internal static bool IsSpiritOfRedemption(WoWUnit? unit)
        {
            if (unit == null || unit.Class != WoWClass.Priest)
                return false;
            var form = unit.Shapeshift;
            return IsSpiritOfRedemption(unit.Class, form,
                form != ShapeshiftForm.SpiritOfRedemption && unit.HasAura(27827));
        }

        internal static bool ShouldBlockRestForCompletionLoot(
            bool awaitingCompletionLoot,
            bool hasEligibleLoot,
            bool hasPendingLootRetry) =>
            awaitingCompletionLoot && (hasEligibleLoot || hasPendingLootRetry);

        private static bool HasPendingCompletionLootRetry(long nowMs)
        {
            if (_pendingLootGuid != 0UL)
            {
                if (LootTargeting.Instance.AlreadyLooted.ContainsKey(_pendingLootGuid))
                {
                    ClearPendingLootState();
                }
                else if (_lastLootInteractSentUtcMs == 0L || nowMs - _lastLootInteractSentUtcMs <= 5000L)
                {
                    return true;
                }
            }

            return LootRetry.Any(p => p.Value > nowMs &&
                                      !LootTargeting.Instance.AlreadyLooted.ContainsKey(p.Key) &&
                                      !Blacklist.Contains(p.Key));
        }

        private bool IsRestingPhaseActive()
        {
            var me = StyxWoW.Me;
            if (me == null || me.Combat || me.Dead || me.IsGhost || me.IsSwimming || IsSpiritOfRedemption(me) ||
                SquadContext.IsPullCommitActive(
                    _pullCommittedGuid, _pullCommittedUntilMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                return false;

            var leader = SquadContext.GetLeaderStateSnapshot();
            if (ShouldBlockRestForCompletionLoot(
                    leader?.AwaitingCompletionLoot == true,
                    FindEligibleLoot() != null,
                    HasPendingCompletionLootRetry(Environment.TickCount64)))
                return false;

            bool partyMemberInCombat = HasLivingAllyInCombat(leader, me.Guid);
            HostilesNearbyForRest(out bool hostileAggroNearby, out bool hostileInMeleeRange,
                out WoWUnit? nearestThreat, out float nearestDistance);
            if (ShouldDeferRest(hostileAggroNearby, hostileInMeleeRange, partyMemberInCombat))
            {
                if (SquadContext.IsDungeonModeActive &&
                    (leader?.Phase == SquadPhase.Resting || SquadContext.GetLocalMemberStateSnapshot()?.NeedsRest == true) &&
                    RestGateDiagnostic.TryAcquire(Environment.TickCount64))
                {
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                        "[Dungeon Rest Gate] owner={0} phase={1} localNeedsRest={2} health={3:F1} mana={4:F1} combat={5} partyCombat={6} hostileAggro={7} hostileMelee={8} position={9} threat={10}:{11} threatDistance={12:F1} threatPosition={13}",
                        me.Name, leader?.Phase.ToString() ?? "none", SquadContext.GetLocalMemberStateSnapshot()?.NeedsRest == true,
                        me.HealthPercent, me.ManaPercent, me.Combat, partyMemberInCombat,
                        hostileAggroNearby, hostileInMeleeRange, me.Location, nearestThreat?.Name ?? "none",
                        nearestThreat?.Guid ?? 0UL, nearestThreat == null ? -1f : nearestDistance, nearestThreat?.Location));
                }
                return false;
            }

            if (leader != null && leader.Phase == SquadPhase.Resting)
                return true;

            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            float currentPowerPct = me.Class == WoWClass.Druid && me.MaxMana > 0 ? (float)me.ManaPercent : (float)me.PowerPercent;
            return SquadContext.GetLocalMemberStateSnapshot()?.NeedsRest == true ||
                GetBossRecoveryManaTarget(settings, leader, me) > currentPowerPct;
        }

        private static int GetBossRecoveryManaTarget(SquadSettings settings, SquadLeaderState? leader, LocalPlayer me) =>
            (settings.Role == SquadRole.Healer || settings.Role == SquadRole.HybridOffHeal) &&
            (me.PowerType == WoWPowerType.Mana || me.Class == WoWClass.Druid) && IsBossPullBlocked(settings, leader, me)
                ? SquadDungeonService.GetBossReadinessManaPercent(settings)
                : 0;

        internal static bool ShouldDrinkDuringRest(bool usesMana, float currentManaPct, int manaTarget, bool hasDrinkAura) =>
            usesMana && currentManaPct < manaTarget && !hasDrinkAura;

        internal static bool ShouldCancelDruidFormToDrink(
            bool isDruid,
            ShapeshiftForm form,
            float currentManaPct,
            int manaTarget,
            bool dungeonRest)
        {
            if (!isDruid || form == ShapeshiftForm.Normal)
                return false;
            if (dungeonRest && form == ShapeshiftForm.Moonkin)
                return currentManaPct < manaTarget - 10;
            return true;
        }

        private static RunStatus RunRestBehavior()
        {
            SquadPartySyncService.LogAction("Resting");
            var me = StyxWoW.Me!;
            if (me.IsSwimming)
            {
                SquadPartySyncService.LogAction("Resting deferred while swimming");
                return RunStatus.Failure;
            }

            bool dungeonRest = SquadContext.IsDungeonModeActive;
            if (me.IsMoving || (dungeonRest && Navigator.HasActivePath))
            {
                if (dungeonRest)
                    Navigator.Clear();
                WoWMovement.MoveStop();
                if (dungeonRest)
                    return RunStatus.Success;
            }

            if (me.Mounted)
            {
                Mount.Dismount("Resting");
                if (dungeonRest)
                    return RunStatus.Success;
            }

            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            if (SquadProvisioningService.TryConjureForSelf(settings))
                return RunStatus.Success;
            if (me.HealthPercent < settings.ResumeRestHealthPct && !me.HasAura("Food") && !me.HasAura("Refreshment"))
                Rest.FeedImmediate();

            bool isDruid = me.Class == WoWClass.Druid;
            bool usesMana = me.PowerType == WoWPowerType.Mana || isDruid;
            float currentManaPct = isDruid && me.MaxMana > 0 ? (float)me.ManaPercent : (float)me.PowerPercent;
            int manaTarget = Math.Max(settings.ResumeRestManaPct,
                GetBossRecoveryManaTarget(settings, SquadContext.GetLeaderStateSnapshot(), me));
            bool hasDrinkAura = me.HasAura("Drink") || me.HasAura("Refreshment");
            bool shouldDrink = ShouldDrinkDuringRest(usesMana, currentManaPct, manaTarget, hasDrinkAura);
            if (dungeonRest && RestDiagnostic.TryAcquire(Environment.TickCount64))
            {
                DiagnosticLog.TryWrite(() =>
                {
                    var drink = Consumable.GetBestDrink(false);
                    Logging.WriteDiagnostic("[Dungeon Rest Decision] owner={0} mana={1:F1} target={2} powerType={3} form={4} drinkAura={5} candidate={6} shouldDrink={7} noDrink={8}",
                        me.Name, currentManaPct, manaTarget, me.PowerType, me.Shapeshift, hasDrinkAura,
                        drink?.Name ?? "none", shouldDrink, Rest.NoDrink);
                });
            }
            if (shouldDrink)
            {
                if (isDruid && me.Shapeshift != ShapeshiftForm.Normal)
                {
                    if (!ShouldCancelDruidFormToDrink(isDruid, me.Shapeshift, currentManaPct, manaTarget, dungeonRest))
                        return RunStatus.Success;
                    Mount.ClearShapeshift();
                    if (dungeonRest)
                        return RunStatus.Success;
                }

                if (me.PowerType == WoWPowerType.Mana || me.Shapeshift == ShapeshiftForm.Normal)
                    Rest.DrinkImmediate();
            }

            var restBehavior = RoutineManager.Current?.RestBehavior;
            if (restBehavior != null && (me.HealthPercent < settings.ResumeRestHealthPct || (usesMana && currentManaPct < manaTarget)))
            {
                _restTicked = true;
                TickRoutine(ref _activeRestRoutine, restBehavior);
            }

            return RunStatus.Success;
        }

        private bool IsProvisioningTickNeeded()
        {
            var me = StyxWoW.Me;
            if (me == null || me.Combat || me.Dead || me.IsGhost)
                return false;

            if (_provisioning.IsTradeBusy || _provisioning.IsRitualOrTableBusy(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                return true;

            var leader = SquadContext.GetLeaderStateSnapshot();
            return leader != null && leader.Phase == SquadPhase.Provisioning;
        }

        private static bool IsLootNeeded()
        {
            var me = StyxWoW.Me;
            if (me == null || me.Combat || me.Dead || me.IsGhost || me.FreeNormalBagSlots == 0)
                return false;

            if (SquadContext.ActivePullCommitGuid != 0)
                return false;

            if (LootFrame.Instance.IsVisible)
                return true;

            var leader = SquadContext.GetLeaderStateSnapshot();
            if (leader != null)
            {
                if (!leader.HasValidMap || !IsSameMapForNavigation(me.MapId, leader.MapId))
                    return false;
                if (leader.InCombat || leader.FocusTargetGuid != 0)
                    return false;
                if (leader.Phase != SquadPhase.Looting &&
                    leader.Phase != SquadPhase.Grinding &&
                    leader.Phase != SquadPhase.DungeonClearing)
                    return false;
            }

            if (HasNearbySquadThreat())
                return false;

            if (FindEligibleLoot() != null)
                return true;

            if (SquadContext.IsDungeonModeActive)
            {
                long nowMs = Environment.TickCount64;
                if (DeadBossLootDiagnostic.TryAcquire(nowMs))
                    LogDeadBossLootDiagnostic(me, nowMs);
            }
            return false;
        }

        private static bool HasNearbySquadThreat()
        {
            var me = StyxWoW.Me;
            if (me == null)
                return false;

            var memberGuids = SquadContext.GetKnownMemberGuids();
            return ObjectManager.CachedUnits.Any(u =>
                u != null && u.IsValid && !u.Dead && u.Combat && u.Attackable && !u.IsFriendly && !u.IsPlayer &&
                !SquadTankBridge.IsExcludedNexusFrayerUnit(u) &&
                u.Location.Distance(me.Location) <= 45f &&
                (u.IsTargetingMeOrPet || u.IsTargetingMyPartyMember ||
                 (u.CurrentTargetGuid != 0 && memberGuids.Contains(u.CurrentTargetGuid))));
        }

        private static readonly Dictionary<ulong, long> LootRetry = new();
        private static ulong _pendingLootGuid;
        private static bool _pendingLootIsGameObject;
        private static int _pendingLootInteractCount;
        private static long _lastLootInteractSentUtcMs;

        internal static bool ResetTransientLootOnGenerationChange(
            ref int observedGeneration, int currentGeneration, Dictionary<ulong, long> retry, System.Action clearPending)
        {
            if (observedGeneration == currentGeneration)
                return false;
            observedGeneration = currentGeneration;
            retry.Clear();
            clearPending();
            return true;
        }

        private static void ClearPendingLootState()
        {
            _pendingLootGuid = 0UL;
            _pendingLootIsGameObject = false;
            _pendingLootInteractCount = 0;
            _lastLootInteractSentUtcMs = 0L;
        }

        internal static bool IsDesignatedDungeonChestLooter(
            SquadBotMode botMode,
            bool isInsideDungeonMap,
            SquadRole role,
            ulong localGuid,
            ulong effectiveTankGuid)
        {
            if (botMode != SquadBotMode.Dungeon || !isInsideDungeonMap)
                return true;
            if (effectiveTankGuid != 0UL)
                return localGuid == effectiveTankGuid;
            return role == SquadRole.TankLeader;
        }

        private static bool IsLocalDesignatedDungeonChestLooter()
        {
            var me = StyxWoW.Me;
            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            var leader = SquadContext.GetLeaderStateSnapshot();
            return IsDesignatedDungeonChestLooter(
                SquadContext.ResolveBotMode(leader, settings),
                me != null && SquadDungeonService.IsInDungeonMap(me),
                settings.Role,
                me?.Guid ?? 0UL,
                leader?.EffectiveTankGuid ?? 0UL);
        }

        private static readonly DiagnosticThrottle LootMechanismDiagnostic = new(30000L);

        internal static bool IsDungeonMechanismExcludedFromLoot(uint mapId, uint objectEntry) =>
            mapId == 542U && objectEntry == 181982U;

        internal static bool IsScriptMechanismExcludedFromLoot(bool inDungeon, bool hasObjectHandler, bool isChest, bool isAvoidance) =>
            inDungeon && (isAvoidance || (hasObjectHandler && !isChest));

        private static bool IsScriptObjectExcludedFromLoot(WoWGameObject go, HashSet<uint>? scriptEntries) =>
            IsScriptMechanismExcludedFromLoot(true, scriptEntries?.Contains(go.Entry) == true, go.IsChest,
                global::Bots.DungeonBuddy.DungeonManager.IsObjectAvoidanceEntry(go.Entry));

        private static void SquadIncludeLootsFilter(List<WoWObject> incomingObjects, HashSet<WoWObject> outgoingObjects)
        {
            LevelBot.LevelbotIncludeLootsFilter(incomingObjects, outgoingObjects);

            if (!SquadContext.IsDungeonModeActive)
                return;

            var me = StyxWoW.Me;
            if (me == null || !SquadDungeonService.IsInDungeonMap(me))
                return;

            HashSet<uint> scriptEntries = GetDungeonScriptObjectEntries();
            var excludedMechanism = incomingObjects.FirstOrDefault(o =>
                o is WoWGameObject go && (IsDungeonMechanismExcludedFromLoot(me.MapId, go.Entry) ||
                    IsScriptObjectExcludedFromLoot(go, scriptEntries)));
            if (excludedMechanism != null && LootMechanismDiagnostic.TryAcquire(Environment.TickCount64))
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] loot mechanism excluded: map={0} entry={1} guid={2}",
                    me.MapId, excludedMechanism.Entry, excludedMechanism.Guid));
            outgoingObjects.RemoveWhere(o => o is WoWGameObject go &&
                (IsDungeonMechanismExcludedFromLoot(me.MapId, go.Entry) ||
                 IsScriptObjectExcludedFromLoot(go, scriptEntries)));
            bool chestLooter = IsLocalDesignatedDungeonChestLooter();
            if (!chestLooter)
            {
                outgoingObjects.RemoveWhere(o => o is WoWGameObject go &&
                    (go.IsChest || (scriptEntries.Count > 0 && scriptEntries.Contains(go.Entry))));
                return;
            }

            outgoingObjects.RemoveWhere(o => o is WoWGameObject go && go.IsChest && go.Locked);

            foreach (WoWObject obj in incomingObjects)
            {
                if (obj is not WoWGameObject gameObj || !gameObj.IsValid || IsDungeonMechanismExcludedFromLoot(me.MapId, gameObj.Entry))
                    continue;
                bool scriptObject = scriptEntries.Count > 0 && scriptEntries.Contains(gameObj.Entry) &&
                    global::Bots.DungeonBuddy.DungeonManager.IsObjectHandlerSuppressed?.Invoke(gameObj) != true;
                if (IsScriptObjectExcludedFromLoot(gameObj, scriptEntries))
                    continue;
                if (!gameObj.IsChest && !scriptObject)
                    continue;
                if (gameObj.Locked && !scriptObject)
                    continue;
                if (gameObj.Distance > (scriptObject ? CompletionChestRadius : LootTargeting.LootRadius))
                    continue;
                if (!gameObj.CanLoot && !scriptObject)
                    continue;
                if (Blacklist.Contains(gameObj.Guid) || LootTargeting.Instance.AlreadyLooted.ContainsKey(gameObj.Guid))
                    continue;
                if (ProfileManager.CurrentProfile?.Blackspots?.Any(bs => bs.Location.Distance(gameObj.Location) <= bs.Radius) == true)
                    continue;

                outgoingObjects.Add(gameObj);
            }
        }

        private void LogCompletionLootScan(long now)
        {
            if (now - _lastCompletionLootScanUtcMs < CompletionLootScanIntervalMs)
                return;
            _lastCompletionLootScanUtcMs = now;

            var me = StyxWoW.Me;
            if (me == null)
                return;

            var leader = SquadContext.GetLeaderStateSnapshot();
            var reference = leader != null && leader.HasValidMap
                ? new WoWPoint(leader.X, leader.Y, leader.Z)
                : me.Location;
            HashSet<uint> scriptEntries = GetDungeonScriptObjectEntries();
            var found = new List<string>();
            foreach (var go in ObjectManager.CachedObjects)
            {
                if (go == null || !go.IsValid || go.Distance > CompletionChestRadius)
                    continue;
                bool scriptObject = scriptEntries.Count > 0 && scriptEntries.Contains(go.Entry);
                if (!go.IsChest && !scriptObject)
                    continue;
                found.Add($"{go.Entry}:{go.Name} d={reference.Distance(go.Location):F0} my={go.Location.Distance(me.Location):F0} " +
                          $"sub={go.SubType} chest={go.IsChest} canLoot={go.CanLoot} locked={go.Locked} inUse={go.InUse} " +
                          $"state={go.State} script={scriptObject} looted={LootTargeting.Instance.AlreadyLooted.ContainsKey(go.Guid)}");
            }

            Logging.WriteDebug("[PartyGrind Dungeon] Completion loot scan: {0}",
                found.Count == 0
                    ? "no chest or script object within " + CompletionChestRadius.ToString("F0") + " yd"
                    : string.Join(" | ", found));
        }

        private static float MaxLootDistanceFromLeader(WoWObject o, bool scriptObject)
        {
            if (scriptObject)
                return CompletionChestRadius;
            if (o is WoWGameObject go && go.IsChest)
                return (float)LootTargeting.LootRadius;
            return 25f;
        }

        private static HashSet<uint> GetDungeonScriptObjectEntries()
        {
            var entries = global::Bots.DungeonBuddy.DungeonManager.GetObjectHandlerEntries();
            return entries.Count == 0 ? new HashSet<uint>() : new HashSet<uint>(entries);
        }

        private static WoWObject? FindEligibleLoot()
        {
            var leader = SquadContext.GetLeaderStateSnapshot();
            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            bool insideDungeon = SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(StyxWoW.Me);
            bool bossesOnly = insideDungeon &&
                              (leader?.DungeonLootMode ?? settings.DungeonLootMode) == SquadDungeonLootMode.BossesOnly;
            bool canLootDungeonChests = !insideDungeon || IsLocalDesignatedDungeonChestLooter();
            long now = Environment.TickCount64;
            foreach (var guid in LootRetry.Where(p => p.Value <= now).Select(p => p.Key).ToList())
                LootRetry.Remove(guid);
            var me = StyxWoW.Me;
            HashSet<uint> scriptEntries = insideDungeon ? GetDungeonScriptObjectEntries() : new HashSet<uint>();
            return LootTargeting.Instance.LootingList.FirstOrDefault(o =>
                o != null && !LootRetry.ContainsKey(o.Guid) &&
                IsEligibleLootObject(o, bossesOnly, canLootDungeonChests, leader, me, scriptEntries, allowLockedChest: !insideDungeon));
        }

        private static void LogDeadBossLootDiagnostic(LocalPlayer me, long nowMs)
        {
            try
            {
                var bosses = global::Bots.DungeonBuddy.BossManager.BossEncounters;
                if (bosses == null || bosses.Count == 0)
                    return;
                var deadBossEntries = new HashSet<uint>(bosses.Where(b => !b.IsAlive).Select(b => b.EntryId));
                if (deadBossEntries.Count == 0)
                    return;
                bool chestLooter = IsLocalDesignatedDungeonChestLooter();
                foreach (var unit in ObjectManager.CachedUnits)
                {
                    if (unit == null || !unit.IsValid || !unit.Dead || !deadBossEntries.Contains(unit.Entry))
                        continue;
                    float dist = unit.Location.Distance(me.Location);
                    if (dist > 50f)
                        continue;
                    bool canLoot = false;
                    try { canLoot = unit.CanLoot; } catch { }
                    bool alreadyLooted = LootTargeting.Instance.AlreadyLooted.ContainsKey(unit.Guid);
                    bool blacklisted = Blacklist.Contains(unit.Guid);
                    long retryUntil = LootRetry.TryGetValue(unit.Guid, out long r) ? Math.Max(0L, r - nowMs) : 0L;
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                        "[Dungeon Diagnostic] dead boss loot skipped: entry={0} name='{1}' guid={2} dist={3:F1} canLoot={4} alreadyLooted={5} blacklisted={6} retryInMs={7} chestLooter={8}",
                        unit.Entry, unit.Name, unit.Guid, dist, canLoot, alreadyLooted, blacklisted, retryUntil, chestLooter));
                }
            }
            catch (Exception ex)
            {
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] dead boss loot snapshot unavailable: {0}", ex.GetType().Name));
            }
        }

        private static bool IsEligibleLootObject(
            WoWObject? o,
            bool bossesOnly,
            bool canLootDungeonChests,
            SquadLeaderState? leader,
            LocalPlayer? me,
            HashSet<uint>? scriptObjectEntries = null,
            bool allowLockedChest = false)
        {
            if (o == null || !o.IsValid || LootTargeting.Instance.AlreadyLooted.ContainsKey(o.Guid))
                return false;
            if (o is WoWGameObject && me != null && IsDungeonMechanismExcludedFromLoot(me.MapId, o.Entry))
                return false;
            bool scriptObject = scriptObjectEntries != null && scriptObjectEntries.Count > 0 &&
                                scriptObjectEntries.Contains(o.Entry);
            if (o is WoWGameObject mechanism && SquadContext.IsDungeonModeActive && me != null &&
                SquadDungeonService.IsInDungeonMap(me) && IsScriptObjectExcludedFromLoot(mechanism, scriptObjectEntries))
                return false;
            bool allowLocked = allowLockedChest || scriptObject;
            float maxLeaderDistance = MaxLootDistanceFromLeader(o, scriptObject);
            if (leader != null && (me == null || !leader.HasValidMap || !IsSameMapForNavigation(me.MapId, leader.MapId) ||
                                   o.Location.Distance(new WoWPoint(leader.X, leader.Y, leader.Z)) > maxLeaderDistance))
                return false;
            if (o is WoWGameObject go)
            {
                bool chestish = go.IsChest || scriptObject;
                if (chestish && !canLootDungeonChests)
                    return false;
                if (go.IsChest && go.Locked && !allowLocked)
                    return false;
                if (bossesOnly)
                    return chestish;
                return true;
            }
            if (!bossesOnly)
                return true;
            if (o is WoWUnit unit)
            {
                return global::Bots.DungeonBuddy.BossManager.Bosses.Any(b => b.EntryId == unit.Entry) ||
                       global::Bots.DungeonBuddy.Profiles.ProfileManager.CurrentProfile?.BossEncounters.Any(b => b.Entry == unit.Entry) == true;
            }
            return false;
        }

        private static bool HasPendingLocalDungeonLoot(LocalPlayer me)
        {
            var leader = SquadContext.GetLeaderStateSnapshot();
            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            if (!SquadContext.IsDungeonModeActive || !SquadDungeonService.IsInDungeonMap(me))
                return false;
            bool bossesOnly = (leader?.DungeonLootMode ?? settings.DungeonLootMode) == SquadDungeonLootMode.BossesOnly;
            bool canLootDungeonChests = IsLocalDesignatedDungeonChestLooter();
            HashSet<uint> scriptEntries = GetDungeonScriptObjectEntries();
            foreach (var unit in ObjectManager.CachedUnits)
            {
                if (unit == null || !unit.IsValid || !unit.Dead || !unit.CanLoot)
                    continue;
                if (unit.Location.Distance(me.Location) > LootTargeting.LootRadius)
                    continue;
                if (Blacklist.Contains(unit.Guid))
                    continue;
                if (IsEligibleLootObject(unit, bossesOnly, canLootDungeonChests, leader, me, scriptEntries))
                    return true;
            }
            foreach (var go in ObjectManager.CachedObjects)
            {
                if (go == null || !go.IsValid)
                    continue;
                bool scriptObject = scriptEntries.Count > 0 && scriptEntries.Contains(go.Entry);
                if (!go.IsChest && !scriptObject)
                    continue;
                if (go.Location.Distance(me.Location) > (scriptObject ? CompletionChestRadius : LootTargeting.LootRadius))
                    continue;
                if (Blacklist.Contains(go.Guid))
                    continue;
                bool genericCanLoot = !go.Locked && go.CanLoot;
                bool scriptCanHandle = !genericCanLoot && scriptObject &&
                    global::Bots.DungeonBuddy.DungeonManager.IsObjectHandlerSuppressed?.Invoke(go) != true;
                if (!genericCanLoot && !scriptCanHandle)
                    continue;
                if (IsEligibleLootObject(go, bossesOnly, canLootDungeonChests, leader, me, scriptEntries, allowLockedChest: scriptCanHandle))
                    return true;
            }
            return false;
        }

        private static bool IsOpenLootSourceEligibleForAutoBind(ulong openGuid, LocalPlayer? me)
        {
            long nowMs = Environment.TickCount64;
            if (openGuid == 0UL ||
                openGuid != _pendingLootGuid ||
                _pendingLootInteractCount <= 0 ||
                _lastLootInteractSentUtcMs <= 0L ||
                nowMs - _lastLootInteractSentUtcMs > 5000L ||
                Blacklist.Contains(openGuid))
            {
                return false;
            }
            if (LootRetry.TryGetValue(openGuid, out long retryUntil))
            {
                if (retryUntil > nowMs)
                    return false;
                LootRetry.Remove(openGuid);
            }

            WoWObject? source = ObjectManager.GetObjectByGuid<WoWObject>(openGuid);
            if (source == null || !source.IsValid)
                return false;

            var leader = SquadContext.GetLeaderStateSnapshot();
            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            bool insideDungeon = SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(me);
            bool bossesOnly = insideDungeon &&
                              (leader?.DungeonLootMode ?? settings.DungeonLootMode) == SquadDungeonLootMode.BossesOnly;
            bool canLootDungeonChests = !insideDungeon || IsLocalDesignatedDungeonChestLooter();
            HashSet<uint> scriptEntries = insideDungeon ? GetDungeonScriptObjectEntries() : new HashSet<uint>();
            return IsEligibleLootObject(
                source,
                bossesOnly,
                canLootDungeonChests,
                leader,
                me,
                scriptEntries,
                allowLockedChest: !insideDungeon || scriptEntries.Contains(source.Entry));
        }

        private static RunStatus RunLootBehavior()
        {
            var me = StyxWoW.Me!;
            if (LootFrame.Instance.IsVisible)
            {
                ulong openGuid = LootFrame.Instance.LootingObjectGuid;
                if (_pendingLootGuid != 0UL && openGuid != _pendingLootGuid)
                    ClearPendingLootState();

                bool confirmBindOnPickup = IsOpenLootSourceEligibleForAutoBind(openGuid, me);
                if (!confirmBindOnPickup && LootFrame.Instance.HasPendingBindConfirmPopup())
                    return RunStatus.Success;

                bool lootWindowVisibleBefore = LootFrame.Instance.IsVisible;
                SquadPartySyncService.LogAction("Looting");
                bool? remainingLoot = LootFrame.Instance.LootAllAndCheckRemaining(confirmBindOnPickup);
                bool alreadyLootedAfter = false;
                if (remainingLoot == false && openGuid != 0UL)
                {
                    LootTargeting.Instance.AlreadyLooted[openGuid] = DateTime.UtcNow;
                    alreadyLootedAfter = true;
                    if (ObjectManager.GetObjectByGuid<WoWGameObject>(openGuid) != null)
                    {
                        Blacklist.Add(openGuid, TimeSpan.FromMinutes(10));
                        LootRetry[openGuid] = Environment.TickCount64 + 30000L;
                    }
                }
                else if (remainingLoot != false && openGuid != 0UL)
                {
                    long retryDelayMs = remainingLoot == true ? 2000L : 10000L;
                    LootRetry[openGuid] = Environment.TickCount64 + retryDelayMs;
                }
                if (openGuid != 0UL)
                {
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                        "[Dungeon Diagnostic] loot attempt: guid={0} visibleBefore={1} confirmBoP={2} remaining={3} alreadyLooted={4}",
                        openGuid, lootWindowVisibleBefore, confirmBindOnPickup,
                        remainingLoot.HasValue ? remainingLoot.Value.ToString() : "null",
                        alreadyLootedAfter));
                }

                if (openGuid == _pendingLootGuid)
                    ClearPendingLootState();
                return RunStatus.Success;
            }

            long nowMs = Environment.TickCount64;
            var lootObj = FindEligibleLoot();
            if (lootObj == null || !lootObj.IsValid)
            {
                if (_lastLootInteractSentUtcMs == 0L || nowMs - _lastLootInteractSentUtcMs > 5000L)
                    ClearPendingLootState();
                return RunStatus.Failure;
            }

            if (_pendingLootGuid != 0UL &&
                _pendingLootGuid != lootObj.Guid &&
                _lastLootInteractSentUtcMs > 0L &&
                nowMs - _lastLootInteractSentUtcMs <= 5000L)
            {
                return RunStatus.Success;
            }

            var leader = SquadContext.GetLeaderStateSnapshot();
            if (leader != null)
            {
                HashSet<uint> lootScriptEntries = GetDungeonScriptObjectEntries();
                bool lootScriptObject = lootScriptEntries.Count > 0 && lootScriptEntries.Contains(lootObj.Entry);
                if (lootObj.Location.Distance(new WoWPoint(leader.X, leader.Y, leader.Z)) > MaxLootDistanceFromLeader(lootObj, lootScriptObject))
                    return RunStatus.Failure;
            }

            if (lootObj.Location.Distance(me.Location) > 4.5f)
            {
                SquadPartySyncService.LogAction("Moving to loot " + lootObj.Name);
                if (Navigator.MoveTo(lootObj.Location, "Looting " + lootObj.Name) == MoveResult.PathGenerationFailed)
                {
                    LootRetry[lootObj.Guid] = Environment.TickCount64 + 15000;
                    Navigator.Clear();
                    return FindEligibleLoot() == null ? RunStatus.Failure : RunStatus.Success;
                }
                return RunStatus.Success;
            }

            if (me.IsMoving) WoWMovement.MoveStop();
            if (_pendingLootGuid != lootObj.Guid)
            {
                _pendingLootGuid = lootObj.Guid;
                _pendingLootIsGameObject = lootObj is WoWGameObject;
                _pendingLootInteractCount = 0;
                _lastLootInteractSentUtcMs = 0L;
            }

            if (_lastLootInteractSentUtcMs > 0L && nowMs - _lastLootInteractSentUtcMs < 2100L)
                return RunStatus.Success;

            if (_pendingLootIsGameObject && _pendingLootInteractCount >= 3)
            {
                LootRetry[lootObj.Guid] = nowMs + 15000L;
                ClearPendingLootState();
                return FindEligibleLoot() == null ? RunStatus.Failure : RunStatus.Success;
            }
            _pendingLootInteractCount++;
            _lastLootInteractSentUtcMs = nowMs;
            SquadPartySyncService.LogAction("Looting " + lootObj.Name);
            lootObj.Interact();
            return RunStatus.Success;
        }

        private RunStatus RunTravelOrPullBehavior()
        {
            var me = StyxWoW.Me;
            if (me == null)
                return RunStatus.Failure;

            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            var leader = SquadContext.GetLeaderStateSnapshot();
            bool isDungeon = SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(me);

            if (isDungeon && global::Bots.DungeonBuddy.Helpers.ScriptHelpers.IsNexusSphereInteractionActive)
            {
                _diagnosticBranch = "nexus-sphere-interaction";
                return RunStatus.Success;
            }

            if (isDungeon && !global::Bots.DungeonBuddy.Helpers.ScriptHelpers.MovementEnabled)
            {
                _diagnosticBranch = "travel-movement-disabled";
                return RunStatus.Success;
            }

            ulong effectiveTankGuid = isDungeon ? leader?.EffectiveTankGuid ?? 0UL : 0UL;
            bool anotherTankDrives = effectiveTankGuid != 0 && effectiveTankGuid != me.Guid;
            bool drivesTravel = effectiveTankGuid != 0 ? !anotherTankDrives : settings.IsCoordinator;

            if (drivesTravel)
            {
                if (isDungeon && leader?.Phase == SquadPhase.WaitingResurrection && !me.Combat)
                {
                    _diagnosticBranch = "travel-waiting-res";
                    if (me.IsMoving)
                        WoWMovement.MoveStop();
                    return RunStatus.Success;
                }

                if (me.GotAlivePet)
                    WoWPetControl.Follow();

                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (_pullCommittedGuid != 0 && IsPullCommitReleased(now))
                    ClearPullCommit();

                bool bossPullBlocked = isDungeon && IsBossPullBlocked(settings, leader, me);
                if (bossPullBlocked)
                    ClearIdlePullCommit();

                if (_pullCommittedGuid != 0)
                {
                    bool followerCombat = leader?.Members?.Any(m => m.IsConnected && !m.IsDead && !m.IsGhost &&
                        SquadPrePullCrowdControl.CountsAsActiveCombat(m.IsInCombat, m.PrePullCcTargetGuid)) == true;
                    if (followerCombat)
                    {
                        ClearPullCommit();
                    }
                    else
                    {
                        var committed = ObjectManager.GetObjectByGuid<WoWUnit>(_pullCommittedGuid);
                        if (committed != null && committed.IsValid && !committed.Dead && !committed.IsFriendly &&
                            !SquadTankBridge.IsExcludedNexusFrayerUnit(committed))
                        {
                            bool resumeCommitted = true;
                            if (_pullCommittedIsBacktrack && !me.Combat && isDungeon && !anotherTankDrives &&
                                !committed.Combat && !committed.IsTargetingMyPartyMember && !committed.IsTargetingMeOrPet &&
                                !IsCommittedBacktrackPullStillReady(me, settings, leader, committed, bossPullBlocked))
                            {
                                ClearPullCommit();
                                resumeCommitted = false;
                            }

                            if (resumeCommitted)
                            {
                                if (SquadPrePullCrowdControl.ShouldHoldPull(committed.Guid, now))
                                {
                                    if (me.IsMoving)
                                        WoWMovement.MoveStop();
                                    return RunStatus.Success;
                                }

                                if (me.CurrentTargetGuid != committed.Guid)
                                    committed.Target();
                                if (!me.Combat && isDungeon && !anotherTankDrives)
                                {
                                    if (SquadTankBridge.TryExecuteSafeDungeonPull(_pullCommittedGuid))
                                        return RunStatus.Success;
                                    if (AbandonBlacklistedIdlePull(me, _pullCommittedGuid))
                                        return RunStatus.Failure;
                                }
                                return RunRoutineCombat(_pullCommittedGuid);
                            }
                        }
                        else
                        {
                            ClearPullCommit();
                        }
                    }
                }

                if (SquadContext.IsDungeonModeActive && !isDungeon)
                {
                    if (me.IsMoving)
                        WoWMovement.MoveStop();
                    return RunStatus.Success;
                }

                // 1. Hard backtrack toward lagging squadmate if > HardBacktrackDistance.
                if (_coordinator.IsHardBacktracking && leader?.Members != null)
                {
                    if (ShouldSkipHardBacktrackWhileFalling(isDungeon, me.IsFalling))
                        return RunStatus.Success;
                    _pullGatherReadySinceUtcMs = 0L;
                    var trailing = leader.Members
                        .Where(m => m.IsConnected && !m.IsDead && !m.IsGhost && m.MapId == me.MapId)
                        .OrderByDescending(m => m.DistanceToLeader)
                        .FirstOrDefault();
                    if (trailing != null)
                    {
                        var trailingPos = new WoWPoint(trailing.X, trailing.Y, trailing.Z);
                        var backPt = _coordinator.GetBacktrackTarget(me.Location, trailingPos);
                        bool usedPreservedRoute = false;
                        if (isDungeon && (!backPt.HasValue || backPt.Value.Distance(trailingPos) <= 1.0f))
                        {
                            var preservedPt = SquadCoordinatorService.ResolvePreservedRouteNextPoint(
                                leader.PreservedDungeonRoute, me.Location, trailingPos, me.MapId);
                            if (preservedPt.HasValue)
                            {
                                backPt = preservedPt;
                                usedPreservedRoute = true;
                            }
                        }
                        if (backPt.HasValue)
                        {
                            var backBlockReason = SquadTankBridge.TankMoveBlockReason.None;
                            WoWUnit? blocker = null;
                            bool backSafe = !isDungeon || SquadTankBridge.EvaluateSafeTankMove(backPt.Value, 0UL, "backtrack", out backBlockReason, out blocker);
                            if (!backSafe && backBlockReason == SquadTankBridge.TankMoveBlockReason.PathUnavailable)
                            {
                                long fallbackNowMs = Environment.TickCount64;
                                if (fallbackNowMs >= _failedBacktrackFallbackUntilMs ||
                                    backPt.Value.Distance(_failedBacktrackFallbackDest) > 2.0f)
                                {
                                    WoWPoint originalFailedBackPt = backPt.Value;
                                    WoWPoint? fallbackBackPt = SquadCoordinatorService.ResolveFallbackBacktrackTarget(
                                        leader.Breadcrumbs,
                                        me.Location,
                                        trailingPos,
                                        originalFailedBackPt,
                                        candidate => Navigator.IsNavigatorLoaded && Navigator.CanNavigateFully(me.Location, candidate));
                                    if (fallbackBackPt.HasValue)
                                    {
                                        backPt = fallbackBackPt;
                                        backSafe = SquadTankBridge.EvaluateSafeTankMove(backPt.Value, 0UL, "backtrack", out backBlockReason, out blocker);
                                        if (backSafe)
                                        {
                                            _failedBacktrackFallbackDest = WoWPoint.Zero;
                                            _failedBacktrackFallbackUntilMs = 0L;
                                        }
                                        else
                                        {
                                            _failedBacktrackFallbackDest = originalFailedBackPt;
                                            _failedBacktrackFallbackUntilMs = fallbackNowMs + 2000L;
                                        }
                                    }
                                    else
                                    {
                                        _failedBacktrackFallbackDest = originalFailedBackPt;
                                        _failedBacktrackFallbackUntilMs = fallbackNowMs + 2000L;
                                    }
                                }
                            }

                            if (!backSafe)
                            {
                                WoWPoint safePrefixPoint = WoWPoint.Zero;
                                long prefixNowMs = Environment.TickCount64;
                                if (backBlockReason == SquadTankBridge.TankMoveBlockReason.IdleHostileOnPath && Navigator.IsNavigatorLoaded)
                                {
                                    WoWPoint[] backPath = Navigator.GeneratePath(me.Location, backPt.Value);
                                    safePrefixPoint = SquadDungeonService.ResolveSafePartialAdvanceStep(
                                        me.Location,
                                        backPath,
                                        backPt.Value,
                                        candidate => candidate != WoWPoint.Zero &&
                                                     (prefixNowMs >= _failedBacktrackPrefixUntilMs || candidate.Distance(_failedBacktrackPrefixPoint) > 2.0f) &&
                                                     SquadTankBridge.IsSafeTankMove(candidate, 0UL, "backtrack"),
                                        minProgressYards: 2.0f,
                                        sampleIntervalYards: 2.0f);
                                }

                                if (backBlockReason == SquadTankBridge.TankMoveBlockReason.IdleHostileOnPath &&
                                    !anotherTankDrives &&
                                    blocker != null &&
                                    CanCommitBacktrackBlockerUnit(blocker, Environment.TickCount64) &&
                                    (safePrefixPoint == WoWPoint.Zero || me.Location.Distance(blocker.Location) <= 32f) &&
                                    SquadTankBridge.CanClearBacktrackPathBlocker(
                                        leader,
                                        settings.MaxPullGatherDistance,
                                        trailing.CharacterName,
                                        blockerFound: true,
                                        SquadTankBridge.CountPullPackSize(blocker),
                                        blockerIsBoss: SquadDungeonService.IsKnownBossUnit(blocker),
                                        bossPullBlocked: bossPullBlocked,
                                        blockerIsDeprioritizedFrayer: SquadTankBridge.IsRegeneratingNexusFrayerUnit(blocker)))
                                {
                                    _packPullHoldSinceUtcMs = 0;
                                    SetCoordinatorFocus(blocker.Guid, blocker);
                                    if (SquadPrePullCrowdControl.ShouldHoldPull(blocker.Guid, now))
                                    {
                                        _focusChangedUtcMs = now;
                                        if (me.IsMoving)
                                            WoWMovement.MoveStop();
                                        SquadPartySyncService.LogAction("Dungeon: preparing pre-pull CC for " + blocker.Name);
                                        return RunStatus.Success;
                                    }
                                    BeginPullCommit(blocker.Guid, now, isBacktrack: true);
                                    ResetDungeonCorridorBlock();
                                    blocker.Target();
                                    SquadPartySyncService.LogAction("Dungeon: clearing backtrack blocker " + blocker.Name);
                                    if (SquadTankBridge.TryExecuteSafeDungeonPull(blocker.Guid))
                                        return RunStatus.Success;
                                    if (AbandonBlacklistedIdlePull(me, blocker.Guid))
                                        return RunStatus.Failure;
                                    if (_currentFocusGuid == blocker.Guid)
                                        SetCoordinatorFocus(0UL);
                                    ClearPullCommit();
                                }

                                if (safePrefixPoint != WoWPoint.Zero)
                                {
                                    MoveResult prefixMoveResult = Navigator.MoveTo(safePrefixPoint, 1.5f, "Advancing along safe backtrack path");
                                    if (prefixMoveResult != MoveResult.Failed && prefixMoveResult != MoveResult.PathGenerationFailed)
                                    {
                                        SquadPartySyncService.LogAction("Moving along safe backtrack path for " + trailing.CharacterName);
                                        return RunStatus.Success;
                                    }
                                    _failedBacktrackPrefixPoint = safePrefixPoint;
                                    _failedBacktrackPrefixUntilMs = Environment.TickCount64 + 1500L;
                                    Navigator.Clear();
                                }

                                SquadPartySyncService.LogAction(backBlockReason == SquadTankBridge.TankMoveBlockReason.PathUnavailable
                                    ? "Dungeon: holding backtrack due to unavailable path"
                                    : "Dungeon: holding backtrack due to idle hostiles");
                                if (isDungeon)
                                {
                                    string regroupReason = !usedPreservedRoute && backPt.Value.Distance(trailingPos) <= 1.0f &&
                                        SquadCoordinatorService.ResolvePreservedRouteNextPoint(leader.PreservedDungeonRoute, me.Location, trailingPos, me.MapId) == null
                                        ? "no-preserved-route"
                                        : (backBlockReason == SquadTankBridge.TankMoveBlockReason.PathUnavailable
                                            ? "backtrack-path-unavailable"
                                            : "backtrack-blocked-20s");
                                    ReportEntranceRegroupProgressOrRequest(me.Location, leader, settings, regroupReason, now);
                                }
                                if (me.IsMoving) WoWMovement.MoveStop();
                                return RunStatus.Success;
                            }
                            if (isDungeon && me.Location.Distance(_entranceRegroupProgressPos) > 5f)
                                ResetEntranceRegroupTracking();
                            SquadPartySyncService.LogAction("Moving back for " + trailing.CharacterName);
                            Navigator.MoveTo(backPt.Value, "Backtracking for lagging squadmate");
                            return RunStatus.Success;
                        }
                    }
                }

                // 2. Soft wait when follower > SoftWaitDistance.
                if (_coordinator.IsWaitingForFollowerDebounced)
                {
                    _pullGatherReadySinceUtcMs = 0L;
                    SquadPartySyncService.LogAction("Waiting for squadmate");
                    if (me.IsMoving) WoWMovement.MoveStop();
                    return RunStatus.Success;
                }

                if (isDungeon)
                {
                    if (bossPullBlocked)
                    {
                        _diagnosticBranch = "travel-boss-readiness";
                        LogDungeonGatherDiagnostic("boss-readiness", leader, settings);
                        SquadPartySyncService.LogAction("Dungeon: holding pre-boss readiness barrier");
                        if (me.IsMoving)
                            WoWMovement.MoveStop();
                        return RunStatus.Success;
                    }

                    bool followerCombat = leader?.Members?.Any(m => m.IsConnected && !m.IsDead && !m.IsGhost &&
                        SquadPrePullCrowdControl.CountsAsActiveCombat(m.IsInCombat, m.PrePullCcTargetGuid)) == true;
                    if (!followerCombat && SquadTankBridge.CanInitiatePull(leader, settings.MaxPullGatherDistance))
                    {
                        WoWUnit? heldTarget = _currentFocusGuid != 0 && SquadPrePullCrowdControl.ShouldHoldPull(_currentFocusGuid, now)
                            ? ObjectManager.GetObjectByGuid<WoWUnit>(_currentFocusGuid)
                            : null;
                        bool keepHeldFocus = IsEligiblePullTarget(heldTarget) &&
                            !SquadCcSafety.IsCrowdControlDisqualifyingTarget(heldTarget) &&
                            !IsTargetProtectedForPullFocus(heldTarget!.Guid) &&
                            !SquadTankBridge.ShouldSkipRegeneratingNexusFrayerUnit(heldTarget);
                        WoWUnit? dungeonTarget = keepHeldFocus
                            ? heldTarget
                            : Targeting.Instance.TargetList.FirstOrDefault(unit =>
                                IsEligiblePullTarget(unit) &&
                                !SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit) &&
                                !IsTargetProtectedForPullFocus(unit!.Guid, _currentFocusGuid) &&
                                !SquadTankBridge.ShouldSkipRegeneratingNexusFrayerUnit(unit));
                        if (!keepHeldFocus && IsEligiblePullTarget(dungeonTarget) &&
                            !SquadCcSafety.IsCrowdControlDisqualifyingTarget(dungeonTarget))
                        {
                            WoWUnit? isolatedTarget = SquadTankBridge.SelectIsolatedPullTarget(
                                dungeonTarget, me.Location, SquadTankBridge.MaxPullCandidateScanRadius);
                            if (isolatedTarget == null)
                            {
                                dungeonTarget = null;
                            }
                            else if (isolatedTarget.Guid != dungeonTarget.Guid)
                            {
                                SquadPartySyncService.LogAction("Dungeon: pulling " + isolatedTarget.Name +
                                    " instead of " + dungeonTarget.Name + " to keep the pack small");
                                dungeonTarget = isolatedTarget;
                            }
                        }
                        else if (!keepHeldFocus)
                        {
                            dungeonTarget = null;
                        }

                        if (dungeonTarget != null && IsEligiblePullCandidateDistance(me.Location.Distance(dungeonTarget.Location), me.MapId))
                        {
                            bool startingPackHold = _packPullHoldSinceUtcMs == 0;
                            if (startingPackHold)
                                _packPullHoldSinceUtcMs = now;

                            int packSize = SquadTankBridge.CountPullPackSize(dungeonTarget);
                            if (SquadTankBridge.IsPackPullTooRisky(
                                    packSize,
                                    LowestPartyManaPercent(leader),
                                    now - _packPullHoldSinceUtcMs))
                            {
                                if (startingPackHold)
                                {
                                    SquadPartySyncService.LogAction("Dungeon: holding pull of " + dungeonTarget.Name +
                                        " (pack of " + packSize + " while the group recovers mana)");
                                }

                                StopMovementUnlessDungeonForcedStep(leader?.LeaderGuid ?? 0UL, now);
                                return RunStatus.Success;
                            }

                            if (SquadPrePullCrowdControl.ShouldHoldPull(dungeonTarget.Guid, now))
                            {
                                if (_currentFocusGuid != dungeonTarget.Guid)
                                {
                                    SetCoordinatorFocus(dungeonTarget.Guid, dungeonTarget);
                                    _focusChangedUtcMs = now;
                                    SquadPartySyncService.LogAction("Dungeon: preparing pre-pull CC for " + dungeonTarget.Name);
                                }
                                if (me.IsMoving)
                                    WoWMovement.MoveStop();
                                return RunStatus.Success;
                            }

                            _packPullHoldSinceUtcMs = 0;
                            SetCoordinatorFocus(dungeonTarget.Guid, dungeonTarget);
                            BeginPullCommit(dungeonTarget.Guid, now);
                            ResetDungeonCorridorBlock();
                            dungeonTarget.Target();
                            if (!me.Combat && !anotherTankDrives)
                            {
                                if (SquadTankBridge.TryExecuteSafeDungeonPull(dungeonTarget.Guid))
                                    return RunStatus.Success;
                                if (AbandonBlacklistedIdlePull(me, dungeonTarget.Guid))
                                    return RunStatus.Failure;
                            }
                            return RunRoutineCombat(dungeonTarget.Guid);
                        }
                    }

                    bool canInitiateAfterGather = leader == null || SquadTankBridge.CanInitiatePull(
                        leader, settings.MaxPullGatherDistance + PullGatherDistanceHysteresis);
                    bool bypassGatherHoldForGauntlet =
                        canInitiateAfterGather &&
                        leader != null &&
                        settings.Role == SquadRole.TankLeader &&
                        !anotherTankDrives &&
                        SquadTankBridge.IsRespawningGauntletCorridor(
                            true,
                            me.MapId,
                            me.Z,
                            global::Bots.DungeonBuddy.BossManager.CurrentBoss?.Entry) &&
                        AreLivingMembersHealthyAndGathered(
                            (float)me.HealthPercent,
                            me.Location,
                            me.MapId,
                            leader.Members,
                            settings.MaxPullGatherDistance + PullGatherDistanceHysteresis);
                    bool bypassGatherHoldForVioletHoldWave =
                        canInitiateAfterGather &&
                        me.MapId == SquadTankBridge.VioletHoldMapId &&
                        !bossPullBlocked &&
                        Targeting.Instance.FirstUnit != null;
                    if (!bypassGatherHoldForGauntlet &&
                        !bypassGatherHoldForVioletHoldWave &&
                        ShouldHoldPullGatherRelease(canInitiateAfterGather, ref _pullGatherReadySinceUtcMs, now))
                    {
                        _diagnosticBranch = "travel-wait-gather";
                        LogDungeonGatherDiagnostic("pull-gather", leader, settings);
                        SquadPartySyncService.LogAction("Dungeon: waiting for squadmates to gather");
                        if (!DungeonForcedStepActive(leader?.LeaderGuid ?? 0UL, now))
                            Navigator.NavigationProvider?.StuckHandler?.Reset();
                        else if (!me.IsMoving)
                            _dungeonForcedStepLastProgressUtcMs = now;
                        StopMovementUnlessDungeonForcedStep(leader?.LeaderGuid ?? 0UL, now);
                        return RunStatus.Success;
                    }

                    if (followerCombat && !IsRespawningGauntletPushThroughActive(me, settings, leader))
                    {
                        SquadPartySyncService.LogAction("Dungeon: holding advance while a squadmate is in combat");
                        if (me.IsMoving)
                            WoWMovement.MoveStop();
                        return RunStatus.Success;
                    }

                    if (isDungeon && TryTickActiveDropJump(me))
                        return RunStatus.Success;
                    WoWPoint nextDungeonPt = _dungeon.ComputeLeaderNextDungeonPoint();
                    ulong leaderGuid = leader?.LeaderGuid ?? 0UL;
                    if (nextDungeonPt == WoWPoint.Zero)
                    {
                        bool hasRecentUnreachableBlacklist = _lastUnreachableBlacklistMapId == me.MapId &&
                            now - _lastUnreachableBlacklistUtcMs <= 60000L;
                        WoWPoint preservedBossObj = !hasRecentUnreachableBlacklist
                            ? _dungeon.GetUnreachableCurrentBossProfileLocation(me.MapId)
                            : WoWPoint.Zero;
                        if (ShouldPreserveForcedStepObjectiveDuringUnreachableDrop(
                                nextDungeonPt,
                                _dungeonForcedStep,
                                _dungeonForcedStepObjective,
                                preservedBossObj,
                                me.Location,
                                me.IsFalling,
                                hasRecentUnreachableBlacklist) &&
                            DungeonForcedStepActive(leaderGuid, now))
                        {
                            nextDungeonPt = preservedBossObj;
                            if (now - _lastPreserveDropStepLogUtcMs >= 2000L)
                            {
                                _lastPreserveDropStepLogUtcMs = now;
                                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Tank Decision] advance=preserve-drop-step position={0} step={1} objective={2} falling={3} dz={4:F1}",
                                    me.Location, _dungeonForcedStep, preservedBossObj, me.IsFalling, me.Location.Z - _dungeonForcedStep.Z));
                            }
                        }
                    }
                    _diagnosticBranch = nextDungeonPt == WoWPoint.Zero ? "travel-no-objective" : "travel-objective";
                    if (nextDungeonPt != WoWPoint.Zero && me.Location.Distance(nextDungeonPt) > SquadDungeonService.HotspotArrivalDistance)
                    {
                        SyncDungeonForcedStepObjective(nextDungeonPt);
                        var trashPoints = CollectDungeonTrashPoints(me.Location, DungeonTrashScanRadius);

                        if (DungeonForcedStepActive(leaderGuid, now))
                        {
                            WoWPoint activeStep = _dungeonForcedStep;
                            WoWPoint[] remainingActiveLegs =
                                Navigator.Destination != WoWPoint.Zero && Navigator.Destination.Distance(activeStep) <= 1f
                                    ? Navigator.GetRemainingNavPath()
                                    : Array.Empty<WoWPoint>();
                            bool hasTrashOnActiveStep = SquadDungeonService.HasTrashOnPolylineStep(
                                me.Location,
                                remainingActiveLegs.Length > 0 ? remainingActiveLegs : _cachedDungeonAdvancePath,
                                activeStep,
                                trashPoints);
                            bool holdForTrash = EvaluateDungeonCorridorBlock(
                                _dungeonForcedStepBypassTrashGrace,
                                hasTrashOnActiveStep,
                                me.MapId,
                                nextDungeonPt,
                                ref _dungeonAdvanceBlockedMapId,
                                ref _dungeonAdvanceBlockedObjective,
                                ref _dungeonAdvanceLastHoldEvalUtcMs,
                                ref _dungeonAdvanceBlockedSinceUtcMs,
                                now,
                                out bool newlyBlocked,
                                out bool graceExpired);
                            if (newlyBlocked)
                                SquadPartySyncService.LogAction("Dungeon: clearing trash before " + (leader?.CurrentBossName ?? "next objective"));
                            if (graceExpired && !_dungeonForcedStepBypassTrashGrace)
                            {
                                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Tank Decision] advance=resume reason=trash-hold-expired position={0} step={1} objective={2} trashCount={3}",
                                    me.Location, activeStep, nextDungeonPt, trashPoints.Count));
                                _dungeonForcedStepBypassTrashGrace = true;
                            }
                            bool midDropAllowed = false;
                            if ((graceExpired || _dungeonForcedStepBypassTrashGrace) &&
                                !_dungeonForcedStepBypassIdleHostileVeto &&
                                !SquadTankBridge.EvaluateSafeTankMove(activeStep, 0UL, "advance", out var forcedBlockReason))
                            {
                                bool navDestMatchesActiveStep = Navigator.Destination != WoWPoint.Zero &&
                                    Navigator.Destination.Distance(activeStep) <= 1f;
                                bool hasActiveStepPath = Navigator.HasActivePath && navDestMatchesActiveStep;
                                bool effectiveHasActivePath = hasActiveStepPath || (me.IsFalling && navDestMatchesActiveStep);
                                WoWPoint[] remainingActivePath = hasActiveStepPath
                                    ? Navigator.GetRemainingNavPath()
                                    : Array.Empty<WoWPoint>();
                                string? midDropBlockerDiag = null;
                                bool remainingPathSafe = false;
                                if (forcedBlockReason == SquadTankBridge.TankMoveBlockReason.PathUnavailable &&
                                    effectiveHasActivePath &&
                                    ShouldAllowForcedStepPathUnavailableMidDrop(me.Location, activeStep, forcedBlockReason, effectiveHasActivePath, remainingPathSafeFromIdleHostiles: true, isFalling: me.IsFalling))
                                {
                                    WoWPoint[] safetyLeg = remainingActivePath.Length > 0
                                        ? remainingActivePath
                                        : new[] { activeStep };
                                    remainingPathSafe = IsRecoveryLegSafeFromIdleHostiles(
                                        me.Location,
                                        safetyLeg,
                                        out midDropBlockerDiag,
                                        remainingActivePath.Length > 0 ? (WoWPoint?)null : activeStep);
                                    midDropAllowed = ShouldAllowForcedStepPathUnavailableMidDrop(
                                        me.Location,
                                        activeStep,
                                        forcedBlockReason,
                                        effectiveHasActivePath,
                                        remainingPathSafe,
                                        isFalling: me.IsFalling);
                                }
                                if (!midDropAllowed)
                                {
                                    float midDropDz = me.Location.Z - activeStep.Z;
                                    float midDropDist2D = me.Location.Distance2D(activeStep);
                                    float maxMidDrop = me.IsFalling ? DeepVerticalDropMaxDelta : 15f;
                                    if (forcedBlockReason == SquadTankBridge.TankMoveBlockReason.PathUnavailable &&
                                        midDropDz >= 1.5f &&
                                        midDropDz <= maxMidDrop &&
                                        midDropDist2D <= 20f)
                                    {
                                        string rejectReason = !effectiveHasActivePath
                                            ? "no-active-path"
                                            : (!ShouldAllowForcedStepPathUnavailableMidDrop(me.Location, activeStep, forcedBlockReason, effectiveHasActivePath, remainingPathSafeFromIdleHostiles: true, isFalling: me.IsFalling)
                                                ? "drop-out-of-range"
                                                : "idle-hostile-unsafe");
                                        LogThrottledMidDropReject(
                                            rejectReason,
                                            now,
                                            "[Dungeon Tank Decision] advance=mid-drop-reject reason={0} from={1} activeStep={2} dz={3:F1} dist2d={4:F1} falling={5} hasActivePath={6} navDestMatch={7} remainingPts={8} bypassTrash={9} blocker={10}",
                                            rejectReason, me.Location, activeStep, midDropDz, midDropDist2D, me.IsFalling, hasActiveStepPath, navDestMatchesActiveStep, remainingActivePath.Length, _dungeonForcedStepBypassTrashGrace, midDropBlockerDiag ?? "-");
                                    }
                                    _dungeonForcedStepWasHeldForTrash = true;
                                    _dungeonForcedStepIssuedUtcMs = now;
                                    if (_dungeonAdvanceForcedSafetyBlockedStep != activeStep)
                                    {
                                        _dungeonAdvanceForcedSafetyBlockedStep = activeStep;
                                        _dungeonAdvanceForcedSafetyBlockedSinceUtcMs = 0;
                                    }
                                    bool bypassedIdleVeto = false;
                                    if (forcedBlockReason == SquadTankBridge.TankMoveBlockReason.IdleHostileOnPath)
                                    {
                                        if (ShouldForcePastPostGraceIdleHostileBlock(
                                            _currentFocusGuid != 0,
                                            me.Combat,
                                            Navigator.CanNavigateFully(me.Location, activeStep),
                                            forcedBlockReason,
                                            ref _dungeonAdvanceForcedSafetyBlockedSinceUtcMs,
                                            now))
                                        {
                                            _dungeonForcedStepBypassIdleHostileVeto = true;
                                            _dungeonForcedStepLastProgressUtcMs = now;
                                            bypassedIdleVeto = true;
                                            DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Tank Decision] advance=force-bypass reason=forced-step-idle-hold-expired position={0} step={1} objective={2}",
                                                me.Location, activeStep, nextDungeonPt));
                                        }
                                    }
                                    else if (IsPostGraceAdvanceHoldStalled(ref _dungeonAdvanceForcedSafetyBlockedSinceUtcMs, now))
                                    {
                                        HandleFailedDungeonStep(activeStep, nextDungeonPt, me.MapId, now);
                                        return RunStatus.Success;
                                    }

                                    if (!bypassedIdleVeto)
                                    {
                                        if (me.IsMoving)
                                            WoWMovement.MoveStop();
                                        return RunStatus.Success;
                                    }
                                }
                            }
                            _dungeonAdvanceForcedSafetyBlockedStep = WoWPoint.Zero;
                            _dungeonAdvanceForcedSafetyBlockedSinceUtcMs = 0;

                            if (!holdForTrash)
                            {
                                if (_dungeonForcedStepWasHeldForTrash)
                                {
                                    _dungeonForcedStepWasHeldForTrash = false;
                                    _dungeonForcedStepLastProgressUtcMs = now;
                                }

                                float resumePrecision = _dungeonForcedStepMovePrecision > 0f
                                    ? _dungeonForcedStepMovePrecision
                                    : Math.Min(Navigator.PathPrecision, DungeonForcedStepArrivalDistance);
                                MoveResult activeResult = Navigator.MoveTo(activeStep, resumePrecision, "Advancing through dungeon");
                                if (Navigator.IsRidingElevator)
                                {
                                    _dungeonForcedStepIssuedUtcMs = now;
                                    _dungeonForcedStepLastProgressUtcMs = now;
                                    return RunStatus.Success;
                                }
                                float curStepDist = ComputeDungeonStepDistance(me.Location, activeStep, nextDungeonPt);
                                float curObjDist = me.Location.Distance(nextDungeonPt);
                                bool reachedStep = HasReachedDungeonStep(me.Location, activeStep, resumePrecision, nextDungeonPt);
                                if ((activeResult == MoveResult.ReachedDestination &&
                                     (reachedStep ||
                                      curObjDist <= SquadDungeonService.HotspotArrivalDistance)) ||
                                    reachedStep)
                                {
                                    ClearDungeonForcedStep();
                                    ResetDungeonStepFailures();
                                    return RunStatus.Success;
                                }
                                bool stalled = EvaluateDungeonStepProgress(
                                    curStepDist,
                                    curObjDist,
                                    ref _dungeonForcedStepBestDist,
                                    ref _dungeonForcedObjectiveBestDist,
                                    ref _dungeonForcedStepLastProgressUtcMs,
                                    now);

                                if (activeResult == MoveResult.PathGenerationFailed || activeResult == MoveResult.Failed || stalled)
                                {
                                    if (midDropAllowed &&
                                        me.IsFalling &&
                                        (activeResult == MoveResult.PathGenerationFailed || activeResult == MoveResult.Failed))
                                    {
                                        return RunStatus.Success;
                                    }
                                    if ((activeResult == MoveResult.PathGenerationFailed || activeResult == MoveResult.Failed) &&
                                        !_dungeon.IsDungeonNavigationPointBlacklisted(me.MapId, activeStep, now) &&
                                        TryStartValidatedDropJump(me, activeStep, "forced-step-drop"))
                                    {
                                        return RunStatus.Success;
                                    }
                                    HandleFailedDungeonStep(activeStep, nextDungeonPt, me.MapId, now);
                                }
                                return RunStatus.Success;
                            }

                            _dungeonForcedStepWasHeldForTrash = true;
                            _dungeonForcedStepLastProgressUtcMs = now;
                            if (me.IsMoving)
                                WoWMovement.MoveStop();
                            return RunStatus.Success;
                        }

                        if (_cachedDungeonAdvanceObjective != nextDungeonPt ||
                            now - _lastDungeonAdvancePathUtcMs >= DungeonAdvancePathRefreshMs)
                        {
                            _cachedDungeonAdvanceObjective = nextDungeonPt;
                            _cachedDungeonAdvancePath = Navigator.GeneratePath(me.Location, nextDungeonPt);
                            _lastDungeonAdvancePathUtcMs = now;
                        }
                        else if (_cachedDungeonAdvancePath.Length == 0)
                        {
                            StopMovementUnlessDungeonForcedStep(leaderGuid, now);
                            return RunStatus.Success;
                        }

                        WoWPoint advanceStep = SquadDungeonService.ResolvePolylineAdvanceStep(
                            me.Location,
                            _cachedDungeonAdvancePath,
                            nextDungeonPt,
                            trashPoints);

                        bool continuingPostGraceSafetyHold =
                            _dungeonAdvanceSafeMoveBlockedSinceUtcMs > 0 &&
                            _dungeonAdvanceSafeMoveBlockedObjective == nextDungeonPt &&
                            (_dungeonAdvanceSafeMoveLastEvalUtcMs == 0 ||
                             now - _dungeonAdvanceSafeMoveLastEvalUtcMs < DungeonCorridorInactivityResetMs);
                        if (!continuingPostGraceSafetyHold)
                        {
                            _dungeonAdvanceSafeMoveBlockedSinceUtcMs = 0;
                            _dungeonAdvanceSafeMoveLastEvalUtcMs = 0;
                        }
                        else
                        {
                            _dungeonAdvanceSafeMoveLastEvalUtcMs = now;
                        }

                        bool bypassTrashGrace = continuingPostGraceSafetyHold;
                        bool graceElapsed = false;
                        if (!continuingPostGraceSafetyHold &&
                            EvaluateDungeonCorridorBlock(
                            bypassTrashGrace: false,
                            hasTrashOnSegment: advanceStep == WoWPoint.Zero,
                            me.MapId,
                            nextDungeonPt,
                            ref _dungeonAdvanceBlockedMapId,
                            ref _dungeonAdvanceBlockedObjective,
                            ref _dungeonAdvanceLastHoldEvalUtcMs,
                            ref _dungeonAdvanceBlockedSinceUtcMs,
                            now,
                            out bool blockedStarted,
                            out graceElapsed))
                        {
                            if (blockedStarted)
                                SquadPartySyncService.LogAction("Dungeon: clearing trash before " + (leader?.CurrentBossName ?? "next objective"));
                            StopMovementUnlessDungeonForcedStep(leaderGuid, now);
                            return RunStatus.Success;
                        }
                        else if (continuingPostGraceSafetyHold || graceElapsed)
                        {
                            if (!continuingPostGraceSafetyHold)
                            {
                                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Tank Decision] advance=consider-bypass reason=trash-hold-expired position={0} objective={1} trashCount={2}",
                                    me.Location, nextDungeonPt, trashPoints.Count));
                            }
                            bypassTrashGrace = true;
                            advanceStep = SquadDungeonService.ResolvePolylineAdvanceStep(
                                me.Location,
                                _cachedDungeonAdvancePath,
                                nextDungeonPt,
                                null,
                                clearance: 0f);
                        }

                        if (advanceStep == WoWPoint.Zero)
                        {
                            _dungeonAdvanceSafeMoveBlockedSinceUtcMs = 0;
                            StopMovementUnlessDungeonForcedStep(leaderGuid, now);
                            return RunStatus.Success;
                        }

                        bool canNavigatePrimaryStep = !_dungeon.IsDungeonNavigationPointBlacklisted(me.MapId, advanceStep, now) &&
                                                      Navigator.CanNavigateFully(me.Location, advanceStep);
                        var advanceSafetyBlock = SquadTankBridge.TankMoveBlockReason.None;
                        bool primaryStepUsable = canNavigatePrimaryStep &&
                                                 (!bypassTrashGrace ||
                                                  SquadTankBridge.EvaluateSafeTankMove(advanceStep, 0UL, "advance", out advanceSafetyBlock));
                        bool bypassIdleHostileVeto = false;
                        if (!primaryStepUsable)
                        {
                            WoWPoint fallbackPolyStep = WoWPoint.Zero;
                            int firstOverBudgetIndex = -1;
                            if (_cachedDungeonAdvancePath.Length > 0)
                            {
                                WoWPoint cursor = me.Location;
                                float cumulativePolyDist = 0f;
                                int maxBudgetIndex = -1;
                                for (int i = 0; i < _cachedDungeonAdvancePath.Length; i++)
                                {
                                    WoWPoint wp = _cachedDungeonAdvancePath[i];
                                    if (wp == WoWPoint.Zero)
                                        continue;
                                    cumulativePolyDist += cursor.Distance(wp);
                                    cursor = wp;
                                    if (cumulativePolyDist > SquadDungeonService.DungeonAdvanceStepDistance)
                                    {
                                        firstOverBudgetIndex = i;
                                        break;
                                    }
                                    maxBudgetIndex = i;
                                }

                                for (int i = maxBudgetIndex; i >= 0; i--)
                                {
                                    WoWPoint candidate = _cachedDungeonAdvancePath[i];
                                    if (candidate == WoWPoint.Zero ||
                                        me.Location.Distance(candidate) <= DungeonForcedStepArrivalDistance)
                                        continue;
                                    if (_dungeon.IsDungeonNavigationPointBlacklisted(me.MapId, candidate, now))
                                        continue;
                                    if (!bypassTrashGrace &&
                                        SquadDungeonService.HasTrashOnPolylineStep(me.Location, _cachedDungeonAdvancePath, candidate, trashPoints))
                                        continue;
                                    if (bypassTrashGrace && !SquadTankBridge.IsSafeTankMove(candidate, 0UL, "advance"))
                                        continue;
                                    if (Navigator.CanNavigateFully(me.Location, candidate))
                                    {
                                        fallbackPolyStep = candidate;
                                        break;
                                    }
                                }

                                if (fallbackPolyStep == WoWPoint.Zero &&
                                    !canNavigatePrimaryStep &&
                                    me.Location.Z - advanceStep.Z >= 3.5f &&
                                    firstOverBudgetIndex >= 0)
                                {
                                    WoWPoint dropVertex = TrySelectVerticalDropVertex(
                                        me.Location,
                                        _cachedDungeonAdvancePath,
                                        firstOverBudgetIndex,
                                        wp => !_dungeon.IsDungeonNavigationPointBlacklisted(me.MapId, wp, now) &&
                                              (bypassTrashGrace || !SquadDungeonService.HasTrashOnPolylineStep(me.Location, _cachedDungeonAdvancePath, wp, trashPoints)) &&
                                              Navigator.CanNavigateFully(me.Location, wp) &&
                                              (!bypassTrashGrace || SquadTankBridge.IsSafeTankMove(wp, 0UL, "advance")));
                                    if (dropVertex != WoWPoint.Zero)
                                    {
                                        fallbackPolyStep = dropVertex;
                                        DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                                            "[Dungeon Tank Decision] advance=vertical-drop-vertex pos={0} rawStep={1} vertex={2} dz={3:F1} dist2d={4:F1} bypassTrash={5}",
                                            me.Location, advanceStep, dropVertex, me.Location.Z - dropVertex.Z, me.Location.Distance2D(dropVertex), bypassTrashGrace));
                                    }
                                }
                            }

                            if (fallbackPolyStep == WoWPoint.Zero &&
                                bypassTrashGrace &&
                                canNavigatePrimaryStep &&
                                advanceSafetyBlock == SquadTankBridge.TankMoveBlockReason.IdleHostileOnPath)
                            {
                                fallbackPolyStep = SquadDungeonService.ResolveSafePartialAdvanceStep(
                                    me.Location,
                                    _cachedDungeonAdvancePath,
                                    advanceStep,
                                    candidate => Navigator.CanNavigateFully(me.Location, candidate) &&
                                                 SquadTankBridge.IsSafeTankMove(candidate, 0UL, "advance"),
                                    isEligibleDestination: candidate => !_dungeon.IsDungeonNavigationPointBlacklisted(me.MapId, candidate, now));
                            }

                            if (fallbackPolyStep == WoWPoint.Zero)
                            {
                                if (bypassTrashGrace &&
                                    canNavigatePrimaryStep &&
                                    advanceSafetyBlock == SquadTankBridge.TankMoveBlockReason.IdleHostileOnPath)
                                {
                                    if (ShouldForcePastPostGraceIdleHostileBlock(
                                        _currentFocusGuid != 0,
                                        me.Combat,
                                        canNavigatePrimaryStep,
                                        advanceSafetyBlock,
                                        ref _dungeonAdvanceSafeMoveBlockedSinceUtcMs,
                                        now))
                                    {
                                        _dungeonAdvanceSafeMoveLastEvalUtcMs = 0;
                                        _dungeonAdvanceSafeMoveBlockedObjective = WoWPoint.Zero;
                                        bypassIdleHostileVeto = true;
                                        DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Tank Decision] advance=force-bypass reason=post-grace-idle-hold-expired position={0} step={1} objective={2}",
                                            me.Location, advanceStep, nextDungeonPt));
                                    }
                                    else
                                    {
                                        _dungeonAdvanceSafeMoveLastEvalUtcMs = now;
                                        _dungeonAdvanceSafeMoveBlockedObjective = nextDungeonPt;
                                        if (me.IsMoving)
                                            WoWMovement.MoveStop();
                                        return RunStatus.Success;
                                    }
                                }
                                else
                                {
                                    if (!bypassTrashGrace &&
                                        !canNavigatePrimaryStep &&
                                        !_dungeon.IsDungeonNavigationPointBlacklisted(me.MapId, advanceStep, now) &&
                                        TryStartValidatedDropJump(me, advanceStep))
                                    {
                                        return RunStatus.Success;
                                    }
                                    if (me.Location.Z - advanceStep.Z >= 3.5f)
                                    {
                                        string nextPtsDiag = firstOverBudgetIndex >= 0
                                            ? string.Join("->", _cachedDungeonAdvancePath.Skip(firstOverBudgetIndex).Take(3).Select(p => p.ToString()))
                                            : "-";
                                        DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                                            "[Dungeon Tank Decision] advance=drop-path-diag pos={0} step={1} dz={2:F1} dist2d={3:F1} pathLen={4} overBudgetIdx={5} nextPts={6} bypassTrash={7}",
                                            me.Location, advanceStep, me.Location.Z - advanceStep.Z, me.Location.Distance2D(advanceStep), _cachedDungeonAdvancePath.Length, firstOverBudgetIndex, nextPtsDiag, bypassTrashGrace));
                                    }
                                    _dungeonAdvanceSafeMoveBlockedSinceUtcMs = 0;
                                    _dungeonAdvanceSafeMoveLastEvalUtcMs = 0;
                                    _dungeonAdvanceSafeMoveBlockedObjective = WoWPoint.Zero;
                                    if (me.IsMoving)
                                        WoWMovement.MoveStop();
                                    HandleFailedDungeonStep(advanceStep, nextDungeonPt, me.MapId, now);
                                    return RunStatus.Success;
                                }
                            }
                            else
                            {
                                advanceStep = fallbackPolyStep;
                            }
                        }

                        string advanceSnapLog = "-";
                        if (me.Location.Z - advanceStep.Z >= 1.5f &&
                            Navigator.IsNavigatorLoaded)
                        {
                            bool snappedOk = global::Styx.Logic.Pathing.DefaultStuckHandler.TrySnapPointToMesh(advanceStep, 0.5f, 3.5f, 1.5f, out WoWPoint snappedStep, out string snapDiag);
                            advanceSnapLog = snapDiag;
                            if (snappedOk &&
                                snappedStep.Distance(advanceStep) > 0.25f &&
                                !_dungeon.IsDungeonNavigationPointBlacklisted(me.MapId, snappedStep, now) &&
                                (bypassTrashGrace || !SquadDungeonService.HasTrashOnPolylineStep(me.Location, _cachedDungeonAdvancePath, snappedStep, trashPoints)) &&
                                Navigator.CanNavigateFully(me.Location, snappedStep) &&
                                (!bypassTrashGrace || bypassIdleHostileVeto || SquadTankBridge.IsSafeTankMove(snappedStep, 0UL, "advance")))
                            {
                                advanceStep = snappedStep;
                            }
                        }
                        if (_recentAdvanceOriginsMapId != me.MapId)
                        {
                            _recentAdvanceOrigins.Clear();
                            _recentAdvanceOriginsMapId = me.MapId;
                        }
                        bool nearRecentFailedEdge = _lastFailedAdvanceMapId == me.MapId &&
                            _lastFailedAdvanceLocation != WoWPoint.Zero &&
                            now - _lastFailedAdvanceUtcMs <= 60000L &&
                            me.Location.Distance(_lastFailedAdvanceLocation) < 10f;
                        if (!nearRecentFailedEdge)
                            RecordRecentAdvanceOrigin(_recentAdvanceOrigins, me.Location);
                        _unreachableRecoveryDestination = WoWPoint.Zero;
                        _unreachableRecoveryBestDist = float.MaxValue;
                        _unreachableRecoveryLastProgressUtcMs = 0;
                        ResetDungeonDownhillRecovery(clearLastStep: false);
                        _dungeonAdvanceSafeMoveBlockedSinceUtcMs = 0;
                        _dungeonAdvanceSafeMoveBlockedObjective = WoWPoint.Zero;
                        SquadPartySyncService.LogAction("Dungeon: advancing toward " + (leader?.CurrentBossName ?? "next objective"));
                        DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Tank Decision] advance=issue position={0} step={1} objective={2} trashCount={3} bypassTrash={4} bypassIdle={5} snap={6}",
                            me.Location, advanceStep, nextDungeonPt, trashPoints.Count, bypassTrashGrace, bypassIdleHostileVeto, advanceSnapLog));
                        IssueDungeonForcedStep(advanceStep, nextDungeonPt, leaderGuid, now, bypassTrashGrace, bypassIdleHostileVeto);
                    }
                    else if (nextDungeonPt == WoWPoint.Zero &&
                             (_recentAdvanceOriginsMapId == me.MapId || _lastIssuedDungeonStepMapId == me.MapId) &&
                             ((_lastUnreachableBlacklistMapId == me.MapId && now - _lastUnreachableBlacklistUtcMs <= 60000L) ||
                              _dungeon.GetUnreachableCurrentBossProfileLocation(me.MapId) != WoWPoint.Zero))
                    {
                        bool hasRecentBlacklist = _lastUnreachableBlacklistMapId == me.MapId &&
                            now - _lastUnreachableBlacklistUtcMs <= 60000L;
                        WoWPoint unreachableBossObjective = !hasRecentBlacklist
                            ? _dungeon.GetUnreachableCurrentBossProfileLocation(me.MapId)
                            : WoWPoint.Zero;
                        if (TryTickActiveDownhillRecovery(me, now))
                            return RunStatus.Success;
                        if (_unreachableRecoveryDestination != WoWPoint.Zero)
                        {
                            float recDist = me.Location.Distance(_unreachableRecoveryDestination);
                            if (ShouldKeepUnreachableRecovery(
                                    recDist,
                                    ref _unreachableRecoveryBestDist,
                                    ref _unreachableRecoveryLastProgressUtcMs,
                                    _lastUnreachableRecoveryUtcMs,
                                    now))
                            {
                                MoveResult recMove = Navigator.MoveTo(_unreachableRecoveryDestination, "Recovering from unreachable dungeon objective");
                                if (recMove != MoveResult.Failed && recMove != MoveResult.PathGenerationFailed && recMove != MoveResult.ReachedDestination)
                                    return RunStatus.Success;
                            }
                            else if (recDist <= 3.0f && hasRecentBlacklist)
                            {
                                _recentAdvanceOrigins.Clear();
                            }
                            _unreachableRecoveryDestination = WoWPoint.Zero;
                            _unreachableRecoveryBestDist = float.MaxValue;
                            _unreachableRecoveryLastProgressUtcMs = 0;
                        }

                        if (_recentAdvanceOriginsMapId == me.MapId && _recentAdvanceOrigins.Count > 0)
                        {
                            WoWPoint recovery = TrySelectUnreachableRecoveryPoint(
                                me.Location,
                                _recentAdvanceOrigins,
                                _lastUnreachableRecoveryUtcMs,
                                now,
                                pt => Navigator.CanNavigateFully(me.Location, pt) &&
                                      (unreachableBossObjective == WoWPoint.Zero ||
                                       Navigator.CanNavigateFully(pt, unreachableBossObjective)) &&
                                      SquadTankBridge.IsSafeTankMove(pt, 0UL, "advance"),
                                failedLocation: hasRecentBlacklist && _lastFailedAdvanceMapId == me.MapId ? _lastFailedAdvanceLocation : me.Location,
                                preferClosest: !hasRecentBlacklist && unreachableBossObjective != WoWPoint.Zero);
                            if (recovery != WoWPoint.Zero)
                            {
                                _lastUnreachableRecoveryUtcMs = now;
                                _unreachableRecoveryLastProgressUtcMs = now;
                                _unreachableRecoveryBestDist = me.Location.Distance(recovery);
                                _unreachableRecoveryDestination = recovery;
                                _recentAdvanceOrigins.Remove(recovery);
                                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Tank Decision] advance=recovery position={0} recovery={1}",
                                    me.Location, recovery));
                                Navigator.MoveTo(recovery, "Recovering from unreachable dungeon objective");
                                return RunStatus.Success;
                            }
                        }
                        if (!hasRecentBlacklist &&
                            unreachableBossObjective != WoWPoint.Zero)
                        {
                            WoWPoint rawTarget = _lastIssuedDungeonStep;
                            float rawDz = rawTarget != WoWPoint.Zero ? me.Location.Z - rawTarget.Z : 0f;
                            long ageMs = _lastIssuedDungeonStepUtcMs > 0L ? now - _lastIssuedDungeonStepUtcMs : -1L;
                            if (!EvaluateStrandedDownhillEligibility(
                                    me.MapId,
                                    me.Location,
                                    _lastIssuedDungeonStepMapId,
                                    rawTarget,
                                    _lastIssuedDungeonStepObjective,
                                    unreachableBossObjective,
                                    _lastIssuedDungeonStepUtcMs,
                                    now,
                                    _lastDownhillRecoveryAttemptUtcMs,
                                    out string eligReject))
                            {
                                if (rawTarget != WoWPoint.Zero)
                                {
                                    LogThrottledDownhillReject(
                                        eligReject,
                                        now,
                                        "[Dungeon Tank Decision] advance=downhill-reject reason={0} pos={1} target={2} dz={3:F1} dist2d={4:F1} ageMs={5} canNavObj=- safe=- snapDiag=-",
                                        eligReject, me.Location, rawTarget, rawDz, me.Location.Distance2D(rawTarget), ageMs);
                                }
                            }
                            else
                            {
                                bool hasSnapped = global::Styx.Logic.Pathing.DefaultStuckHandler.TrySnapPointToMesh(
                                    rawTarget, 0.5f, 3.5f, 1.5f, out WoWPoint snappedTarget, out string snapDiag);
                                WoWPoint resolvedTarget = rawTarget;
                                bool snappedObjNavigable = true;
                                bool rawObjNavigable = true;
                                if (hasSnapped)
                                {
                                    if (Navigator.CanNavigateFully(snappedTarget, unreachableBossObjective))
                                    {
                                        resolvedTarget = snappedTarget;
                                    }
                                    else
                                    {
                                        hasSnapped = false;
                                        snappedObjNavigable = false;
                                    }
                                }
                                if (!hasSnapped && rawDz >= 3.5f)
                                    rawObjNavigable = Navigator.CanNavigateFully(rawTarget, unreachableBossObjective);

                                float resolvedDz = me.Location.Z - resolvedTarget.Z;
                                if (!hasSnapped && rawDz < 3.5f)
                                {
                                    string snapReason = snappedObjNavigable ? "snap-failed" : "snapped-obj-not-navigable";
                                    LogThrottledDownhillReject(
                                        snapReason,
                                        now,
                                        "[Dungeon Tank Decision] advance=downhill-reject reason={0} pos={1} target={2} dz={3:F1} dist2d={4:F1} ageMs={5} canNavObj={6} safe=- snapDiag={7}",
                                        snapReason, me.Location, rawTarget, rawDz, me.Location.Distance2D(rawTarget), ageMs, snappedObjNavigable ? "-" : "False", snapDiag);
                                }
                                else if (!hasSnapped && !rawObjNavigable)
                                {
                                    LogThrottledDownhillReject(
                                        "obj-not-navigable",
                                        now,
                                        "[Dungeon Tank Decision] advance=downhill-reject reason=obj-not-navigable pos={0} target={1} dz={2:F1} dist2d={3:F1} ageMs={4} canNavObj=False safe=- snapDiag={5}",
                                        me.Location, rawTarget, rawDz, me.Location.Distance2D(rawTarget), ageMs, snapDiag);
                                }
                                else if (!IsRecoveryLegSafeFromIdleHostiles(me.Location, new[] { resolvedTarget }, out string? blockerDiag, resolvedTarget))
                                {
                                    LogThrottledDownhillReject(
                                        "idle-hostile",
                                        now,
                                        "[Dungeon Tank Decision] advance=downhill-reject reason=idle-hostile pos={0} target={1} dz={2:F1} dist2d={3:F1} ageMs={4} canNavObj=True safe=False snapDiag={5} blocker={6}",
                                        me.Location, resolvedTarget, resolvedDz, me.Location.Distance2D(resolvedTarget), ageMs, snapDiag, blockerDiag ?? "-");
                                }
                                else if (resolvedDz >= 3.5f)
                                {
                                    if (!me.IsFalling && !me.IsSwimming)
                                        _lastDownhillRecoveryAttemptUtcMs = now;
                                    if (TryStartValidatedDropJump(me, resolvedTarget, "stranded-downhill"))
                                        return RunStatus.Success;
                                }
                                else if (CanFallBackToClickToMoveDownhill(resolvedDz) && hasSnapped)
                                {
                                    _lastDownhillRecoveryAttemptUtcMs = now;
                                    _activeDownhillRecoveryTarget = resolvedTarget;
                                    _activeDownhillRecoveryStartedUtcMs = now;
                                    _activeDownhillRecoveryLastProgressUtcMs = now;
                                    _activeDownhillRecoveryBestDist = me.Location.Distance(resolvedTarget);
                                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Tank Decision] advance=downhill-recovery position={0} rawTarget={1} target={2} rawDz={3:F1} dz={4:F1} dist2d={5:F1} snapDiag={6}",
                                        me.Location, rawTarget, resolvedTarget, rawDz, resolvedDz, me.Location.Distance2D(resolvedTarget), snapDiag));
                                    WoWMovement.ClickToMove(resolvedTarget);
                                    return RunStatus.Success;
                                }
                                else
                                {
                                    LogThrottledDownhillReject(
                                        "resolved-dz-out-of-range",
                                        now,
                                        "[Dungeon Tank Decision] advance=downhill-reject reason=resolved-dz-out-of-range pos={0} target={1} dz={2:F1} dist2d={3:F1} ageMs={4} canNavObj=True safe=True snapDiag={5}",
                                        me.Location, resolvedTarget, resolvedDz, me.Location.Distance2D(resolvedTarget), ageMs, snapDiag);
                                }
                            }
                        }
                        if (me.IsMoving)
                            WoWMovement.MoveStop();
                    }
                    else
                    {
                        _unreachableRecoveryDestination = WoWPoint.Zero;
                        _unreachableRecoveryBestDist = float.MaxValue;
                        _unreachableRecoveryLastProgressUtcMs = 0;
                        ResetDungeonDownhillRecovery(clearLastStep: false);
                        if (me.IsMoving)
                            WoWMovement.MoveStop();
                    }
                    return RunStatus.Success;
                }

                if (SquadContext.IsDungeonModeActive)
                {
                    if (me.IsMoving)
                        WoWMovement.MoveStop();
                    return RunStatus.Success;
                }

                // 3. Migrate cleanly to new sub-profile hotspot when MigratingZone.
                var grindArea = StyxWoW.AreaManager?.CurrentGrindArea ?? (ProfileManager.CurrentOuterProfile != null ? ProfileManager.CurrentProfile?.GrindArea : null);
                if (leader != null && leader.Phase == SquadPhase.MigratingZone && grindArea != null && grindArea.Hotspots.Count > 0)
                {
                    if (!leader.HasValidMap || !IsSameMapForNavigation(me.MapId, leader.MapId))
                    {
                        if (me.IsMoving) WoWMovement.MoveStop();
                        return RunStatus.Success;
                    }
                    WoWPoint hs = grindArea.CurrentHotSpot.Position;
                    if (me.Location.Distance(hs) > 10f)
                    {
                        SquadPartySyncService.LogAction("Moving to new zone hotspot");
                        Navigator.MoveTo(hs, "Migrating to new sub-profile hotspot");
                        return RunStatus.Success;
                    }
                    return RunStatus.Success;
                }

                // 4. Ready to pull?
                bool followerCombatGrind = leader?.Members?.Any(m => m.IsConnected && !m.IsDead && !m.IsGhost &&
                    SquadPrePullCrowdControl.CountsAsActiveCombat(m.IsInCombat, m.PrePullCcTargetGuid)) == true;
                if (!followerCombatGrind && SquadTankBridge.CanInitiatePull(leader, settings.MaxPullGatherDistance))
                {
                    WoWUnit? target = Targeting.Instance.TargetList.FirstOrDefault(u =>
                        IsEligiblePullTarget(u) && !u!.IsCrowdControlled &&
                        IsEligiblePullCandidateDistance(me.Location.Distance(u.Location)));
                    if (target != null)
                    {
                        SetCoordinatorFocus(target.Guid, target);
                        _focusChangedUtcMs = now;
                        BeginPullCommit(target.Guid, now);
                        target.Target();
                        return RunRoutineCombat(target.Guid);
                    }
                }

                // 5. Roam GrindArea hotspots (GrindArea.CurrentHotSpot automatically cycles hotspots)
                if (grindArea != null && grindArea.Hotspots.Count > 0)
                {
                    WoWPoint hotspot = grindArea.CurrentHotSpot.Position;
                    if (hotspot != WoWPoint.Zero && me.Location.Distance2D(hotspot) > 12f)
                    {
                        SquadPartySyncService.LogAction("Moving to grind hotspot");
                        Navigator.MoveTo(hotspot, "Roaming hotspot");
                        return RunStatus.Success;
                    }
                }

                return RunStatus.Success;
            }
            else
            {
                if (me.GotAlivePet)
                {
                    WoWPetControl.SetStance(WoWPetSpell.PetStance.Passive);
                    WoWPetControl.Follow();
                }

                if (leader == null || !leader.HasValidMap || !IsSameMapForNavigation(me.MapId, leader.MapId))
                {
                    Navigator.Clear();
                    WoWMovement.MoveStop();
                    return RunStatus.Success;
                }

                if (isDungeon && _entranceRegroupProgressUtcMs != 0L &&
                    me.Location.Distance(_entranceRegroupProgressPos) > 5f)
                {
                    ResetEntranceRegroupTracking();
                }

                if (anotherTankDrives)
                {
                    var tank = ObjectManager.GetObjectByGuid<WoWPlayer>(effectiveTankGuid);
                    if (tank != null && tank.IsValid && tank.IsAlive)
                    {
                        if (isDungeon && (TryTickActiveDropJump(me) || TryTickActiveDownhillRecovery(me, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())))
                            return RunStatus.Success;
                        float dTank = me.Location.Distance(tank.Location);
                        float standoff = settings.Role == SquadRole.Healer ? settings.HealerStandoffDistance : settings.RangedStandoffDistance;
                        float effectiveGatherLimit = leader != null && leader.MaxPullGatherDistance > 0f
                            ? MathF.Min(settings.MaxPullGatherDistance, leader.MaxPullGatherDistance)
                            : settings.MaxPullGatherDistance;
                        DungeonTankFollowAction followAction = EvaluateDungeonTankFollowAction(
                            settings.Role, dTank, tank.InLineOfSpellSight, standoff, effectiveGatherLimit);
                        if (followAction == DungeonTankFollowAction.Move)
                        {
                            WoWPoint moveGoal = tank.Location;
                            bool isRangedBacklineFollow = settings.Role is SquadRole.DpsRanged or SquadRole.Healer;
                            WoWPoint[] followIdleHostiles = Array.Empty<WoWPoint>();
                            Func<WoWPoint, bool>? effectiveTankPointSafeCheck = null;
                            if (isDungeon)
                            {
                                long followNowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                var idleUnitSnapshots = SquadTankBridge.GetIdleHostileUnits(excludeIdleRegeneratingFrayers: true);
                                var idleHostilesWithLevels = idleUnitSnapshots.Select(u => (u.Location, (int)u.Level)).ToArray();
                                var idleHostiles = idleUnitSnapshots.Select(u => u.Location).ToArray();
                                followIdleHostiles = idleHostiles;
                                var (followSlotIdx, followSlotCount) = SquadFormationService.ResolveSubRoleSlot(me.Name ?? string.Empty, settings.Role, leader);
                                Func<WoWPoint, bool>? followReachable = CreateFollowReachablePredicate(me.Location);
                                bool isTankPointSafe(WoWPoint pt) => IsSafeDungeonFollowPoint(pt, me.Location, idleHostilesWithLevels, (int)me.Level);
                                effectiveTankPointSafeCheck = isTankPointSafe;
                                float? backlineFollowStandoff = isRangedBacklineFollow
                                    ? ResolveDungeonFollowStandoffDistance(standoff, effectiveGatherLimit)
                                    : null;
                                Func<WoWPoint, WoWPoint?>? followResolve = followReachable != null
                                    ? candidate => ResolveGroundedBacklineCandidate(
                                        me.Location,
                                        candidate,
                                        tank.Location,
                                        maxHeightDiff: 4.0f,
                                        pt => isTankPointSafe(pt) &&
                                              IsSafeDungeonBacklinePoint(
                                                  pt,
                                                  tank.Location,
                                                  Navigator.IsNavigatorLoaded ? Navigator.FindDistanceToWall(pt, 5f) : 5f,
                                                  Navigator.IsNavigatorLoaded,
                                                  maxHeightDiff: 4.0f),
                                        followReachable)
                                    : null;
                                WoWPoint computedBackGoal = backlineFollowStandoff.HasValue
                                    ? SquadFormationService.ComputeDungeonStandoffPositionResolved(
                                        tank.Location,
                                        tank.Rotation,
                                        null,
                                        leader?.Breadcrumbs,
                                        me.MapId,
                                        backlineFollowStandoff.Value,
                                        followSlotIdx,
                                        followSlotCount,
                                        null,
                                        null,
                                        isTankPointSafe,
                                        followResolve)
                                    : WoWPoint.Zero;
                                if (computedBackGoal != WoWPoint.Zero &&
                                    (!IsSafeDungeonBacklinePoint(
                                        computedBackGoal,
                                        tank.Location,
                                        Navigator.IsNavigatorLoaded ? Navigator.FindDistanceToWall(computedBackGoal, 5f) : 5f,
                                        Navigator.IsNavigatorLoaded,
                                        maxHeightDiff: 4.0f) ||
                                     !TryValidateDungeonNavigatedPath(me.Location, computedBackGoal, tank.Location, out _, maxHeightDiff: 4.0f)))
                                {
                                    computedBackGoal = WoWPoint.Zero;
                                }

                                bool allowCorridorTrust = IsBreadcrumbOwnerEffectiveTank(leader);
                                bool IsFollowPathSafe(WoWPoint destination, out IReadOnlyList<WoWPoint> checkedPath) =>
                                    HasSafeDungeonFollowPathToDestination(
                                        me.Location, destination, idleHostilesWithLevels, (int)me.Level,
                                        leader?.Breadcrumbs, me.MapId, followNowUtcMs, allowCorridorTrust, out checkedPath);

                                bool tankPointSafe = isTankPointSafe(tank.Location);
                                WoWPoint? preservedTankPt = dTank > settings.HardBacktrackDistance
                                    ? SquadCoordinatorService.ResolvePreservedRouteNextPoint(
                                        leader?.PreservedDungeonRoute, me.Location, tank.Location, me.MapId)
                                    : null;
                                if (preservedTankPt.HasValue &&
                                    isTankPointSafe(preservedTankPt.Value) &&
                                    (followReachable == null || followReachable(preservedTankPt.Value)) &&
                                    IsFollowPathSafe(preservedTankPt.Value, out _))
                                {
                                    moveGoal = preservedTankPt.Value;
                                }
                                else
                                {
                                    moveGoal = SelectDungeonTankFollowDestination(
                                        me.Location,
                                        tank.Location,
                                        tank.InLineOfSpellSight,
                                        tankPointSafe,
                                        computedBackGoal,
                                        leader?.Breadcrumbs,
                                        me.MapId,
                                        Navigator.PathPrecision,
                                        isTankPointSafe,
                                        candidate => (followReachable == null || followReachable(candidate)) && IsFollowPathSafe(candidate, out _));
                                }

                                if (moveGoal == tank.Location && !tankPointSafe)
                                {
                                    if (dTank > effectiveGatherLimit && Navigator.IsNavigatorLoaded)
                                    {
                                        WoWPoint[]? rawTankPath = Navigator.ComputeRawPath(me.Location, tank.Location, out bool rawTankPartial);
                                        if (!rawTankPartial && rawTankPath != null && rawTankPath.Length >= 2)
                                        {
                                            WoWPoint safePartial = SelectSafePartialFollowDestination(
                                                me.Location,
                                                rawTankPath,
                                                tank.Location,
                                                dTank,
                                                effectiveGatherLimit,
                                                candidate => (followReachable == null || followReachable(candidate)) &&
                                                             isTankPointSafe(candidate) &&
                                                             IsFollowPathSafe(candidate, out _));
                                            if (safePartial != WoWPoint.Zero)
                                            {
                                                MoveResult partialMoveResult = Navigator.MoveTo(safePartial, "Approaching dungeon tank " + tank.Name);
                                                if (partialMoveResult is not (MoveResult.Failed or MoveResult.PathGenerationFailed or MoveResult.ReachedDestination))
                                                {
                                                    if (_dungeonFollowBlockDiagnostic.TryAcquire(Environment.TickCount64))
                                                    {
                                                        DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                                                            "[Dungeon Diagnostic] follower-safe-approach: character={0} tank={1} dTank={2:F1} pos={3} target={4} tankPos={5}",
                                                            me.Name ?? string.Empty, tank.Name ?? string.Empty, dTank, me.Location, safePartial, tank.Location));
                                                    }
                                                    ResetDungeonFollowHold();
                                                    SquadPartySyncService.LogAction("Dungeon: moving closer to tank " + tank.Name);
                                                    return RunStatus.Success;
                                                }
                                            }
                                        }
                                    }
                                    if (HoldUnsafeTankFollow(
                                            me,
                                            tank.Name ?? string.Empty,
                                            dTank,
                                            "unsafe-tank-destination",
                                            tank.Location,
                                            idleUnitSnapshots,
                                            u => u.Location != WoWPoint.Zero &&
                                                 MathF.Abs(u.Location.Z - tank.Location.Z) <= SquadTankBridge.TankChaseHeight &&
                                                 u.Location.Distance2D(tank.Location) < SquadTankBridge.ResolveLevelAdjustedClearance(
                                                     SquadTankBridge.DungeonFollowPointClearance, (int)me.Level, (int)u.Level),
                                            "avoidance-or-origin"))
                                    {
                                        ResetDungeonFollowHold();
                                        return RunStatus.Success;
                                    }
                                }

                                if (!IsFollowPathSafe(moveGoal, out IReadOnlyList<WoWPoint> followPathPoints))
                                {
                                    if (me.Location.Z - tank.Location.Z > 3.5f && followPathPoints.Count > 0)
                                    {
                                        WoWPoint dropStep = SquadDungeonService.ResolvePolylineAdvanceStep(
                                            me.Location,
                                            followPathPoints as WoWPoint[] ?? followPathPoints.ToArray(),
                                            tank.Location,
                                            idleHostiles);
                                        if (dropStep != WoWPoint.Zero &&
                                            isTankPointSafe(dropStep) &&
                                            TryStartValidatedDropJump(me, dropStep, "effective-tank-drop"))
                                        {
                                            return RunStatus.Success;
                                        }
                                    }
                                    else if (followPathPoints.Count == 0 &&
                                             me.Location.Z - tank.Location.Z > 1.5f &&
                                             TryAttemptFollowerBreadcrumbDownhillRecovery(
                                                 me,
                                                 tank.Location,
                                                 leader?.Breadcrumbs,
                                                 isTankPointSafe,
                                                 followNowUtcMs,
                                                 followNowUtcMs))
                                    {
                                        return RunStatus.Success;
                                    }
                                    if (ShouldHoldUnsafeDungeonFollowPath(
                                        me,
                                        tank.Name ?? string.Empty,
                                        dTank,
                                        effectiveGatherLimit,
                                        moveGoal,
                                        isTankPointSafe(moveGoal),
                                        followPathPoints,
                                        idleUnitSnapshots,
                                        idleHostiles,
                                        followNowUtcMs))
                                    {
                                        if (dTank > settings.HardBacktrackDistance && leader?.InCombat != true)
                                            ReportEntranceRegroupProgressOrRequest(me.Location, leader, settings, "follow-blocked-20s", followNowUtcMs);
                                        return RunStatus.Success;
                                    }
                                }
                                else
                                {
                                    ResetDungeonFollowHold();
                                }
                            }
                            SquadPartySyncService.LogAction("Dungeon: following tank " + tank.Name);
                            MoveResult followMove = Navigator.MoveTo(moveGoal, "Following dungeon tank " + tank.Name);
                            if (isDungeon &&
                                (followMove == MoveResult.Failed || followMove == MoveResult.PathGenerationFailed) &&
                                me.Location.Z - tank.Location.Z > 1.5f)
                            {
                                bool startedDropJump = false;
                                WoWPoint[] dropPath = me.Location.Z - tank.Location.Z > 3.5f
                                    ? Navigator.GeneratePath(me.Location, tank.Location)
                                    : Array.Empty<WoWPoint>();
                                WoWPoint dropStep = dropPath.Length > 0
                                    ? SquadDungeonService.ResolvePolylineAdvanceStep(me.Location, dropPath, tank.Location, followIdleHostiles)
                                    : WoWPoint.Zero;
                                if (dropStep != WoWPoint.Zero &&
                                    (effectiveTankPointSafeCheck == null || effectiveTankPointSafeCheck(dropStep)))
                                {
                                    startedDropJump = TryStartValidatedDropJump(me, dropStep, "effective-tank-move-failed-drop");
                                }
                                if (!startedDropJump)
                                {
                                    long fallbackNowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                    TryAttemptFollowerBreadcrumbDownhillRecovery(
                                        me,
                                        tank.Location,
                                        leader?.Breadcrumbs,
                                        effectiveTankPointSafeCheck ?? (_ => true),
                                        fallbackNowUtcMs,
                                        fallbackNowUtcMs);
                                }
                            }
                        }
                        else
                        {
                            ResetDungeonFollowHold();
                            if (me.IsMoving && followAction == DungeonTankFollowAction.Stop)
                                WoWMovement.MoveStop();
                        }
                        return RunStatus.Success;
                    }
                }

                if (SquadContext.IsDungeonModeActive && !isDungeon)
                {
                    if (me.IsMoving)
                        WoWMovement.MoveStop();
                    return RunStatus.Success;
                }

                if (isDungeon && (TryTickActiveDropJump(me) || TryTickActiveDownhillRecovery(me, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())))
                    return RunStatus.Success;
                int slotIdx = SquadContext.GetMySlotIndex(me.Name, leader);
                WoWPoint followPos = isDungeon
                    ? SquadFormationService.ComputeDungeonFollowPosition(me.Location, leader, slotIdx, _travelProgress)
                    : SquadFormationService.ComputeTravelFollowPosition(me.Location, leader, slotIdx, _travelProgress);
                WoWPoint originalFollowPos = followPos;
                bool usedPreservedFollowRoute = false;
                long leaderFollowNowUtcMs = isDungeon ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : 0L;
                List<WoWUnit>? precomputedIdleSnapshots = null;
                (WoWPoint, int)[]? precomputedIdleWithLevels = null;
                WoWPoint[]? precomputedIdleHostiles = null;
                Func<WoWPoint, bool>? precomputedFollowReachable = null;
                bool precomputedAllowCorridorTrust = false;
                Func<WoWPoint, bool>? precomputedIsLeaderPointSafe = null;
                var leaderPos = leader != null ? new WoWPoint(leader.X, leader.Y, leader.Z) : WoWPoint.Zero;
                bool isLeaderRouteGeometrySafe(WoWPoint candidate, ref IReadOnlyList<WoWPoint> checkedPath, WoWPoint referencePos)
                {
                    if (!Navigator.IsNavigatorLoaded)
                        return true;
                    if (checkedPath.Count == 0 && !TryComputeFollowCheckPath(me.Location, candidate, out checkedPath))
                        return false;
                    return IsSafeDungeonNavigatedPath(
                        me.Location,
                        candidate,
                        referencePos,
                        checkedPath,
                        partial: false,
                        wallDistanceProvider: null,
                        maxHeightDiff: 6.0f);
                }
                bool isLeaderPathSafeWithRef(WoWPoint candidate, WoWPoint referencePos, out IReadOnlyList<WoWPoint> checkedPath)
                {
                    checkedPath = Array.Empty<WoWPoint>();
                    if ((precomputedFollowReachable != null && !precomputedFollowReachable(candidate)) ||
                        !HasSafeDungeonFollowPathToDestination(
                            me.Location, candidate, precomputedIdleWithLevels!, (int)me.Level,
                            leader!.Breadcrumbs, me.MapId, leaderFollowNowUtcMs, precomputedAllowCorridorTrust, out checkedPath))
                        return false;
                    return isLeaderRouteGeometrySafe(candidate, ref checkedPath, referencePos);
                }
                if (isDungeon && leader != null && me.Location.Distance(leaderPos) > settings.HardBacktrackDistance)
                {
                    WoWPoint? preservedFollowCandidate = SquadCoordinatorService.ResolvePreservedRouteNextPoint(
                        leader.PreservedDungeonRoute, me.Location, leaderPos, me.MapId);
                    if (preservedFollowCandidate.HasValue)
                    {
                        precomputedIdleSnapshots = SquadTankBridge.GetIdleHostileUnits(excludeIdleRegeneratingFrayers: true);
                        precomputedIdleWithLevels = precomputedIdleSnapshots.Select(u => (u.Location, (int)u.Level)).ToArray();
                        precomputedIdleHostiles = precomputedIdleSnapshots.Select(u => u.Location).ToArray();
                        precomputedFollowReachable = CreateFollowReachablePredicate(me.Location);
                        precomputedAllowCorridorTrust = IsBreadcrumbOwnerEffectiveTank(leader);
                        precomputedIsLeaderPointSafe = pt => IsSafeDungeonFollowPoint(pt, me.Location, precomputedIdleWithLevels, (int)me.Level);
                        if (precomputedIsLeaderPointSafe(preservedFollowCandidate.Value) &&
                            isLeaderPathSafeWithRef(preservedFollowCandidate.Value, preservedFollowCandidate.Value, out _))
                        {
                            followPos = preservedFollowCandidate.Value;
                            usedPreservedFollowRoute = true;
                        }
                    }
                }
                float stopWithin = isDungeon || leader.IsWaitingForFollower ? 2.5f : 4.0f;
                if (me.Location.Distance(followPos) > stopWithin)
                {
                    if (isDungeon)
                    {
                        var idleUnitSnapshots = precomputedIdleSnapshots ?? SquadTankBridge.GetIdleHostileUnits(excludeIdleRegeneratingFrayers: true);
                        precomputedIdleWithLevels ??= idleUnitSnapshots.Select(u => (u.Location, (int)u.Level)).ToArray();
                        var idleHostilesWithLevels = precomputedIdleWithLevels;
                        var idleHostiles = precomputedIdleHostiles ?? idleUnitSnapshots.Select(u => u.Location).ToArray();
                        IReadOnlyList<WoWPoint> followPathPoints = Array.Empty<WoWPoint>();
                        precomputedFollowReachable ??= CreateFollowReachablePredicate(me.Location);
                        precomputedAllowCorridorTrust = IsBreadcrumbOwnerEffectiveTank(leader);
                        precomputedIsLeaderPointSafe ??= pt => IsSafeDungeonFollowPoint(pt, me.Location, idleHostilesWithLevels, (int)me.Level);
                        Func<WoWPoint, bool> isLeaderPointSafe = precomputedIsLeaderPointSafe;
                        WoWPoint offsetFollowPos = originalFollowPos;
                        bool isLeaderPathSafe(WoWPoint candidate, out IReadOnlyList<WoWPoint> checkedPath) =>
                            isLeaderPathSafeWithRef(
                                candidate,
                                usedPreservedFollowRoute ? candidate : ResolveFollowRouteReferencePos(candidate, leaderPos, offsetFollowPos),
                                out checkedPath);

                        bool isOffsetFollowGeoSafe = usedPreservedFollowRoute ||
                            (IsSafeDungeonBacklinePoint(
                                followPos,
                                leaderPos,
                                Navigator.IsNavigatorLoaded ? Navigator.FindDistanceToWall(followPos, 5f) : 5f,
                                Navigator.IsNavigatorLoaded,
                                maxHeightDiff: 6.0f,
                                minWallDistance: 1.6f) &&
                             TryValidateDungeonNavigatedPath(me.Location, followPos, leaderPos, out _, maxHeightDiff: 6.0f));

                        if (!isOffsetFollowGeoSafe || !isLeaderPointSafe(followPos) || !isLeaderPathSafe(followPos, out followPathPoints))
                        {
                            bool leaderPointSafe = isLeaderPointSafe(leaderPos);
                            WoWPoint fallbackStep = SelectDungeonTankFollowDestination(
                                me.Location,
                                leaderPos,
                                tankInLineOfSight: false,
                                leaderPointSafe,
                                isOffsetFollowGeoSafe ? followPos : WoWPoint.Zero,
                                leader.Breadcrumbs,
                                me.MapId,
                                Navigator.PathPrecision,
                                isLeaderPointSafe,
                                candidate => isLeaderPathSafe(candidate, out _));
                            bool fallbackUsable = fallbackStep != WoWPoint.Zero &&
                                (fallbackStep != leaderPos || leaderPointSafe) &&
                                isLeaderPointSafe(fallbackStep) &&
                                isLeaderPathSafe(fallbackStep, out _);
                            if (fallbackUsable)
                            {
                                followPos = fallbackStep;
                                ResetDungeonFollowHold();
                            }
                            else
                            {
                                if (!isOffsetFollowGeoSafe)
                                {
                                    followPos = leaderPos;
                                    isLeaderPathSafe(followPos, out followPathPoints);
                                }
                                float dLeader = me.Location.Distance(leaderPos);
                                if (!isLeaderRouteGeometrySafe(
                                        followPos,
                                        ref followPathPoints,
                                        usedPreservedFollowRoute ? followPos : ResolveFollowRouteReferencePos(followPos, leaderPos, offsetFollowPos)))
                                {
                                    if (me.Location.Z - leaderPos.Z > 3.5f && followPathPoints.Count > 0)
                                    {
                                        WoWPoint dropStep = SquadDungeonService.ResolvePolylineAdvanceStep(
                                            me.Location,
                                            followPathPoints as WoWPoint[] ?? followPathPoints.ToArray(),
                                            leaderPos,
                                            idleHostiles);
                                        if (dropStep != WoWPoint.Zero &&
                                            isLeaderPointSafe(dropStep) &&
                                            TryStartValidatedDropJump(me, dropStep, "follower-drop"))
                                        {
                                            return RunStatus.Success;
                                        }
                                    }
                                    else if (followPathPoints.Count == 0 &&
                                             me.Location.Z - leaderPos.Z > 1.5f &&
                                             TryAttemptFollowerBreadcrumbDownhillRecovery(
                                                 me,
                                                 leaderPos,
                                                 leader.Breadcrumbs,
                                                 isLeaderPointSafe,
                                                 leaderFollowNowUtcMs,
                                                 leaderFollowNowUtcMs))
                                    {
                                        return RunStatus.Success;
                                    }
                                    ResetDungeonFollowHold();
                                    HoldUnsafeTankFollow(
                                        me,
                                        leader.LeaderName,
                                        dLeader,
                                        "unsafe-follow-geometry",
                                        followPos,
                                        idleUnitSnapshots,
                                        _ => false,
                                        "steep-drop-or-unnavigable");
                                    return RunStatus.Success;
                                }
                                float gatherLimit = leader.MaxPullGatherDistance > 0f
                                    ? MathF.Min(settings.MaxPullGatherDistance, leader.MaxPullGatherDistance)
                                    : settings.MaxPullGatherDistance;
                                if (ShouldHoldUnsafeDungeonFollowPath(
                                    me,
                                    leader.LeaderName,
                                    dLeader,
                                    gatherLimit,
                                    followPos,
                                    isLeaderPointSafe(followPos),
                                    followPathPoints,
                                    idleUnitSnapshots,
                                    idleHostiles,
                                    leaderFollowNowUtcMs))
                                {
                                    if (dLeader > settings.HardBacktrackDistance && !leader.InCombat)
                                    {
                                        string followRegroupReason = SquadCoordinatorService.ResolvePreservedRouteNextPoint(
                                            leader.PreservedDungeonRoute, me.Location, leaderPos, me.MapId) == null
                                            ? "no-preserved-route"
                                            : "follow-blocked-20s";
                                        ReportEntranceRegroupProgressOrRequest(me.Location, leader, settings, followRegroupReason, leaderFollowNowUtcMs);
                                    }
                                    return RunStatus.Success;
                                }
                            }
                        }
                        else
                        {
                            ResetDungeonFollowHold();
                        }
                    }
                    SquadPartySyncService.LogAction("Following " + leader.LeaderName);
                    Navigator.MoveTo(followPos, "Following " + leader.LeaderName);
                }
                else
                {
                    ResetDungeonFollowHold();
                    if (me.IsMoving)
                        WoWMovement.MoveStop();
                }

                return RunStatus.Success;
            }
        }

        private static string ComputeFileHash(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    return string.Empty;
                using var sha = SHA256.Create();
                using var stream = File.OpenRead(path);
                return Convert.ToHexString(sha.ComputeHash(stream));
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    internal enum DungeonTankFollowAction
    {
        Keep,
        Move,
        Stop
    }

    internal enum BacklineMovement
    {
        HoldPosition,
        MoveToSlot
    }
}
