using System;
using System.Collections.Generic;
using System.Linq;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Helpers;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;

namespace CopilotBuddy.Bots.PartyGrind.Logic
{
    /// <summary>
    /// Snapshot of active profile metadata used by <see cref="SquadCoordinatorService"/>.
    /// Kept decoupled from WoW memory so coordinator logic is fully unit-testable.
    /// </summary>
    public sealed class SquadProfileSnapshot
    {
        public string ProfileXmlPath { get; set; } = string.Empty;
        public string ProfileXmlHash { get; set; } = string.Empty;
        public string SubProfileName { get; set; } = string.Empty;
        public int SubProfileMinLevel { get; set; } = 1;
        public int SubProfileMaxLevel { get; set; } = 85;
        /// <summary>Highest MaxLevel of the loaded profile's sub-profiles; 0 when unknown.</summary>
        public int ProfileMaxLevel { get; set; }
        public uint? MapId { get; set; }
        public float HotspotX { get; set; }
        public float HotspotY { get; set; }
        public float HotspotZ { get; set; }
        public uint? TownRallyMapId { get; set; }
        public float TownRallyX { get; set; }
        public float TownRallyY { get; set; }
        public float TownRallyZ { get; set; }
        public float SafeCorpseRallyX { get; set; }
        public float SafeCorpseRallyY { get; set; }
        public float SafeCorpseRallyZ { get; set; }
        public bool HasProfile { get; set; } = true;
    }

    /// <summary>
    /// Authoritative coordinator state machine for PartyGrindBot.
    /// Computes EffectiveSquadMinLevel, synchronized SquadPhase, breadcrumbs, distance hysteresis,
    /// TownRun completion gate, wipe/corpse recovery, and provisioning arbitration.
    /// </summary>
    public sealed class SquadCoordinatorService
    {
        private sealed class MemberHistoryRecord
        {
            public string Name = string.Empty;
            public ulong Guid;
            public SquadRole Role;
            public WoWClass Class;
            public int Level;
            public string LevelSource = string.Empty;
            public (string Source, int Raw)? RejectedLevel;
            public bool Disconnected;
            public bool GraceExpired;
            public float XpPercent;
            public long LastSeenUtcMs;
            public bool NeedsRest;
            public SquadMemberState? LastState;
        }

        private readonly Dictionary<string, MemberHistoryRecord> _history = new Dictionary<string, MemberHistoryRecord>(StringComparer.OrdinalIgnoreCase);
        private readonly DiagnosticThrottle _provisionDiagnostic = new(10000L);
        private readonly Dictionary<string, long> _provisionCooldownUntilMs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private readonly List<SquadBreadcrumb> _breadcrumbs = new List<SquadBreadcrumb>();
        private readonly List<SquadBreadcrumb> _preservedDungeonRoute = new List<SquadBreadcrumb>();
        private SquadDungeonRegroupPhase _dungeonRegroupPhase = SquadDungeonRegroupPhase.Idle;
        private string _dungeonRegroupReason = string.Empty;
        private long _dungeonRegroupPhaseSinceUtcMs;
        private long _dungeonRegroupCooldownUntilUtcMs;
        internal const long DungeonRegroupPhaseTimeoutMs = 45000L;
        internal const long DungeonRegroupCooldownMs = 30000L;
        private const float PreservedRouteSpacingYards = 8f;

        private int? _lastLoggedMinLevel;
        private bool _isWaitingForFollower;
        private bool _isHardBacktracking;
        private long _waitingSinceUtcMs;
        private long _notWaitingSinceUtcMs;
        private long _gatherWaitSinceUtcMs;
        private long _notGatherWaitSinceUtcMs;
        private long _softWaitEscalationSinceUtcMs;
        private bool _isWaitingForFollowerDebounced;
        private bool _isGatherWaitDebounced;

        private const long DistanceDebounceMs = 2000L;
        internal const float PullGatherDistanceHysteresis = 4.0f;
        internal const long SoftWaitToBacktrackEscalationMs = 15000L;

        internal static bool ShouldEscalateDungeonGatherHoldToBacktrack(
            bool notPaused,
            bool isDungeonMode,
            bool anyInCombat,
            bool inLootWindow,
            bool anyDead,
            bool anyResting,
            bool isSoftWaitDebounced,
            bool isGatherWaitDebounced,
            bool isGatherWaitActive,
            float maxFollowerDist,
            float resumeDistance) =>
            notPaused &&
            isDungeonMode &&
            !anyInCombat &&
            !inLootWindow &&
            !anyDead &&
            !anyResting &&
            (isSoftWaitDebounced || (isGatherWaitDebounced && isGatherWaitActive)) &&
            maxFollowerDist > resumeDistance;
        internal const long ActiveRitualProvisionTimeoutMs = 25000L;
        private const long UnreachableCorpseReleaseGraceMs = 5000L;
        private const float MaxResurrectionReach3dDistance = 55f;
        private const float MaxResurrectionVerticalDistance = 25f;

        internal static bool AreAllDeadMembersUnreachableForResurrection(IReadOnlyList<SquadMemberState> rosterStates)
        {
            if (rosterStates == null || rosterStates.Count == 0)
                return false;

            var waitingDead = rosterStates.Where(m => m.IsDead && !m.IsGhost).ToList();
            if (waitingDead.Count == 0)
                return false;

            var livingRessers = rosterStates.Where(m => !m.IsDead && !m.IsGhost && m.CanResurrect).ToList();
            if (livingRessers.Count == 0)
                return false;

            foreach (var dead in waitingDead)
            {
                if (!dead.HasValidMap)
                    return false;
                var deadPos = new WoWPoint(dead.X, dead.Y, dead.Z);
                foreach (var resser in livingRessers)
                {
                    if (!resser.HasValidMap)
                        return false;
                    if (dead.MapId == resser.MapId &&
                        MathF.Abs(dead.Z - resser.Z) <= MaxResurrectionVerticalDistance &&
                        deadPos.Distance(new WoWPoint(resser.X, resser.Y, resser.Z)) <= MaxResurrectionReach3dDistance)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        internal static bool ShouldTriggerUnreachableCorpseRelease(
            bool allDeadMembersUnreachable,
            ref long unreachableSinceUtcMs,
            long nowUtcMs)
        {
            if (!allDeadMembersUnreachable)
            {
                unreachableSinceUtcMs = 0L;
                return false;
            }

            if (unreachableSinceUtcMs <= 0L)
            {
                unreachableSinceUtcMs = nowUtcMs;
                return false;
            }

            return (nowUtcMs - unreachableSinceUtcMs) >= UnreachableCorpseReleaseGraceMs;
        }
        private bool _inTownRun;
        private bool _allTownTasksComplete;
        private bool _inLootWindow;
        private bool _dungeonCompleted;
        private SquadDungeonResetPhase _dungeonResetPhase = SquadDungeonResetPhase.Idle;
        private SquadDungeonResetPhase _lastLoggedResetPhase = SquadDungeonResetPhase.Idle;
        private long _dungeonResetStateSinceUtcMs;
        private long _lastExitingWarnUtcMs;
        private long _dungeonCompletedAtUtcMs;
        private bool _awaitingCompletionLoot;
        private bool _completionLootHoldLogged;
        private long _lastCompletionLootSeenUtcMs;
        private int _resetBaselineGeneration;
        private readonly HashSet<ulong> _dungeonRunParticipants = new();
        internal const long MaxLootWindowResPauseMs = 60000L;
        private long _lootWindowEndsUtcMs;
        private long _lootWindowPausedAtUtcMs;
        private long _lootWindowPausedTotalMs;
        private long _lootWindowHardCappedAtUtcMs;
        private readonly HashSet<string> _hardCappedLootingNames = new(StringComparer.OrdinalIgnoreCase);
        private bool _wasAnyInCombat;
        private bool _combatSawGauntletUnit;
        private bool _combatSawNonGauntletUnit;
        private long _resWaitStartedUtcMs;
        private long _unreachableCorpseWaitStartedUtcMs;
        private string _unreachableCorpseWaitKey = string.Empty;
        private string _resWaitMemberKey = string.Empty;
        private bool _inCorpseRun;
        private bool _migratingZone;
        private string _lastSubProfileKey = string.Empty;
        private uint _lastBreadcrumbMapId;
        private WoWPoint _lastBreadcrumbLivePoint;
        private bool _pausedBreadcrumbsDuringBacktrack;
        private int _breadcrumbGeneration;
        private long _breadcrumbSequence;
        private string _activeProvisioner = string.Empty;
        private string _activeTradeTarget = string.Empty;
        private long _provisionStartedUtcMs;
        private bool _provisionUsedRitualWindow;
        private SquadPhase? _lastLoggedPhase;
        private bool _assignedFood, _assignedDrink, _assignedHealthstone, _assignedDungeonItems;
        private uint _assignedDungeonId;
        private string _townRunRequestedByName = string.Empty;
        private string _townRunRequestReason = string.Empty;
        private long _townRunRequestedUtcMs;
        private readonly Dictionary<string, long> _townRunRequestAckUtcMs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        public bool IsPausedManually { get; set; }
        public string ManualPauseReason { get; set; } = string.Empty;
        public bool IsWaitingForFollower => _isWaitingForFollower;
        public bool IsWaitingForFollowerDebounced => _isWaitingForFollowerDebounced;
        public bool IsHardBacktracking => _isHardBacktracking;
        public float MaxFollowerDistance { get; private set; }

        public void Reset()
        {
            IsPausedManually = false;
            ManualPauseReason = string.Empty;
            _history.Clear();
            _lastLoggedMinLevel = null;
            _provisionCooldownUntilMs.Clear();
            ClearBreadcrumbs();
            _isWaitingForFollower = false;
            _isHardBacktracking = false;
            _waitingSinceUtcMs = 0;
            _notWaitingSinceUtcMs = 0;
            _gatherWaitSinceUtcMs = 0;
            _notGatherWaitSinceUtcMs = 0;
            _softWaitEscalationSinceUtcMs = 0;
            _isWaitingForFollowerDebounced = false;
            _isGatherWaitDebounced = false;
            MaxFollowerDistance = 0f;
            _inTownRun = false;
            _dungeonCompleted = false;
            ResetDungeonResetState();
            _allTownTasksComplete = false;
            _inLootWindow = false;
            _lootWindowEndsUtcMs = 0;
            _lootWindowPausedAtUtcMs = 0;
            _lootWindowPausedTotalMs = 0;
            _lootWindowHardCappedAtUtcMs = 0;
            _hardCappedLootingNames.Clear();
            _wasAnyInCombat = false;
            _combatSawGauntletUnit = false;
            _combatSawNonGauntletUnit = false;
            _resWaitStartedUtcMs = 0;
            _unreachableCorpseWaitStartedUtcMs = 0;
            _unreachableCorpseWaitKey = string.Empty;
            _resWaitMemberKey = string.Empty;
            _inCorpseRun = false;
            _migratingZone = false;
            _lastSubProfileKey = string.Empty;
            _lastBreadcrumbMapId = 0;
            _preservedDungeonRoute.Clear();
            _dungeonRegroupPhase = SquadDungeonRegroupPhase.Idle;
            _dungeonRegroupReason = string.Empty;
            _dungeonRegroupPhaseSinceUtcMs = 0L;
            _dungeonRegroupCooldownUntilUtcMs = 0L;
            _activeProvisioner = string.Empty;
            _activeTradeTarget = string.Empty;
            _provisionStartedUtcMs = 0;
            _provisionUsedRitualWindow = false;
            _assignedFood = _assignedDrink = _assignedHealthstone = _assignedDungeonItems = false;
            _assignedDungeonId = 0;
            _townRunRequestedByName = string.Empty;
            _townRunRequestReason = string.Empty;
            _townRunRequestedUtcMs = 0;
            _townRunRequestAckUtcMs.Clear();
        }

        internal static bool UpdateLootWindowPause(
            bool inLootWindow,
            bool pauseForResurrection,
            bool anyInCombat,
            long nowUtcMs,
            ref long pausedAtUtcMs,
            ref long lootWindowEndsUtcMs,
            ref long pausedTotalMs,
            long maxPauseMs = MaxLootWindowResPauseMs)
        {
            if (!inLootWindow || anyInCombat)
            {
                pausedAtUtcMs = 0;
                pausedTotalMs = 0;
                return false;
            }

            if (pauseForResurrection)
            {
                if (pausedAtUtcMs == 0)
                    pausedAtUtcMs = nowUtcMs;
                if (pausedTotalMs + Math.Max(0L, nowUtcMs - pausedAtUtcMs) < maxPauseMs)
                    return true;
            }

            if (pausedAtUtcMs > 0)
            {
                long remainingBudget = Math.Max(0L, maxPauseMs - pausedTotalMs);
                long delta = Math.Clamp(nowUtcMs - pausedAtUtcMs, 0L, remainingBudget);
                lootWindowEndsUtcMs += delta;
                pausedTotalMs += delta;
                pausedAtUtcMs = 0;
            }

            return false;
        }

        internal static bool ShouldSelectRestingPhase(bool anyNeedsRest, bool pullCommitActive) =>
            anyNeedsRest && !pullCommitActive;

        internal static bool ShouldSkipPostCombatLootWindow(bool sawGauntletUnit, bool sawNonGauntletUnit) =>
            sawGauntletUnit && !sawNonGauntletUnit;

        /// <summary>
        /// Evaluates one coordinator tick using purely provided inputs and returns the broadcastable
        /// <see cref="SquadLeaderState"/>.
        /// </summary>
        public SquadLeaderState EvaluateTick(
            SquadSettings settings,
            SquadMemberState leaderLocal,
            IReadOnlyList<SquadConnectedMemberSnapshot> connectedClients,
            SquadProfileSnapshot profile,
            ulong focusTargetGuid,
            ulong secondaryTargetGuid,
            long pullStartedUtcMs,
            float leaderFacing,
            long nowUtcMs,
            float? effectiveProfileLevelHint = null,
            Func<int, SquadProfileSnapshot>? resolveProfile = null,
            SquadTownRunRequest? localTownRunRequest = null,
            SquadDungeonSnapshot? dungeon = null,
            int instanceResetGeneration = 0,
            int hourlyInstancesRunCount = 0,
            int lockoutRemainingSeconds = 0,
            Func<int, SquadDungeonSnapshot>? resolveDungeon = null,
            bool? combatTickGauntletOnly = null,
            bool leaderIsFalling = false)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (leaderLocal == null) throw new ArgumentNullException(nameof(leaderLocal));
            profile ??= new SquadProfileSnapshot { HasProfile = false };
            bool isDungeonMode = settings.BotMode == SquadBotMode.Dungeon;

            // 1. Merge coordinator + connected clients into roster and update level history.
            var rosterStates = new List<SquadMemberState>(1 + connectedClients.Count) { leaderLocal };
            var connectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(leaderLocal.CharacterName))
            {
                connectedNames.Add(leaderLocal.CharacterName.Trim());
                UpsertHistory(leaderLocal, "local", nowUtcMs);
            }

            var assignments = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var roles = new Dictionary<string, SquadRole>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(leaderLocal.CharacterName))
                roles[leaderLocal.CharacterName.Trim()] = leaderLocal.Role;

            foreach (var snap in connectedClients)
            {
                if (string.IsNullOrWhiteSpace(snap.CharacterName))
                    continue;
                string name = snap.CharacterName.Trim();
                assignments[name] = snap.SlotIndex;

                var state = snap.LatestState ?? new SquadMemberState
                {
                    CharacterName = name,
                    Guid = snap.Handshake.Guid,
                    Class = snap.Handshake.Class,
                    Role = snap.Handshake.Role,
                    Level = snap.Handshake.Level,
                    HasValidMap = false
                };

                roles[name] = state.Role;
                if (snap.IsConnected)
                {
                    connectedNames.Add(name);
                    rosterStates.Add(state);
                    UpsertHistory(state, snap.LatestState == null ? "handshake" : "telemetry", nowUtcMs, snap.Handshake.Level);
                    if (snap.LatestState == null) _history[name].LastState = null;
                }
            }

            // 2. Compute EffectiveSquadMinLevel (including recently disconnected members within DisconnectGraceSeconds).
            long graceMs = Math.Max(0, settings.DisconnectGraceSeconds) * 1000L;
            foreach (var rec in _history.Values.Where(r => !r.Disconnected && !connectedNames.Contains(r.Name)))
            {
                rec.Disconnected = true;
                Logging.WriteDebug("[PartyGrind Level] Disconnected member={0} guid={1} confirmed={2} graceMs={3}",
                    rec.Name, rec.Guid, rec.Level, graceMs);
            }
            foreach (var rec in _history.Values.Where(r => r.Disconnected && !r.GraceExpired && nowUtcMs - r.LastSeenUtcMs > graceMs))
            {
                Logging.WriteDebug("[PartyGrind Level] Grace expired member={0} guid={1} confirmed={2}", rec.Name, rec.Guid, rec.Level);
                rec.GraceExpired = true;
                rec.LastState = null;
                rec.NeedsRest = false;
            }
            var lowest = _history.Values.Where(r => !r.GraceExpired && r.Level > 0)
                .OrderBy(r => r.Level).ThenBy(r => r.XpPercent).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            int effectiveMinLevel = lowest?.Level ?? 0;
            string lowestName = lowest?.Name ?? string.Empty;
            float lowestXpPct = lowest?.XpPercent ?? 0f;
            if (_lastLoggedMinLevel != effectiveMinLevel)
            {
                Logging.WriteDebug("[PartyGrind Level] Profile minimum {0} -> {1} member={2} guid={3} source={4} inGrace={5}",
                    _lastLoggedMinLevel, effectiveMinLevel, lowestName, lowest?.Guid, lowest?.LevelSource, lowest?.Disconnected);
                _lastLoggedMinLevel = effectiveMinLevel;
            }

            var telemetryNames = new HashSet<string>(
                connectedClients.Where(s => s.IsConnected && s.LatestState != null).Select(s => s.CharacterName.Trim()),
                StringComparer.OrdinalIgnoreCase);
            telemetryNames.Add(leaderLocal.CharacterName.Trim());
            rosterStates.RemoveAll(m => !telemetryNames.Contains(m.CharacterName.Trim()));
            if (effectiveMinLevel > 0 && resolveProfile != null) profile = resolveProfile(effectiveMinLevel);
            if (isDungeonMode && resolveDungeon != null) dungeon = resolveDungeon(effectiveMinLevel);

            // The squad grinds until its lowest member passes the highest level range of the
            // loaded profile. Any member above that range keeps grinding with the squad
            // instead of being dropped from the profile. An unknown profile maximum never
            // ends the session: the sub-profile stays loaded and the squad keeps grinding.
            // The cap is only meaningful once every expected member has reported a level:
            // a member that is still missing could be the lowest one and keep the squad below
            // the maximum, so an incomplete roster is treated as unknown and never caps.
            var reportedLevelNames = new HashSet<string>(
                _history.Values.Where(r => !r.GraceExpired && r.Level > 0).Select(r => r.Name),
                StringComparer.OrdinalIgnoreCase);
            bool awaitingExpectedMember = settings.GetExpectedMemberNames()
                .Any(n => !reportedLevelNames.Contains(n));
            int profileMaxLevel = profile.ProfileMaxLevel;

            // Detect sub-profile transition -> MigratingZone.
            if (isDungeonMode)
            {
                _migratingZone = false;
            }
            else if (profile.HasProfile && profile.MapId.HasValue)
            {
                string subProfileKey = $"{profile.ProfileXmlPath}|{profile.ProfileXmlHash}|{profile.SubProfileName}|{profile.SubProfileMinLevel}|{profile.SubProfileMaxLevel}|{profile.MapId.Value}";
                if (!string.IsNullOrEmpty(_lastSubProfileKey) &&
                    !string.Equals(_lastSubProfileKey, subProfileKey, StringComparison.Ordinal))
                {
                    _migratingZone = true;
                    ClearBreadcrumbs();
                }
                _lastSubProfileKey = subProfileKey;
            }

            // 3. Evaluate distance hysteresis to living connected members on the same map before updating breadcrumbs.
            var leaderPoint = new WoWPoint(leaderLocal.X, leaderLocal.Y, leaderLocal.Z);
            float maxFollowerDist = 0f;
            foreach (var m in rosterStates)
            {
                if (string.Equals(m.CharacterName, leaderLocal.CharacterName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (m.IsDead || m.IsGhost || m.MapId != leaderLocal.MapId)
                    continue;
                float d = leaderPoint.Distance(new WoWPoint(m.X, m.Y, m.Z));
                if (d > maxFollowerDist)
                    maxFollowerDist = d;
            }

            if (!_isWaitingForFollower && maxFollowerDist > settings.SoftWaitDistance)
                _isWaitingForFollower = true;
            else if (_isWaitingForFollower && maxFollowerDist <= settings.ResumeDistance)
                _isWaitingForFollower = false;

            if (!_isHardBacktracking && maxFollowerDist > settings.HardBacktrackDistance)
                _isHardBacktracking = true;
            else if (_isHardBacktracking && maxFollowerDist <= settings.ResumeDistance)
                _isHardBacktracking = false;

            // 4. Record movement breadcrumbs while alive/un-ghosted and not backtracking
            // so dungeon corridors remain monotonic even across long curved wings.
            bool leaderDeadOrGhost = leaderLocal.IsDead || leaderLocal.IsGhost;
            UpdateBreadcrumbs(
                leaderLocal.MapId,
                leaderLocal.X,
                leaderLocal.Y,
                leaderLocal.Z,
                nowUtcMs,
                isDungeonMode,
                leaderDeadOrGhost,
                allowAppend: !_isHardBacktracking,
                hasValidMap: leaderLocal.HasValidMap,
                isFalling: leaderIsFalling);

            MaxFollowerDistance = maxFollowerDist;
            bool rawWaiting = maxFollowerDist > settings.SoftWaitDistance;
            bool rawResume = maxFollowerDist <= settings.ResumeDistance;
            if (rawWaiting)
            {
                if (_waitingSinceUtcMs == 0)
                    _waitingSinceUtcMs = nowUtcMs;
                _notWaitingSinceUtcMs = 0;
                if (nowUtcMs - _waitingSinceUtcMs >= DistanceDebounceMs)
                    _isWaitingForFollowerDebounced = true;
            }
            else if (rawResume)
            {
                if (_notWaitingSinceUtcMs == 0)
                    _notWaitingSinceUtcMs = nowUtcMs;
                _waitingSinceUtcMs = 0;
                if (nowUtcMs - _notWaitingSinceUtcMs >= DistanceDebounceMs)
                    _isWaitingForFollowerDebounced = false;
            }
            else
            {
                _waitingSinceUtcMs = 0;
                _notWaitingSinceUtcMs = 0;
            }

            bool rawGatherWait = isDungeonMode &&
                settings.MaxPullGatherDistance > 0f &&
                maxFollowerDist > settings.MaxPullGatherDistance + PullGatherDistanceHysteresis;
            bool rawGatherResume = !isDungeonMode ||
                settings.MaxPullGatherDistance <= 0f ||
                maxFollowerDist <= MathF.Max(settings.ResumeDistance, settings.MaxPullGatherDistance);
            if (rawGatherWait)
            {
                if (_gatherWaitSinceUtcMs == 0)
                    _gatherWaitSinceUtcMs = nowUtcMs;
                _notGatherWaitSinceUtcMs = 0;
                if (nowUtcMs - _gatherWaitSinceUtcMs >= DistanceDebounceMs)
                    _isGatherWaitDebounced = true;
            }
            else if (rawGatherResume)
            {
                if (_notGatherWaitSinceUtcMs == 0)
                    _notGatherWaitSinceUtcMs = nowUtcMs;
                _gatherWaitSinceUtcMs = 0;
                if (nowUtcMs - _notGatherWaitSinceUtcMs >= DistanceDebounceMs)
                    _isGatherWaitDebounced = false;
            }
            else
            {
                _gatherWaitSinceUtcMs = 0;
                _notGatherWaitSinceUtcMs = 0;
            }

            // 5. Evaluate combat, death/resurrection, looting, resting, provisioning, town run.
            bool anyInCombat = rosterStates.Any(m => SquadPrePullCrowdControl.CountsAsActiveCombat(m.IsInCombat, m.PrePullCcTargetGuid));
            bool anyDeadForEscalation = rosterStates.Any(m => m.IsDead || m.IsGhost);
            bool anyRestingForEscalation = rosterStates.Any(m => m.NeedsRest);
            if (ShouldEscalateDungeonGatherHoldToBacktrack(
                    !IsPausedManually,
                    isDungeonMode,
                    anyInCombat,
                    _inLootWindow,
                    anyDeadForEscalation,
                    anyRestingForEscalation,
                    _isWaitingForFollowerDebounced,
                    _isGatherWaitDebounced,
                    rawGatherWait,
                    maxFollowerDist,
                    settings.ResumeDistance))
            {
                if (_softWaitEscalationSinceUtcMs == 0)
                    _softWaitEscalationSinceUtcMs = nowUtcMs;
                else if (!_isHardBacktracking && nowUtcMs - _softWaitEscalationSinceUtcMs >= SoftWaitToBacktrackEscalationMs)
                    _isHardBacktracking = true;
            }
            else
            {
                _softWaitEscalationSinceUtcMs = 0;
            }
            bool anyDead = rosterStates.Any(m => m.IsDead || m.IsGhost);
            bool allDead = rosterStates.Count > 0 && rosterStates.All(m => m.IsDead || m.IsGhost);
            bool hasLivingResCapable = rosterStates.Any(m =>
                !m.IsDead && !m.IsGhost &&
                m.CanResurrect);
            // A connected member that has not reported telemetry is unknown, not dead and
            // not proof that nobody can resurrect. Do not act on an incomplete roster.
            bool rosterIncomplete = connectedClients.Any(s => s.IsConnected &&
                s.LatestState == null && !string.IsNullOrWhiteSpace(s.CharacterName));

            // Level cap: the squad has finished the profile only when its lowest member passed
            // the profile maximum and every expected member reported a level. A missing or
            // not-yet-reporting member is unknown, so the cap stays false until all of them
            // are accounted for instead of ending the session on a partial roster.
            bool levelCapReached = !isDungeonMode && profile.HasProfile && profileMaxLevel > 0 &&
                !rosterIncomplete && !awaitingExpectedMember &&
                effectiveMinLevel > profileMaxLevel;

            if (anyInCombat)
            {
                if (!isDungeonMode || combatTickGauntletOnly == false)
                    _combatSawNonGauntletUnit = true;
                else if (combatTickGauntletOnly == true)
                    _combatSawGauntletUnit = true;
            }

            if (_wasAnyInCombat && !anyInCombat && !allDead)
            {
                if (!ShouldSkipPostCombatLootWindow(_combatSawGauntletUnit, _combatSawNonGauntletUnit))
                {
                    _inLootWindow = true;
                    _lootWindowEndsUtcMs = nowUtcMs + Math.Max(1, settings.MaxLootWindowSeconds) * 1000L;
                    _lootWindowPausedAtUtcMs = 0;
                    _lootWindowPausedTotalMs = 0;
                    _lootWindowHardCappedAtUtcMs = 0;
                    _hardCappedLootingNames.Clear();
                }
            }
            if (!anyInCombat)
            {
                _combatSawGauntletUnit = false;
                _combatSawNonGauntletUnit = false;
            }
            if (anyInCombat)
            {
                _lootWindowPausedAtUtcMs = 0;
                _lootWindowPausedTotalMs = 0;
                _lootWindowHardCappedAtUtcMs = 0;
                _hardCappedLootingNames.Clear();
            }
            _wasAnyInCombat = anyInCombat;

            if (_inLootWindow)
            {
                bool pauseLootForRes = anyDead && !anyInCombat && !_inCorpseRun;
                bool lootWindowPaused = UpdateLootWindowPause(
                    _inLootWindow,
                    pauseLootForRes,
                    anyInCombat,
                    nowUtcMs,
                    ref _lootWindowPausedAtUtcMs,
                    ref _lootWindowEndsUtcMs,
                    ref _lootWindowPausedTotalMs);
                bool anyLooting = rosterStates.Any(m => m.IsLooting);
                bool hardCapReached = !lootWindowPaused && nowUtcMs >= (_lootWindowEndsUtcMs + 4000L);
                if (anyInCombat || (!lootWindowPaused && ((!anyLooting && nowUtcMs >= _lootWindowEndsUtcMs) || hardCapReached)))
                {
                    _inLootWindow = false;
                    _lootWindowPausedAtUtcMs = 0;
                    _lootWindowPausedTotalMs = 0;
                    if (hardCapReached && !anyInCombat && anyLooting)
                    {
                        _lootWindowHardCappedAtUtcMs = nowUtcMs;
                        _hardCappedLootingNames.Clear();
                        foreach (var m in rosterStates)
                        {
                            if (m.IsLooting && !string.IsNullOrWhiteSpace(m.CharacterName))
                                _hardCappedLootingNames.Add(m.CharacterName.Trim());
                        }
                    }
                }
            }

            string? deadMemberKey = !anyInCombat
                ? rosterStates.Where(m => m.IsDead || m.IsGhost)
                    .OrderBy(m => m.CharacterName, StringComparer.OrdinalIgnoreCase)
                    .Select(m => $"{m.CharacterName?.Trim()}|{m.Guid}")
                    .FirstOrDefault()
                : null;

            if (deadMemberKey != null)
            {
                if (string.IsNullOrEmpty(_resWaitMemberKey))
                {
                    _resWaitStartedUtcMs = nowUtcMs;
                    _resWaitMemberKey = deadMemberKey;
                }
            }
            else if (!anyDead)
            {
                _resWaitStartedUtcMs = 0;
                _unreachableCorpseWaitStartedUtcMs = 0;
                _unreachableCorpseWaitKey = string.Empty;
                _resWaitMemberKey = string.Empty;
                _inCorpseRun = false;
            }

            bool allDeadMembersUnreachable = isDungeonMode && anyDead && !allDead && !anyInCombat && !rosterIncomplete &&
                AreAllDeadMembersUnreachableForResurrection(rosterStates);

            string currentUnreachableKey = allDeadMembersUnreachable
                ? string.Join(",", rosterStates
                    .Where(m => m.IsDead && !m.IsGhost)
                    .OrderBy(m => m.CharacterName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(m => m.Guid)
                    .Select(m => $"{m.CharacterName?.Trim()}|{m.Guid}"))
                : string.Empty;
            bool regularResTimeoutExceeded = _resWaitStartedUtcMs > 0 &&
                (nowUtcMs - _resWaitStartedUtcMs) >= Math.Max(5, settings.WaitForPartyRessSeconds) * 1000L;
            if (!string.Equals(currentUnreachableKey, _unreachableCorpseWaitKey, StringComparison.Ordinal))
            {
                _unreachableCorpseWaitKey = currentUnreachableKey;
                _unreachableCorpseWaitStartedUtcMs = 0L;
                if (_inCorpseRun && !allDead && hasLivingResCapable && !regularResTimeoutExceeded)
                    _inCorpseRun = false;
            }

            bool unreachableRessTimeoutExceeded = ShouldTriggerUnreachableCorpseRelease(
                allDeadMembersUnreachable, ref _unreachableCorpseWaitStartedUtcMs, nowUtcMs);

            bool resTimeoutExceeded = unreachableRessTimeoutExceeded || regularResTimeoutExceeded;

            if (!rosterIncomplete &&
                (allDead || (anyDead && !hasLivingResCapable && !anyInCombat) || resTimeoutExceeded))
            {
                _inCorpseRun = true;
            }

            // Check migration completion
            if (_migratingZone)
            {
                var hotspot = new WoWPoint(profile.HotspotX, profile.HotspotY, profile.HotspotZ);
                bool allArrived = !rosterIncomplete &&
                    profile.MapId.HasValue &&
                    rosterStates.Where(m => !m.IsDead && !m.IsGhost).All(m =>
                        m.HasValidMap &&
                        m.MapId == profile.MapId.Value &&
                        new WoWPoint(m.X, m.Y, m.Z).Distance(hotspot) <= settings.SoftWaitDistance);

                if (allArrived)
                    _migratingZone = false;
            }

            // Evaluate per-member rest hysteresis.
            bool anyNeedsRest = false;
            foreach (var m in rosterStates)
            {
                if (m.IsDead || m.IsGhost)
                    continue;
                string key = m.CharacterName?.Trim() ?? string.Empty;
                bool wasResting = !string.IsNullOrEmpty(key) && _history.TryGetValue(key, out var rec) && rec.NeedsRest;
                bool isDruid = m.Class == WoWClass.Druid;
                bool usesMana = m.PowerType == WoWPowerType.Mana || isDruid;
                float powerPct = isDruid ? m.ManaPercent : m.PowerPercent;
                bool evaluated = EvaluateRestHysteresis(wasResting, m.HealthPercent, powerPct, usesMana, settings);
                bool combinedRest = evaluated || m.NeedsRest;
                if (!string.IsNullOrEmpty(key) && _history.TryGetValue(key, out var histRec))
                    histRec.NeedsRest = combinedRest;
                if (combinedRest)
                    anyNeedsRest = true;
            }

            // Evaluate TownRun trigger & completion gate. A member announcement
            // (TownRunRequested) is the explicit "idę do miasta" signal and always starts a
            // group run; the per-member Needs* flags are the automatic trigger and only
            // apply while SyncTownRuns is enabled.
            var townRally = new WoWPoint(profile.TownRallyX, profile.TownRallyY, profile.TownRallyZ);
            SquadTownRunRequest? townRequest = ResolveTownRunRequest(connectedClients, localTownRunRequest);
            bool anyInsideDungeon = isDungeonMode && (dungeon?.IsInsideDungeon == true || rosterStates.Any(m => m.IsInsideDungeon));

            bool anyPendingCompletionLoot = isDungeonMode && anyInsideDungeon && !anyInCombat && !anyDead &&
                HasAnyPendingCompletionLoot(rosterStates);
            if (anyPendingCompletionLoot)
                _lastCompletionLootSeenUtcMs = nowUtcMs;
            long msSinceLastCompletionLoot = _lastCompletionLootSeenUtcMs > 0
                ? Math.Max(0L, nowUtcMs - _lastCompletionLootSeenUtcMs)
                : long.MaxValue;
            long completionElapsedMs = _dungeonCompletedAtUtcMs > 0
                ? Math.Max(0L, nowUtcMs - _dungeonCompletedAtUtcMs)
                : 0L;
            bool holdCompletionLoot = ShouldHoldCompletionExit(
                anyInsideDungeon && (_dungeonCompleted || dungeon?.IsDungeonComplete == true || dungeon?.ResetPendingOutside == true),
                anyPendingCompletionLoot,
                msSinceLastCompletionLoot,
                completionElapsedMs,
                settings.DungeonCompletionLootGraceSeconds,
                settings.DungeonCompletionLootMaxSeconds);
            _awaitingCompletionLoot = holdCompletionLoot;
            if (holdCompletionLoot && !_completionLootHoldLogged)
            {
                _completionLootHoldLogged = true;
                Logging.Write("[PartyGrind Dungeon] Dungeon complete: holding exit for completion loot (grace={0}s, cap={1}s).",
                    settings.DungeonCompletionLootGraceSeconds, settings.DungeonCompletionLootMaxSeconds);
                SquadPartySyncService.MarkActivity();
            }
            else if (!holdCompletionLoot && _completionLootHoldLogged)
            {
                _completionLootHoldLogged = false;
                Logging.Write("[PartyGrind Dungeon] Completion loot wait over: {0}",
                    anyPendingCompletionLoot ? "cap reached, exiting with loot pending" : "loot collected, exiting");
                SquadPartySyncService.MarkActivity();
            }

            EvaluateDungeonResetState(
                isDungeonMode,
                anyInCombat,
                anyDead,
                anyInsideDungeon,
                leaderLocal,
                rosterStates,
                connectedClients,
                dungeon,
                instanceResetGeneration,
                nowUtcMs,
                holdCompletionLoot);

            if (!_inTownRun)
            {
                bool anyNeedsTown = rosterStates.Any(m =>
                    !m.IsDead && !m.IsGhost && HasTownNeed(m));
                bool anyNeedsRepair = rosterStates.Any(m =>
                    !m.IsDead && !m.IsGhost && m.NeedsRepair);
                bool allowInDungeonRequest = IsManualOrRepairDungeonRequest(townRequest);
                bool canStartTownRun = ShouldAllowDungeonTownRun(
                    isDungeonMode,
                    settings.DungeonEntryMode,
                    isDungeonMode && anyInsideDungeon
                        ? (dungeon == null || dungeon.HasRandomPartyMembers)
                        : dungeon?.HasRandomPartyMembers == true,
                    anyInsideDungeon,
                    anyInCombat,
                    anyDead,
                    _dungeonResetPhase,
                    _dungeonCompleted,
                    _awaitingCompletionLoot,
                    settings.SyncTownRuns && anyNeedsRepair,
                    allowInDungeonRequest);
                if (canStartTownRun &&
                    ((anyInsideDungeon ? allowInDungeonRequest : townRequest != null) ||
                     (settings.SyncTownRuns && (anyInsideDungeon ? anyNeedsRepair : anyNeedsTown))))
                {
                    _inTownRun = true;
                    _allTownTasksComplete = false;
                    if (townRequest != null)
                    {
                        _townRunRequestedByName = townRequest.CharacterName;
                        _townRunRequestReason = townRequest.Reason;
                        _townRunRequestedUtcMs = townRequest.RequestedUtcMs;
                        // Consume every pending announcement, including older ones, so a
                        // superseded request cannot resurface after the run finishes.
                        AckAllTownRunRequests(connectedClients, localTownRunRequest);
                    }
                    else
                    {
                        _townRunRequestedByName = string.Empty;
                        _townRunRequestReason = string.Empty;
                        _townRunRequestedUtcMs = 0;
                    }
                }
            }
            else
            {
                // A second member may announce while the run is already active: keep the
                // newest announcement visible without restarting the run.
                if (townRequest != null)
                {
                    AckAllTownRunRequests(connectedClients, localTownRunRequest);
                    _townRunRequestedByName = townRequest.CharacterName;
                    _townRunRequestReason = townRequest.Reason;
                    _townRunRequestedUtcMs = townRequest.RequestedUtcMs;
                }

                // Completion must account for every connected participant, including a
                // reconnecting member that has not yet sent a telemetry sample.
                var townParticipants = new List<SquadMemberState>(1 + connectedClients.Count) { leaderLocal };
                foreach (var snap in connectedClients.Where(s => s.IsConnected && !string.IsNullOrWhiteSpace(s.CharacterName)))
                {
                    townParticipants.Add(snap.LatestState ?? new SquadMemberState
                    {
                        CharacterName = snap.CharacterName.Trim(),
                        Guid = snap.Handshake.Guid,
                        Class = snap.Handshake.Class,
                        Role = snap.Handshake.Role,
                        Level = snap.Handshake.Level
                    });
                }
                bool pendingTelemetry = connectedClients.Any(s => s.IsConnected && s.LatestState == null &&
                    !string.IsNullOrWhiteSpace(s.CharacterName));
                bool anyStillHasNeed = townParticipants.Any(m => HasTownNeed(m));
                bool allDoneAndAtRally = !pendingTelemetry && townParticipants.Count > 0 && townParticipants.All(m =>
                    m.TownTasksComplete &&
                    (!profile.TownRallyMapId.HasValue || m.MapId == profile.TownRallyMapId.Value) &&
                    new WoWPoint(m.X, m.Y, m.Z).Distance2D(townRally) <= 20.0f);

                if (!anyInCombat && !anyDead && allDoneAndAtRally && !anyStillHasNeed)
                {
                    _allTownTasksComplete = true;
                    _inTownRun = false;
                    _townRunRequestedByName = string.Empty;
                    _townRunRequestReason = string.Empty;
                    _townRunRequestedUtcMs = 0;
                }
                else
                {
                    _allTownTasksComplete = false;
                }
            }

            bool pullCommitActive = SquadContext.IsActivePullCommit(nowUtcMs);
            if (anyInCombat || anyDead || _inTownRun || _migratingZone || _dungeonResetPhase != SquadDungeonResetPhase.Idle)
            {
                if (!string.IsNullOrEmpty(_activeProvisioner))
                {
                    Logging.WriteDebug("[PartyGrind Provision] Cleared '{0}' (combat/death/town/rest/migration)",
                        _activeProvisioner);
                    SquadPartySyncService.MarkActivity();
                }
                ClearProvisioning();
            }
            else if (!pullCommitActive || !string.IsNullOrEmpty(_activeProvisioner))
            {
                bool recentLootHardCap = _lootWindowHardCappedAtUtcMs > 0 && nowUtcMs - _lootWindowHardCappedAtUtcMs < 15000L;
                if (!recentLootHardCap)
                {
                    _hardCappedLootingNames.Clear();
                }
                else if (_hardCappedLootingNames.Count > 0)
                {
                    _hardCappedLootingNames.RemoveWhere(name => !rosterStates.Any(m =>
                        m.IsLooting && string.Equals((m.CharacterName ?? string.Empty).Trim(), name, StringComparison.OrdinalIgnoreCase)));
                }
                bool lootClear = !_inLootWindow && !rosterStates.Any(m =>
                    m.IsLooting && (!recentLootHardCap || !_hardCappedLootingNames.Contains((m.CharacterName ?? string.Empty).Trim())));
                EvaluateProvisioningArbitration(
                    settings,
                    rosterStates,
                    nowUtcMs,
                    dungeon?.HasRandomPartyMembers != true,
                    isDungeonMode,
                    dungeon?.ActiveDungeonId ?? 0U,
                    dungeon?.EffectiveTankGuid ?? (settings.Role == SquadRole.TankLeader ? leaderLocal.Guid : 0UL),
                    lootClear,
                    anyInsideDungeon,
                    anyInsideDungeon && leaderLocal.IsInsideDungeon && leaderLocal.HasValidMap ? leaderLocal.MapId : (uint?)null,
                    allowNewAssignment: !pullCommitActive);
            }

            SquadPhase phase;
            string pauseReason = string.Empty;
            if (IsPausedManually)
            {
                phase = SquadPhase.Paused;
                pauseReason = ManualPauseReason;
            }
            else if (!anyInCombat && !anyDead && !anyInsideDungeon && rosterStates.Any(m => !string.IsNullOrEmpty(m.TownBlockedReason)))
            {
                // Keep the town block pending, but never let it suppress combat or
                // death recovery that must be resolved first.
                phase = SquadPhase.Paused;
                pauseReason = rosterStates.First(m => !string.IsNullOrEmpty(m.TownBlockedReason)).TownBlockedReason;
            }
            else if (!isDungeonMode && !profile.HasProfile)
            {
                phase = SquadPhase.Initializing;
            }
            else if (_inCorpseRun && anyDead)
            {
                phase = SquadPhase.CorpseRun;
            }
            else if (anyDead && !anyInCombat)
            {
                phase = SquadPhase.WaitingResurrection;
            }
            else if (isDungeonMode)
            {
                if (anyInCombat)
                {
                    phase = SquadPhase.DungeonClearing;
                }
                else if (_dungeonResetPhase == SquadDungeonResetPhase.Exiting ||
                         (anyInsideDungeon && _dungeonCompleted && !_inLootWindow))
                {
                    if (_awaitingCompletionLoot)
                    {
                        if (_dungeonResetPhase != SquadDungeonResetPhase.Completed)
                        {
                            _dungeonResetPhase = SquadDungeonResetPhase.Completed;
                            _dungeonResetStateSinceUtcMs = nowUtcMs;
                            _lastExitingWarnUtcMs = 0;
                        }
                        phase = SquadPhase.Looting;
                    }
                    else
                    {
                        phase = SquadPhase.DungeonCompleteExit;
                    }
                }
                else if (_dungeonResetPhase is SquadDungeonResetPhase.Disbanding or SquadDungeonResetPhase.Resetting or SquadDungeonResetPhase.Reinviting)
                {
                    phase = settings.DungeonEntryMode == SquadDungeonEntryMode.WalkInPortalFarm
                        ? SquadPhase.DungeonTravelToPortal
                        : SquadPhase.DungeonQueueing;
                }
                else if (_inLootWindow && (settings.DungeonLootMode == SquadDungeonLootMode.AllTrashAndBosses || _dungeonCompleted))
                {
                    phase = SquadPhase.Looting;
                }
                else if (_awaitingCompletionLoot)
                {
                    phase = SquadPhase.Looting;
                }
                else if (!string.IsNullOrEmpty(_activeProvisioner) &&
                         !pullCommitActive &&
                         (_assignedDungeonItems || _assignedHealthstone || dungeon?.HasRandomPartyMembers != true))
                {
                    phase = SquadPhase.Provisioning;
                }
                else if (anyInsideDungeon && _inTownRun &&
                         settings.DungeonEntryMode != SquadDungeonEntryMode.WalkInPortalFarm &&
                         dungeon != null &&
                         !dungeon.HasRandomPartyMembers &&
                         !_dungeonCompleted &&
                         !_awaitingCompletionLoot)
                {
                    phase = SquadPhase.TownRun;
                }
                else if (ShouldSelectRestingPhase(anyNeedsRest, pullCommitActive))
                {
                    phase = SquadPhase.Resting;
                }
                else if (!anyInsideDungeon && _inTownRun)
                {
                    phase = SquadPhase.TownRun;
                }
                else if (!anyInsideDungeon && lockoutRemainingSeconds > 0 && settings.DungeonEntryMode == SquadDungeonEntryMode.WalkInPortalFarm)
                {
                    phase = SquadPhase.DungeonLockoutWait;
                }
                else if (anyInsideDungeon)
                {
                    phase = SquadPhase.DungeonClearing;
                }
                else if (settings.DungeonEntryMode == SquadDungeonEntryMode.WalkInPortalFarm)
                {
                    phase = SquadPhase.DungeonTravelToPortal;
                }
                else
                {
                    phase = SquadPhase.DungeonQueueing;
                }
            }
            else if (anyInCombat)
            {
                phase = _migratingZone ? SquadPhase.MigratingZone : SquadPhase.Grinding;
            }
            else if (_migratingZone)
            {
                phase = SquadPhase.MigratingZone;
            }
            else if (_inLootWindow)
            {
                // Only the bounded loot window drives this phase; a stale follower
                // IsLooting flag must not keep the squad in Looting after its hard cap.
                phase = SquadPhase.Looting;
            }
            else if (!string.IsNullOrEmpty(_activeProvisioner))
            {
                phase = SquadPhase.Provisioning;
            }
            else if (ShouldSelectRestingPhase(anyNeedsRest, pullCommitActive))
            {
                phase = SquadPhase.Resting;
            }
            else if (_inTownRun)
            {
                phase = SquadPhase.TownRun;
            }
            else
            {
                phase = SquadPhase.Grinding;
            }

            if (_lastLoggedPhase != phase)
            {
                Logging.WriteDebug("[PartyGrind Phase] {0} -> {1} (provisioner='{2}', target='{3}', pause='{4}')",
                    _lastLoggedPhase?.ToString() ?? "init", phase, _activeProvisioner, _activeTradeTarget, pauseReason);
                if (phase is SquadPhase.CorpseRun or SquadPhase.WaitingResurrection)
                    Styx.Logic.Pathing.Navigator.StuckHandler?.Reset();
                SquadPartySyncService.MarkActivity();
                _lastLoggedPhase = phase;
            }

            bool anyNeedsEntranceRegroup = rosterStates.Any(m => !m.IsDead && !m.IsGhost && m.NeedsEntranceRegroup);
            string requestedRegroupReason = rosterStates
                .FirstOrDefault(m => !m.IsDead && !m.IsGhost && m.NeedsEntranceRegroup && !string.IsNullOrEmpty(m.EntranceRegroupReason))
                ?.EntranceRegroupReason ?? _dungeonRegroupReason;
            uint? regroupMapId = dungeon?.ActiveDungeonMapId;
            var aliveRoster = rosterStates.Where(m => !m.IsDead && !m.IsGhost).ToList();
            bool allAliveHaveValidMap = aliveRoster.Count > 0 && aliveRoster.All(m => m.HasValidMap);
            bool allAliveOutsideDungeon = allAliveHaveValidMap && aliveRoster.All(m =>
                regroupMapId.HasValue ? m.MapId != regroupMapId.Value : !m.IsInsideDungeon);
            bool allAliveInsideDungeon = allAliveHaveValidMap && aliveRoster.All(m =>
                regroupMapId.HasValue ? m.MapId == regroupMapId.Value : m.IsInsideDungeon);
            bool hasAnyAliveInsideDungeon = aliveRoster.Any(m =>
                m.HasValidMap && (regroupMapId.HasValue ? m.MapId == regroupMapId.Value : m.IsInsideDungeon));
            var (nextRegroupPhase, clearRegroupRoutes, setRegroupCooldown, nextRegroupReason) =
                EvaluateDungeonEntranceRegroupPhase(
                    _dungeonRegroupPhase,
                    _dungeonRegroupPhaseSinceUtcMs,
                    _dungeonRegroupCooldownUntilUtcMs,
                    nowUtcMs,
                    isDungeonMode,
                    settings.DungeonEntryMode,
                    _dungeonResetPhase != SquadDungeonResetPhase.Idle || _dungeonCompleted || _awaitingCompletionLoot,
                    anyInCombat,
                    anyDead,
                    rosterIncomplete,
                    anyNeedsEntranceRegroup,
                    requestedRegroupReason,
                    allAliveOutsideDungeon,
                    allAliveInsideDungeon,
                    hasAnyAliveInsideDungeon);
            if (nextRegroupPhase != _dungeonRegroupPhase)
            {
                Logging.Write("[PartyGrind Regroup] {0} -> {1} (reason='{2}')",
                    _dungeonRegroupPhase, nextRegroupPhase, nextRegroupReason);
                _dungeonRegroupPhase = nextRegroupPhase;
                _dungeonRegroupPhaseSinceUtcMs = nextRegroupPhase == SquadDungeonRegroupPhase.Idle ? 0L : nowUtcMs;
                _dungeonRegroupReason = nextRegroupPhase == SquadDungeonRegroupPhase.Idle ? string.Empty : nextRegroupReason;
                SquadPartySyncService.MarkActivity();
            }
            if (clearRegroupRoutes)
            {
                ClearBreadcrumbs();
                _preservedDungeonRoute.Clear();
            }
            if (setRegroupCooldown)
                _dungeonRegroupCooldownUntilUtcMs = nowUtcMs + DungeonRegroupCooldownMs;

            // 7. Build member summaries for HUD & peer services.
            var summaries = BuildMemberSummaries(rosterStates, connectedNames, leaderPoint, leaderLocal.MapId, nowUtcMs);

            return new SquadLeaderState
            {
                LeaderGuid = leaderLocal.Guid,
                LeaderName = leaderLocal.CharacterName ?? string.Empty,
                Phase = phase,
                PauseReason = pauseReason,
                ProfileXmlPath = profile.ProfileXmlPath,
                ProfileXmlHash = profile.ProfileXmlHash,
                ActiveSubProfileName = profile.SubProfileName,
                ActiveSubProfileMinLevel = profile.SubProfileMinLevel,
                ActiveSubProfileMaxLevel = profile.SubProfileMaxLevel,
                ProfileMaxLevel = profileMaxLevel,
                EffectiveSquadMinLevel = effectiveMinLevel,
                LowestMemberName = lowestName,
                LowestMemberXpPercent = lowestXpPct,
                LevelCapReached = levelCapReached,
                MapId = leaderLocal.MapId,
                HasValidMap = leaderLocal.HasValidMap,
                ZoneId = leaderLocal.ZoneId,
                X = leaderLocal.X,
                Y = leaderLocal.Y,
                Z = leaderLocal.Z,
                Facing = leaderFacing,
                IsMounted = leaderLocal.IsMounted,
                IsFlying = false,
                InCombat = anyInCombat,
                IsWaitingForFollower = _isWaitingForFollowerDebounced,
                ResumeDistance = settings.ResumeDistance,
                MaxPullGatherDistance = settings.MaxPullGatherDistance,
                IsLootWindowActive = _inLootWindow,
                IsDead = leaderLocal.IsDead,
                IsGhost = leaderLocal.IsGhost,
                FocusTargetGuid = focusTargetGuid,
                SecondaryTargetGuid = secondaryTargetGuid,
                PullStartedUtcMs = pullStartedUtcMs,
                ActiveHotspotX = profile.HotspotX,
                ActiveHotspotY = profile.HotspotY,
                ActiveHotspotZ = profile.HotspotZ,
                Breadcrumbs = _breadcrumbs.Select(b => new SquadBreadcrumb
                {
                    MapId = b.MapId,
                    X = b.X,
                    Y = b.Y,
                    Z = b.Z,
                    TimestampUtcMs = b.TimestampUtcMs,
                    RouteGeneration = b.RouteGeneration,
                    Sequence = b.Sequence
                }).ToList(),
                PreservedDungeonRoute = _preservedDungeonRoute.Select(b => new SquadBreadcrumb
                {
                    MapId = b.MapId,
                    X = b.X,
                    Y = b.Y,
                    Z = b.Z,
                    TimestampUtcMs = b.TimestampUtcMs,
                    RouteGeneration = b.RouteGeneration,
                    Sequence = b.Sequence
                }).ToList(),
                DungeonRegroupPhase = _dungeonRegroupPhase,
                DungeonRegroupReason = _dungeonRegroupReason,
                TownRallyX = profile.TownRallyX,
                TownRallyY = profile.TownRallyY,
                TownRallyZ = profile.TownRallyZ,
                TownRallyMapId = profile.TownRallyMapId,
                AllTownTasksComplete = _allTownTasksComplete,
                IsTownRunActive = _inTownRun,
                TownRunInterrupted = _inTownRun && (anyInCombat || anyDead),
                TownRunRequestedByName = _townRunRequestedByName,
                TownRunRequestReason = _townRunRequestReason,
                TownRunRequestedUtcMs = _townRunRequestedUtcMs,
                TownRunRequestAcknowledgements = new Dictionary<string, long>(_townRunRequestAckUtcMs, StringComparer.OrdinalIgnoreCase),
                SquadCorpseRallyX = profile.SafeCorpseRallyX,
                SquadCorpseRallyY = profile.SafeCorpseRallyY,
                SquadCorpseRallyZ = profile.SafeCorpseRallyZ,
                ReleaseCorpseOrder = !rosterIncomplete && _inCorpseRun && anyDead,
                ActiveProvisionerName = _activeProvisioner,
                ActiveTradeTargetName = _activeTradeTarget,
                IsDungeonItemTransferAssignment = isDungeonMode && _assignedDungeonItems,
                BotMode = settings.BotMode,
                DungeonEntryMode = settings.DungeonEntryMode,
                DungeonLootMode = settings.DungeonLootMode,
                KillOptionalBosses = settings.KillOptionalBosses,
                EnableDungeonCc = settings.EnableDungeonCc,
                EnableDungeonCombatCc = settings.EnableDungeonCombatCc,
                DungeonCombatCcActiveMobThreshold = settings.DungeonCombatCcActiveMobThreshold,
                IsInsideDungeon = dungeon?.IsInsideDungeon == true || leaderLocal.IsInsideDungeon,
                ActiveDungeonId = dungeon?.ActiveDungeonId ?? 0U,
                ActiveDungeonMapId = dungeon?.ActiveDungeonMapId,
                ActiveDungeonName = dungeon?.ActiveDungeonName ?? string.Empty,
                CurrentBossEntry = dungeon?.CurrentBossEntry ?? 0U,
                CurrentBossName = dungeon?.CurrentBossName ?? string.Empty,
                KilledBossCount = dungeon?.KilledBossCount ?? 0,
                KilledBossEntries = dungeon?.KilledBossEntries != null ? new List<uint>(dungeon.KilledBossEntries) : new List<uint>(),
                TotalBossCount = dungeon?.TotalBossCount ?? 0,
                IsDungeonComplete = _dungeonCompleted,
                AwaitingCompletionLoot = _awaitingCompletionLoot,
                AcceptLfgProposalOrder = isDungeonMode && _dungeonResetPhase == SquadDungeonResetPhase.Idle && !_inTownRun && !anyDead && (dungeon?.LfgProposalPending == true || rosterStates.Any(m => m.LfgProposalPending)),
                DungeonResetPendingOutside = isDungeonMode && _dungeonResetPhase is SquadDungeonResetPhase.Exiting or SquadDungeonResetPhase.Disbanding or SquadDungeonResetPhase.Resetting,
                TeleportOutOrder = isDungeonMode && phase == SquadPhase.DungeonCompleteExit && !anyInCombat && !anyDead && settings.DungeonEntryMode != SquadDungeonEntryMode.WalkInPortalFarm,
                DungeonResetPhase = isDungeonMode ? _dungeonResetPhase : SquadDungeonResetPhase.Idle,
                SuspendAutoInvite = isDungeonMode && _dungeonResetPhase is SquadDungeonResetPhase.Completed or SquadDungeonResetPhase.Exiting or SquadDungeonResetPhase.Disbanding or SquadDungeonResetPhase.Resetting,
                DungeonResetStateSinceUtcMs = isDungeonMode ? _dungeonResetStateSinceUtcMs : 0L,
                LfgStatusText = dungeon?.LfgMode ?? string.Empty,
                HasRandomPartyMembers = dungeon?.HasRandomPartyMembers == true,
                EffectiveTankGuid = dungeon?.EffectiveTankGuid ?? (settings.Role == SquadRole.TankLeader ? leaderLocal.Guid : 0UL),
                DungeonPortalX = dungeon?.PortalX ?? 0f,
                DungeonPortalY = dungeon?.PortalY ?? 0f,
                DungeonPortalZ = dungeon?.PortalZ ?? 0f,
                DungeonPortalMapId = dungeon?.PortalMapId,
                DungeonExitX = dungeon?.ExitX ?? 0f,
                DungeonExitY = dungeon?.ExitY ?? 0f,
                DungeonExitZ = dungeon?.ExitZ ?? 0f,
                InstanceResetGeneration = instanceResetGeneration,
                HourlyInstancesRunCount = hourlyInstancesRunCount,
                LockoutRemainingSeconds = lockoutRemainingSeconds,
                MemberAssignments = assignments,
                MemberRoles = roles,
                Members = summaries
            };
        }

        private void ResetDungeonResetState()
        {
            _dungeonCompleted = false;
            _dungeonResetPhase = SquadDungeonResetPhase.Idle;
            _lastLoggedResetPhase = SquadDungeonResetPhase.Idle;
            _dungeonResetStateSinceUtcMs = 0;
            _lastExitingWarnUtcMs = 0;
            _dungeonCompletedAtUtcMs = 0;
            _awaitingCompletionLoot = false;
            _completionLootHoldLogged = false;
            _lastCompletionLootSeenUtcMs = 0;
            _resetBaselineGeneration = 0;
            _dungeonRunParticipants.Clear();
        }

        internal static bool HasAnyPendingCompletionLoot(IReadOnlyList<SquadMemberState> rosterStates)
        {
            for (int i = 0; i < rosterStates.Count; i++)
            {
                var member = rosterStates[i];
                if (member == null || member.IsInCombat || member.IsDead || member.IsGhost)
                    continue;
                if (member.HasPendingDungeonLoot || member.IsLooting)
                    return true;
            }
            return false;
        }

        internal static bool ShouldHoldCompletionExit(
            bool dungeonCompleted,
            bool anyPendingCompletionLoot,
            long msSinceLastPendingLoot,
            long completionElapsedMs,
            int settleSeconds,
            int maxWaitSeconds)
        {
            if (!dungeonCompleted)
                return false;

            long capMs = Math.Max(0, maxWaitSeconds) * 1000L;
            if (capMs <= 0L || completionElapsedMs >= capMs)
                return false;

            if (anyPendingCompletionLoot)
                return true;

            long settleMs = Math.Max(0, settleSeconds) * 1000L;
            return msSinceLastPendingLoot < settleMs;
        }

        private bool IsSquadConfirmedOutsideDungeon(
            bool anyInsideDungeon,
            SquadMemberState leaderLocal,
            IReadOnlyList<SquadConnectedMemberSnapshot> connectedClients,
            long nowUtcMs)
        {
            if (anyInsideDungeon || !leaderLocal.HasValidMap || leaderLocal.IsInsideDungeon)
                return false;
            return SquadDungeonService.AreAllRunParticipantsOutside(
                _dungeonRunParticipants,
                leaderLocal.Guid,
                connectedClients,
                _dungeonCompletedAtUtcMs,
                nowUtcMs);
        }

        private void EvaluateDungeonResetState(
            bool isDungeonMode,
            bool anyInCombat,
            bool anyDead,
            bool anyInsideDungeon,
            SquadMemberState leaderLocal,
            IReadOnlyList<SquadMemberState> rosterStates,
            IReadOnlyList<SquadConnectedMemberSnapshot> connectedClients,
            SquadDungeonSnapshot? dungeon,
            int instanceResetGeneration,
            long nowUtcMs,
            bool holdCompletionLoot = false)
        {
            if (!isDungeonMode)
            {
                ResetDungeonResetState();
                return;
            }

            if (dungeon == null)
                return;

            if (anyInsideDungeon && _dungeonResetPhase == SquadDungeonResetPhase.Idle)
            {
                foreach (var member in rosterStates)
                {
                    if (member.Guid != 0 && member.IsInsideDungeon)
                        _dungeonRunParticipants.Add(member.Guid);
                }
                if (dungeon.IsInsideDungeon && leaderLocal.Guid != 0)
                    _dungeonRunParticipants.Add(leaderLocal.Guid);
            }

            bool snapshotComplete = dungeon.IsDungeonComplete || dungeon.ResetPendingOutside;
            _dungeonCompleted = _dungeonResetPhase switch
            {
                SquadDungeonResetPhase.Idle => snapshotComplete && (anyInsideDungeon || dungeon.ResetPendingOutside),
                SquadDungeonResetPhase.Completed => true,
                SquadDungeonResetPhase.Exiting => true,
                SquadDungeonResetPhase.Disbanding => true,
                SquadDungeonResetPhase.Resetting => false,
                SquadDungeonResetPhase.Reinviting => false,
                _ => false
            };

            if (_dungeonResetPhase == SquadDungeonResetPhase.Idle && _dungeonCompleted)
            {
                if (_dungeonCompletedAtUtcMs == 0)
                    _dungeonCompletedAtUtcMs = nowUtcMs;
                _dungeonResetPhase = (_inLootWindow || anyInCombat || anyDead || holdCompletionLoot)
                    ? SquadDungeonResetPhase.Completed
                    : SquadDungeonResetPhase.Exiting;
                _dungeonResetStateSinceUtcMs = nowUtcMs;
                _lastExitingWarnUtcMs = 0;
            }

            if (_dungeonResetPhase == SquadDungeonResetPhase.Completed &&
                !_inLootWindow &&
                !holdCompletionLoot &&
                !anyInCombat &&
                !anyDead)
            {
                _dungeonResetPhase = SquadDungeonResetPhase.Exiting;
                _dungeonResetStateSinceUtcMs = nowUtcMs;
                _lastExitingWarnUtcMs = 0;
            }

            if (_dungeonResetPhase == SquadDungeonResetPhase.Exiting)
            {
                bool allOutside = IsSquadConfirmedOutsideDungeon(anyInsideDungeon, leaderLocal, connectedClients, nowUtcMs);
                if (!anyInCombat && !anyDead && allOutside)
                {
                    _dungeonResetPhase = SquadDungeonResetPhase.Disbanding;
                    _dungeonResetStateSinceUtcMs = nowUtcMs;
                    _lastExitingWarnUtcMs = 0;
                }
                else if (!anyInsideDungeon && leaderLocal.HasValidMap && !leaderLocal.IsInsideDungeon &&
                         nowUtcMs - _dungeonResetStateSinceUtcMs >= 15000L &&
                         nowUtcMs - _lastExitingWarnUtcMs >= 10000L)
                {
                    _lastExitingWarnUtcMs = nowUtcMs;
                    Logging.Write("[PartyGrind Dungeon] Exiting waiting for outside telemetry from all squad participants.");
                }
            }

            if (_dungeonResetPhase == SquadDungeonResetPhase.Disbanding)
            {
                bool allOutside = IsSquadConfirmedOutsideDungeon(anyInsideDungeon, leaderLocal, connectedClients, nowUtcMs);
                if (anyInsideDungeon || (leaderLocal.HasValidMap && leaderLocal.IsInsideDungeon))
                {
                    _dungeonResetPhase = SquadDungeonResetPhase.Exiting;
                    _dungeonResetStateSinceUtcMs = nowUtcMs;
                    _lastExitingWarnUtcMs = 0;
                }
                else if (allOutside &&
                         !anyInCombat &&
                         !anyDead &&
                         !dungeon.IsInPartyOrRaid)
                {
                    _resetBaselineGeneration = instanceResetGeneration;
                    _dungeonResetPhase = SquadDungeonResetPhase.Resetting;
                    _dungeonResetStateSinceUtcMs = nowUtcMs;
                }
            }

            if (_dungeonResetPhase == SquadDungeonResetPhase.Resetting &&
                instanceResetGeneration > _resetBaselineGeneration)
            {
                _dungeonResetPhase = SquadDungeonResetPhase.Reinviting;
                _dungeonResetStateSinceUtcMs = nowUtcMs;
                _dungeonCompleted = false;
                _dungeonCompletedAtUtcMs = 0;
                _dungeonRunParticipants.Clear();
            }

            if (_dungeonResetPhase == SquadDungeonResetPhase.Reinviting &&
                dungeon.AllExpectedMembersInParty)
            {
                _dungeonResetPhase = SquadDungeonResetPhase.Idle;
                _dungeonResetStateSinceUtcMs = nowUtcMs;
            }

            if (_lastLoggedResetPhase != _dungeonResetPhase)
            {
                Logging.Write("[PartyGrind Dungeon] Reset phase: {0} -> {1}", _lastLoggedResetPhase, _dungeonResetPhase);
                _lastLoggedResetPhase = _dungeonResetPhase;
            }
        }

        /// <summary>
        /// Picks the newest not-yet-consumed town-run announcement. Acknowledgement is
        /// deliberately left to the caller: a request deferred by combat must stay
        /// pending so it can still start the run once the fight is over.
        /// </summary>
        private SquadTownRunRequest? ResolveTownRunRequest(
            IReadOnlyList<SquadConnectedMemberSnapshot> connectedClients,
            SquadTownRunRequest? localRequest)
        {
            SquadTownRunRequest? best = null;
            ConsiderTownRunRequest(localRequest, ref best);
            foreach (var snap in connectedClients)
            {
                if (!snap.IsConnected)
                    continue;
                ConsiderTownRunRequest(snap.LatestTownRunRequest, ref best);
            }
            return best;
        }

        private void ConsiderTownRunRequest(SquadTownRunRequest? request, ref SquadTownRunRequest? best)
        {
            if (!IsTownRunRequestActionable(request))
                return;
            if (best == null || request!.RequestedUtcMs > best.RequestedUtcMs)
                best = request;
        }

        private void AckAllTownRunRequests(
            IReadOnlyList<SquadConnectedMemberSnapshot> connectedClients,
            SquadTownRunRequest? localRequest)
        {
            AckTownRunRequest(localRequest);
            foreach (var snap in connectedClients)
            {
                if (snap.IsConnected)
                    AckTownRunRequest(snap.LatestTownRunRequest);
            }
        }

        private bool IsTownRunRequestActionable(SquadTownRunRequest? request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.CharacterName) || request.RequestedUtcMs <= 0)
                return false;
            string name = request.CharacterName.Trim();
            return !_townRunRequestAckUtcMs.TryGetValue(name, out long ack) || request.RequestedUtcMs > ack;
        }

        private void AckTownRunRequest(SquadTownRunRequest? request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.CharacterName))
                return;
            string name = request.CharacterName.Trim();
            if (!_townRunRequestAckUtcMs.TryGetValue(name, out long ack) || request.RequestedUtcMs > ack)
                _townRunRequestAckUtcMs[name] = request.RequestedUtcMs;
        }

        internal static bool IsManualOrRepairDungeonRequest(SquadTownRunRequest? request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Reason))
                return false;

            var tokens = request.Reason.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string token in tokens)
            {
                if (string.Equals(token, "Repair", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!string.Equals(token, "Sell", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(token, "Buy", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(token, "Train", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(token, "Mail", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool ShouldAllowDungeonTownRun(
            bool isDungeonMode,
            SquadDungeonEntryMode entryMode,
            bool hasRandomPartyMembers,
            bool anyInsideDungeon,
            bool anyInCombat,
            bool anyDead,
            SquadDungeonResetPhase resetPhase,
            bool dungeonCompleted,
            bool awaitingCompletionLoot,
            bool anyNeedsRepair,
            bool hasExplicitTownRequest)
        {
            if (anyInCombat || anyDead || resetPhase != SquadDungeonResetPhase.Idle)
                return false;
            if (!anyInsideDungeon)
                return true;
            if (!isDungeonMode || entryMode == SquadDungeonEntryMode.WalkInPortalFarm || hasRandomPartyMembers)
                return false;
            if (dungeonCompleted || awaitingCompletionLoot)
                return false;
            return anyNeedsRepair || hasExplicitTownRequest;
        }

        private static bool HasTownNeed(SquadMemberState m)
        {
            return m.NeedsSell || m.NeedsRepair || m.NeedsBuy || m.NeedsTrain || m.NeedsMail;
        }

        /// <summary>
        /// Rest hysteresis check shared between Coordinator and Members.
        /// </summary>
        public static bool EvaluateRestHysteresis(
            bool wasNeedingRest,
            float healthPct,
            float powerPct,
            bool usesMana,
            SquadSettings settings)
        {
            if (wasNeedingRest)
            {
                bool hpOk = healthPct >= settings.ResumeRestHealthPct;
                bool mpOk = !usesMana || powerPct >= settings.ResumeRestManaPct;
                return !(hpOk && mpOk);
            }

            bool lowHp = healthPct < settings.TriggerRestHealthPct;
            bool lowMp = usesMana && powerPct < settings.TriggerRestManaPct;
            return lowHp || lowMp;
        }

        internal static (SquadDungeonRegroupPhase NextPhase, bool ClearRoutes, bool SetCooldown, string Reason)
            EvaluateDungeonEntranceRegroupPhase(
                SquadDungeonRegroupPhase currentPhase,
                long phaseSinceUtcMs,
                long cooldownUntilUtcMs,
                long nowUtcMs,
                bool isDungeonMode,
                SquadDungeonEntryMode entryMode,
                bool hasResetInProgress,
                bool anyInCombat,
                bool anyDead,
                bool rosterIncomplete,
                bool anyNeedsRegroup,
                string requestedReason,
                bool allAliveOutsideDungeon,
                bool allAliveInsideDungeon,
                bool hasAnyAliveInsideDungeon)
        {
            if (!isDungeonMode || entryMode == SquadDungeonEntryMode.WalkInPortalFarm || hasResetInProgress)
                return (SquadDungeonRegroupPhase.Idle, false, false, string.Empty);

            if (currentPhase != SquadDungeonRegroupPhase.Idle && (anyInCombat || anyDead))
                return (SquadDungeonRegroupPhase.Idle, false, true, "combat-or-death");

            if (currentPhase != SquadDungeonRegroupPhase.Idle &&
                phaseSinceUtcMs > 0 &&
                nowUtcMs - phaseSinceUtcMs >= DungeonRegroupPhaseTimeoutMs)
            {
                return (SquadDungeonRegroupPhase.Idle, false, true, "timeout");
            }

            return currentPhase switch
            {
                SquadDungeonRegroupPhase.Idle when anyNeedsRegroup && !anyInCombat && !anyDead && !rosterIncomplete &&
                    nowUtcMs >= cooldownUntilUtcMs && hasAnyAliveInsideDungeon =>
                    (SquadDungeonRegroupPhase.TeleportingOut, false, false, requestedReason),
                SquadDungeonRegroupPhase.TeleportingOut when !rosterIncomplete && allAliveOutsideDungeon =>
                    (SquadDungeonRegroupPhase.TeleportingIn, true, false, requestedReason),
                SquadDungeonRegroupPhase.TeleportingIn when !rosterIncomplete && allAliveInsideDungeon =>
                    (SquadDungeonRegroupPhase.Idle, false, true, string.Empty),
                _ => (currentPhase, false, false, requestedReason)
            };
        }

        internal static WoWPoint? ResolvePreservedRouteNextPoint(
            IReadOnlyList<SquadBreadcrumb>? route,
            WoWPoint currentPos,
            WoWPoint targetPos,
            uint mapId,
            float maxEndpointDist = 85f,
            float minStepDist = 10f)
        {
            if (route == null || route.Count < 2 || currentPos == WoWPoint.Zero || targetPos == WoWPoint.Zero)
                return null;

            int curIdx = -1;
            int tgtIdx = -1;
            float curBest = float.MaxValue;
            float tgtBest = float.MaxValue;
            var points = new List<WoWPoint>(route.Count);
            for (int i = 0; i < route.Count; i++)
            {
                var b = route[i];
                if (mapId != 0U && b.MapId != mapId)
                    continue;
                var pt = new WoWPoint(b.X, b.Y, b.Z);
                int idx = points.Count;
                points.Add(pt);
                float dc = pt.Distance(currentPos);
                if (dc < curBest)
                {
                    curBest = dc;
                    curIdx = idx;
                }
                float dt = pt.Distance(targetPos);
                if (dt < tgtBest)
                {
                    tgtBest = dt;
                    tgtIdx = idx;
                }
            }

            if (points.Count < 2 || curIdx < 0 || tgtIdx < 0 || curBest > maxEndpointDist || tgtBest > maxEndpointDist)
                return null;

            if (curIdx == tgtIdx)
                return targetPos.Distance(currentPos) >= minStepDist ? targetPos : null;

            int step = tgtIdx > curIdx ? 1 : -1;
            for (int i = curIdx + step; step > 0 ? i <= tgtIdx : i >= tgtIdx; i += step)
            {
                if (points[i].Distance(currentPos) >= minStepDist)
                    return points[i];
            }

            return points[tgtIdx].Distance(currentPos) > 1.0f ? points[tgtIdx] : null;
        }

        public WoWPoint? GetBacktrackTarget(WoWPoint currentLeaderPos, WoWPoint trailingMemberPos) =>
            ResolveBacktrackTarget(_breadcrumbs, currentLeaderPos, trailingMemberPos);

        private static bool TryFindBacktrackIndices(
            IReadOnlyList<SquadBreadcrumb> breadcrumbs,
            WoWPoint currentLeaderPos,
            WoWPoint trailingMemberPos,
            out int latestGeneration,
            out int trailingIdx,
            out int effectiveLeaderIdx,
            out float leaderBestDist)
        {
            latestGeneration = breadcrumbs[^1].RouteGeneration;
            trailingIdx = -1;
            effectiveLeaderIdx = -1;
            leaderBestDist = float.MaxValue;
            float trailingBestDist = float.MaxValue;
            for (int i = 0; i < breadcrumbs.Count; i++)
            {
                if (breadcrumbs[i].RouteGeneration != latestGeneration)
                    continue;
                var pt = new WoWPoint(breadcrumbs[i].X, breadcrumbs[i].Y, breadcrumbs[i].Z);
                float d = pt.Distance(trailingMemberPos);
                if (d < trailingBestDist)
                {
                    trailingBestDist = d;
                    trailingIdx = i;
                }
            }

            if (trailingIdx < 0 || trailingBestDist > 65f)
                return false;

            int leaderIdx = -1;
            int earliestNearLeaderIdx = -1;
            for (int i = trailingIdx; i < breadcrumbs.Count; i++)
            {
                if (breadcrumbs[i].RouteGeneration != latestGeneration)
                    continue;
                var pt = new WoWPoint(breadcrumbs[i].X, breadcrumbs[i].Y, breadcrumbs[i].Z);
                float d = pt.Distance(currentLeaderPos);
                if (d <= 12f && earliestNearLeaderIdx < 0)
                    earliestNearLeaderIdx = i;
                if (d < leaderBestDist)
                {
                    leaderBestDist = d;
                    leaderIdx = i;
                }
            }

            effectiveLeaderIdx = earliestNearLeaderIdx >= 0 ? earliestNearLeaderIdx : leaderIdx;
            return effectiveLeaderIdx > trailingIdx && leaderBestDist <= 85f;
        }

        internal static WoWPoint? ResolveBacktrackTarget(
            IReadOnlyList<SquadBreadcrumb>? breadcrumbs,
            WoWPoint currentLeaderPos,
            WoWPoint trailingMemberPos)
        {
            if (breadcrumbs == null || breadcrumbs.Count == 0)
                return trailingMemberPos;

            if (TryFindBacktrackIndices(breadcrumbs, currentLeaderPos, trailingMemberPos, out int latestGeneration, out int trailingIdx, out int effectiveLeaderIdx, out _))
            {
                for (int i = effectiveLeaderIdx; i >= trailingIdx; i--)
                {
                    if (breadcrumbs[i].RouteGeneration != latestGeneration)
                        continue;
                    var pt = new WoWPoint(breadcrumbs[i].X, breadcrumbs[i].Y, breadcrumbs[i].Z);
                    if (pt.Distance(currentLeaderPos) >= 10f)
                        return pt;
                }
                return trailingMemberPos;
            }

            // Fallback when trail does not span both endpoints: pick last breadcrumb strictly closer to trailing member.
            for (int i = breadcrumbs.Count - 1; i >= 0; i--)
            {
                var bc = breadcrumbs[i];
                var pt = new WoWPoint(bc.X, bc.Y, bc.Z);
                if (pt.Distance(currentLeaderPos) >= 10f &&
                    pt.Distance(trailingMemberPos) < currentLeaderPos.Distance(trailingMemberPos))
                    return pt;
            }
            return trailingMemberPos;
        }

        internal static WoWPoint? ResolveFallbackBacktrackTarget(
            IReadOnlyList<SquadBreadcrumb>? breadcrumbs,
            WoWPoint currentLeaderPos,
            WoWPoint trailingMemberPos,
            WoWPoint failedTarget,
            Func<WoWPoint, bool> isReachable,
            int maxCandidates = 8)
        {
            int checkedCount = 0;
            bool CanTry(WoWPoint candidate)
            {
                if (checkedCount >= maxCandidates)
                    return false;
                if (candidate == WoWPoint.Zero || candidate.Distance(failedTarget) <= 3.0f)
                    return false;
                checkedCount++;
                return isReachable(candidate);
            }

            if (CanTry(trailingMemberPos))
                return trailingMemberPos;

            if (breadcrumbs == null || breadcrumbs.Count == 0 || checkedCount >= maxCandidates)
                return null;

            WoWPoint lastTested = failedTarget;
            if (TryFindBacktrackIndices(breadcrumbs, currentLeaderPos, trailingMemberPos, out int latestGeneration, out int trailingIdx, out int effectiveLeaderIdx, out _))
            {
                for (int i = effectiveLeaderIdx; i >= trailingIdx && checkedCount < maxCandidates; i--)
                {
                    if (breadcrumbs[i].RouteGeneration != latestGeneration)
                        continue;
                    var pt = new WoWPoint(breadcrumbs[i].X, breadcrumbs[i].Y, breadcrumbs[i].Z);
                    if (pt.Distance(currentLeaderPos) < 10f || pt.Distance(lastTested) <= 3.0f)
                        continue;
                    lastTested = pt;
                    if (CanTry(pt))
                        return pt;
                }
            }

            for (int i = breadcrumbs.Count - 1; i >= 0 && checkedCount < maxCandidates; i--)
            {
                var bc = breadcrumbs[i];
                var pt = new WoWPoint(bc.X, bc.Y, bc.Z);
                if (pt.Distance(currentLeaderPos) < 10f ||
                    pt.Distance(trailingMemberPos) >= currentLeaderPos.Distance(trailingMemberPos) ||
                    pt.Distance(lastTested) <= 3.0f)
                    continue;
                lastTested = pt;
                if (CanTry(pt))
                    return pt;
            }

            return null;
        }

        public void RecordProvisionCooldown(string characterName, int cooldownSeconds, long nowUtcMs)
        {
            if (string.IsNullOrWhiteSpace(characterName))
                return;
            _provisionCooldownUntilMs[characterName.Trim()] = nowUtcMs + Math.Max(1, cooldownSeconds) * 1000L;
        }

        private void UpsertHistory(SquadMemberState state, string source, long nowUtcMs, int handshakeLevel = 0)
        {
            string name = state.CharacterName?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(name))
                return;

            if (!_history.TryGetValue(name, out var rec) || (state.Guid != 0 && rec.Guid != 0 && state.Guid != rec.Guid))
            {
                rec = new MemberHistoryRecord { Name = name };
                _history[name] = rec;
            }

            if (rec.Disconnected)
                Logging.WriteDebug("[PartyGrind Level] Reconnected member={0} guid={1} afterMs={2}", name, state.Guid, nowUtcMs - rec.LastSeenUtcMs);
            rec.Disconnected = false;
            rec.GraceExpired = false;
            if (state.Guid != 0) rec.Guid = state.Guid;
            rec.Role = state.Role;
            rec.Class = state.Class;
            int previousLevel = rec.Level;
            if (handshakeLevel > rec.Level && handshakeLevel <= byte.MaxValue)
            {
                rec.Level = handshakeLevel;
                rec.XpPercent = 0f;
                rec.LevelSource = "handshake";
            }
            if (state.Level is <= 0 or > byte.MaxValue || state.Level < rec.Level)
            {
                if (rec.RejectedLevel != (source, state.Level))
                    Logging.WriteDebug("[PartyGrind Level] Rejected member={0} guid={1} source={2} raw={3} confirmed={4} confirmedSource={5}",
                        name, state.Guid, source, state.Level, rec.Level, rec.LevelSource);
                rec.RejectedLevel = (source, state.Level);
            }
            else
            {
                if (rec.RejectedLevel.HasValue)
                    Logging.WriteDebug("[PartyGrind Level] Recovered member={0} guid={1} source={2} raw={3}", name, state.Guid, source, state.Level);
                rec.RejectedLevel = null;
                if (source != "handshake")
                {
                    float xp = ComputeXpPercent(state);
                    rec.XpPercent = state.Level == rec.Level ? Math.Max(rec.XpPercent, xp) : xp;
                }
                rec.Level = state.Level;
                rec.LevelSource = source;
            }
            if (rec.Level != previousLevel)
                Logging.WriteDebug("[PartyGrind Level] Accepted member={0} guid={1} source={2} level={3}->{4}",
                    name, rec.Guid, rec.LevelSource, previousLevel, rec.Level);
            rec.LastSeenUtcMs = nowUtcMs;
            rec.LastState = state;
        }

        private const int MaxStandardBreadcrumbs = 30;
        private const int MaxDungeonBreadcrumbs = 250;
        private const float BreadcrumbDiscontinuityResetDistance = 80f;

        private void ClearBreadcrumbs()
        {
            _breadcrumbs.Clear();
            _lastBreadcrumbLivePoint = WoWPoint.Zero;
            _pausedBreadcrumbsDuringBacktrack = false;
            _breadcrumbGeneration++;
        }

        private void UpdateBreadcrumbs(
            uint mapId,
            float x,
            float y,
            float z,
            long nowUtcMs,
            bool isDungeonMode = false,
            bool isDeadOrGhost = false,
            bool allowAppend = true,
            bool hasValidMap = true,
            bool isFalling = false)
        {
            if (isDeadOrGhost || !hasValidMap)
                return;

            if (isFalling)
            {
                if (_lastBreadcrumbMapId == mapId)
                    _lastBreadcrumbLivePoint = new WoWPoint(x, y, z);
                return;
            }

            if (_lastBreadcrumbMapId != mapId)
            {
                ClearBreadcrumbs();
                _preservedDungeonRoute.Clear();
                _lastBreadcrumbMapId = mapId;
            }

            if (isDungeonMode && allowAppend && _dungeonRegroupPhase == SquadDungeonRegroupPhase.Idle)
            {
                bool canAppendPreserved = _preservedDungeonRoute.Count == 0;
                if (!canAppendPreserved)
                {
                    float distFromPreserved = new WoWPoint(_preservedDungeonRoute[^1].X, _preservedDungeonRoute[^1].Y, _preservedDungeonRoute[^1].Z)
                        .Distance(new WoWPoint(x, y, z));
                    canAppendPreserved = distFromPreserved >= PreservedRouteSpacingYards &&
                                         distFromPreserved <= BreadcrumbDiscontinuityResetDistance;
                }
                if (canAppendPreserved)
                {
                    _preservedDungeonRoute.Add(new SquadBreadcrumb
                    {
                        MapId = mapId, X = x, Y = y, Z = z, TimestampUtcMs = nowUtcMs,
                        RouteGeneration = _breadcrumbGeneration, Sequence = _breadcrumbSequence
                    });
                    while (_preservedDungeonRoute.Count > MaxDungeonBreadcrumbs)
                        _preservedDungeonRoute.RemoveAt(0);
                }
            }

            var current = new WoWPoint(x, y, z);
            if (_lastBreadcrumbLivePoint != WoWPoint.Zero &&
                current.Distance(_lastBreadcrumbLivePoint) > BreadcrumbDiscontinuityResetDistance)
            {
                ClearBreadcrumbs();
            }
            _lastBreadcrumbLivePoint = current;

            if (_breadcrumbs.Count == 0)
            {
                if (!allowAppend)
                    return;
                _breadcrumbs.Add(new SquadBreadcrumb
                {
                    MapId = mapId, X = x, Y = y, Z = z, TimestampUtcMs = nowUtcMs,
                    RouteGeneration = _breadcrumbGeneration, Sequence = ++_breadcrumbSequence
                });
                return;
            }

            if (!allowAppend)
            {
                _pausedBreadcrumbsDuringBacktrack = true;
                return;
            }

            if (_pausedBreadcrumbsDuringBacktrack)
            {
                _pausedBreadcrumbsDuringBacktrack = false;
                var tailPt = new WoWPoint(_breadcrumbs[^1].X, _breadcrumbs[^1].Y, _breadcrumbs[^1].Z);
                if (current.Distance(tailPt) > 15.0f)
                {
                    int nearestIdx = -1;
                    float nearestDist = float.MaxValue;
                    for (int i = 0; i < _breadcrumbs.Count; i++)
                    {
                        float d = current.Distance(new WoWPoint(_breadcrumbs[i].X, _breadcrumbs[i].Y, _breadcrumbs[i].Z));
                        if (d < nearestDist)
                        {
                            nearestDist = d;
                            nearestIdx = i;
                        }
                    }

                    if (nearestIdx >= 0 && nearestDist <= 25.0f && nearestIdx < _breadcrumbs.Count - 1)
                    {
                        _breadcrumbs.RemoveRange(nearestIdx + 1, _breadcrumbs.Count - nearestIdx - 1);
                        _breadcrumbGeneration++;
                        for (int i = 0; i < _breadcrumbs.Count; i++)
                            _breadcrumbs[i].RouteGeneration = _breadcrumbGeneration;
                    }
                    else if (nearestIdx < 0 || nearestDist > 25.0f)
                        ClearBreadcrumbs();
                    _lastBreadcrumbLivePoint = current;
                    if (_breadcrumbs.Count == 0)
                    {
                        _breadcrumbs.Add(new SquadBreadcrumb
                        {
                            MapId = mapId, X = x, Y = y, Z = z, TimestampUtcMs = nowUtcMs,
                            RouteGeneration = _breadcrumbGeneration, Sequence = ++_breadcrumbSequence
                        });
                        return;
                    }
                }
            }

            var last = _breadcrumbs[^1];
            float distFromLast = current.Distance(new WoWPoint(last.X, last.Y, last.Z));

            int maxBreadcrumbs = isDungeonMode ? MaxDungeonBreadcrumbs : MaxStandardBreadcrumbs;
            if (distFromLast >= 5.0f)
            {
                _breadcrumbs.Add(new SquadBreadcrumb
                {
                    MapId = mapId, X = x, Y = y, Z = z, TimestampUtcMs = nowUtcMs,
                    RouteGeneration = _breadcrumbGeneration, Sequence = ++_breadcrumbSequence
                });
                while (_breadcrumbs.Count > maxBreadcrumbs)
                    _breadcrumbs.RemoveAt(0);
            }
        }

        private static bool CanProvideHealthstoneTo(SquadMemberState provider, SquadMemberState receiver) =>
            provider.CanProvideHealthstone && provider.HealthstoneMinReceiverLevel is int minLevel && receiver.Level >= minLevel;

        internal static bool ShouldDeferMageProvisioningOutsideDungeon(
            bool isDungeonMode,
            bool anyInsideDungeon,
            SquadSettings settings,
            IReadOnlyList<SquadMemberState> rosterStates)
        {
            if (!isDungeonMode || anyInsideDungeon || !settings.EnableMageProvisioning || !settings.UseRitualTablesWhenAvailable)
                return false;

            bool hasRitualMage = rosterStates.Any(m =>
                !m.IsDead && !m.IsGhost &&
                m.Class == WoWClass.Mage && m.Level >= 70 &&
                m.CanProvideRefreshmentRitual);
            if (!hasRitualMage)
                return false;

            return rosterStates.Count(m => !m.IsDead && !m.IsGhost && (m.WantsFood || m.WantsDrink)) >= 2;
        }

        internal static bool AreProvisionParticipantsOnExpectedMap(
            bool isDungeonMode,
            bool anyInsideDungeon,
            uint? expectedDungeonMapId,
            SquadMemberState provider,
            SquadMemberState receiver)
        {
            if (provider.MapId != receiver.MapId)
                return false;
            if (!isDungeonMode || !anyInsideDungeon)
                return true;
            if (!provider.IsInsideDungeon || !receiver.IsInsideDungeon)
                return false;
            return !expectedDungeonMapId.HasValue || provider.MapId == expectedDungeonMapId.Value;
        }

        internal static long ResolveProvisionTimeoutMs(
            long baseTimeoutMs,
            bool assignedFoodOrDrink,
            bool assignedHealthstone,
            bool providerBusy,
            bool ritualPending,
            bool receiverStillNeeds,
            bool usedRitualWindow = false)
        {
            if (ritualPending || usedRitualWindow)
                return Math.Max(baseTimeoutMs, ActiveRitualProvisionTimeoutMs);
            if ((assignedFoodOrDrink || assignedHealthstone) && providerBusy && receiverStillNeeds)
                return Math.Max(baseTimeoutMs, ActiveRitualProvisionTimeoutMs);
            return baseTimeoutMs;
        }

        private void EvaluateProvisioningArbitration(
            SquadSettings settings,
            List<SquadMemberState> rosterStates,
            long nowUtcMs,
            bool allowFoodAndDrink,
            bool isDungeonMode = false,
            uint activeDungeonId = 0U,
            ulong effectiveTankGuid = 0UL,
            bool allowDungeonItems = false,
            bool anyInsideDungeon = false,
            uint? expectedDungeonMapId = null,
            bool allowNewAssignment = true)
        {
            if (!allowFoodAndDrink && (_assignedFood || _assignedDrink))
            {
                ClearProvisioning();
                SquadPartySyncService.MarkActivity();
            }

            long baseTimeoutMs = Math.Max(4, settings.TradeOfferTimeoutSeconds + 3) * 1000L;

            if (!string.IsNullOrEmpty(_activeProvisioner))
            {
                var prov = rosterStates.FirstOrDefault(m => string.Equals(m.CharacterName, _activeProvisioner, StringComparison.OrdinalIgnoreCase));
                var recv = string.IsNullOrEmpty(_activeTradeTarget)
                    ? null
                    : rosterStates.FirstOrDefault(m => string.Equals(m.CharacterName, _activeTradeTarget, StringComparison.OrdinalIgnoreCase));

                bool ritualPending = (_assignedHealthstone && prov?.IsHealthstoneRitualPending == true) ||
                    ((_assignedFood || _assignedDrink) && prov?.IsRefreshmentRitualPending == true);
                bool receiverNeedsAssigned = recv != null && ((_assignedFood && recv.WantsFood) ||
                    (_assignedDrink && recv.WantsDrink) || (_assignedHealthstone && recv.WantsHealthstone));
                if (ritualPending)
                    _provisionUsedRitualWindow = true;
                bool activePreparation = _provisionUsedRitualWindow ||
                    prov?.IsProvisioningBusy == true ||
                    recv?.IsProvisioningBusy == true;
                long timeoutMs = _assignedDungeonItems
                    ? baseTimeoutMs
                    : ResolveProvisionTimeoutMs(
                        baseTimeoutMs,
                        _assignedFood || _assignedDrink,
                        _assignedHealthstone,
                        activePreparation,
                        ritualPending,
                        receiverNeedsAssigned,
                        _provisionUsedRitualWindow);

                if (_provisionDiagnostic.TryAcquire(nowUtcMs))
                {
                    float? distance = prov != null && recv != null && prov.MapId == recv.MapId
                        ? new WoWPoint(prov.X, prov.Y, prov.Z).Distance(new WoWPoint(recv.X, recv.Y, recv.Z))
                        : null;
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[PartyGrind Provision Diagnostic] assignment: utcMs={0} provider={1} receiver={2} elapsedMs={3} timeoutMs={4} food={5} drink={6} healthstone={7} dungeonItems={8} dungeonId={9} providerPresent={10} providerBusy={11} ritualPending={12} providerMap={13} receiverPresent={14} receiverMap={15} receiverBags={16} wantsFood={17} wantsDrink={18} wantsHealthstone={19} distance={20} allowFoodDrink={21} allowDungeonItems={22} receiverResting={23} receiverMounted={24}",
                        nowUtcMs, _activeProvisioner, _activeTradeTarget, Math.Max(0L, nowUtcMs - _provisionStartedUtcMs), timeoutMs,
                        _assignedFood, _assignedDrink, _assignedHealthstone, _assignedDungeonItems, _assignedDungeonId,
                        prov != null, prov?.IsProvisioningBusy, ritualPending, prov?.MapId,
                        recv != null, recv?.MapId, recv?.FreeBagSlots, recv?.WantsFood, recv?.WantsDrink, recv?.WantsHealthstone,
                        distance, allowFoodAndDrink, allowDungeonItems, recv?.IsResting, recv?.IsMounted));
                }

                if (!_assignedDungeonItems &&
                    (prov == null || recv == null ||
                     !AreProvisionParticipantsOnExpectedMap(isDungeonMode, anyInsideDungeon, expectedDungeonMapId, prov, recv)))
                {
                    Logging.WriteDebug("[PartyGrind Provision] Released '{0}' -> '{1}' (participants no longer on expected map)",
                        _activeProvisioner, _activeTradeTarget);
                    SquadPartySyncService.MarkActivity();
                    ClearProvisioning();
                }
                else
                {
                bool ritualHardCapExceeded = (nowUtcMs - _provisionStartedUtcMs) > Math.Max(timeoutMs, ActiveRitualProvisionTimeoutMs);
                if (!ritualHardCapExceeded && _assignedHealthstone && recv != null && prov?.IsHealthstoneRitualPending == true)
                    return;

                if (!ritualHardCapExceeded && (_assignedFood || _assignedDrink) && recv != null && prov?.IsRefreshmentRitualPending == true)
                    return;

                bool timedOut = (nowUtcMs - _provisionStartedUtcMs) > timeoutMs;
                if (_assignedDungeonItems)
                {
                    var currentTankReceiver = isDungeonMode
                        ? rosterStates.FirstOrDefault(m =>
                            !m.IsDead && !m.IsGhost && m.FreeBagSlots >= 1 &&
                            (effectiveTankGuid != 0UL ? m.Guid == effectiveTankGuid : m.Role == SquadRole.TankLeader))
                        : null;
                    bool sameTargetAndDungeon = currentTankReceiver != null &&
                                                recv != null &&
                                                recv.Guid == currentTankReceiver.Guid &&
                                                _assignedDungeonId == activeDungeonId;
                    bool dungeonTradeStillNeeded = sameTargetAndDungeon && prov != null && recv != null &&
                        (allowDungeonItems || prov.IsProvisioningBusy) &&
                        !prov.IsDead && !prov.IsGhost && !recv.IsDead && !recv.IsGhost &&
                        prov.MapId == recv.MapId &&
                        recv.FreeBagSlots >= 1 &&
                        (prov.IsProvisioningBusy ||
                         (SquadProvisioningService.GetNeededDungeonTransferEntries(
                              prov.TradableDungeonItems, recv.HeldDungeonItems, _assignedDungeonId, prov.HeldDungeonItems).Count > 0 &&
                          SquadProvisioningService.HasRequiredTankReceiverBagSpace(
                              recv.HeldDungeonItems, recv.FreeBagSlots, prov.TradableDungeonItems, _assignedDungeonId, prov.HeldDungeonItems)));
                    if (timedOut)
                    {
                        if (!string.IsNullOrEmpty(_activeProvisioner) && !string.IsNullOrEmpty(_activeTradeTarget))
                            RecordProvisionCooldown(BuildDungeonTransferCooldownKey(_activeProvisioner, _activeTradeTarget), settings.ProvisionCooldownSeconds, nowUtcMs);
                        Logging.WriteDebug("[PartyGrind Provision] Dungeon item transfer timeout '{0}' -> '{1}' elapsedMs={2} timeoutMs={3} cooldownSeconds={4} dungeonId={5} providerBusy={6} stillNeeded={7}",
                            _activeProvisioner, _activeTradeTarget, nowUtcMs - _provisionStartedUtcMs, timeoutMs,
                            settings.ProvisionCooldownSeconds, _assignedDungeonId, prov?.IsProvisioningBusy, dungeonTradeStillNeeded);
                        SquadPartySyncService.MarkActivity();
                        ClearProvisioning();
                    }
                    else if (dungeonTradeStillNeeded)
                    {
                        return;
                    }
                    else
                    {
                        Logging.WriteDebug("[PartyGrind Provision] Dungeon item transfer done '{0}' -> '{1}'",
                            _activeProvisioner, _activeTradeTarget);
                        SquadPartySyncService.MarkActivity();
                        ClearProvisioning();
                    }
                }
                else
                {
                    bool receiverStillNeeds = recv != null && ((_assignedFood && recv.WantsFood) ||
                        (_assignedDrink && recv.WantsDrink) || (_assignedHealthstone && recv.WantsHealthstone));
                    bool stillNeeded = prov != null && (prov.IsProvisioningBusy || (recv?.IsProvisioningBusy == true) || receiverStillNeeds);

                    bool healthstoneSupplyLost = _assignedHealthstone &&
                        receiverStillNeeds &&
                        (prov == null || (!prov.IsProvisioningBusy &&
                            (recv == null || !CanProvideHealthstoneTo(prov, recv))));

                    if (healthstoneSupplyLost)
                    {
                        Logging.WriteDebug("[PartyGrind Provision] Released '{0}' -> '{1}' (healthstone unavailable)",
                            _activeProvisioner, _activeTradeTarget);
                        SquadPartySyncService.MarkActivity();
                        ClearProvisioning();
                    }
                    else if (timedOut && recv != null && !receiverStillNeeds)
                    {
                        Logging.WriteDebug("[PartyGrind Provision] Released '{0}' -> '{1}' (needs resolved at timeout; trade status unconfirmed)",
                            _activeProvisioner, _activeTradeTarget);
                        SquadPartySyncService.MarkActivity();
                        ClearProvisioning();
                    }
                    else if (timedOut)
                    {
                        if (!string.IsNullOrEmpty(_activeTradeTarget))
                            RecordProvisionCooldown(_activeTradeTarget, settings.ProvisionCooldownSeconds, nowUtcMs);
                        Logging.WriteDebug("[PartyGrind Provision] Timeout '{0}' -> '{1}' (cooldown {2}s) elapsedMs={3} timeoutMs={4} food={5} drink={6} healthstone={7} providerBusy={8} stillNeeded={9} receiverWantsFood={10} receiverWantsDrink={11} receiverWantsHealthstone={12}",
                            _activeProvisioner, _activeTradeTarget, settings.ProvisionCooldownSeconds,
                            nowUtcMs - _provisionStartedUtcMs, timeoutMs, _assignedFood, _assignedDrink, _assignedHealthstone,
                            prov?.IsProvisioningBusy, stillNeeded, recv?.WantsFood, recv?.WantsDrink, recv?.WantsHealthstone);
                        SquadPartySyncService.MarkActivity();
                        ClearProvisioning();
                    }
                    else if (stillNeeded)
                    {
                        return;
                    }
                    else
                    {
                        Logging.WriteDebug("[PartyGrind Provision] Done '{0}' -> '{1}' (needs resolved)",
                            _activeProvisioner, _activeTradeTarget);
                        SquadPartySyncService.MarkActivity();
                        ClearProvisioning();
                    }
                }
                }
            }

            if (!allowNewAssignment)
                return;

            if (isDungeonMode && allowDungeonItems)
            {
                var tankReceiver = rosterStates.FirstOrDefault(m =>
                    !m.IsDead && !m.IsGhost && m.FreeBagSlots >= 1 &&
                    (effectiveTankGuid != 0UL ? m.Guid == effectiveTankGuid : m.Role == SquadRole.TankLeader));
                if (tankReceiver != null)
                {
                    var tankPos = new WoWPoint(tankReceiver.X, tankReceiver.Y, tankReceiver.Z);
                    var carrier = rosterStates.FirstOrDefault(m =>
                    {
                        if (m.IsDead || m.IsGhost ||
                            string.Equals(m.CharacterName, tankReceiver.CharacterName, StringComparison.OrdinalIgnoreCase) ||
                            m.MapId != tankReceiver.MapId ||
                            tankPos.Distance(new WoWPoint(m.X, m.Y, m.Z)) > SquadProvisioningService.MaxDungeonTransferDistance ||
                            IsOnProvisionCooldown(BuildDungeonTransferCooldownKey(m.CharacterName, tankReceiver.CharacterName), nowUtcMs))
                            return false;

                        var transferEntries = SquadProvisioningService.GetNeededDungeonTransferEntries(
                            m.TradableDungeonItems, tankReceiver.HeldDungeonItems, activeDungeonId, m.HeldDungeonItems);
                        return transferEntries.Count > 0 &&
                               SquadProvisioningService.HasRequiredTankReceiverBagSpace(
                                   tankReceiver.HeldDungeonItems,
                                   tankReceiver.FreeBagSlots,
                                   m.TradableDungeonItems,
                                   activeDungeonId,
                                   m.HeldDungeonItems);
                    });
                    if (carrier != null)
                    {
                        _assignedFood = _assignedDrink = _assignedHealthstone = false;
                        _assignedDungeonItems = true;
                        _assignedDungeonId = activeDungeonId;
                        _activeProvisioner = carrier.CharacterName;
                        _activeTradeTarget = tankReceiver.CharacterName;
                        _provisionStartedUtcMs = nowUtcMs;
                        Logging.WriteDebug("[PartyGrind Provision] Assigned dungeon item transfer '{0}' -> '{1}'",
                            carrier.CharacterName, tankReceiver.CharacterName);
                        SquadPartySyncService.MarkActivity();
                        return;
                    }
                }
            }

            // Pick next provisioner -> target pair (Mage first, then Warlock).
            if (allowFoodAndDrink && settings.EnableMageProvisioning &&
                !ShouldDeferMageProvisioningOutsideDungeon(isDungeonMode, anyInsideDungeon, settings, rosterStates))
            {
                foreach (var mage in rosterStates.Where(m => !m.IsDead && !m.IsGhost && (m.CanProvideMageFood || m.CanProvideMageDrink)))
                {
                    var magePos = new WoWPoint(mage.X, mage.Y, mage.Z);
                    var target = rosterStates.FirstOrDefault(m =>
                        !m.IsDead && !m.IsGhost &&
                        !string.Equals(m.CharacterName, mage.CharacterName, StringComparison.OrdinalIgnoreCase) &&
                        AreProvisionParticipantsOnExpectedMap(isDungeonMode, anyInsideDungeon, expectedDungeonMapId, mage, m) &&
                        magePos.Distance(new WoWPoint(m.X, m.Y, m.Z)) <= 40f &&
                        m.FreeBagSlots >= 2 &&
                        ((mage.CanProvideMageFood && m.WantsFood) || (mage.CanProvideMageDrink && m.WantsDrink)) &&
                        !IsOnProvisionCooldown(m.CharacterName, nowUtcMs));

                    if (target != null)
                    {
                        _assignedFood = mage.CanProvideMageFood && target.WantsFood;
                        _assignedDrink = mage.CanProvideMageDrink && target.WantsDrink;
                        _assignedHealthstone = false;
                        _activeProvisioner = mage.CharacterName;
                        _activeTradeTarget = target.CharacterName;
                        _provisionStartedUtcMs = nowUtcMs;
                        Logging.WriteDebug("[PartyGrind Provision] Assigned '{0}' -> '{1}' (food={2}, drink={3})",
                            mage.CharacterName, target.CharacterName, _assignedFood, _assignedDrink);
                        SquadPartySyncService.MarkActivity();
                        return;
                    }
                }
            }

            if (settings.EnableWarlockHealthstones)
            {
                foreach (var warlock in rosterStates.Where(m => !m.IsDead && !m.IsGhost && m.CanProvideHealthstone))
                {
                    var lockPos = new WoWPoint(warlock.X, warlock.Y, warlock.Z);
                    var target = rosterStates.FirstOrDefault(m =>
                        !m.IsDead && !m.IsGhost &&
                        !string.Equals(m.CharacterName, warlock.CharacterName, StringComparison.OrdinalIgnoreCase) &&
                        AreProvisionParticipantsOnExpectedMap(isDungeonMode, anyInsideDungeon, expectedDungeonMapId, warlock, m) &&
                        lockPos.Distance(new WoWPoint(m.X, m.Y, m.Z)) <= 40f &&
                        m.FreeBagSlots >= 2 &&
                        m.WantsHealthstone && CanProvideHealthstoneTo(warlock, m) &&
                        !IsOnProvisionCooldown(m.CharacterName, nowUtcMs));

                    if (target != null)
                    {
                        _assignedFood = _assignedDrink = false;
                        _assignedHealthstone = true;
                        _activeProvisioner = warlock.CharacterName;
                        _activeTradeTarget = target.CharacterName;
                        _provisionStartedUtcMs = nowUtcMs;
                        Logging.WriteDebug("[PartyGrind Provision] Assigned '{0}' -> '{1}' (healthstone)",
                            warlock.CharacterName, target.CharacterName);
                        SquadPartySyncService.MarkActivity();
                        return;
                    }
                }
            }
        }

        private static string BuildDungeonTransferCooldownKey(string providerName, string receiverName)
        {
            return "dungeon:" + providerName.Trim() + "->" + receiverName.Trim();
        }

        private bool IsOnProvisionCooldown(string name, long nowUtcMs)
        {
            return !string.IsNullOrWhiteSpace(name) &&
                _provisionCooldownUntilMs.TryGetValue(name.Trim(), out long until) &&
                nowUtcMs < until;
        }

        private void ClearProvisioning()
        {
            _activeProvisioner = string.Empty;
            _activeTradeTarget = string.Empty;
            _provisionStartedUtcMs = 0;
            _provisionUsedRitualWindow = false;
            _assignedFood = _assignedDrink = _assignedHealthstone = _assignedDungeonItems = false;
            _assignedDungeonId = 0;
        }

        private List<SquadMemberSummary> BuildMemberSummaries(
            List<SquadMemberState> activeRoster,
            HashSet<string> connectedNames,
            WoWPoint leaderPoint,
            uint leaderMapId,
            long nowUtcMs)
        {
            var result = new List<SquadMemberSummary>();
            var activeByName = new Dictionary<string, SquadMemberState>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in activeRoster)
            {
                if (!string.IsNullOrWhiteSpace(m.CharacterName))
                    activeByName[m.CharacterName.Trim()] = m;
            }

            foreach (var m in activeRoster)
            {
                result.Add(ToSummary(m, isConnected: true, leaderPoint, leaderMapId));
            }

            foreach (var kv in _history)
            {
                if (kv.Value.GraceExpired || activeByName.ContainsKey(kv.Key))
                    continue;
                if (kv.Value.LastState == null)
                {
                    result.Add(new SquadMemberSummary
                    {
                        CharacterName = kv.Value.Name, Guid = kv.Value.Guid,
                        Role = kv.Value.Role, Class = kv.Value.Class, Level = kv.Value.Level, XpPercent = kv.Value.XpPercent,
                        HasTelemetry = false, IsConnected = connectedNames.Contains(kv.Key),
                        DistanceToLeader = -1f, StateLabel = "Awaiting telemetry"
                    });
                }
                else
                {
                    var summary = ToSummary(kv.Value.LastState, isConnected: connectedNames.Contains(kv.Key), leaderPoint, leaderMapId);
                    summary.StateLabel = connectedNames.Contains(kv.Key) ? "Awaiting telemetry" : "Disconnected";
                    result.Add(summary);
                }
            }

            return result
                .OrderBy(s => s.Role == SquadRole.TankLeader ? 0 : 1)
                .ThenBy(s => s.CharacterName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private SquadMemberSummary ToSummary(SquadMemberState m, bool isConnected, WoWPoint leaderPoint, uint leaderMapId)
        {
            _history.TryGetValue(m.CharacterName.Trim(), out var rec);
            string label = m.IsDead || m.IsGhost ? "Dead"
                : m.IsInCombat ? "Combat"
                : !m.TownTasksComplete && (m.NeedsSell || m.NeedsRepair || m.NeedsBuy || m.NeedsTrain || m.NeedsMail) && _inTownRun ? "TownRun"
                : m.IsResting || m.NeedsRest ? "Resting"
                : m.IsLooting ? "Looting"
                : m.IsProvisioningBusy ? "Provisioning"
                : "Grinding";

            float dist = m.MapId == leaderMapId ? leaderPoint.Distance(new WoWPoint(m.X, m.Y, m.Z)) : -1f;
            return new SquadMemberSummary
            {
                CharacterName = m.CharacterName,
                Guid = m.Guid,
                Role = m.Role,
                Class = m.Class,
                Level = rec?.Level ?? m.Level,
                XpPercent = rec?.XpPercent ?? ComputeXpPercent(m),
                XpPerHour = m.XpPerHour,
                HealthPercent = m.HealthPercent,
                PowerPercent = m.PowerPercent,
                PowerType = m.PowerType,
                MapId = m.MapId,
                X = m.X,
                Y = m.Y,
                Z = m.Z,
                DistanceToLeader = dist,
                IsDead = m.IsDead,
                IsGhost = m.IsGhost,
                IsInCombat = m.IsInCombat,
                NeedsRest = m.NeedsRest,
                IsResting = m.IsResting,
                IsLooting = m.IsLooting,
                NeedsTown = m.NeedsSell || m.NeedsRepair || m.NeedsBuy || m.NeedsTrain || m.NeedsMail,
                TownTasksComplete = m.TownTasksComplete,
                KnownBlessings = m.KnownBlessings,
                KnownCrowdControlSpells = m.KnownCrowdControlSpells,
                PrePullCcTargetGuid = m.PrePullCcTargetGuid,
                CombatCcTargetGuid = m.CombatCcTargetGuid,
                CanMount = m.CanMount,
                CanFly = m.CanFly,
                IsMounted = m.IsMounted,
                FreeBagSlots = m.FreeBagSlots,
                WantsFood = m.WantsFood,
                WantsDrink = m.WantsDrink,
                WantsHealthstone = m.WantsHealthstone,
                HeldDungeonItems = m.HeldDungeonItems != null ? new List<uint>(m.HeldDungeonItems) : new List<uint>(),
                TradableDungeonItems = m.TradableDungeonItems != null ? new List<uint>(m.TradableDungeonItems) : new List<uint>(),
                CanProvideMageFood = m.CanProvideMageFood,
                CanProvideMageDrink = m.CanProvideMageDrink,
                CanProvideHealthstone = m.CanProvideHealthstone,
                IsProvisioningBusy = m.IsProvisioningBusy,
                IsInsideDungeon = m.IsInsideDungeon,
                IsConnected = isConnected,
                StateLabel = label
            };
        }

        private static float ComputeXpPercent(SquadMemberState m)
        {
            if (m.NextLevelXp == 0)
                return 0f;
            float pct = (m.CurrentXp * 100f) / m.NextLevelXp;
            return Math.Clamp(pct, 0f, 100f);
        }
    }
}
