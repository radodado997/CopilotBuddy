using System;
using System.Collections.Generic;
using System.Linq;
using Bots.DungeonBuddy;
using Bots.DungeonBuddy.Avoidance;
using Bots.DungeonBuddy.Enums;
using Styx;
using Styx.Helpers;
using Styx.Logic;
using Styx.Logic.Pathing;
using Styx.Logic.POI;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Styx.WoWInternals;
using Styx.WoWInternals.DBC;
using Styx.WoWInternals.WoWObjects;
using TreeSharp;

using DbProfileManager = global::Bots.DungeonBuddy.Profiles.ProfileManager;
using AvoidanceManager = global::Bots.DungeonBuddy.Avoidance.AvoidanceManager;
using AvoidanceCastInterruptor = global::Bots.DungeonBuddy.Helpers.AvoidanceCastInterruptor;

namespace CopilotBuddy.Bots.PartyGrind.Logic
{
    public sealed class SquadDungeonSnapshot
    {
        public bool IsInsideDungeon { get; set; }
        public uint ActiveDungeonId { get; set; }
        public uint? ActiveDungeonMapId { get; set; }
        public string ActiveDungeonName { get; set; } = string.Empty;
        public uint CurrentBossEntry { get; set; }
        public string CurrentBossName { get; set; } = string.Empty;
        public int KilledBossCount { get; set; }
        public List<uint> KilledBossEntries { get; set; } = new();
        public int TotalBossCount { get; set; }
        public bool IsDungeonComplete { get; set; }
        public bool ResetPendingOutside { get; set; }
        public bool IsInPartyOrRaid { get; set; }
        public bool AllExpectedMembersInParty { get; set; } = true;
        public bool LfgProposalPending { get; set; }
        public string LfgMode { get; set; } = string.Empty;
        public bool HasRandomPartyMembers { get; set; }
        public ulong EffectiveTankGuid { get; set; }
        public float PortalX { get; set; }
        public float PortalY { get; set; }
        public float PortalZ { get; set; }
        public uint? PortalMapId { get; set; }
        public float ExitX { get; set; }
        public float ExitY { get; set; }
        public float ExitZ { get; set; }
    }

    public readonly struct DungeonBracketEntry
    {
        public DungeonBracketEntry(uint dungeonId, int minLevel, int maxLevel, bool allianceFriendly, bool hordeFriendly)
        {
            DungeonId = dungeonId;
            MinLevel = minLevel;
            MaxLevel = maxLevel;
            AllianceFriendly = allianceFriendly;
            HordeFriendly = hordeFriendly;
        }

        public uint DungeonId { get; }
        public int MinLevel { get; }
        public int MaxLevel { get; }
        public bool AllianceFriendly { get; }
        public bool HordeFriendly { get; }
    }

    public sealed class SquadDungeonService
    {
        private static readonly DungeonBracketEntry[] DefaultBracketPlaylist =
        {
            new DungeonBracketEntry(4, 13, 18, false, true),
            new DungeonBracketEntry(6, 16, 22, true, false),
            new DungeonBracketEntry(1, 17, 24, true, true),
            new DungeonBracketEntry(8, 18, 25, true, true),
            new DungeonBracketEntry(12, 22, 29, true, false),
            new DungeonBracketEntry(10, 22, 28, true, true),
            new DungeonBracketEntry(16, 25, 32, true, true),
            new DungeonBracketEntry(18, 28, 33, true, true),
            new DungeonBracketEntry(163, 31, 36, true, true),
            new DungeonBracketEntry(164, 34, 39, true, true),
            new DungeonBracketEntry(165, 36, 42, true, true),
            new DungeonBracketEntry(20, 35, 42, true, true),
            new DungeonBracketEntry(22, 37, 44, true, true),
            new DungeonBracketEntry(24, 42, 50, true, true),
            new DungeonBracketEntry(28, 46, 53, true, true),
            new DungeonBracketEntry(30, 50, 56, true, true),
            new DungeonBracketEntry(276, 54, 60, true, true),
            new DungeonBracketEntry(40, 56, 61, true, true),
            new DungeonBracketEntry(136, 59, 63, true, true),
            new DungeonBracketEntry(137, 60, 64, true, true),
            new DungeonBracketEntry(140, 61, 65, true, true),
            new DungeonBracketEntry(146, 63, 67, true, true),
            new DungeonBracketEntry(148, 64, 68, true, true),
            new DungeonBracketEntry(202, 68, 72, true, true),
            new DungeonBracketEntry(225, 70, 74, true, true),
            new DungeonBracketEntry(204, 71, 75, true, true),
            new DungeonBracketEntry(214, 73, 77, true, true),
            new DungeonBracketEntry(216, 75, 79, true, true),
            new DungeonBracketEntry(207, 77, 80, true, true),
            new DungeonBracketEntry(206, 78, 80, true, true)
        };

        private static readonly HashSet<uint> KnownBossEntries = new HashSet<uint>
        {
            11517, 11520, 11518, 11519, 17830,
            644, 3586, 643, 642, 1763, 646, 645, 647, 639, 596, 626, 599,
            5775, 3670, 3673, 3669, 3654, 3674, 3653, 3671, 5912, 3672, 3655, 3652,
            3914, 3886, 4279, 3887, 4278, 4274, 3927, 14682, 4275, 3872,
            4887, 4831, 12902, 6243, 12876, 4830, 4832, 4829,
            1716, 1663, 1717, 1666, 1696, 1720,
            4421, 4420, 4422, 4428, 4424, 6168, 4425, 4842,
            7800, 7079, 7361, 6235, 6229, 6228, 6231,
            3983, 6488, 6490, 6489, 14693, 4543, 23682, 23800, 3974, 6487, 3975, 4542, 3976, 3977,
            7355, 14686, 7356, 7357, 8567, 7354, 7358,
            7057, 6910, 7228, 7023, 7206, 7291, 4854, 2748, 6906,
            10082, 10080, 7272, 8127, 7271, 7274, 7275, 7796, 7797, 7267, 10081, 7795, 7273, 7608, 7606, 7604,
            13742, 13741, 13740, 13739, 12236, 13738, 13282, 12258, 12237, 12225, 12203, 13601, 13596, 12201,
            1063, 5400, 5713, 5715, 5714, 5717, 5712, 5716, 5399, 5401, 8580, 8443, 5711, 5710, 5721, 5720, 5719, 5722, 5709,
            9018, 9025, 9319, 9031, 9029, 9027, 9028, 9032, 9030, 16059, 9024, 9041, 9042, 9476, 9056, 9017, 9016, 9033, 8983,
            9543, 9537, 9502, 9499, 23872, 9156, 8923, 17808, 9039, 9040, 9037, 9034, 9038, 9036, 9938, 10076, 8929, 9019,
            11447, 11498, 11497, 14354, 14327, 14349, 13280, 11490, 11492, 16097,
            14326, 14322, 14321, 14323, 14325, 14324, 11501, 11489, 11487, 11467, 11488, 14690, 11496, 14506, 11486,
            10263, 9218, 9219, 9217, 9196, 9236, 9237, 16080, 9596, 10596, 10376, 10584, 9736, 10220, 10268, 9718, 9568,
            10393, 14684, 11058, 10558, 10516, 16387, 11143, 10808, 11032, 11120, 10997, 10811, 10813, 16101, 16102,
            10809, 10437, 10436, 11121, 10438, 10435, 10439, 10440,
            17913, 17911, 17910, 17914, 17912,
            14861, 10506, 14695, 10503, 11622, 14516, 10433, 10432, 16118, 10508, 10505, 11261, 10901, 10507, 10504, 10502, 1853,
            9816, 10264, 10509, 10899, 10339, 10429, 10430, 16042, 10363,
            14517, 14507, 14510, 11382, 15114, 14509, 14515, 11380, 14834, 15082, 15083, 15084, 15085,
            10184, 12118, 11982, 12259, 12057, 12056, 12264, 12098, 11988, 12018, 11502,
            12435, 13020, 12017, 11983, 14601, 11981, 14020, 11583, 12557, 10162,
            15348, 15341, 15340, 15370, 15369, 15339,
            15263, 15511, 15543, 15544, 15516, 15510, 15299, 15509, 15276, 15275, 15517, 15727, 15589,
            30549, 16803, 15930, 15929, 15956, 15953, 15952, 16028, 15931, 15932, 15928,
            15954, 15936, 16011, 16061, 16060, 16065, 16064, 16062, 16063, 15989, 15990, 25465,
            17306, 17308, 17537, 17307, 17536, 17381, 17380, 17377,
            25740, 17941, 17991, 17942, 17770, 18105, 17826, 17827, 17882,
            18341, 18343, 22930, 18344, 18371, 18373,
            17848, 17862, 18096, 28132, 18472, 23035, 18473,
            17797, 17796, 17798, 18731, 18667, 18732, 18708,
            16807, 20923, 16809, 16808, 17879, 17880, 17881,
            19218, 19710, 19219, 19221, 19220, 17976, 17975, 17978, 17980, 17977,
            20870, 20886, 20885, 20912, 20904, 24723, 24744, 24560, 24664,
            15550, 16151, 28194, 15687, 16457, 15691, 15688, 16524, 15689, 15690, 17225, 17229,
            16179, 16181, 16180, 17535, 17546, 17543, 17547, 17548, 18168, 17521, 17533, 17534,
            18831, 19044, 18835, 18836, 18834, 18832, 17257,
            29024, 28514, 23576, 23574, 23578, 28515, 29023, 23577, 28517, 29022, 24239, 23863,
            21216, 21217, 21215, 21214, 21213, 21212, 21875,
            19514, 19516, 18805, 19622, 20064, 20060, 20062, 20063, 21270, 21269, 21271, 21268, 21273, 21274, 21272,
            17767, 17808, 17888, 17842, 17968,
            22887, 22898, 22841, 22871, 22948, 23420, 23419, 23418, 22947, 23426, 22917, 22949, 22950, 22951, 22952,
            24891, 25319, 24850, 24882, 25038, 25165, 25166, 25741, 25315, 25840, 24892,
            23953, 27390, 24200, 23954, 23980, 27389, 24201,
            26798, 26796, 26731, 26832, 26928, 26929, 26930, 26763, 26794, 26723,
            28684, 28921, 29120,
            29309, 29308, 29310, 29311, 30258,
            26630, 26631, 27483, 26632, 27696,
            29315, 29313, 29312, 29316, 29266, 29314, 31134,
            29304, 29305, 29307, 29306, 29932,
            27977, 27975, 28234, 27978,
            28586, 28587, 28546, 28923,
            27654, 27447, 27655, 27656,
            26529, 26530, 26532, 32273, 26533, 29620,
            26668, 26687, 26693, 26861,
            35617, 35569, 35572, 35571, 35570,
            34702, 34701, 34705, 34657, 34703,
            34928, 35119, 35451,
            36497, 36502,
            36494, 36477, 36476, 36658,
            38112, 38113, 37226,
            30451, 30452, 30449, 28860,
            31125, 33993, 35013, 38433,
            28859,
            33113, 33118, 33186, 33293, 33670, 33329, 33651,
            32867, 32927, 32857, 32930, 33515, 34035, 32933, 32934, 33524,
            33350, 32906, 32865, 32845,
            33271, 33890, 33136, 33288, 32915, 32913, 32914, 32882, 33432, 34014, 32871,
            34796, 35144, 34799, 34797, 34780,
            34461, 34460, 34469, 34467, 34468, 34465, 34471, 34466, 34473, 34472, 34470, 34463, 34474, 34475,
            34458, 34451, 34459, 34448, 34449, 34445, 34456, 34447, 34441, 34454, 34444, 34455, 34450, 34453,
            34497, 34496, 34564,
            36612, 36855, 37813, 36626, 36627, 36678, 37972, 37970, 37973, 37955, 36789, 37950, 36853, 36597, 37217, 37025, 36661,
            39746, 39747, 39751, 39863, 39899, 40142,
            14889, 14888, 14890, 14887, 14464, 6109, 14461, 15205, 15204, 15305, 15203, 14454, 9026, 14457,
            18728, 12397, 17711, 18398, 18399, 18400, 18401, 18402
        };

        private readonly List<long> _instanceResetTimestampsUtcMs = new List<long>();
        private bool _scriptsLoaded;
        private bool _lfgEventsAttached;
        private uint _lastSyncedMapId;
        private uint _lastSyncedDungeonId;
        private long _lastLfgPollUtcMs;
        private long _lastQueueAttemptUtcMs;
        private long _lastRoleSetUtcMs;
        private long _lastProposalAcceptUtcMs;
        private long _lastTeleportInUtcMs;
        private long _lastTeleportOutUtcMs;
        private long _lastInstanceResetAttemptUtcMs;
        private int _instanceResetGeneration;
        private int _lastResetGeneration;
        private int _lastObservedResetGenOnFollower;
        private readonly HashSet<uint> _currentRunKilledBosses = new();
        private readonly HashSet<uint> _leaderImportedKilledBosses = new();
        private readonly HashSet<uint> _manuallySkippedBosses = new();
        private bool _regroupResumePending;
        private uint _lastSkippedBossEntry;

        public bool IsBossManuallySkipped(uint entry) =>
            entry != 0U && _manuallySkippedBosses.Contains(entry);

        internal static uint ResolveBossEntryToSkip(
            uint requestedEntry,
            uint currentBossEntry,
            IReadOnlyCollection<uint> livingRelevantBossEntries,
            uint finalBossEntry = 0U)
        {
            if (livingRelevantBossEntries == null || livingRelevantBossEntries.Count <= 1)
                return 0U;

            uint candidate = requestedEntry != 0U ? requestedEntry : currentBossEntry;
            if (candidate == 0U || (finalBossEntry != 0U && candidate == finalBossEntry) || !livingRelevantBossEntries.Contains(candidate))
                return 0U;

            return candidate;
        }

        public uint ConsumeLastSkippedBossEntry()
        {
            uint entry = _lastSkippedBossEntry;
            _lastSkippedBossEntry = 0U;
            return entry;
        }
        internal const float HotspotArrivalDistance = 4.5f;
        internal const long ResetPendingOutsideTimeoutMs = 20000L;
        // Trash is cleared one breadcrumb at a time: the leader never advances more than a
        // single step and refuses any step whose corridor still holds live hostile trash.
        internal const float DungeonAdvanceStepDistance = 18f;
        internal const float DungeonAdvanceTrashClearance = 12f;
        internal const float DungeonAdvanceClearanceHeight = 8f;
        internal const long DungeonStepBlacklistCooldownMs = 30000L;
        internal const long DoorBlockedStepBlacklistCooldownMs = 120000L;
        internal const int DungeonStepMaxConsecutiveFailures = 3;
        internal const long DungeonStepStallTimeoutMs = 4500L;
        internal const float DungeonStepMinProgressYards = 1.5f;
        internal const float DoorObservationRadius = 60f;
        internal const float DoorClearedConfirmRadius = 45f;
        internal const float DoorCorridorCrossTolerance = 6f;
        internal const float DoorCorridorHeightTolerance = 16f;
        internal const float DoorPlayerMaxDistance = 16f;
        internal const float DoorBlackspotRadius = 7f;
        internal const float DoorBlackspotHeight = 14f;
        // A boss may only be approached directly while it is already inside pull range;
        // farther bosses have to be reached through the cleared breadcrumb corridor.
        internal const float BossFallbackApproachDistance = 40f;
        private bool _runtimeInitialized;
        private bool _resetPendingOutside;
        private long _resetPendingOutsideSinceUtcMs;
        private uint _walkInRunDungeonId;
        private uint _walkInRunMapId;
        private uint _lastOutsideEntranceDungeonId;
        private uint _lastOutsideEntranceMapId;
        private WoWPoint _lastOutsideEntrancePoint = WoWPoint.Zero;
        private int _hotspotIndex;
        private readonly HashSet<int> _visitedFallbackHotspots = new();
        private uint _breadcrumbBossEntry;
        private int _breadcrumbIndex;
        private int _selectedBreadcrumbIndex = -1;
        private readonly Dictionary<uint, int> _altBossBreadcrumbIndex = new();
        internal const long EmptyBossArrivalGraceMs = 4000L;
        private static readonly HashSet<uint> EventBossEntries = new()
        {
            28234U,
            28921U,
            31134U
        };
        private uint _emptyBossArrivalEntry;
        private long _emptyBossArrivalSinceUtcMs;
        private long _lastEmptyBossArrivalTickUtcMs;
        private readonly HashSet<uint> _visitedEmptyAltBosses = new();
        private readonly Dictionary<(int X, int Y, int Z, uint MapId), long> _blacklistedNavPoints = new();
        private readonly Dictionary<(uint Entry, int X, int Y, int Z, uint MapId), ObservedClosedDoor> _observedClosedDoors = new();
        private readonly Dictionary<(uint Entry, int X, int Y, int Z, uint MapId), DynamicBlackspot> _observedDoorBlackspots = new();
        private readonly Dictionary<(uint Entry, int X, int Y, int Z, uint MapId), DynamicBlackspot> _suspendedExitDoorBlackspots = new();
        internal const long MaxExitDetourWindowMs = 20000L;
        private uint _exitProgressMapId;
        private WoWPoint _exitProgressAnchor;
        private readonly List<WoWPoint> _exitRecentAnchors = new();
        private long _exitProgressSinceUtcMs;
        private long _exitProgressGlobalStartUtcMs;
        private long _exitProgressLastTickUtcMs;
        private float _exitProgressBestDistanceToExit;

        internal readonly record struct ClosedDoorObstacleCandidate(uint Entry, string Name, WoWPoint Location);

        internal readonly record struct ObservedClosedDoor(uint Entry, string Name, WoWPoint Location, uint MapId, long UntilUtcMs)
        {
            internal required Dictionary<(int X, int Y, int Z, uint MapId), long> BlockedPoints { get; init; }
        }
        internal const long LeaderTargetCacheTtlMs = 350L;
        internal const float LeaderTargetCacheMoveTolerance = 2.0f;
        private long _cachedLeaderTargetUtcMs;
        private uint _cachedLeaderTargetMapId;
        private WoWPoint _cachedLeaderTargetOrigin = WoWPoint.Zero;
        private uint _cachedLeaderTargetBossEntry;
        private PoiType _cachedLeaderTargetPoiType;
        private WoWPoint _cachedLeaderTargetPoiLoc = WoWPoint.Zero;
        private int _cachedLeaderTargetBlacklistCount;
        private WoWPoint _cachedLeaderTargetResult = WoWPoint.Zero;
        private uint _lastUnreachableBossMapId;
        private WoWPoint _lastUnreachableBossLocation = WoWPoint.Zero;
        private bool _lfgRunCompletedAwaitingRequeue;
        private bool _countedCurrentWalkInEntry;
        private bool _townRunResumePending;
        internal const long ObjectFirstCompletionCooldownMs = 5000L;
        internal const long ObjectRepeatCompletionCooldownMs = 60000L;
        internal const long ObjectMaxCompletionCooldownMs = 300000L;
        internal const long ObjectRunningTimeoutMs = 12000L;
        internal const long ObjectTimeoutCooldownMs = 30000L;

        private sealed class DungeonObjectAttemptState
        {
            public int CompletionCount { get; set; }
            public long SuppressedUntilMs { get; set; }
        }

        private readonly Dictionary<ulong, DungeonObjectAttemptState> _objectAttemptStates = new();
        private readonly Dictionary<Composite, long> _suppressedObjectHandlersUntilMs = new();
        private Composite? _activeObjectBehavior;
        private Composite? _activeObjectHandler;
        private ulong _activeObjectGuid;
        private long _activeObjectRunningSinceMs;
        private string _activeObjectHandlerName = string.Empty;
        private readonly DiagnosticThrottle _navigationDiagnostic = new(5000L);
        private readonly DiagnosticThrottle _targetDiagnostic = new(5000L);
        private readonly DiagnosticThrottle _encounterDiagnostic = new(5000L);
        private readonly DiagnosticThrottle _groundAvoidanceDiagnostic = new(5000L);
        private readonly AvoidanceCastInterruptor _groundAvoidanceCastInterruptor = new();
        private readonly GroundAvoidanceProgress _groundAvoidanceProgress = new();
        private readonly DiagnosticThrottle _objectStartDiagnostic = new(5000L);
        private readonly DiagnosticThrottle _objectStopDiagnostic = new(5000L);
        private readonly DiagnosticThrottle _objectCompletionDiagnostic = new(5000L);
        private readonly DiagnosticThrottle _objectIdleDiagnostic = new(15000L);
        private Composite? _activeEncounterBehavior;
        private WoWUnit? _activeEncounterTarget;
        internal const long EncounterScriptStallTimeoutMs = 20000L;
        internal const long EncounterScriptStallCooldownMs = 15000L;
        private WoWPoint _encounterScriptStallAnchor = WoWPoint.Zero;
        private long _encounterScriptStallSinceUtcMs;
        private long _encounterScriptSuppressedUntilUtcMs;

        public int InstanceResetGeneration => _instanceResetGeneration;
        internal int SyncedResetGeneration => _lastResetGeneration;

        public void InitializeRuntime(SquadSettings settings)
        {
            if (SquadContext.ResolveBotMode(SquadContext.GetLeaderStateSnapshot(), settings) == SquadBotMode.Dungeon)
                InitializeDungeonRuntime();
        }

        private void InitializeDungeonRuntime()
        {
            if (_runtimeInitialized)
                return;

            if (!_scriptsLoaded)
            {
                DungeonManager.LoadDungeonScripts();
                _scriptsLoaded = true;
            }

            if (!_lfgEventsAttached)
            {
                LfgManager.AttachLfgEvents();
                _lfgEventsAttached = true;
            }

            WorldObstacleManager.Initialize();
            _runtimeInitialized = true;
            _lastSyncedMapId = 0;
            _lastSyncedDungeonId = 0;
            _lastLfgPollUtcMs = 0;
            _lastQueueAttemptUtcMs = 0;
            _lastRoleSetUtcMs = 0;
            _lastProposalAcceptUtcMs = 0;
            _lastTeleportOutUtcMs = 0;
            _lastInstanceResetAttemptUtcMs = 0;
            _lastObservedResetGenOnFollower = 0;
            _groundAvoidanceProgress.Reset();
            _groundAvoidanceCastInterruptor.Reset();
            ResetLeaderNavigationState();
            _lfgRunCompletedAwaitingRequeue = false;
            _townRunResumePending = false;
            _regroupResumePending = false;
            _manuallySkippedBosses.Clear();
            ClearResetPendingOutside();
            ClearObjectScriptTracking();
            DungeonManager.IsObjectHandlerSuppressed = IsDungeonObjectSuppressed;
            DungeonManager.IsObjectHandlerCompositeSuppressed = IsDungeonObjectCompositeSuppressed;
            StopActiveEncounter();
        }

        public void ShutdownRuntime()
        {
            StopActiveObjectAvoidanceBehavior();
            StopActiveEncounter();
            StopActiveObjectBehavior();
            DungeonManager.IsObjectHandlerSuppressed = null;
            DungeonManager.IsObjectHandlerCompositeSuppressed = null;
            ClearObjectScriptTracking();
            if (_lfgEventsAttached)
            {
                try { LfgManager.DetachLfgEvents(); } catch { }
                _lfgEventsAttached = false;
            }
            try { global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ReleaseScriptMovementBlocks(); } catch { }
            try { DungeonManager.Clear(); } catch { }
            try { BossManager.Reset(); } catch { }
            _currentRunKilledBosses.Clear();
            _leaderImportedKilledBosses.Clear();
            _manuallySkippedBosses.Clear();
            try { WorldObstacleManager.Shutdown(); } catch { }
            try { AvoidanceManager.Clear(); } catch { }
            _runtimeInitialized = false;
            _lastSyncedMapId = 0;
            _lastSyncedDungeonId = 0;
            _groundAvoidanceProgress.Reset();
            _groundAvoidanceCastInterruptor.Reset();
            ResetLeaderNavigationState();
            _lfgRunCompletedAwaitingRequeue = false;
            _townRunResumePending = false;
            _regroupResumePending = false;
            _lastInstanceResetAttemptUtcMs = 0;
            _lastObservedResetGenOnFollower = 0;
            ClearWalkInRun();
        }

        private void ResetLeaderNavigationState()
        {
            _hotspotIndex = 0;
            _visitedFallbackHotspots.Clear();
            _breadcrumbBossEntry = 0;
            _breadcrumbIndex = 0;
            _selectedBreadcrumbIndex = -1;
            _altBossBreadcrumbIndex.Clear();
            ClearEmptyBossArrival();
            _visitedEmptyAltBosses.Clear();
            _blacklistedNavPoints.Clear();
            _observedClosedDoors.Clear();
            _suspendedExitDoorBlackspots.Clear();
            ClearExitProgressTracking();
            if (_observedDoorBlackspots.Count > 0)
            {
                var staleDoorBlackspots = _observedDoorBlackspots.Values.ToArray();
                _observedDoorBlackspots.Clear();
                try
                {
                    DynamicBlackspotManager.RemoveBlackspots(staleDoorBlackspots);
                    if (Navigator.NavigationProvider != null)
                    {
                        DynamicBlackspotManager.Pulse();
                        Navigator.Clear();
                    }
                }
                catch { }
            }
            ClearLeaderTargetCache();
        }

        public void StopActiveEncounter()
        {
            var active = _activeEncounterBehavior;
            _activeEncounterBehavior = null;
            var target = _activeEncounterTarget;
            _activeEncounterTarget = null;
            if (active != null)
            {
                try { active.Stop(target); } catch { }
            }
        }

        internal void StopActiveObjectAvoidanceBehavior()
        {
            DungeonManager.StopObjectAvoidanceHandlersBehaviorIfRunning();
        }

        internal bool TryRunObjectAvoidanceBehaviors()
        {
            var me = StyxWoW.Me;
            if (me == null || DungeonManager.CurrentDungeon == null || !IsInDungeonMap(me))
            {
                StopActiveObjectAvoidanceBehavior();
                return false;
            }

            var behavior = DungeonManager.CurrentObjectAvoidanceHandlersBehavior;
            if (!behavior.IsRunning)
                behavior.Start(null);
            RunStatus status = behavior.Tick(null);
            return status == RunStatus.Running || status == RunStatus.Success;
        }

        public void StopActiveEncounterScriptBehavior()
        {
            DungeonManager.StopEncounterHandlersBehaviorIfRunning();
            ResetEncounterScriptStallTracking();
            StopActiveEncounter();
        }

        public void PulseEnvironment(SquadSettings settings, SquadLeaderState? leader, long nowUtcMs)
        {
            if (SquadContext.ResolveBotMode(leader, settings) != SquadBotMode.Dungeon)
            {
                if (_runtimeInitialized)
                    ShutdownRuntime();
                return;
            }

            InitializeDungeonRuntime();

            global::Bots.DungeonBuddy.Helpers.ScriptHelpers.UpdateMovementBlocks();
            AvoidanceManager.Update();
            DynamicBlackspotManager.Pulse();

            if (nowUtcMs - _lastLfgPollUtcMs >= 750L)
            {
                _lastLfgPollUtcMs = nowUtcMs;
                string mode = SafeGetLfgMode();
                if (mode == "proposal" && !LfgManager.ProposalPending)
                    LfgManager.MarkProposalPending();
                else if (mode == "rolecheck" && !LfgManager.RoleCheckPending)
                    LfgManager.RoleCheckPending = true;
            }

            SyncActiveDungeon(settings, leader);
            var deadBossCheck = BossManager.CreateCheckForDeadBossBehavior();
            deadBossCheck.Start(null);
            try { deadBossCheck.Tick(null); }
            finally { deadBossCheck.Stop(null); }
        }

        private void SyncActiveDungeon(SquadSettings settings, SquadLeaderState? leader)
        {
            var me = StyxWoW.Me;
            if (me == null)
                return;

            bool inDungeonMap = IsInDungeonMap(me);
            uint lfgId = LfgManager.CurrentLfgDungeonId;
            SquadDungeonEntryMode entryMode = leader?.DungeonEntryMode ?? settings.DungeonEntryMode;

            uint desiredDungeonId = 0;
            if (inDungeonMap)
            {
                int currentGen = settings.IsCoordinator ? _instanceResetGeneration : leader?.InstanceResetGeneration ?? _instanceResetGeneration;
                bool generationChanged = currentGen != _lastResetGeneration;
                if (generationChanged)
                {
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] reset generation changed: old={0} new={1} map={2} dungeon={3} killedBefore={4}",
                        _lastResetGeneration, currentGen, me.MapId, _lastSyncedDungeonId, string.Join(",", _currentRunKilledBosses)));
                    StopActiveEncounter();
                    DungeonManager.StopEncounterHandlersBehaviorIfRunning();
                    StopActiveObjectBehavior();
                    DungeonManager.Clear();
                    BossManager.Reset();
                    _currentRunKilledBosses.Clear();
                    _leaderImportedKilledBosses.Clear();
                    _manuallySkippedBosses.Clear();
                    ResetLeaderNavigationState();
                    ClearObjectScriptTracking();
                    _lastSyncedDungeonId = 0;
                    _lastResetGeneration = currentGen;
                    _townRunResumePending = false;
                    _regroupResumePending = false;
                }

                if (entryMode != SquadDungeonEntryMode.WalkInPortalFarm && lfgId > 0)
                {
                    desiredDungeonId = lfgId;
                }
                else if (entryMode == SquadDungeonEntryMode.WalkInPortalFarm)
                {
                    desiredDungeonId = ResolveWalkInTarget(settings, leader, SquadContext.GetEffectiveProfileLevel(), !me.IsHorde);
                }
                else if (!settings.IsCoordinator && leader?.ActiveDungeonMapId == me.MapId)
                {
                    desiredDungeonId = leader.ActiveDungeonId;
                }

                if (desiredDungeonId == 0)
                {
                    try { desiredDungeonId = DbProfileManager.GetLfgDungeonIdFromMapId(me.MapId); }
                    catch { desiredDungeonId = 0; }
                }

                if (desiredDungeonId > 0 && (generationChanged || _lastSyncedDungeonId != desiredDungeonId || _lastSyncedMapId != me.MapId || DungeonManager.CurrentDungeon == null))
                {
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] syncing dungeon: previousId={0} newId={1} previousMap={2} map={3} generationChanged={4} missingScript={5} restoringKilled={6}",
                        _lastSyncedDungeonId, desiredDungeonId, _lastSyncedMapId, me.MapId, generationChanged,
                        DungeonManager.CurrentDungeon == null, string.Join(",", _currentRunKilledBosses)));
                    StopActiveEncounter();
                    StopActiveObjectBehavior();
                    ResetLeaderNavigationState();
                    ClearObjectScriptTracking();
                    DungeonManager.SetDungeonById(desiredDungeonId);
                    BossManager.RestoreKilledBosses(_currentRunKilledBosses);
                    LfgManager.DungeonCompletedReason = CompleteReason.None;
                    _lfgRunCompletedAwaitingRequeue = false;
                    _townRunResumePending = false;
                    _regroupResumePending = false;
                    _lastSyncedDungeonId = desiredDungeonId;
                    _lastSyncedMapId = me.MapId;
                }
                else if (desiredDungeonId > 0 && DungeonManager.CurrentDungeon != null)
                {
                    _townRunResumePending = false;
                    _regroupResumePending = false;
                    foreach (var b in BossManager.Bosses)
                    {
                        if (b.IsDead)
                        {
                            _currentRunKilledBosses.Add(b.EntryId);
                        }
                        else
                        {
                            _currentRunKilledBosses.Remove(b.EntryId);
                            _leaderImportedKilledBosses.Remove(b.EntryId);
                        }
                    }
                    if (settings.IsCoordinator && SquadContext.TryConsumeSkipBossRequest(out uint requestedSkipEntry))
                    {
                        bool? skipIsHorde = me != null && StyxWoW.IsInGame ? (bool?)me.IsHorde : null;
                        bool skipKillOptional = BossManager.KillOptionalBossesEnabled;
                        var livingRelevantBosses = BossManager.Bosses
                            .Where(b => !b.IsDead &&
                                        BossManager.IsBossAvailableToFaction(b, skipIsHorde) &&
                                        (!b.IsOptional || skipKillOptional))
                            .ToList();
                        uint finalBossEntry = livingRelevantBosses
                            .FirstOrDefault(b => BossManager.IsBossFinalForFaction(b, skipIsHorde))?.EntryId ?? 0U;
                        var currentBossForSkip = BossManager.SelectCurrentBoss(skipKillOptional, skipIsHorde);
                        uint entryToSkip = ResolveBossEntryToSkip(
                            requestedSkipEntry,
                            currentBossForSkip?.EntryId ?? 0U,
                            livingRelevantBosses.Select(b => b.EntryId).ToList(),
                            finalBossEntry);
                        if (entryToSkip != 0U)
                        {
                            string skippedName = livingRelevantBosses.FirstOrDefault(b => b.EntryId == entryToSkip)?.Name ?? string.Empty;
                            BossManager.RestoreKilledBosses(new[] { entryToSkip });
                            _currentRunKilledBosses.Add(entryToSkip);
                            _manuallySkippedBosses.Add(entryToSkip);
                            StopActiveEncounter();
                            DungeonManager.StopEncounterHandlersBehaviorIfRunning();
                            StopActiveObjectBehavior();
                            ResetLeaderNavigationState();
                            ClearObjectScriptTracking();
                            Navigator.Clear();
                            _lastSkippedBossEntry = entryToSkip;
                            var nextBoss = BossManager.SelectCurrentBoss(skipKillOptional, skipIsHorde);
                            Logging.Write("[PartyGrind BossSkip] Skipped boss={0}:{1} next={2}:{3}",
                                entryToSkip, skippedName, nextBoss?.EntryId ?? 0U, nextBoss?.Name ?? "none");
                        }
                        else
                        {
                            Logging.Write("[PartyGrind BossSkip] Ignored skip request entry={0} (last/final or invalid boss)", requestedSkipEntry);
                        }
                    }
                    if (!settings.IsCoordinator && leader != null &&
                        leader.ActiveDungeonId == desiredDungeonId &&
                        leader.ActiveDungeonMapId == me.MapId &&
                        !generationChanged)
                    {
                        var (toMarkDead, toRevive) = ReconcileLeaderKilledBosses(
                            leader.KilledBossEntries,
                            _currentRunKilledBosses,
                            _leaderImportedKilledBosses);
                        if (toMarkDead.Count > 0)
                        {
                            foreach (uint entry in toMarkDead)
                            {
                                _currentRunKilledBosses.Add(entry);
                                _leaderImportedKilledBosses.Add(entry);
                            }
                            BossManager.RestoreKilledBosses(toMarkDead);
                            DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] syncing killed bosses from leader: entries={0}", string.Join(",", toMarkDead)));
                        }
                        if (toRevive.Count > 0)
                        {
                            foreach (uint entry in toRevive)
                            {
                                _currentRunKilledBosses.Remove(entry);
                                _leaderImportedKilledBosses.Remove(entry);
                            }
                            BossManager.RestoreAliveBosses(toRevive);
                            DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] reviving leader-retracted bosses: entries={0}", string.Join(",", toRevive)));
                        }
                    }
                }
            }
            else
            {
                bool isCorpseRun = me != null && (me.Dead || me.IsGhost || leader?.Phase == SquadPhase.CorpseRun);
                bool townRunSignal = leader?.Phase == SquadPhase.TownRun || leader?.IsTownRunActive == true || leader?.TownRunInterrupted == true;
                bool regroupSignal = leader != null && leader.DungeonRegroupPhase != SquadDungeonRegroupPhase.Idle;
                bool resetPending = leader != null && leader.DungeonResetPhase != SquadDungeonResetPhase.Idle;
                if (townRunSignal && !_lfgRunCompletedAwaitingRequeue && !resetPending && _lastSyncedDungeonId != 0)
                    _townRunResumePending = true;
                if (regroupSignal && !_lfgRunCompletedAwaitingRequeue && !resetPending && _lastSyncedDungeonId != 0)
                    _regroupResumePending = true;
                if (_lfgRunCompletedAwaitingRequeue || resetPending)
                {
                    _townRunResumePending = false;
                    _regroupResumePending = false;
                }
                bool isTownRunTemporaryExit = (townRunSignal || _townRunResumePending) && !_lfgRunCompletedAwaitingRequeue && !resetPending;
                bool isRegroupTemporaryExit = (regroupSignal || _regroupResumePending) && !_lfgRunCompletedAwaitingRequeue && !resetPending;
                if ((isCorpseRun || isTownRunTemporaryExit || isRegroupTemporaryExit) && _lastSyncedDungeonId != 0)
                {
                    StopActiveEncounter();
                    DungeonManager.StopEncounterHandlersBehaviorIfRunning();
                    StopActiveObjectBehavior();
                    StopActiveObjectAvoidanceBehavior();
                }
                else if (!isCorpseRun && !isTownRunTemporaryExit && !isRegroupTemporaryExit && _lastSyncedDungeonId != 0)
                {
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] clearing dungeon runtime after leaving map: dungeon={0} previousMap={1} map={2} killedBefore={3}",
                        _lastSyncedDungeonId, _lastSyncedMapId, me.MapId, string.Join(",", _currentRunKilledBosses)));
                    StopActiveEncounter();
                    StopActiveObjectBehavior();
                    DungeonManager.Clear();
                    BossManager.Reset();
                    _lastSyncedDungeonId = 0;
                    ResetLeaderNavigationState();
                    _currentRunKilledBosses.Clear();
                    _leaderImportedKilledBosses.Clear();
                    _manuallySkippedBosses.Clear();
                    ClearObjectScriptTracking();
                }
                _lastSyncedMapId = me.MapId;
            }
        }

        private uint ResolveWalkInTarget(SquadSettings settings, SquadLeaderState? leader, int level, bool isAlliance)
        {
            if (!settings.IsCoordinator && leader != null)
                return leader.ActiveDungeonId;

            return _walkInRunDungeonId != 0 ? _walkInRunDungeonId : ResolveTargetDungeonId(settings, level, isAlliance);
        }

        public static bool IsInDungeonMap(LocalPlayer? me)
        {
            if (me == null)
                return false;
            try
            {
                return me.CurrentMap.IsDungeon || me.CurrentMap.IsRaid;
            }
            catch
            {
                return false;
            }
        }

        internal static string BuildIsInPartyOrRaidScript() =>
            "return (GetNumPartyMembers() > 0 or GetNumRaidMembers() > 0) and 1 or 0";

        internal static string BuildEmptyGroupResetScript() =>
            "if GetNumPartyMembers() == 0 and GetNumRaidMembers() == 0 then ResetInstances(); return 1 end return 0";

        private static bool IsInPartyOrRaidLua() =>
            Lua.GetReturnVal<int>(BuildIsInPartyOrRaidScript(), 0) == 1;

        public static string SafeGetLfgMode()
        {
            try
            {
                return (Lua.GetReturnVal<string>("return GetLFGMode() or ''", 0) ?? string.Empty).ToLowerInvariant();
            }
            catch
            {
                return string.Empty;
            }
        }

        public static bool HasDeserterOrRandomCooldown()
        {
            var me = StyxWoW.Me;
            if (!StyxWoW.IsInWorld || me is not { IsValid: true, IsAlive: true } || me.IsGhost)
                return true;
            try
            {
                return me.HasAura(71041) || me.HasAura(26013);
            }
            catch (OverflowException)
            {
                SquadPartySyncService.LogAction("Dungeon: LFG cooldown unreadable; deferring queue");
                return true;
            }
        }

        public static uint ResolveTargetDungeonId(
            SquadSettings settings,
            int effectiveSquadMinLevel,
            bool isAlliance,
            IReadOnlyList<DungeonBracketEntry>? playlistOverride = null)
        {
            uint[] explicitIds = settings.GetSelectedDungeonIds();
            if (explicitIds.Length > 0)
            {
                if (explicitIds.Length == 1 || effectiveSquadMinLevel <= 0)
                    return explicitIds[0];

                var playlist = playlistOverride ?? DefaultBracketPlaylist;
                foreach (uint id in explicitIds)
                {
                    var match = playlist.FirstOrDefault(e => e.DungeonId == id);
                    if (match.DungeonId == id && effectiveSquadMinLevel >= match.MinLevel && effectiveSquadMinLevel <= match.MaxLevel)
                        return id;
                }
                return explicitIds[0];
            }

            if (effectiveSquadMinLevel <= 0)
                return 0;

            var entries = playlistOverride ?? DefaultBracketPlaylist;
            DungeonBracketEntry? best = null;
            foreach (var entry in entries)
            {
                if (isAlliance && !entry.AllianceFriendly)
                    continue;
                if (!isAlliance && !entry.HordeFriendly)
                    continue;
                if (effectiveSquadMinLevel >= entry.MinLevel && effectiveSquadMinLevel <= entry.MaxLevel)
                {
                    if (best == null || entry.MinLevel > best.Value.MinLevel)
                        best = entry;
                }
            }

            if (best.HasValue)
                return best.Value.DungeonId;

            var fallback = entries
                .Where(e => (isAlliance && e.AllianceFriendly) || (!isAlliance && e.HordeFriendly))
                .Where(e => e.MinLevel <= effectiveSquadMinLevel)
                .OrderByDescending(e => e.MaxLevel)
                .FirstOrDefault();
            return fallback.DungeonId;
        }

        public static (bool HasRandomPlayers, ulong EffectiveTankGuid) EvaluatePartyComposition(
            ulong coordinatorGuid,
            SquadRole coordinatorRole,
            IReadOnlyCollection<ulong> squadBotGuids,
            IReadOnlyList<(ulong Guid, bool IsTankRoleAssigned, bool IsAlive)> inGamePartyMembers)
        {
            var configuredTanks = coordinatorRole == SquadRole.TankLeader
                ? new[] { coordinatorGuid }
                : Array.Empty<ulong>();
            return EvaluatePartyComposition(squadBotGuids, inGamePartyMembers, configuredTanks);
        }

        internal static (bool HasRandomPlayers, ulong EffectiveTankGuid) EvaluatePartyComposition(
            IReadOnlyCollection<ulong> squadBotGuids,
            IReadOnlyList<(ulong Guid, bool IsTankRoleAssigned, bool IsAlive)> inGamePartyMembers,
            IReadOnlyCollection<ulong> configuredTanks)
        {
            bool hasRandom = false;
            ulong assignedTankGuid = 0UL;
            ulong configuredTankGuid = 0UL;

            foreach (var pm in inGamePartyMembers)
            {
                if (pm.Guid == 0)
                    continue;
                if (!squadBotGuids.Contains(pm.Guid))
                    hasRandom = true;
                if (pm.IsTankRoleAssigned && pm.IsAlive && assignedTankGuid == 0UL)
                    assignedTankGuid = pm.Guid;
                if (pm.IsAlive && configuredTankGuid == 0UL && configuredTanks.Contains(pm.Guid))
                    configuredTankGuid = pm.Guid;
            }

            return (hasRandom, assignedTankGuid != 0UL ? assignedTankGuid : configuredTankGuid);
        }

        private void ClearWalkInRun()
        {
            ClearResetPendingOutside();
            _walkInRunDungeonId = 0;
            _walkInRunMapId = 0;
            _lastOutsideEntranceDungeonId = 0;
            _lastOutsideEntranceMapId = 0;
            _lastOutsideEntrancePoint = WoWPoint.Zero;
            ResetLeaderNavigationState();
            _countedCurrentWalkInEntry = false;
            _lfgRunCompletedAwaitingRequeue = false;
            _townRunResumePending = false;
            _regroupResumePending = false;
            _currentRunKilledBosses.Clear();
            _leaderImportedKilledBosses.Clear();
            _manuallySkippedBosses.Clear();
        }

        internal static bool HasFreshExitEvidence(
            ulong participantGuid, IReadOnlyList<SquadConnectedMemberSnapshot> connected, long completedAtUtcMs, long nowUtcMs)
        {
            return connected.Any(m => m.IsConnected &&
                                      m.LastStateReceivedUtcMs > completedAtUtcMs &&
                                      m.LastStateReceivedUtcMs <= nowUtcMs &&
                                      nowUtcMs - m.LastStateReceivedUtcMs <= 5000L &&
                                      m.LatestState is { HasDungeonTelemetry: true, HasValidMap: true, IsInsideDungeon: false } state &&
                                      state.Guid == participantGuid);
        }

        internal static bool AreAllRunParticipantsOutside(
            IReadOnlyCollection<ulong> participantGuids,
            ulong coordinatorGuid,
            IReadOnlyList<SquadConnectedMemberSnapshot> connected,
            long completedAtUtcMs,
            long nowUtcMs)
        {
            if (completedAtUtcMs <= 0)
                return false;

            foreach (ulong guid in participantGuids)
            {
                if (guid == 0 || guid == coordinatorGuid)
                    continue;
                if (!HasFreshExitEvidence(guid, connected, completedAtUtcMs, nowUtcMs))
                    return false;
            }

            foreach (var snap in connected)
            {
                if (!snap.IsConnected)
                    continue;
                ulong guid = snap.LatestState?.Guid ?? snap.Handshake.Guid;
                if (guid == 0 || guid == coordinatorGuid)
                    continue;
                if (!HasFreshExitEvidence(guid, connected, completedAtUtcMs, nowUtcMs))
                    return false;
            }

            return true;
        }

        public void RecordWalkInEntry(long nowUtcMs)
        {
            PruneResetHistory(nowUtcMs);
            _instanceResetTimestampsUtcMs.Add(nowUtcMs);
            _countedCurrentWalkInEntry = true;
        }

        public void RecordInstanceReset(long nowUtcMs)
        {
            PruneResetHistory(nowUtcMs);
            if (!_countedCurrentWalkInEntry)
            {
                _instanceResetTimestampsUtcMs.Add(nowUtcMs);
            }
            _instanceResetGeneration++;
            ClearWalkInRun();
        }

        public void PruneResetHistory(long nowUtcMs)
        {
            const long OneHourMs = 3600_000L;
            _instanceResetTimestampsUtcMs.RemoveAll(ts => nowUtcMs - ts >= OneHourMs);
        }

        public int GetHourlyResetCount(long nowUtcMs)
        {
            PruneResetHistory(nowUtcMs);
            return _instanceResetTimestampsUtcMs.Count;
        }

        public int GetLockoutRemainingSeconds(long nowUtcMs, int maxInstancesPerHour)
        {
            PruneResetHistory(nowUtcMs);
            int cap = Math.Max(1, maxInstancesPerHour);
            if (_instanceResetTimestampsUtcMs.Count < cap)
                return 0;

            long oldest = _instanceResetTimestampsUtcMs.Min();
            long unlockAt = oldest + 3600_000L;
            long remMs = Math.Max(0L, unlockAt - nowUtcMs);
            return (int)Math.Ceiling(remMs / 1000.0);
        }

        internal bool CanReenterCurrentWalkInRun => _countedCurrentWalkInEntry && !_resetPendingOutside;

        internal int GetWalkInEntryLockoutRemainingSeconds(long nowUtcMs, int maxInstancesPerHour) =>
            CanReenterCurrentWalkInRun ? 0 : GetLockoutRemainingSeconds(nowUtcMs, maxInstancesPerHour);

        public bool IsResetPendingOutside => _resetPendingOutside;

        public void MarkResetPendingOutside()
        {
            _resetPendingOutside = true;
            _resetPendingOutsideSinceUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        internal static bool ShouldAbandonResetPendingOutside(bool resetIssued, long pendingSinceUtcMs, long nowUtcMs) =>
            !resetIssued &&
            pendingSinceUtcMs > 0 &&
            nowUtcMs - pendingSinceUtcMs >= ResetPendingOutsideTimeoutMs;

        private void ClearResetPendingOutside()
        {
            _resetPendingOutside = false;
            _resetPendingOutsideSinceUtcMs = 0;
        }

        internal static (int KilledBosses, int TotalBosses, bool FinalBossKilled, bool IsComplete) EvaluateBossProgress(
            IReadOnlyList<BossManager.Boss> bosses,
            BossManager.Boss? currentBoss,
            bool killOptionalBosses,
            bool? isHorde,
            bool inDungeon,
            CompleteReason lfgCompletedReason)
        {
            int totalBosses = bosses.Count(b =>
                BossManager.IsBossAvailableToFaction(b, isHorde) &&
                (!b.IsOptional || killOptionalBosses));
            int killedBosses = bosses.Count(b =>
                b.IsDead &&
                BossManager.IsBossAvailableToFaction(b, isHorde) &&
                (!b.IsOptional || killOptionalBosses));
            bool finalBossKilled = bosses.Any(b =>
                b.IsDead && BossManager.IsBossFinalForFaction(b, isHorde));
            bool complete = inDungeon && (
                lfgCompletedReason != CompleteReason.None ||
                finalBossKilled ||
                (totalBosses > 0 && currentBoss == null));
            return (killedBosses, totalBosses, finalBossKilled, complete);
        }

        public SquadDungeonSnapshot CaptureSnapshot(SquadSettings settings, IReadOnlyList<SquadConnectedMemberSnapshot> connected, int effectiveMinLevel, long nowUtcMs)
        {
            var me = StyxWoW.Me;
            var botGuids = new HashSet<ulong>();
            var configuredTanks = new HashSet<ulong>();
            if (me != null && me.Guid != 0)
            {
                botGuids.Add(me.Guid);
                if (settings.Role == SquadRole.TankLeader)
                    configuredTanks.Add(me.Guid);
            }
            foreach (var c in connected)
            {
                if (c.IsConnected && c.Handshake.Guid != 0)
                {
                    botGuids.Add(c.Handshake.Guid);
                    if (c.Handshake.Role == SquadRole.TankLeader)
                        configuredTanks.Add(c.Handshake.Guid);
                }
                if (c.LatestState != null && c.LatestState.Guid != 0)
                    botGuids.Add(c.LatestState.Guid);
            }

            var partyList = new List<(ulong Guid, bool IsTankRoleAssigned, bool IsAlive)>();
            if (me != null)
            {
                bool meTankAssigned = (me.Role & WoWPartyMember.GroupRole.Tank) != 0;
                partyList.Add((me.Guid, meTankAssigned, me.IsAlive));
                foreach (var pm in me.GroupInfo.AllMembers)
                {
                    if (pm.Guid == 0 || pm.Guid == me.Guid)
                        continue;
                    bool isTank = pm.HasRole(WoWPartyMember.GroupRole.Tank);
                    var pObj = pm.ToPlayer();
                    bool alive = pObj is { IsValid: true } ? pObj.IsAlive : (pm.IsOnline && !pm.Dead && !pm.Ghost);
                    partyList.Add((pm.Guid, isTank, alive));
                }
            }

            var (hasRandom, effectiveTankGuid) = EvaluatePartyComposition(botGuids, partyList, configuredTanks);

            bool inDungeon = IsInDungeonMap(me);
            bool walkIn = settings.DungeonEntryMode == SquadDungeonEntryMode.WalkInPortalFarm;
            var currentDungeon = DungeonManager.CurrentDungeon;
            uint activeId = inDungeon ? currentDungeon?.DungeonId ?? _lastSyncedDungeonId : 0U;
            if (activeId == 0)
            {
                activeId = walkIn
                    ? ResolveWalkInTarget(settings, SquadContext.GetLeaderStateSnapshot(), effectiveMinLevel, me == null || !me.IsHorde)
                    : LfgManager.CurrentLfgDungeonId;
                if (!inDungeon && settings.IsCoordinator && settings.DungeonEntryMode == SquadDungeonEntryMode.LfgSpecificByBracket)
                    activeId = ResolveTargetDungeonId(settings, effectiveMinLevel, me == null || !me.IsHorde);
            }

            WoWPoint portal = inDungeon && currentDungeon != null
                ? currentDungeon.Entrance
                : (activeId > 0 ? DungeonManager.GetEntranceForDungeon(activeId) : WoWPoint.Zero);
            if (!inDungeon && activeId > 0 && me != null && StyxWoW.IsInWorld && me.IsAlive && !me.IsGhost &&
                ShouldCaptureOutsideEntrance(me.Location, portal))
            {
                _lastOutsideEntranceDungeonId = activeId;
                _lastOutsideEntranceMapId = me.MapId;
                _lastOutsideEntrancePoint = portal;
            }
            if (portal == WoWPoint.Zero && activeId > 0)
            {
                uint? expectedMapId = !inDungeon && me != null ? me.MapId : null;
                portal = GetRecentOutsideEntrance(activeId, expectedMapId);
            }
            WoWPoint exit = currentDungeon?.ExitLocation ?? WoWPoint.Zero;

            bool? isHorde = me != null && StyxWoW.IsInGame ? (bool?)me.IsHorde : null;
            bool killOptionalBosses = BossManager.KillOptionalBossesEnabled;
            var bosses = BossManager.Bosses;
            var currentBoss = BossManager.SelectCurrentBoss(killOptionalBosses, isHorde);
            var (killedBosses, totalBosses, _, complete) = EvaluateBossProgress(
                bosses,
                currentBoss,
                killOptionalBosses,
                isHorde,
                inDungeon,
                LfgManager.DungeonCompletedReason);

            bool isInPartyOrRaid = partyList.Count > 1;
            bool attendanceConfirmed = true;
            var partyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (me != null && !string.IsNullOrWhiteSpace(me.Name))
                partyNames.Add(me.Name.Trim());
            if (StyxWoW.IsInGame && me != null)
            {
                bool luaRosterReadSucceeded = false;
                try
                {
                    isInPartyOrRaid = IsInPartyOrRaidLua();
                    string luaRoster = Lua.GetReturnVal<string>(
                        "local s='' " +
                        "if GetNumRaidMembers() > 0 then " +
                            "for i=1,GetNumRaidMembers() do local n,_,_,_,_,_,_,online=GetRaidRosterInfo(i) if n and n~='' and online then s=s..n..';' end end " +
                        "elseif GetNumPartyMembers() > 0 then " +
                            "for i=1,GetNumPartyMembers() do local n=UnitName('party'..i) if n and n~='' and UnitIsConnected('party'..i) then s=s..n..';' end end " +
                        "end return s", 0) ?? string.Empty;
                    foreach (string entry in luaRoster.Split(';', StringSplitOptions.RemoveEmptyEntries))
                        partyNames.Add(entry.Trim());
                    luaRosterReadSucceeded = true;
                }
                catch { }

                if (!luaRosterReadSucceeded)
                {
                    int validMembers = 0;
                    foreach (var pm in me.GroupInfo.AllMembers)
                    {
                        if (pm.Guid != 0 && pm.IsOnline && !string.IsNullOrWhiteSpace(pm.Name))
                        {
                            partyNames.Add(pm.Name.Trim());
                            validMembers++;
                        }
                    }
                    if (isInPartyOrRaid && validMembers == 0)
                        attendanceConfirmed = false;
                }
            }
            else if (me != null)
            {
                foreach (var pm in me.GroupInfo.AllMembers)
                {
                    if (pm.Guid != 0 && !string.IsNullOrWhiteSpace(pm.Name))
                        partyNames.Add(pm.Name.Trim());
                }
            }

            var requiredNames = new HashSet<string>(settings.GetExpectedMemberNames(), StringComparer.OrdinalIgnoreCase);
            if (requiredNames.Count == 0)
            {
                foreach (var c in connected.Where(c => c.IsConnected && !string.IsNullOrWhiteSpace(c.CharacterName)))
                    requiredNames.Add(c.CharacterName.Trim());
            }
            if (me != null && !string.IsNullOrWhiteSpace(me.Name))
                requiredNames.Add(me.Name.Trim());
            bool allExpectedMembersInParty = attendanceConfirmed && requiredNames.All(partyNames.Contains);

            if (settings.IsCoordinator && me != null)
            {
                if (inDungeon)
                {
                    if (walkIn && !_countedCurrentWalkInEntry)
                    {
                        RecordWalkInEntry(nowUtcMs);
                    }
                    _walkInRunDungeonId = activeId;
                    _walkInRunMapId = me.MapId;
                    if (complete && !_resetPendingOutside)
                        MarkResetPendingOutside();
                }
            }

            if (!walkIn && inDungeon && complete)
                _lfgRunCompletedAwaitingRequeue = true;

            uint? instanceMapId = null;
            if (activeId > 0)
            {
                try
                {
                    var dbc = LfgDungeons.GetById(activeId);
                    if (dbc != null && dbc.MapId >= 0)
                        instanceMapId = (uint)dbc.MapId;
                }
                catch { }
            }

            return new SquadDungeonSnapshot
            {
                IsInsideDungeon = inDungeon,
                ActiveDungeonId = activeId,
                ActiveDungeonMapId = inDungeon && me != null ? me.MapId : instanceMapId,
                ActiveDungeonName = currentDungeon?.Name ?? string.Empty,
                CurrentBossEntry = currentBoss?.Entry ?? 0U,
                CurrentBossName = currentBoss?.Name ?? string.Empty,
                KilledBossCount = killedBosses,
                KilledBossEntries = _currentRunKilledBosses.OrderBy(id => id).ToList(),
                TotalBossCount = totalBosses,
                IsDungeonComplete = complete,
                ResetPendingOutside = _resetPendingOutside,
                IsInPartyOrRaid = isInPartyOrRaid,
                AllExpectedMembersInParty = allExpectedMembersInParty,
                LfgProposalPending = LfgManager.ProposalPending || SafeGetLfgMode() == "proposal",
                LfgMode = SafeGetLfgMode(),
                HasRandomPartyMembers = hasRandom,
                EffectiveTankGuid = effectiveTankGuid,
                PortalX = portal.X,
                PortalY = portal.Y,
                PortalZ = portal.Z,
                PortalMapId = me != null && !inDungeon && StyxWoW.IsInWorld ? me.MapId : null,
                ExitX = exit.X,
                ExitY = exit.Y,
                ExitZ = exit.Z
            };
        }

        public static void ApplySquadLfgRole(SquadRole role, bool isCoordinator)
        {
            bool tank = role == SquadRole.TankLeader;
            bool healer = role == SquadRole.Healer;
            bool dps = !tank && !healer;
            string leaderFlag = isCoordinator ? "true" : "false";
            Lua.DoString($"SetLFGRoles({leaderFlag},{(tank ? "true" : "false")},{(healer ? "true" : "false")},{(dps ? "true" : "false")})");
        }

        internal static bool ShouldTeleportIntoLfgPartyOutsideDungeon(
            string lfgMode,
            bool isInDungeonMap,
            bool lfgRunCompletedAwaitingRequeue,
            CompleteReason completedReason,
            bool leaderDungeonComplete,
            SquadDungeonRegroupPhase regroupPhase = SquadDungeonRegroupPhase.Idle)
        {
            if (regroupPhase == SquadDungeonRegroupPhase.TeleportingOut)
                return false;

            if (isInDungeonMap || !string.Equals(lfgMode, "lfgparty", StringComparison.OrdinalIgnoreCase))
                return false;

            if (lfgRunCompletedAwaitingRequeue || completedReason != CompleteReason.None || leaderDungeonComplete)
                return false;

            return true;
        }

        public bool RunEntranceRegroupTick(SquadSettings settings, SquadLeaderState? leader, long nowUtcMs)
        {
            var me = StyxWoW.Me;
            if (me == null || leader == null || leader.DungeonRegroupPhase == SquadDungeonRegroupPhase.Idle)
                return false;

            SquadDungeonEntryMode entryMode = leader.DungeonEntryMode;
            if (entryMode == SquadDungeonEntryMode.WalkInPortalFarm)
                return false;

            string lfgMode = SafeGetLfgMode();
            if (lfgMode != "lfgparty" && lfgMode != "abandonedindungeon")
                return false;

            if (leader.DungeonRegroupPhase == SquadDungeonRegroupPhase.TeleportingOut)
            {
                if (!IsInDungeonMap(me))
                {
                    if (me.IsMoving)
                        WoWMovement.MoveStop();
                    SquadPartySyncService.LogAction("Dungeon: regroup waiting outside");
                    return true;
                }
                if (me.IsMoving)
                    WoWMovement.MoveStop();
                if (nowUtcMs - _lastTeleportOutUtcMs >= 3500L)
                {
                    _lastTeleportOutUtcMs = nowUtcMs;
                    Lua.DoString("LFGTeleport(true);");
                    SquadPartySyncService.LogAction("Dungeon: regroup teleporting out");
                }
                return true;
            }

            if (leader.DungeonRegroupPhase == SquadDungeonRegroupPhase.TeleportingIn)
            {
                if (IsInDungeonMap(me))
                {
                    if (me.IsMoving)
                        WoWMovement.MoveStop();
                    SquadPartySyncService.LogAction("Dungeon: regroup ready at entrance");
                    return true;
                }
                if (me.IsMoving)
                    WoWMovement.MoveStop();
                if (me.Mounted)
                {
                    Mount.Dismount("LFG regroup teleport in");
                    return true;
                }
                if (nowUtcMs - _lastTeleportInUtcMs >= 3500L)
                {
                    _lastTeleportInUtcMs = nowUtcMs;
                    LfgManager.TeleportIn();
                    SquadPartySyncService.LogAction("Dungeon: regroup teleporting in");
                }
                return true;
            }

            return false;
        }

        private bool HandleDungeonResetStateTick(SquadSettings settings, SquadLeaderState? leader, long nowUtcMs)
        {
            var me = StyxWoW.Me;
            if (me == null)
                return false;

            if (!settings.IsCoordinator && leader != null)
            {
                if (leader.InstanceResetGeneration != _lastObservedResetGenOnFollower)
                {
                    _lastObservedResetGenOnFollower = leader.InstanceResetGeneration;
                    _lfgRunCompletedAwaitingRequeue = false;
                    LfgManager.DungeonCompletedReason = CompleteReason.None;
                    LfgManager.ResetProposalFlags();
                }
            }

            SquadDungeonResetPhase resetPhase = leader?.DungeonResetPhase ?? SquadDungeonResetPhase.Idle;
            if (resetPhase == SquadDungeonResetPhase.Idle)
                return false;

            if (me.IsMoving)
                WoWMovement.MoveStop();

            switch (resetPhase)
            {
                case SquadDungeonResetPhase.Completed:
                case SquadDungeonResetPhase.Exiting:
                    SquadPartySyncService.LogAction("Dungeon: waiting for reset exit confirmation");
                    return true;

                case SquadDungeonResetPhase.Disbanding:
                {
                    bool squadPausedCombatOrDead = leader != null &&
                        (leader.Phase == SquadPhase.Paused || leader.InCombat || leader.IsDead || leader.IsGhost ||
                         leader.Members.Any(m => m.IsConnected && (m.IsDead || m.IsGhost)));
                    if (!squadPausedCombatOrDead)
                    {
                        if (settings.IsCoordinator)
                        {
                            long disbandingMs = leader != null ? nowUtcMs - leader.DungeonResetStateSinceUtcMs : 0L;
                            if (leader != null &&
                                ((!me.GroupInfo.IsLeader && disbandingMs >= 4000L) || disbandingMs >= 6000L) &&
                                IsInPartyOrRaidLua())
                            {
                                Lua.DoString("LeaveParty();");
                            }
                        }
                        else if (!IsInDungeonMap(me) &&
                                 leader != null &&
                                 nowUtcMs - leader.DungeonResetStateSinceUtcMs >= 2500L &&
                                 IsInPartyOrRaidLua())
                        {
                            Lua.DoString("LeaveParty();");
                        }
                    }
                    SquadPartySyncService.LogAction("Dungeon: disbanding party before reset");
                    return true;
                }

                case SquadDungeonResetPhase.Resetting:
                    if (settings.IsCoordinator && !IsInDungeonMap(me) && nowUtcMs - _lastInstanceResetAttemptUtcMs >= 500L)
                    {
                        _lastInstanceResetAttemptUtcMs = nowUtcMs;
                        bool emptyAndReset = Lua.GetReturnVal<int>(BuildEmptyGroupResetScript(), 0) == 1;
                        if (emptyAndReset)
                        {
                            RecordInstanceReset(nowUtcMs);
                            _lfgRunCompletedAwaitingRequeue = false;
                            _townRunResumePending = false;
                            LfgManager.DungeonCompletedReason = CompleteReason.None;
                            LfgManager.ResetProposalFlags();
                            BossManager.Reset();
                            DungeonManager.Clear();
                            ClearResetPendingOutside();
                            Logging.Write("[PartyGrind Dungeon] Group empty; called ResetInstances() (generation={0}).", _instanceResetGeneration);
                        }
                    }
                    else if (!settings.IsCoordinator)
                    {
                        _lfgRunCompletedAwaitingRequeue = false;
                        LfgManager.DungeonCompletedReason = CompleteReason.None;
                    }
                    SquadPartySyncService.LogAction("Dungeon: resetting instance");
                    return true;

                case SquadDungeonResetPhase.Reinviting:
                    _lfgRunCompletedAwaitingRequeue = false;
                    LfgManager.DungeonCompletedReason = CompleteReason.None;
                    SquadPartySyncService.LogAction("Dungeon: waiting for all members to rejoin party");
                    return true;

                default:
                    return false;
            }
        }

        public bool RunQueueingOrEntryTick(SquadSettings settings, SquadLeaderState? leader, long nowUtcMs)
        {
            var me = StyxWoW.Me;
            if (me == null || me.Dead || me.IsGhost)
                return false;

            if (HandleDungeonResetStateTick(settings, leader, nowUtcMs))
                return true;

            if (LfgManager.RoleCheckPending || SafeGetLfgMode() == "rolecheck")
            {
                _lfgRunCompletedAwaitingRequeue = false;
                ApplySquadLfgRole(settings.Role, settings.IsCoordinator);
                Lua.DoString("if LFDRoleCheckPopupAcceptButton and LFDRoleCheckPopupAcceptButton:IsVisible() then LFDRoleCheckPopupAcceptButton:Click() end; if StaticPopup1 and StaticPopup1:IsVisible() and StaticPopup1.which == 'LFG_ROLE_CHECK_CONFIRM' and StaticPopup1Button1 then StaticPopup1Button1:Click() end");
                LfgManager.RoleCheckPending = false;
                SquadPartySyncService.LogAction("Dungeon: confirmed LFG role check");
                return true;
            }

            bool proposalActive = LfgManager.ProposalPending || SafeGetLfgMode() == "proposal";
            bool shouldAccept = proposalActive && (settings.IsCoordinator || leader?.AcceptLfgProposalOrder == true || leader == null);
            if (shouldAccept && nowUtcMs - _lastProposalAcceptUtcMs >= 1500L)
            {
                _lastProposalAcceptUtcMs = nowUtcMs;
                _lfgRunCompletedAwaitingRequeue = false;
                LfgManager.AcceptProposal();
                LfgManager.ProposalPending = false;
                SquadPartySyncService.LogAction("Dungeon: accepting LFG proposal");
                return true;
            }

            if (LfgManager.BootProposalActive)
            {
                LfgManager.BootProposalActive = false;
                return true;
            }

            SquadDungeonEntryMode entryMode = leader?.DungeonEntryMode ?? settings.DungeonEntryMode;
            if (entryMode == SquadDungeonEntryMode.WalkInPortalFarm)
            {
                return RunWalkInPortalEntryTick(settings, leader, nowUtcMs);
            }

            if (nowUtcMs - _lastRoleSetUtcMs >= 20000L)
            {
                _lastRoleSetUtcMs = nowUtcMs;
                ApplySquadLfgRole(settings.Role, settings.IsCoordinator);
            }

            string lfgMode = SafeGetLfgMode();
            if (!string.IsNullOrEmpty(lfgMode) && lfgMode != "lfgparty" && lfgMode != "abandonedindungeon")
            {
                _lfgRunCompletedAwaitingRequeue = false;
                LfgManager.DungeonCompletedReason = CompleteReason.None;
            }

            bool leaderCompletedRun = leader != null &&
                (leader.IsDungeonComplete || leader.TeleportOutOrder || leader.Phase == SquadPhase.DungeonCompleteExit);
            if (ShouldTeleportIntoLfgPartyOutsideDungeon(
                    lfgMode,
                    IsInDungeonMap(me),
                    _lfgRunCompletedAwaitingRequeue,
                    LfgManager.DungeonCompletedReason,
                    leaderCompletedRun,
                    leader?.DungeonRegroupPhase ?? SquadDungeonRegroupPhase.Idle))
            {
                if (me.IsMoving)
                    WoWMovement.MoveStop();
                if (me.Mounted)
                {
                    Mount.Dismount("LFG teleport in");
                    return true;
                }
                if (nowUtcMs - _lastTeleportInUtcMs >= 3500L)
                {
                    _lastTeleportInUtcMs = nowUtcMs;
                    LfgManager.TeleportIn();
                    SquadPartySyncService.LogAction("Dungeon: teleporting into LFG instance");
                }
                return true;
            }

            if (!settings.IsCoordinator)
            {
                if (me.IsMoving)
                    WoWMovement.MoveStop();
                SquadPartySyncService.LogAction("Dungeon: waiting for coordinator LFG queue");
                return true;
            }

            if (lfgMode == "queued" || lfgMode == "proposal" || lfgMode == "rolecheck")
            {
                if (me.IsMoving)
                    WoWMovement.MoveStop();
                SquadPartySyncService.LogAction("Dungeon: in LFG queue (" + lfgMode + ")");
                return true;
            }

            if (HasDeserterOrRandomCooldown() ||
                (leader?.Members != null && leader.Members.Any(m => m.IsConnected && (m.IsDead || m.IsGhost))))
            {
                return true;
            }

            string[] expected = settings.GetExpectedMemberNames();
            if (!settings.AllowPartialSquadLfg)
            {
                var partyNames = new HashSet<string>(
                    me.GroupInfo.PartyMembers.Where(m => m.Guid != 0).Select(m => m.Name),
                    StringComparer.OrdinalIgnoreCase) { me.Name };
                if (!expected.All(partyNames.Contains))
                {
                    SquadPartySyncService.LogAction("Dungeon: waiting for full party before LFG queue");
                    return true;
                }
            }
            else if (expected.Length > 1 && leader?.Members != null)
            {
                int connectedBots = leader.Members.Count(m => m.IsConnected);
                int inPartyBots = 1 + me.PartyMemberInfos.Count(pm =>
                    leader.Members.Any(m => m.IsConnected && m.Guid == pm.Guid));
                if (inPartyBots < connectedBots)
                {
                    SquadPartySyncService.LogAction("Dungeon: waiting for connected squadmates to join party");
                    return true;
                }
            }

            if (nowUtcMs - _lastQueueAttemptUtcMs < 4000L)
                return true;

            _lastQueueAttemptUtcMs = nowUtcMs;
            ApplySquadLfgRole(settings.Role, isCoordinator: true);

            switch (entryMode)
            {
                case SquadDungeonEntryMode.LfgRandomHeroic:
                    LfgManager.QueueForRandomHeroic(setRoles: false);
                    SquadPartySyncService.LogAction("Dungeon: queued Random Heroic");
                    break;

                case SquadDungeonEntryMode.LfgSpecificByBracket:
                {
                    int minLvl = leader?.EffectiveSquadMinLevel > 0 ? leader.EffectiveSquadMinLevel : me.Level;
                    uint targetId = leader?.ActiveDungeonId ?? ResolveTargetDungeonId(settings, minLvl, !me.IsHorde);
                    if (targetId > 0)
                    {
                        LfgManager.QueueForSpecificDungeon(targetId, setRoles: false);
                        SquadPartySyncService.LogAction($"Dungeon: queued specific ID {targetId}");
                    }
                    else
                    {
                        LfgManager.QueueForRandomDungeon(setRoles: false);
                        SquadPartySyncService.LogAction("Dungeon: queued Random Normal (fallback)");
                    }
                    break;
                }

                case SquadDungeonEntryMode.LfgRandomNormal:
                default:
                    QueueRandomDungeonForSquadLevel(leader?.EffectiveSquadMinLevel > 0 ? leader.EffectiveSquadMinLevel : me.Level);
                    SquadPartySyncService.LogAction("Dungeon: queued Random Normal");
                    break;
            }

            LfgManager.ResetProposalFlags();
            LfgManager.DungeonCompletedReason = CompleteReason.None;
            return true;
        }

        private static void QueueRandomDungeonForSquadLevel(int squadMinLevel)
        {
            LfgDungeons? chosen = null;
            foreach (var kv in LfgDungeons.All)
            {
                var d = kv.Value;
                if (!d.IsValid || !d.IsRandomDungeon || d.Difficulty != 0U)
                    continue;
                if (squadMinLevel >= d.MinLevel && squadMinLevel <= d.MaxLevel)
                {
                    chosen = d;
                    break;
                }
            }

            if (chosen != null)
            {
                Lua.DoString($"ClearAllLFGDungeons(); SetLFGDungeon({chosen.Id}); JoinLFG();");
            }
            else
            {
                LfgManager.QueueForRandomDungeon(setRoles: false);
            }
        }

        private bool RunWalkInPortalEntryTick(SquadSettings settings, SquadLeaderState? leader, long nowUtcMs)
        {
            var me = StyxWoW.Me!;
            if (IsInDungeonMap(me))
                return false;

            int entryLockoutSeconds = settings.IsCoordinator
                ? GetWalkInEntryLockoutRemainingSeconds(nowUtcMs, settings.MaxInstancesPerHour)
                : (leader?.LockoutRemainingSeconds ?? 0);
            if (entryLockoutSeconds > 0)
            {
                if (me.IsMoving)
                    WoWMovement.MoveStop();
                SquadPartySyncService.LogAction($"Dungeon: hourly instance cap reached ({entryLockoutSeconds}s remaining)");
                return true;
            }

            uint targetId = ResolveWalkInTarget(settings, leader, SquadContext.GetEffectiveProfileLevel(), !me.IsHorde);
            WoWPoint portal = leader != null && leader.ActiveDungeonId == targetId &&
                (leader.DungeonPortalX != 0f || leader.DungeonPortalY != 0f)
                ? new WoWPoint(leader.DungeonPortalX, leader.DungeonPortalY, leader.DungeonPortalZ)
                : (targetId > 0 ? DungeonManager.GetEntranceForDungeon(targetId) : WoWPoint.Zero);

            if (portal == WoWPoint.Zero)
                return false;

            float dist = me.Location.Distance(portal);
            if (dist > 14f)
            {
                SquadPartySyncService.LogAction("Dungeon: moving to entrance portal");
                global::Bots.DungeonBuddy.DungeonManager.MoveToDungeonEntrance(targetId, portal, "Moving to dungeon portal");
                return true;
            }

            DungeonManager.ReleaseEntranceMovement();
            if (me.Mounted)
            {
                Mount.Dismount("Entering dungeon portal");
                return true;
            }

            if (!settings.IsCoordinator && leader != null)
            {
                var local = SquadContext.GetLocalMemberStateSnapshot();
                if (local != null && local.ObservedResetGeneration < leader.InstanceResetGeneration)
                {
                    if (me.IsMoving)
                        WoWMovement.MoveStop();
                    return true;
                }

                if (!leader.IsInsideDungeon)
                {
                    var leaderPt = new WoWPoint(leader.X, leader.Y, leader.Z);
                    if (leader.MapId != me.MapId || leaderPt.Distance(portal) > 16f)
                    {
                        if (me.IsMoving)
                            WoWMovement.MoveStop();
                        SquadPartySyncService.LogAction("Dungeon: waiting at portal for coordinator");
                        return true;
                    }

                    bool squadGatheredForFollower = leader.Members == null || leader.Members
                        .Where(m => m.IsConnected && !m.IsDead && !m.IsGhost)
                        .All(m => m.MapId == leader.MapId && new WoWPoint(m.X, m.Y, m.Z).Distance(portal) <= 18f);
                    if (!squadGatheredForFollower)
                    {
                        if (me.IsMoving)
                            WoWMovement.MoveStop();
                        SquadPartySyncService.LogAction("Dungeon: waiting at portal for squadmates");
                        return true;
                    }
                }
            }

            if (settings.IsCoordinator && leader?.Members != null)
            {
                bool squadGathered = leader.Members
                    .Where(m => m.IsConnected && !m.IsDead && !m.IsGhost)
                    .All(m => m.IsInsideDungeon || (m.MapId == me.MapId && new WoWPoint(m.X, m.Y, m.Z).Distance(portal) <= 18f));
                if (!squadGathered)
                {
                    if (me.IsMoving)
                        WoWMovement.MoveStop();
                    SquadPartySyncService.LogAction("Dungeon: waiting at portal for squadmates");
                    return true;
                }
            }

            SquadPartySyncService.LogAction("Dungeon: stepping through portal");
            WoWMovement.ClickToMove(portal);
            return true;
        }

        internal int SuspendedExitDoorBlackspotCount => _suspendedExitDoorBlackspots.Count;

        internal void ClearExitProgressTracking()
        {
            _exitProgressMapId = 0;
            _exitProgressAnchor = WoWPoint.Zero;
            _exitRecentAnchors.Clear();
            _exitProgressSinceUtcMs = 0L;
            _exitProgressGlobalStartUtcMs = 0L;
            _exitProgressLastTickUtcMs = 0L;
            _exitProgressBestDistanceToExit = 0f;
        }

        private void ResetExitProgressAnchor(uint mapId, WoWPoint location, WoWPoint exit, long nowUtcMs, bool recordPreviousAnchor = false, bool resetGlobalWindow = true)
        {
            if (recordPreviousAnchor && _exitProgressAnchor != WoWPoint.Zero)
            {
                _exitRecentAnchors.Add(_exitProgressAnchor);
                if (_exitRecentAnchors.Count > 6)
                    _exitRecentAnchors.RemoveAt(0);
            }

            _exitProgressMapId = mapId;
            _exitProgressAnchor = location;
            _exitProgressSinceUtcMs = nowUtcMs;
            if (resetGlobalWindow || _exitProgressGlobalStartUtcMs <= 0L)
                _exitProgressGlobalStartUtcMs = nowUtcMs;
            _exitProgressLastTickUtcMs = nowUtcMs;
            _exitProgressBestDistanceToExit = exit != WoWPoint.Zero ? location.Distance(exit) : 0f;
        }

        private bool IsNearRecentExitAnchor(WoWPoint location)
        {
            for (int i = 0; i < _exitRecentAnchors.Count; i++)
            {
                if (_exitRecentAnchors[i].Distance(location) < 4.0f)
                    return true;
            }
            return false;
        }

        internal bool UpdateExitMovementStalled(uint mapId, WoWPoint location, long nowUtcMs, MoveResult moveResult) =>
            UpdateExitMovementStalled(mapId, location, WoWPoint.Zero, nowUtcMs, moveResult);

        internal bool UpdateExitMovementStalled(uint mapId, WoWPoint location, WoWPoint exit, long nowUtcMs, MoveResult moveResult)
        {
            if (location == WoWPoint.Zero ||
                (moveResult != MoveResult.Moved && moveResult != MoveResult.UnstuckAttempt))
            {
                ClearExitProgressTracking();
                return false;
            }

            bool mapOrInitReset = _exitProgressMapId != mapId ||
                _exitProgressAnchor == WoWPoint.Zero ||
                _exitProgressSinceUtcMs <= 0L;
            bool tickGapReset = _exitProgressLastTickUtcMs > 0L && nowUtcMs - _exitProgressLastTickUtcMs > 2000L;
            float currentExitDistance = exit != WoWPoint.Zero ? location.Distance(exit) : 0f;
            bool advancedTowardExit = exit != WoWPoint.Zero &&
                _exitProgressBestDistanceToExit > 0f &&
                currentExitDistance <= _exitProgressBestDistanceToExit - DungeonStepMinProgressYards;
            bool movedDetourDistance = _exitProgressAnchor != WoWPoint.Zero &&
                _exitProgressAnchor.Distance(location) >= (exit != WoWPoint.Zero ? 6.0f : DungeonStepMinProgressYards) &&
                !IsNearRecentExitAnchor(location);

            if (mapOrInitReset || tickGapReset || advancedTowardExit || movedDetourDistance)
            {
                if (mapOrInitReset || tickGapReset)
                    _exitRecentAnchors.Clear();
                bool resetGlobal = mapOrInitReset || tickGapReset || advancedTowardExit;
                ResetExitProgressAnchor(mapId, location, exit, nowUtcMs, recordPreviousAnchor: !(mapOrInitReset || tickGapReset), resetGlobalWindow: resetGlobal);
                return !resetGlobal &&
                       _exitProgressGlobalStartUtcMs > 0L &&
                       nowUtcMs - _exitProgressGlobalStartUtcMs >= MaxExitDetourWindowMs;
            }

            _exitProgressLastTickUtcMs = nowUtcMs;
            return nowUtcMs - _exitProgressSinceUtcMs >= DungeonStepStallTimeoutMs ||
                   (_exitProgressGlobalStartUtcMs > 0L && nowUtcMs - _exitProgressGlobalStartUtcMs >= MaxExitDetourWindowMs);
        }

        private void RestoreRemovedExitBlackspots(
            IReadOnlyList<((uint Entry, int X, int Y, int Z, uint MapId) Key, DynamicBlackspot Spot)> removedPairs,
            IReadOnlyList<DynamicBlackspot> removedBlackspots)
        {
            try
            {
                foreach (var pair in removedPairs)
                {
                    if (_observedClosedDoors.ContainsKey(pair.Key))
                        _observedDoorBlackspots[pair.Key] = pair.Spot;
                }

                DynamicBlackspotManager.AddBlackspots(removedBlackspots);
                if (Navigator.NavigationProvider != null)
                {
                    DynamicBlackspotManager.Pulse();
                    Navigator.Clear();
                }
            }
            catch { }
        }

        internal void RestoreSuspendedExitDoorBlackspots(uint mapId = 0U)
        {
            if (_suspendedExitDoorBlackspots.Count == 0)
                return;

            var toRestore = new List<((uint Entry, int X, int Y, int Z, uint MapId) Key, DynamicBlackspot Spot)>();
            foreach (var kv in _suspendedExitDoorBlackspots)
            {
                if (mapId == 0U || kv.Key.MapId == mapId)
                    toRestore.Add((kv.Key, kv.Value));
            }

            if (toRestore.Count == 0)
                return;

            var addedPairs = new List<((uint Entry, int X, int Y, int Z, uint MapId) Key, DynamicBlackspot Spot)>(toRestore.Count);
            var addedBlackspots = new List<DynamicBlackspot>(toRestore.Count);
            foreach (var pair in toRestore)
            {
                if (!_observedClosedDoors.ContainsKey(pair.Key))
                {
                    _suspendedExitDoorBlackspots.Remove(pair.Key);
                    continue;
                }
                if (_observedDoorBlackspots.ContainsKey(pair.Key))
                {
                    _suspendedExitDoorBlackspots.Remove(pair.Key);
                    continue;
                }
                addedPairs.Add(pair);
                addedBlackspots.Add(pair.Spot);
            }

            if (addedBlackspots.Count > 0)
            {
                try
                {
                    DynamicBlackspotManager.AddBlackspots(addedBlackspots);
                    foreach (var pair in addedPairs)
                    {
                        _suspendedExitDoorBlackspots.Remove(pair.Key);
                        _observedDoorBlackspots[pair.Key] = pair.Spot;
                    }
                    if (Navigator.NavigationProvider != null)
                    {
                        DynamicBlackspotManager.Pulse();
                        Navigator.Clear();
                    }
                }
                catch { }
                ClearLeaderTargetCache();
            }
        }

        public bool RunTownTeleportOutTick(SquadSettings settings, SquadLeaderState? leader, long nowUtcMs)
        {
            var me = StyxWoW.Me;
            if (me == null || !IsInDungeonMap(me))
                return false;

            SquadDungeonEntryMode entryMode = leader?.DungeonEntryMode ?? settings.DungeonEntryMode;
            if (entryMode == SquadDungeonEntryMode.WalkInPortalFarm)
                return false;

            string lfgMode = SafeGetLfgMode();
            if (lfgMode != "lfgparty" && lfgMode != "abandonedindungeon")
                return false;

            if (me.IsMoving)
                WoWMovement.MoveStop();

            if (nowUtcMs - _lastTeleportOutUtcMs >= 3500L)
            {
                _lastTeleportOutUtcMs = nowUtcMs;
                Lua.DoString("LFGTeleport(true);");
                SquadPartySyncService.LogAction("Dungeon: teleporting out for town run");
            }
            return true;
        }

        public bool RunCompleteExitTick(SquadSettings settings, SquadLeaderState? leader, long nowUtcMs)
        {
            var me = StyxWoW.Me;
            if (me == null)
                return false;

            if (!IsInDungeonMap(me))
            {
                _suspendedExitDoorBlackspots.Clear();
                ClearExitProgressTracking();
                if (leader?.Phase == SquadPhase.DungeonCompleteExit ||
                    leader?.DungeonResetPhase == SquadDungeonResetPhase.Exiting)
                {
                    if (me.IsMoving)
                        WoWMovement.MoveStop();
                    SquadPartySyncService.LogAction("Dungeon: exited instance, waiting for squadmates");
                    return true;
                }
                return false;
            }

            if (leader?.AwaitingCompletionLoot == true)
            {
                ClearExitProgressTracking();
                if (me.IsMoving)
                    WoWMovement.MoveStop();
                return false;
            }

            SquadDungeonEntryMode entryMode = leader?.DungeonEntryMode ?? settings.DungeonEntryMode;
            if (entryMode != SquadDungeonEntryMode.WalkInPortalFarm)
            {
                _suspendedExitDoorBlackspots.Clear();
                ClearExitProgressTracking();
                _lfgRunCompletedAwaitingRequeue = true;
                if (nowUtcMs - _lastTeleportOutUtcMs >= 3500L)
                {
                    _lastTeleportOutUtcMs = nowUtcMs;
                    Lua.DoString("LFGTeleport(true);");
                    LfgManager.DungeonCompletedReason = CompleteReason.None;
                    SquadPartySyncService.LogAction("Dungeon: teleporting out of completed LFG instance");
                }
                return true;
            }

            PruneAndRefreshObservedClosedDoors(me.MapId, me.Location, nowUtcMs);
            WoWPoint exit = DungeonManager.CurrentDungeon?.ExitLocation ??
                (leader != null && (leader.DungeonExitX != 0f || leader.DungeonExitY != 0f)
                    ? new WoWPoint(leader.DungeonExitX, leader.DungeonExitY, leader.DungeonExitZ)
                    : WoWPoint.Zero);

            if (exit != WoWPoint.Zero)
            {
                SquadPartySyncService.LogAction("Dungeon: walking to exit portal");
                if (me.Location.Distance(exit) > 5f)
                {
                    MoveResult moveResult = Navigator.MoveTo(exit, "Exiting completed dungeon");
                    if (Navigator.IsRidingElevator)
                    {
                        ClearExitProgressTracking();
                        return true;
                    }

                    bool stalled = UpdateExitMovementStalled(me.MapId, me.Location, exit, nowUtcMs, moveResult);
                    if ((moveResult == MoveResult.PathGenerationFailed || moveResult == MoveResult.Failed || stalled) &&
                        _observedDoorBlackspots.Count > 0)
                    {
                        var exitKeys = new List<(uint Entry, int X, int Y, int Z, uint MapId)>();
                        foreach (var kv in _observedDoorBlackspots)
                        {
                            if (kv.Key.MapId != me.MapId)
                                continue;

                            WoWPoint spotLoc = kv.Value.Location;
                            if (spotLoc == WoWPoint.Zero ||
                                IsPointNearCorridorSegment(spotLoc, me.Location, exit, DoorBlackspotRadius + 4f, DoorCorridorHeightTolerance) ||
                                spotLoc.Distance(me.Location) <= DoorPlayerMaxDistance ||
                                spotLoc.Distance(exit) <= DoorBlackspotRadius + 4f)
                            {
                                exitKeys.Add(kv.Key);
                            }
                        }

                        if (exitKeys.Count > 0)
                        {
                            var removedPairs = new List<((uint Entry, int X, int Y, int Z, uint MapId) Key, DynamicBlackspot Spot)>(exitKeys.Count);
                            var removedBlackspots = new List<DynamicBlackspot>(exitKeys.Count);
                            bool ownershipResolved = false;
                            try
                            {
                                foreach (var key in exitKeys)
                                {
                                    if (_observedDoorBlackspots.Remove(key, out var spot))
                                    {
                                        removedPairs.Add((key, spot));
                                        removedBlackspots.Add(spot);
                                    }
                                }

                                if (removedBlackspots.Count > 0)
                                {
                                    try
                                    {
                                        DynamicBlackspotManager.RemoveBlackspots(removedBlackspots);
                                        if (Navigator.NavigationProvider != null)
                                        {
                                            DynamicBlackspotManager.Pulse();
                                            Navigator.Clear();
                                        }
                                    }
                                    catch { }
                                }

                                moveResult = Navigator.MoveTo(exit, "Exiting completed dungeon");
                                bool retrySucceeded = Navigator.IsRidingElevator ||
                                    (moveResult != MoveResult.PathGenerationFailed &&
                                     moveResult != MoveResult.Failed &&
                                     moveResult != MoveResult.ReachedDestination);
                                if (retrySucceeded)
                                {
                                    foreach (var pair in removedPairs)
                                    {
                                        if (_observedClosedDoors.ContainsKey(pair.Key))
                                            _suspendedExitDoorBlackspots[pair.Key] = pair.Spot;
                                    }
                                    _exitRecentAnchors.Clear();
                                    ResetExitProgressAnchor(me.MapId, me.Location, exit, nowUtcMs);
                                    stalled = false;
                                }
                                else if (removedPairs.Count > 0)
                                {
                                    RestoreRemovedExitBlackspots(removedPairs, removedBlackspots);
                                }
                                ownershipResolved = true;
                            }
                            finally
                            {
                                if (!ownershipResolved && removedPairs.Count > 0)
                                    RestoreRemovedExitBlackspots(removedPairs, removedBlackspots);
                            }
                        }
                    }

                    if (!Navigator.IsRidingElevator &&
                        (moveResult == MoveResult.PathGenerationFailed ||
                         moveResult == MoveResult.Failed ||
                         moveResult == MoveResult.ReachedDestination ||
                         stalled))
                    {
                        WoWMovement.ClickToMove(exit);
                    }

                    return true;
                }

                ClearExitProgressTracking();
                WoWMovement.ClickToMove(exit);
                return true;
            }

            ClearExitProgressTracking();
            return false;
        }

        internal static bool HasUsableAvoidanceDestination(WoWPoint currentLocation, WoWPoint safeLocation) =>
            float.IsFinite(currentLocation.X) && float.IsFinite(currentLocation.Y) && float.IsFinite(currentLocation.Z) &&
            float.IsFinite(safeLocation.X) && float.IsFinite(safeLocation.Y) && float.IsFinite(safeLocation.Z) &&
            safeLocation != WoWPoint.Zero && currentLocation.Distance(safeLocation) > 0.5f;

        internal static bool HasActiveSpellCast(int castingSpellId, int channeledCastingSpellId) =>
            castingSpellId != 0 || channeledCastingSpellId != 0;

        private static bool IsAvoidanceCandidateSafe(WoWPoint origin, WoWPoint candidate, bool isTankLeader)
        {
            if (Navigator.IsNavigatorLoaded)
            {
                if (Navigator.Raycast(origin, candidate, out _))
                    return false;
                if (Navigator.FindDistanceToWall(candidate, 5f) <= 0.75f)
                    return false;
            }

            if (isTankLeader && !SquadTankBridge.IsSafeTankMove(candidate, 0UL, "avoidance"))
                return false;

            return true;
        }

        internal static bool IsAvoidanceCandidateAwayFromBoss(
            WoWPoint origin,
            WoWPoint candidate,
            WoWPoint? bossLocation,
            float tolerance = 1.5f)
        {
            if (!bossLocation.HasValue || bossLocation.Value == WoWPoint.Zero)
                return true;
            return candidate.Distance2D(bossLocation.Value) >= origin.Distance2D(bossLocation.Value) - tolerance;
        }

        public bool TryRunAvoidanceStep()
        {
            var me = StyxWoW.Me;
            if (me == null || !IsInDungeonMap(me) || !AvoidanceManager.IsInAvoidance(me.Location))
            {
                _groundAvoidanceProgress.Reset();
                _groundAvoidanceCastInterruptor.Reset();
                return false;
            }

            bool isTankLeader = (SquadContext.ActiveSettings ?? SquadSettings.Instance).Role == SquadRole.TankLeader;
            WoWPoint? engagedBossPos = null;
            if (!isTankLeader)
            {
                var currentBoss = BossManager.CurrentBoss;
                WoWUnit? bossUnit = currentBoss != null && !currentBoss.IsDead
                    ? ObjectManager.CachedUnits.FirstOrDefault(u => u != null && u.IsValid && !u.Dead && u.Combat && u.Entry == currentBoss.Entry)
                    : null;
                if (bossUnit != null)
                    engagedBossPos = bossUnit.Location;
                else if (me.CurrentTarget is { IsValid: true, Dead: false, Combat: true } targetUnit && !targetUnit.IsFriendly)
                    engagedBossPos = targetUnit.Location;
            }
            WoWPoint safe = AvoidanceManager.GetSafePoint(
                me.Location,
                10f,
                candidate => IsAvoidanceCandidateSafe(me.Location, candidate, isTankLeader),
                engagedBossPos.HasValue
                    ? candidate => IsAvoidanceCandidateAwayFromBoss(me.Location, candidate, engagedBossPos)
                    : null);
            if (!HasUsableAvoidanceDestination(me.Location, safe))
            {
                _groundAvoidanceProgress.Reset();
                _groundAvoidanceCastInterruptor.Reset();
                if (_groundAvoidanceDiagnostic.TryAcquire(Environment.TickCount64))
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] ground avoidance: map={0} position={1} safePoint={2} usable=false; yielding to other behaviors",
                        me.MapId, me.Location, safe));
                return false;
            }

            long now = Environment.TickCount64;
            var progress = _groundAvoidanceProgress.Update(me.Location, now);
            if (progress != GroundAvoidanceProgressResult.Continue)
            {
                if (progress == GroundAvoidanceProgressResult.NoProgress)
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] ground avoidance: map={0} position={1} safePoint={2} reason=no-progress; yielding to other behaviors",
                        me.MapId, me.Location, safe));
                return false;
            }

            bool casting = HasActiveSpellCast(me.CastingSpellId, me.ChanneledCastingSpellId);
            bool ready = _groundAvoidanceCastInterruptor.Prepare(casting, now, Styx.Logic.Combat.SpellManager.StopCasting, out bool requested);
            if (requested)
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] ground avoidance: requesting cast stop map={0} castId={1} channelId={2}",
                    me.MapId, me.CastingSpellId, me.ChanneledCastingSpellId));
            if (!ready && !requested)
                return true;

            if (isTankLeader)
                SquadTankBridge.NotifyAvoidanceMove(safe, now);

            SquadPartySyncService.LogAction("Dungeon: moving out of ground hazard");
            var moveResult = Navigator.MoveTo(safe, "Avoiding dungeon hazard");
            bool moving = moveResult == MoveResult.Moved || moveResult == MoveResult.PathGenerated || moveResult == MoveResult.UnstuckAttempt;
            if (!moving)
                _groundAvoidanceProgress.Fail(now);
            if (_groundAvoidanceDiagnostic.TryAcquire(now) || !moving)
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] ground avoidance: map={0} position={1} safePoint={2} usable=true moveResult={3} accepted={4}",
                    me.MapId, me.Location, safe, moveResult, moving));
            return moving;
        }

        internal static long ComputeObjectCompletionCooldownMs(int completionCount)
        {
            if (completionCount <= 1)
                return ObjectFirstCompletionCooldownMs;
            if (completionCount == 2)
                return ObjectRepeatCompletionCooldownMs;
            return ObjectMaxCompletionCooldownMs;
        }

        internal bool IsObjectSuppressedAt(ulong guid, long nowUtcMs)
        {
            return guid != 0UL &&
                   _objectAttemptStates.TryGetValue(guid, out var state) &&
                   nowUtcMs < state.SuppressedUntilMs;
        }

        internal void RecordObjectScriptSuccess(ulong guid, long nowUtcMs)
        {
            if (guid == 0UL)
                return;

            if (!_objectAttemptStates.TryGetValue(guid, out var state))
            {
                state = new DungeonObjectAttemptState();
                _objectAttemptStates[guid] = state;
            }

            state.CompletionCount++;
            state.SuppressedUntilMs = nowUtcMs + ComputeObjectCompletionCooldownMs(state.CompletionCount);
        }

        internal void RecordObjectScriptTimeout(ulong guid, long nowUtcMs)
        {
            if (guid == 0UL)
                return;

            if (!_objectAttemptStates.TryGetValue(guid, out var state))
            {
                state = new DungeonObjectAttemptState();
                _objectAttemptStates[guid] = state;
            }

            state.CompletionCount++;
            state.SuppressedUntilMs = nowUtcMs + Math.Max(ObjectTimeoutCooldownMs, ComputeObjectCompletionCooldownMs(state.CompletionCount));
        }

        internal void ClearObjectScriptTracking()
        {
            _objectAttemptStates.Clear();
            _suppressedObjectHandlersUntilMs.Clear();
            _activeObjectHandler = null;
            _activeObjectGuid = 0UL;
            _activeObjectRunningSinceMs = 0L;
            _activeObjectHandlerName = string.Empty;
            ResetEncounterScriptStallTracking();
            _encounterScriptSuppressedUntilUtcMs = 0L;
        }

        private bool IsDungeonObjectSuppressed(WoWGameObject obj)
        {
            return obj != null && IsObjectSuppressedAt(obj.Guid, Environment.TickCount64);
        }

        private bool IsDungeonObjectCompositeSuppressed(Composite composite)
        {
            return composite != null &&
                   _suppressedObjectHandlersUntilMs.TryGetValue(composite, out long untilMs) &&
                   Environment.TickCount64 < untilMs;
        }

        public void StopActiveObjectBehavior()
        {
            var objectBehavior = _activeObjectBehavior;
            if (_activeObjectHandler != null && _objectStopDiagnostic.TryAcquire(Environment.TickCount64))
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] object handler stopped: handler={0} guid={1} elapsedMs={2} reason=interrupted-or-timeout",
                    _activeObjectHandlerName, _activeObjectGuid, Math.Max(0L, Environment.TickCount64 - _activeObjectRunningSinceMs)));
            _activeObjectHandlerName = string.Empty;
            _activeObjectBehavior = null;
            _activeObjectHandler = null;
            if (objectBehavior != null && objectBehavior.IsRunning)
            {
                try { objectBehavior.Stop(null); } catch { }
            }
            DungeonManager.ResetLastActiveObject();
            _activeObjectGuid = 0UL;
            _activeObjectRunningSinceMs = 0L;
        }

        internal static bool ShouldTimeOutStalledEncounterScript(
            bool inCombat,
            bool isCastingOrChanneling,
            WoWPoint currentLocation,
            ref WoWPoint anchor,
            ref long stalledSinceUtcMs,
            long nowUtcMs,
            long timeoutMs = EncounterScriptStallTimeoutMs)
        {
            if (inCombat || isCastingOrChanneling)
            {
                anchor = WoWPoint.Zero;
                stalledSinceUtcMs = 0L;
                return false;
            }

            if (anchor == WoWPoint.Zero || currentLocation.Distance2D(anchor) > 4.5f)
            {
                anchor = currentLocation;
                stalledSinceUtcMs = nowUtcMs;
                return false;
            }

            return stalledSinceUtcMs > 0L && nowUtcMs >= stalledSinceUtcMs + timeoutMs;
        }

        internal void ResetEncounterScriptStallTracking()
        {
            _encounterScriptStallAnchor = WoWPoint.Zero;
            _encounterScriptStallSinceUtcMs = 0L;
        }

        internal static bool ShouldRunEncounterHandlersScript(bool inCombat, long nowUtcMs, long suppressedUntilUtcMs) =>
            inCombat || nowUtcMs >= suppressedUntilUtcMs;

        internal static bool ShouldRunTargetEncounterFallback(bool ranEncounterHandlersScript) =>
            !ranEncounterHandlersScript;

        public bool TryRunDungeonEncounterBehaviors()
        {
            var me = StyxWoW.Me;
            if (me == null || DungeonManager.CurrentDungeon == null || !IsInDungeonMap(me))
            {
                ResetEncounterScriptStallTracking();
                StopActiveEncounter();
                return false;
            }

            RestoreSuspendedExitDoorBlackspots(me.MapId);

            long nowUtcMs = Environment.TickCount64;
            var encounterScript = DungeonManager.CurrentEncounterHandlersBehavior;
            bool ranEncounterHandlersScript = encounterScript != null && ShouldRunEncounterHandlersScript(me.Combat, nowUtcMs, _encounterScriptSuppressedUntilUtcMs);
            if (ranEncounterHandlersScript)
            {
                if (!encounterScript!.IsRunning)
                    encounterScript.Start(null);
                RunStatus scriptStatus = encounterScript.Tick(null);
                if (scriptStatus != RunStatus.Running && encounterScript.IsRunning)
                    encounterScript.Stop(null);
                if (scriptStatus == RunStatus.Running || scriptStatus == RunStatus.Success)
                {
                    if (ShouldTimeOutStalledEncounterScript(
                            me.Combat || !global::Bots.DungeonBuddy.Helpers.ScriptHelpers.MovementEnabled,
                            me.IsCasting || me.IsChanneling,
                            me.Location,
                            ref _encounterScriptStallAnchor,
                            ref _encounterScriptStallSinceUtcMs,
                            nowUtcMs))
                    {
                        _encounterScriptSuppressedUntilUtcMs = nowUtcMs + EncounterScriptStallCooldownMs;
                        ResetEncounterScriptStallTracking();
                        if (encounterScript.IsRunning)
                            encounterScript.Stop(null);
                        Navigator.Clear();
                        if (me.IsMoving)
                            WoWMovement.MoveStop();
                        DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] encounter script stalled: map={0} position={1} cooldownMs={2} statusText={3}",
                            me.MapId, me.Location, EncounterScriptStallCooldownMs, global::Styx.Logic.BehaviorTree.TreeRoot.StatusText ?? string.Empty));
                        SquadPartySyncService.LogAction("Dungeon: skipping stalled encounter interaction");
                        return false;
                    }
                    if (_encounterDiagnostic.TryAcquire(nowUtcMs))
                        DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] encounter script consumed tick: status={0} map={1} position={2} currentBoss={3}:{4}",
                            scriptStatus, me.MapId, me.Location, BossManager.CurrentBoss?.Entry ?? 0U, BossManager.CurrentBoss?.Name ?? "-"));
                    StopActiveEncounter();
                    return true;
                }
            }
            ResetEncounterScriptStallTracking();

            if (!ShouldRunTargetEncounterFallback(ranEncounterHandlersScript))
            {
                StopActiveEncounter();
                return false;
            }

            WoWUnit? target = me.CurrentTarget;
            if (me.Combat && target != null && target.IsValid && target.IsAlive &&
                BossManager.Bosses.Any(b => !b.IsDead && b.EntryId == target.Entry))
            {
                if (target.Guid != _activeEncounterTarget?.Guid)
                {
                    StopActiveEncounter();
                    _activeEncounterTarget = target;
                    _activeEncounterBehavior = DungeonManager.GetEncounterBehavior((int)target.Entry);
                    _activeEncounterBehavior?.Start(target);
                }

                if (_activeEncounterBehavior != null)
                {
                    RunStatus encStatus = _activeEncounterBehavior.Tick(target);
                    if (encStatus != RunStatus.Running)
                        StopActiveEncounter();
                    if (encStatus == RunStatus.Running || encStatus == RunStatus.Success)
                        return true;
                }
            }

            StopActiveEncounter();
            return false;
        }

        internal static bool ShouldDelegateObjectHotspotAndSkipCooldown(
            PoiType prePoiType,
            WoWPoint prePoiLoc,
            PoiType postPoiType,
            WoWPoint postPoiLoc)
        {
            return postPoiType == PoiType.Hotspot &&
                   postPoiLoc != WoWPoint.Zero &&
                   (prePoiType != PoiType.Hotspot || prePoiLoc != postPoiLoc);
        }

        internal static bool ShouldRecordObjectSuccessCooldown(
            bool delegatedHotspotMove,
            bool isContinuousEvent)
        {
            return !delegatedHotspotMove && !isContinuousEvent;
        }

        public bool TryRunDungeonObjectBehaviors()
        {
            var me = StyxWoW.Me;
            if (me == null || DungeonManager.CurrentDungeon == null || !IsInDungeonMap(me))
            {
                StopActiveObjectBehavior();
                return false;
            }

            DungeonManager.IsObjectHandlerSuppressed = IsDungeonObjectSuppressed;
            DungeonManager.IsObjectHandlerCompositeSuppressed = IsDungeonObjectCompositeSuppressed;
            var objectScript = DungeonManager.CurrentPartyGrindObjectHandlersBehavior;
            if (objectScript == null)
                return false;

            if (!ReferenceEquals(_activeObjectBehavior, objectScript))
            {
                StopActiveObjectBehavior();
                _activeObjectBehavior = objectScript;
            }

            long now = Environment.TickCount64;
            PoiType prePoiType = BotPoi.Current.Type;
            WoWPoint prePoiLoc = BotPoi.Current.Location;
            DungeonManager.ResetLastActiveObject();
            if (!objectScript.IsRunning)
                objectScript.Start(null);
            RunStatus scriptStatus = objectScript.Tick(null);
            if (scriptStatus != RunStatus.Running)
            {
                if (objectScript.IsRunning)
                    objectScript.Stop(null);
                _activeObjectBehavior = null;
            }

            ulong handledGuid = DungeonManager.LastActiveObjectGuid;
            Composite? handledComposite = DungeonManager.LastActiveObjectComposite;
            if (scriptStatus == RunStatus.Running)
            {
                if (!ReferenceEquals(_activeObjectHandler, handledComposite))
                {
                    _activeObjectHandler = handledComposite;
                    _activeObjectRunningSinceMs = now;
                    _activeObjectGuid = handledGuid;
                    _activeObjectHandlerName = DungeonManager.LastActiveObjectHandlerName ?? "unknown";
                    if (_objectStartDiagnostic.TryAcquire(now))
                        DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] object handler started: handler={0} object={1} guid={2} map={3} position={4} continuous={5}",
                            _activeObjectHandlerName, DungeonManager.LastActiveObjectName ?? "unknown", handledGuid, me.MapId, me.Location, DungeonManager.LastActiveObjectIsContinuousEvent));
                }
                else
                {
                    if (_activeObjectRunningSinceMs == 0L)
                        _activeObjectRunningSinceMs = now;

                    if (handledGuid != 0UL)
                    {
                        if (_activeObjectGuid != 0UL && _activeObjectGuid != handledGuid)
                        {
                            if (_objectStartDiagnostic.TryAcquire(now))
                                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] object handler target changed: handler={0} oldGuid={1} newGuid={2}; timeout restarted",
                                    _activeObjectHandlerName, _activeObjectGuid, handledGuid));
                            _activeObjectRunningSinceMs = now;
                        }
                        _activeObjectGuid = handledGuid;
                    }
                }

                bool isCastingOrChanneling = me.IsCasting || me.IsChanneling;
                if (isCastingOrChanneling || DungeonManager.LastActiveObjectIsContinuousEvent)
                    _activeObjectRunningSinceMs = now;

                if (ShouldTimeOutDungeonObjectHandler(_activeObjectRunningSinceMs, now, isCastingOrChanneling))
                {
                    ulong timedOutGuid = handledGuid != 0UL ? handledGuid : _activeObjectGuid;
                    if (timedOutGuid != 0UL)
                        RecordObjectScriptTimeout(timedOutGuid, now);
                    else if (handledComposite != null)
                        _suppressedObjectHandlersUntilMs[handledComposite] = now + ObjectTimeoutCooldownMs;
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] object handler timeout: handler={0} object={1} guid={2} elapsedMs={3} cooldownMs={4} map={5} position={6} casting={7} continuous={8}",
                        _activeObjectHandlerName, DungeonManager.LastActiveObjectName ?? "unknown", timedOutGuid,
                        Math.Max(0L, now - _activeObjectRunningSinceMs), ObjectTimeoutCooldownMs, me.MapId, me.Location,
                        isCastingOrChanneling, DungeonManager.LastActiveObjectIsContinuousEvent));
                    SquadPartySyncService.LogAction("Dungeon: skipping unresponsive object " + (DungeonManager.LastActiveObjectName ?? "object"));
                    StopActiveObjectBehavior();
                    return false;
                }

                return true;
            }

            if (scriptStatus == RunStatus.Success)
            {
                if (_objectCompletionDiagnostic.TryAcquire(now))
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] object handler completed: handler={0} object={1} guid={2} map={3} position={4} continuous={5}",
                        DungeonManager.LastActiveObjectHandlerName ?? _activeObjectHandlerName, DungeonManager.LastActiveObjectName ?? "unknown",
                        handledGuid, me.MapId, me.Location, DungeonManager.LastActiveObjectIsContinuousEvent));
                bool delegatedHotspot = ShouldDelegateObjectHotspotAndSkipCooldown(
                    prePoiType, prePoiLoc, BotPoi.Current.Type, BotPoi.Current.Location);
                bool continuousEvent = DungeonManager.LastActiveObjectIsContinuousEvent;
                if (ShouldRecordObjectSuccessCooldown(delegatedHotspot, continuousEvent))
                {
                    ulong completedGuid = handledGuid != 0UL
                        ? handledGuid
                        : (ReferenceEquals(_activeObjectHandler, handledComposite) ? _activeObjectGuid : 0UL);
                    if (completedGuid != 0UL)
                        RecordObjectScriptSuccess(completedGuid, now);
                    else if (handledComposite != null)
                        _suppressedObjectHandlersUntilMs[handledComposite] = now + ObjectFirstCompletionCooldownMs;
                }
                _activeObjectHandler = null;
                _activeObjectGuid = 0UL;
                _activeObjectRunningSinceMs = 0L;
                _activeObjectHandlerName = string.Empty;
                return !delegatedHotspot;
            }

            if (_activeObjectHandler != null && _objectStopDiagnostic.TryAcquire(now))
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] object handler ended: handler={0} guid={1} status={2} elapsedMs={3}",
                    _activeObjectHandlerName, _activeObjectGuid, scriptStatus, Math.Max(0L, now - _activeObjectRunningSinceMs)));
            _activeObjectHandler = null;
            _activeObjectGuid = 0UL;
            _activeObjectRunningSinceMs = 0L;
            _activeObjectHandlerName = string.Empty;
            if (_objectIdleDiagnostic.TryAcquire(now))
                LogIdleObjectHandlersDiagnostic(me, now);
            return false;
        }

        private void LogIdleObjectHandlersDiagnostic(LocalPlayer me, long now)
        {
            try
            {
                var entries = DungeonManager.GetObjectHandlerEntries();
                if (entries.Count == 0)
                    return;
                var entrySet = new HashSet<uint>(entries);
                var firstUnit = Targeting.Instance.FirstUnit;
                string firstUnitInfo = firstUnit != null && firstUnit.IsValid
                    ? $"{firstUnit.Name}@{firstUnit.Distance:F1}yd"
                    : "none";
                string bossState = string.Join(",", BossManager.BossEncounters
                    .Select(b => $"{b.Name}:{(b.IsAlive ? "alive" : "dead")}"));
                foreach (var go in ObjectManager.GetObjectsOfType<WoWGameObject>())
                {
                    if (go == null || !go.IsValid || !entrySet.Contains(go.Entry))
                        continue;
                    bool canUse = false;
                    bool canUseNow = false;
                    bool locked = false;
                    try { canUse = go.CanUse(); } catch { }
                    try { canUseNow = go.CanUseNow(); } catch { }
                    try { locked = go.Locked; } catch { }
                    bool suppressed = IsObjectSuppressedAt(go.Guid, now);
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                        "[Dungeon Diagnostic] object handler idle: entry={0} name='{1}' guid={2} dist={3:F1} canUse={4} canUseNow={5} suppressed={6} locked={7} flags=0x{8:X} state={9} combat={10} firstUnit={11} bosses=[{12}]",
                        go.Entry, go.Name, go.Guid, go.Distance, canUse, canUseNow, suppressed, locked,
                        go.Flags, go.State, me.Combat, firstUnitInfo, bossState));
                }
            }
            catch (Exception ex)
            {
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] object handler idle unavailable: {0}", ex.GetType().Name));
            }
        }

        public bool TryRunDungeonScriptBehaviors()
        {
            if (TryRunDungeonEncounterBehaviors())
            {
                StopActiveObjectBehavior();
                return true;
            }
            return TryRunDungeonObjectBehaviors();
        }

        internal static WoWPoint AdvanceBossBreadcrumb(
            WoWPoint meLocation,
            IReadOnlyList<WoWPoint> bossPath,
            WoWPoint bossProfileLocation,
            WoWPoint? liveBossLocation,
            float? liveBossPathDistance,
            ref int breadcrumbIndex)
        {
            if (liveBossLocation.HasValue && liveBossLocation.Value != WoWPoint.Zero &&
                liveBossPathDistance.HasValue && liveBossPathDistance.Value <= 25f)
            {
                return liveBossLocation.Value;
            }

            if (bossPath != null && bossPath.Count > 0)
            {
                while (breadcrumbIndex < bossPath.Count)
                {
                    WoWPoint crumb = bossPath[breadcrumbIndex];
                    if (crumb == WoWPoint.Zero || meLocation.Distance(crumb) <= HotspotArrivalDistance)
                    {
                        breadcrumbIndex++;
                        continue;
                    }
                    return crumb;
                }
            }

            if (liveBossLocation.HasValue && liveBossLocation.Value != WoWPoint.Zero &&
                liveBossPathDistance.HasValue)
            {
                return liveBossLocation.Value;
            }

            if (bossProfileLocation != WoWPoint.Zero && meLocation.Distance(bossProfileLocation) > HotspotArrivalDistance)
                return bossProfileLocation;

            return WoWPoint.Zero;
        }

        /// <summary>
        /// Perpendicular (2D) distance from <paramref name="point"/> to the corridor segment
        /// <paramref name="from"/>-<paramref name="to"/>. Used to decide whether the next step
        /// of the leader corridor still runs through live trash.
        /// </summary>
        internal static float DistanceToCorridorSegment(WoWPoint point, WoWPoint from, WoWPoint to) =>
            DistanceToCorridorSegment(point, from, to, out _, out _);

        internal static float DistanceToCorridorSegment(WoWPoint point, WoWPoint from, WoWPoint to, out float alongTrack) =>
            DistanceToCorridorSegment(point, from, to, out alongTrack, out _);

        internal static float DistanceToCorridorSegment(
            WoWPoint point,
            WoWPoint from,
            WoWPoint to,
            out float alongTrack,
            out float projectedZ)
        {
            float dx = to.X - from.X;
            float dy = to.Y - from.Y;
            float lengthSquared = dx * dx + dy * dy;
            if (lengthSquared <= 0.0001f)
            {
                alongTrack = 0f;
                projectedZ = from.Z;
                float offsetX = point.X - from.X;
                float offsetY = point.Y - from.Y;
                return MathF.Sqrt(offsetX * offsetX + offsetY * offsetY);
            }

            float length = MathF.Sqrt(lengthSquared);
            alongTrack = ((point.X - from.X) * dx + (point.Y - from.Y) * dy) / length;
            float projection = Math.Clamp(alongTrack / length, 0f, 1f);
            projectedZ = from.Z + (to.Z - from.Z) * projection;
            float closestX = from.X + dx * projection;
            float closestY = from.Y + dy * projection;
            float deltaX = point.X - closestX;
            float deltaY = point.Y - closestY;
            return MathF.Sqrt(deltaX * deltaX + deltaY * deltaY);
        }

        internal static bool HasTrashOnSegment(
            WoWPoint from,
            WoWPoint to,
            IReadOnlyList<WoWPoint>? hostileLocations,
            float clearance = DungeonAdvanceTrashClearance)
        {
            if (clearance <= 0f || hostileLocations == null || hostileLocations.Count == 0)
                return false;

            foreach (WoWPoint hostile in hostileLocations)
            {
                if (hostile == WoWPoint.Zero)
                    continue;
                if (DistanceToCorridorSegment(hostile, from, to, out float alongTrack, out float projectedZ) <= clearance &&
                    alongTrack > 0f &&
                    MathF.Abs(hostile.Z - projectedZ) <= DungeonAdvanceClearanceHeight)
                    return true;
            }

            return false;
        }

        private static float DistanceToPointSegment3D(WoWPoint point, WoWPoint start, WoWPoint end)
        {
            float dx = end.X - start.X;
            float dy = end.Y - start.Y;
            float dz = end.Z - start.Z;
            float lengthSquared = dx * dx + dy * dy + dz * dz;
            if (lengthSquared <= 0.0001f)
                return point.Distance(start);

            float t = Math.Clamp(
                ((point.X - start.X) * dx + (point.Y - start.Y) * dy + (point.Z - start.Z) * dz) / lengthSquared,
                0f,
                1f);
            var closest = new WoWPoint(start.X + dx * t, start.Y + dy * t, start.Z + dz * t);
            return point.Distance(closest);
        }

        private static bool TrySliceRemainingCachedPath(
            WoWPoint from,
            WoWPoint target,
            WoWPoint[] cachedPath,
            out WoWPoint[] remaining,
            out int nearestLegEnd)
        {
            nearestLegEnd = -1;
            float nearestLegDistance = float.MaxValue;
            for (int i = 1; i < cachedPath.Length; i++)
            {
                WoWPoint start = cachedPath[i - 1];
                WoWPoint end = cachedPath[i];
                bool reachesTarget = DistanceToPointSegment3D(target, start, end) <= 0.35f;
                float distance = DistanceToPointSegment3D(from, start, reachesTarget ? target : end);
                if (distance <= nearestLegDistance)
                {
                    nearestLegDistance = distance;
                    nearestLegEnd = i;
                }

                if (reachesTarget)
                {
                    remaining = [.. cachedPath[nearestLegEnd..i], target];
                    return true;
                }
            }

            remaining = Array.Empty<WoWPoint>();
            return false;
        }

        internal static WoWPoint[] GetRemainingCachedPathToStep(WoWPoint from, WoWPoint step, WoWPoint[] cachedPath)
        {
            if (cachedPath != null && cachedPath.Length >= 2 &&
                TrySliceRemainingCachedPath(from, step, cachedPath, out WoWPoint[] remaining, out _))
            {
                return remaining;
            }

            return [step];
        }

        private static int FindNearestCachedPathLegEnd(WoWPoint from, WoWPoint[] cachedPath)
        {
            int nearestLegEnd = -1;
            float nearestLegDistance = float.MaxValue;
            for (int i = 1; i < cachedPath.Length; i++)
            {
                float distance = DistanceToPointSegment3D(from, cachedPath[i - 1], cachedPath[i]);
                if (distance <= nearestLegDistance)
                {
                    nearestLegDistance = distance;
                    nearestLegEnd = i;
                }
            }

            return nearestLegEnd;
        }

        internal static WoWPoint[] GetRemainingCachedPathToObjective(WoWPoint from, WoWPoint objective, WoWPoint[] cachedPath)
        {
            if (cachedPath == null || cachedPath.Length < 2 || objective == WoWPoint.Zero)
                return Array.Empty<WoWPoint>();

            if (cachedPath[^1] == WoWPoint.Zero || cachedPath[^1].Distance(objective) > HotspotArrivalDistance)
                return Array.Empty<WoWPoint>();

            int nearestLegEnd = FindNearestCachedPathLegEnd(from, cachedPath);
            return nearestLegEnd >= 0 ? cachedPath[nearestLegEnd..] : Array.Empty<WoWPoint>();
        }

        internal static bool TryBuildPolylineLegs(
            WoWPoint from,
            IReadOnlyList<WoWPoint>? pathPoints,
            WoWPoint step,
            out List<(WoWPoint From, WoWPoint To)> legs)
        {
            legs = new List<(WoWPoint From, WoWPoint To)>();
            if (pathPoints == null || pathPoints.Count == 0)
                return false;

            var prefix = new List<(WoWPoint From, WoWPoint To)>();
            bool found = false;
            float bestMatchDistance = float.MaxValue;
            WoWPoint cursor = from;
            for (int i = 0; i < pathPoints.Count; i++)
            {
                WoWPoint wp = pathPoints[i];
                if (wp == WoWPoint.Zero)
                    continue;

                if (cursor.Distance(wp) <= 0.1f)
                {
                    cursor = wp;
                    continue;
                }

                float distToLeg = DistanceToPointSegment3D(step, cursor, wp);
                if (distToLeg <= 0.35f && distToLeg < bestMatchDistance - 0.001f)
                {
                    bestMatchDistance = distToLeg;
                    found = true;
                    legs = new List<(WoWPoint From, WoWPoint To)>(prefix);
                    if (cursor.Distance(step) > 0.1f)
                        legs.Add((cursor, step));
                }

                prefix.Add((cursor, wp));
                cursor = wp;
            }

            return found;
        }

        internal static bool HasTrashOnPolylineStep(
            WoWPoint from,
            IReadOnlyList<WoWPoint>? pathPoints,
            WoWPoint step,
            IReadOnlyList<WoWPoint>? hostileLocations,
            float clearance = DungeonAdvanceTrashClearance)
        {
            if (clearance <= 0f || hostileLocations == null || hostileLocations.Count == 0)
                return false;

            if (TryBuildPolylineLegs(from, pathPoints, step, out var legs))
            {
                foreach (var leg in legs)
                {
                    if (HasTrashOnSegment(leg.From, leg.To, hostileLocations, clearance))
                        return true;
                }
                return false;
            }

            return HasTrashOnSegment(from, step, hostileLocations, clearance);
        }

        internal static WoWPoint ResolveSafePartialAdvanceStep(
            WoWPoint from,
            IReadOnlyList<WoWPoint>? pathPoints,
            WoWPoint fullStep,
            Func<WoWPoint, bool> isSafeStep,
            float minProgressYards = 2.0f,
            float sampleIntervalYards = 1.0f,
            Func<WoWPoint, bool>? isEligibleDestination = null)
        {
            if (from.Distance(fullStep) <= 0.1f || fullStep == WoWPoint.Zero || isSafeStep == null)
                return WoWPoint.Zero;

            if (!TryBuildPolylineLegs(from, pathPoints, fullStep, out var legs) || legs.Count == 0)
                legs = new List<(WoWPoint From, WoWPoint To)> { (from, fullStep) };

            float stepSize = MathF.Max(0.5f, sampleIntervalYards);
            WoWPoint best = WoWPoint.Zero;
            foreach (var leg in legs)
            {
                float legLen = leg.From.Distance(leg.To);
                if (legLen <= 0.1f)
                    continue;

                int samples = Math.Max(1, (int)MathF.Ceiling(legLen / stepSize));
                for (int s = 1; s <= samples; s++)
                {
                    float t = (float)s / samples;
                    var candidate = new WoWPoint(
                        leg.From.X + (leg.To.X - leg.From.X) * t,
                        leg.From.Y + (leg.To.Y - leg.From.Y) * t,
                        leg.From.Z + (leg.To.Z - leg.From.Z) * t);
                    if (!isSafeStep(candidate))
                        return best;
                    if ((isEligibleDestination == null || isEligibleDestination(candidate)) &&
                        from.Distance(candidate) >= minProgressYards)
                        best = candidate;
                }
            }

            return best;
        }

        internal static (int X, int Y, int Z, uint MapId) QuantizeNavPoint(uint mapId, WoWPoint point) =>
            ((int)MathF.Round(point.X), (int)MathF.Round(point.Y), (int)MathF.Round(point.Z), mapId);

        internal static bool IsNavPointBlacklisted(
            IReadOnlyDictionary<(int X, int Y, int Z, uint MapId), long> blacklist,
            uint mapId,
            WoWPoint point,
            long nowUtcMs)
        {
            if (point == WoWPoint.Zero || blacklist.Count == 0)
                return false;

            return blacklist.TryGetValue(QuantizeNavPoint(mapId, point), out long untilUtcMs) && nowUtcMs < untilUtcMs;
        }

        internal static void BlacklistNavPoint(
            IDictionary<(int X, int Y, int Z, uint MapId), long> blacklist,
            uint mapId,
            WoWPoint point,
            long nowUtcMs,
            long durationMs = DungeonStepBlacklistCooldownMs)
        {
            if (point == WoWPoint.Zero || durationMs <= 0L)
                return;

            blacklist[QuantizeNavPoint(mapId, point)] = nowUtcMs + durationMs;
        }

        internal static void PruneExpiredNavBlacklist(
            IDictionary<(int X, int Y, int Z, uint MapId), long> blacklist,
            long nowUtcMs)
        {
            if (blacklist.Count == 0)
                return;

            List<(int X, int Y, int Z, uint MapId)>? expired = null;
            foreach (var entry in blacklist)
            {
                if (nowUtcMs >= entry.Value)
                    (expired ??= new List<(int, int, int, uint)>()).Add(entry.Key);
            }

            if (expired == null)
                return;

            foreach (var key in expired)
                blacklist.Remove(key);
        }

        public void BlacklistDungeonNavigationPoint(
            uint mapId,
            WoWPoint point,
            long nowUtcMs,
            long durationMs = DungeonStepBlacklistCooldownMs)
        {
            BlacklistNavPoint(_blacklistedNavPoints, mapId, point, nowUtcMs, durationMs);
            ClearLeaderTargetCache();
        }

        internal static bool ShouldClearBlacklistedHotspotPoi(
            PoiType poiType,
            WoWPoint poiLocation,
            WoWPoint failedObjective)
        {
            return poiType == PoiType.Hotspot &&
                   poiLocation != WoWPoint.Zero &&
                   failedObjective != WoWPoint.Zero &&
                   poiLocation.Distance(failedObjective) <= HotspotArrivalDistance;
        }

        internal static bool ShouldConsiderAlternativeBoss(
            int altKillOrder,
            int? currentKillOrder,
            bool currentBossBlocked)
        {
            if (!currentKillOrder.HasValue)
                return true;
            if (altKillOrder <= currentKillOrder.Value)
                return true;
            return currentBossBlocked;
        }

        internal static bool IsAlternativeBossEligible(
            global::Bots.DungeonBuddy.Profiles.Handlers.Boss candidate,
            int? currentKillOrder,
            bool currentBossBlocked,
            bool killOptionalBosses,
            bool? isHorde)
        {
            if (!BossManager.IsBossAvailableToFaction(candidate.Faction, isHorde))
                return false;
            if (candidate.Optional && !killOptionalBosses)
                return false;
            return ShouldConsiderAlternativeBoss(candidate.KillOrder, currentKillOrder, currentBossBlocked);
        }

        internal static WoWPoint ComputeDoorBlackspotPoint(WoWPoint playerLocation, WoWPoint doorLocation)
        {
            if (doorLocation == WoWPoint.Zero)
                return WoWPoint.Zero;

            if (playerLocation != WoWPoint.Zero && MathF.Abs(doorLocation.Z - playerLocation.Z) <= DoorCorridorHeightTolerance)
                return new WoWPoint(doorLocation.X, doorLocation.Y, (playerLocation.Z + doorLocation.Z) * 0.5f);

            return doorLocation;
        }

        internal static bool IsPointNearCorridorSegment(
            WoWPoint point,
            WoWPoint from,
            WoWPoint to,
            float tolerance = DoorCorridorCrossTolerance,
            float heightTolerance = DoorCorridorHeightTolerance,
            bool allowBeyondEndpoint = false)
        {
            if (point == WoWPoint.Zero || from == WoWPoint.Zero || to == WoWPoint.Zero)
                return false;
            return DistanceToCorridorSegment(point, from, to, out float alongTrack, out float projectedZ) <= tolerance &&
                   alongTrack > 0f &&
                   alongTrack <= from.Distance2D(to) + (allowBeyondEndpoint ? 0.5f : 0f) &&
                   MathF.Abs(point.Z - projectedZ) <= heightTolerance;
        }

        internal static bool DoesPathCrossPoint(
            WoWPoint from,
            IReadOnlyList<WoWPoint>? pathPoints,
            WoWPoint destination,
            WoWPoint point,
            float tolerance = DoorCorridorCrossTolerance,
            float heightTolerance = DoorCorridorHeightTolerance)
        {
            if (from == WoWPoint.Zero || point == WoWPoint.Zero)
                return false;

            if (pathPoints != null && pathPoints.Count > 0)
            {
                WoWPoint cursor = from;
                bool checkedAny = false;
                for (int i = 0; i < pathPoints.Count; i++)
                {
                    WoWPoint wp = pathPoints[i];
                    if (wp == WoWPoint.Zero || cursor.Distance(wp) <= 0.25f)
                        continue;
                    checkedAny = true;
                    bool hasFollowingWaypoint = false;
                    for (int j = i + 1; j < pathPoints.Count; j++)
                    {
                        WoWPoint next = pathPoints[j];
                        if (next != WoWPoint.Zero && wp.Distance(next) > 0.25f)
                        {
                            hasFollowingWaypoint = true;
                            break;
                        }
                    }
                    if (IsPointNearCorridorSegment(point, cursor, wp, tolerance, heightTolerance, allowBeyondEndpoint: hasFollowingWaypoint))
                        return true;
                    cursor = wp;
                }

                if (checkedAny)
                    return false;
            }

            return destination != WoWPoint.Zero && IsPointNearCorridorSegment(point, from, destination, tolerance, heightTolerance);
        }

        internal static ClosedDoorObstacleCandidate? FindBlockingClosedDoor(
            WoWPoint from,
            WoWPoint step,
            WoWPoint objective,
            IReadOnlyList<WoWPoint>? pathPoints,
            IReadOnlyList<ClosedDoorObstacleCandidate>? closedDoors,
            float corridorTolerance = DoorCorridorCrossTolerance,
            float maxPlayerDistance = DoorPlayerMaxDistance,
            float heightTolerance = DoorCorridorHeightTolerance,
            IReadOnlyList<WoWPoint>? objectivePathPoints = null,
            IReadOnlyList<WoWPoint>? fallbackObjectivePathPoints = null)
        {
            if (from == WoWPoint.Zero || closedDoors == null || closedDoors.Count == 0)
                return null;

            foreach (var door in closedDoors
                .Where(d => d.Location != WoWPoint.Zero)
                .OrderBy(d => from.Distance(d.Location)))
            {
                float playerDist2D = from.Distance2D(door.Location);
                if (playerDist2D > maxPlayerDistance || MathF.Abs(from.Z - door.Location.Z) > heightTolerance)
                    continue;
                bool hasRouteToStep = pathPoints != null && pathPoints.Count > 0;
                bool pathPointsReachesObjective = hasRouteToStep &&
                    objective != WoWPoint.Zero &&
                    pathPoints![pathPoints.Count - 1] != WoWPoint.Zero &&
                    pathPoints[pathPoints.Count - 1].Distance(objective) <= HotspotArrivalDistance;
                bool objectivePathReachesObjective = objective != WoWPoint.Zero &&
                    objectivePathPoints != null &&
                    objectivePathPoints.Count > 0 &&
                    objectivePathPoints[^1] != WoWPoint.Zero &&
                    objectivePathPoints[^1].Distance(objective) <= HotspotArrivalDistance;
                bool fallbackPathReachesObjective = objective != WoWPoint.Zero &&
                    fallbackObjectivePathPoints != null &&
                    fallbackObjectivePathPoints.Count > 0 &&
                    fallbackObjectivePathPoints[^1] != WoWPoint.Zero &&
                    fallbackObjectivePathPoints[^1].Distance(objective) <= HotspotArrivalDistance;
                bool hasCompleteObjectiveRoute = objectivePathReachesObjective || fallbackPathReachesObjective;
                bool routeCrossesDoor = false;
                if (hasRouteToStep)
                {
                    WoWPoint stepEndpoint = pathPoints![^1];
                    routeCrossesDoor = pathPointsReachesObjective && !hasCompleteObjectiveRoute
                        ? DoesDetourCrossDoor(from, pathPoints, stepEndpoint, objective, door.Location, corridorTolerance, heightTolerance)
                        : DoesPathCrossPoint(from, pathPoints, step, door.Location, corridorTolerance, heightTolerance);
                }
                else if (step != WoWPoint.Zero && from.Distance(step) > 0.25f)
                    routeCrossesDoor = IsPointNearCorridorSegment(door.Location, from, step, corridorTolerance, heightTolerance);

                if (!routeCrossesDoor && objectivePathPoints != null && objectivePathPoints.Count > 0)
                {
                    WoWPoint objEndpoint = objectivePathPoints[^1];
                    routeCrossesDoor = objectivePathReachesObjective
                        ? DoesDetourCrossDoor(from, objectivePathPoints, objEndpoint, objective, door.Location, corridorTolerance, heightTolerance)
                        : DoesPathCrossPoint(from, objectivePathPoints, objective, door.Location, corridorTolerance, heightTolerance);
                }
                if (!routeCrossesDoor && fallbackObjectivePathPoints != null && fallbackObjectivePathPoints.Count > 0)
                {
                    WoWPoint fbEndpoint = fallbackObjectivePathPoints[^1];
                    routeCrossesDoor = fallbackPathReachesObjective
                        ? DoesDetourCrossDoor(from, fallbackObjectivePathPoints, fbEndpoint, objective, door.Location, corridorTolerance, heightTolerance)
                        : DoesPathCrossPoint(from, fallbackObjectivePathPoints, objective, door.Location, corridorTolerance, heightTolerance);
                }
                if (!routeCrossesDoor && !pathPointsReachesObjective && !hasCompleteObjectiveRoute && objective != WoWPoint.Zero)
                {
                    IReadOnlyList<WoWPoint>? partialRoute =
                        HasUsablePathDirection(from, objectivePathPoints)
                            ? objectivePathPoints
                            : (HasUsablePathDirection(from, fallbackObjectivePathPoints)
                                ? fallbackObjectivePathPoints
                                : (hasRouteToStep && HasUsablePathDirection(from, pathPoints) ? pathPoints : null));
                    if (partialRoute != null)
                    {
                        if (TryGetPartialForwardExtension(from, partialRoute, maxPlayerDistance, objective, out WoWPoint partialEnd, out WoWPoint extendedEnd))
                            routeCrossesDoor = IsPointNearCorridorSegment(door.Location, partialEnd, extendedEnd, corridorTolerance, heightTolerance);
                    }
                    else
                    {
                        routeCrossesDoor = IsPointNearCorridorSegment(door.Location, from, objective, corridorTolerance, heightTolerance);
                    }
                }
                if (routeCrossesDoor)
                    return door;
            }

            return null;
        }

        internal static bool IsPrimaryTargetBlockedByObservedDoors(
            WoWPoint from,
            WoWPoint target,
            IReadOnlyList<ClosedDoorObstacleCandidate>? closedDoors,
            Func<WoWPoint, WoWPoint, IReadOnlyList<WoWPoint>?>? generatePath = null)
        {
            if (closedDoors == null || closedDoors.Count == 0 || from == WoWPoint.Zero || target == WoWPoint.Zero)
                return false;

            IReadOnlyList<WoWPoint>? path = (generatePath ?? ((start, end) => Navigator.GeneratePath(start, end)))(from, target);
            return DoesPathCrossAnyClosedDoor(from, path, target, closedDoors);
        }

        internal static WoWPoint SelectPrimaryBossNavigationTarget(
            WoWPoint meLocation,
            IReadOnlyList<WoWPoint> bossPath,
            WoWPoint bossProfileLocation,
            WoWPoint? eligibleLiveBossLocation,
            float? livePathDist,
            WoWPoint? rawLiveBossLocation,
            IReadOnlyList<ClosedDoorObstacleCandidate>? activeClosedDoors,
            ref int breadcrumbIndex,
            Func<WoWPoint, bool> isPointBlacklisted,
            Func<WoWPoint, bool> isReachableCandidate,
            out bool currentBossBlocked,
            out bool breadcrumbRouteComplete,
            Func<WoWPoint, WoWPoint, IReadOnlyList<WoWPoint>?>? generatePath = null)
        {
            int selectedBreadcrumbIndex = -1;
            return SelectPrimaryBossNavigationTarget(
                meLocation,
                bossPath,
                bossProfileLocation,
                eligibleLiveBossLocation,
                livePathDist,
                rawLiveBossLocation,
                activeClosedDoors,
                ref breadcrumbIndex,
                ref selectedBreadcrumbIndex,
                isPointBlacklisted,
                isReachableCandidate,
                out currentBossBlocked,
                out breadcrumbRouteComplete,
                generatePath);
        }

        internal static WoWPoint SelectPrimaryBossNavigationTarget(
            WoWPoint meLocation,
            IReadOnlyList<WoWPoint> bossPath,
            WoWPoint bossProfileLocation,
            WoWPoint? eligibleLiveBossLocation,
            float? livePathDist,
            WoWPoint? rawLiveBossLocation,
            IReadOnlyList<ClosedDoorObstacleCandidate>? activeClosedDoors,
            ref int breadcrumbIndex,
            ref int selectedBreadcrumbIndex,
            Func<WoWPoint, bool> isPointBlacklisted,
            Func<WoWPoint, bool> isReachableCandidate,
            out bool currentBossBlocked,
            out bool breadcrumbRouteComplete,
            Func<WoWPoint, WoWPoint, IReadOnlyList<WoWPoint>?>? generatePath = null)
        {
            int committedIndex = breadcrumbIndex;
            if (selectedBreadcrumbIndex >= committedIndex &&
                selectedBreadcrumbIndex < bossPath.Count &&
                meLocation.Distance(bossPath[selectedBreadcrumbIndex]) <= HotspotArrivalDistance)
            {
                committedIndex = selectedBreadcrumbIndex + 1;
                selectedBreadcrumbIndex = -1;
            }

            int scanIndex = committedIndex;
            bool anyCrumbBlacklisted = false;
            bool primaryRouteCrossedDoor = false;
            bool liveBossRouteBlocked = false;

            while (scanIndex < bossPath.Count)
            {
                int probeIdx = scanIndex;
                WoWPoint crumb = AdvanceBossBreadcrumb(
                    meLocation,
                    bossPath,
                    WoWPoint.Zero,
                    liveBossRouteBlocked ? null : eligibleLiveBossLocation,
                    livePathDist,
                    ref probeIdx);
                if (crumb == WoWPoint.Zero)
                {
                    if ((!eligibleLiveBossLocation.HasValue || liveBossRouteBlocked) && scanIndex == committedIndex)
                        committedIndex = probeIdx;
                    break;
                }
                if (scanIndex == committedIndex)
                    committedIndex = probeIdx;
                if (!liveBossRouteBlocked && eligibleLiveBossLocation.HasValue && crumb == eligibleLiveBossLocation.Value)
                {
                    if (!IsPrimaryTargetBlockedByObservedDoors(meLocation, crumb, activeClosedDoors, generatePath))
                    {
                        breadcrumbIndex = committedIndex;
                        selectedBreadcrumbIndex = -1;
                        currentBossBlocked = false;
                        breadcrumbRouteComplete = bossPath.Count == 0 || breadcrumbIndex >= bossPath.Count;
                        return crumb;
                    }
                    primaryRouteCrossedDoor = true;
                    liveBossRouteBlocked = true;
                    continue;
                }
                if (!isPointBlacklisted(crumb))
                {
                    if (!IsPrimaryTargetBlockedByObservedDoors(meLocation, crumb, activeClosedDoors, generatePath))
                    {
                        breadcrumbIndex = committedIndex;
                        selectedBreadcrumbIndex = probeIdx;
                        currentBossBlocked = false;
                        breadcrumbRouteComplete = bossPath.Count == 0 || breadcrumbIndex >= bossPath.Count;
                        return crumb;
                    }
                    primaryRouteCrossedDoor = true;
                }
                else
                {
                    anyCrumbBlacklisted = true;
                }
                scanIndex = probeIdx + 1;
            }

            breadcrumbIndex = committedIndex;
            selectedBreadcrumbIndex = -1;
            breadcrumbRouteComplete = bossPath.Count == 0 || breadcrumbIndex >= bossPath.Count;
            int bossIdx = committedIndex;
            WoWPoint bossTarget = AdvanceBossBreadcrumb(
                meLocation,
                Array.Empty<WoWPoint>(),
                bossProfileLocation,
                liveBossRouteBlocked ? null : eligibleLiveBossLocation,
                livePathDist,
                ref bossIdx);
            bool liveBossCandidateSelected = !liveBossRouteBlocked &&
                eligibleLiveBossLocation.HasValue &&
                livePathDist.HasValue &&
                bossTarget == eligibleLiveBossLocation.Value;
            if (bossTarget != WoWPoint.Zero &&
                (liveBossCandidateSelected || isReachableCandidate(bossTarget)))
            {
                if (!IsPrimaryTargetBlockedByObservedDoors(meLocation, bossTarget, activeClosedDoors, generatePath))
                {
                    currentBossBlocked = false;
                    return bossTarget;
                }
                primaryRouteCrossedDoor = true;
            }

            if (liveBossCandidateSelected && bossTarget != WoWPoint.Zero)
            {
                WoWPoint profileTarget = AdvanceBossBreadcrumb(
                    meLocation,
                    Array.Empty<WoWPoint>(),
                    bossProfileLocation,
                    null,
                    null,
                    ref bossIdx);
                if (profileTarget != WoWPoint.Zero &&
                    profileTarget != bossTarget &&
                    isReachableCandidate(profileTarget) &&
                    !IsPrimaryTargetBlockedByObservedDoors(meLocation, profileTarget, activeClosedDoors, generatePath))
                {
                    currentBossBlocked = false;
                    return profileTarget;
                }
                primaryRouteCrossedDoor = true;
            }

            currentBossBlocked =
                anyCrumbBlacklisted ||
                primaryRouteCrossedDoor ||
                isPointBlacklisted(bossProfileLocation) ||
                (rawLiveBossLocation.HasValue && isPointBlacklisted(rawLiveBossLocation.Value));

            return WoWPoint.Zero;
        }

        internal static WoWPoint SelectFallbackHotspot(
            WoWPoint meLocation,
            IReadOnlyList<WoWPoint> hotSpots,
            ref int hotspotIndex,
            HashSet<int> visitedFallbackHotspots,
            Func<WoWPoint, bool> isPointBlacklisted,
            IReadOnlyList<ClosedDoorObstacleCandidate>? activeClosedDoors = null,
            Func<WoWPoint, WoWPoint, IReadOnlyList<WoWPoint>?>? generatePath = null)
        {
            while (hotspotIndex < hotSpots.Count)
            {
                WoWPoint hs = hotSpots[hotspotIndex];
                if (hs == WoWPoint.Zero ||
                    visitedFallbackHotspots.Contains(hotspotIndex) ||
                    meLocation.Distance(hs) <= HotspotArrivalDistance)
                {
                    visitedFallbackHotspots.Remove(hotspotIndex);
                    hotspotIndex++;
                    continue;
                }
                break;
            }

            for (int i = hotspotIndex; i < hotSpots.Count; i++)
            {
                WoWPoint hotspot = hotSpots[i];
                if (hotspot == WoWPoint.Zero || visitedFallbackHotspots.Contains(i))
                    continue;
                if (meLocation.Distance(hotspot) <= HotspotArrivalDistance)
                {
                    visitedFallbackHotspots.Add(i);
                    continue;
                }
                if (isPointBlacklisted(hotspot))
                    continue;
                if (activeClosedDoors != null &&
                    activeClosedDoors.Count > 0 &&
                    IsPrimaryTargetBlockedByObservedDoors(meLocation, hotspot, activeClosedDoors, generatePath))
                {
                    continue;
                }
                return hotspot;
            }

            return WoWPoint.Zero;
        }

        internal static bool IsValidClosedDoorDetour(
            WoWPoint from,
            WoWPoint objective,
            IReadOnlyList<WoWPoint>? detourPath,
            IReadOnlyList<ClosedDoorObstacleCandidate>? activeDoors)
        {
            if (from == WoWPoint.Zero || objective == WoWPoint.Zero || detourPath == null || detourPath.Count == 0)
                return false;

            WoWPoint endpoint = detourPath[detourPath.Count - 1];
            if (endpoint == WoWPoint.Zero || endpoint.Distance(objective) > HotspotArrivalDistance)
                return false;

            if (activeDoors == null || activeDoors.Count == 0)
                return true;

            foreach (var door in activeDoors)
            {
                if (DoesDetourCrossDoor(from, detourPath, endpoint, objective, door.Location))
                    return false;
            }

            return true;
        }

        private static bool DoesDetourCrossDoor(
            WoWPoint from,
            IReadOnlyList<WoWPoint> detourPath,
            WoWPoint endpoint,
            WoWPoint objective,
            WoWPoint doorLocation,
            float tolerance = DoorCorridorCrossTolerance,
            float heightTolerance = DoorCorridorHeightTolerance)
        {
            if (doorLocation == WoWPoint.Zero)
                return false;

            if (DoesPathCrossPoint(from, detourPath, objective, doorLocation, tolerance, heightTolerance))
                return true;

            return objective != WoWPoint.Zero &&
                   endpoint.Distance(objective) > 0.25f &&
                   DoesPathCrossPoint(endpoint, new[] { objective }, objective, doorLocation, tolerance, heightTolerance);
        }

        internal static bool HasUsablePathDirection(WoWPoint from, IReadOnlyList<WoWPoint>? route)
        {
            if (route == null || route.Count == 0)
                return false;

            WoWPoint previous = WoWPoint.Zero;
            for (int i = 0; i < route.Count; i++)
            {
                WoWPoint wp = route[i];
                if (wp == WoWPoint.Zero)
                    continue;
                if (previous != WoWPoint.Zero && previous.Distance2D(wp) > 0.05f)
                    return true;
                if (from != WoWPoint.Zero && from.Distance2D(wp) > 0.05f)
                    return true;
                previous = wp;
            }

            return false;
        }

        private static bool TryGetPartialForwardExtension(
            WoWPoint from,
            IReadOnlyList<WoWPoint> partialRoute,
            float extensionDistance,
            WoWPoint objective,
            out WoWPoint partialEnd,
            out WoWPoint extendedEnd)
        {
            partialEnd = WoWPoint.Zero;
            extendedEnd = WoWPoint.Zero;
            WoWPoint previous = from;
            WoWPoint current = WoWPoint.Zero;
            for (int i = 0; i < partialRoute.Count; i++)
            {
                WoWPoint wp = partialRoute[i];
                if (wp == WoWPoint.Zero)
                    continue;
                if (current != WoWPoint.Zero && current.Distance2D(wp) > 0.05f)
                    previous = current;
                else if (current == WoWPoint.Zero && from != WoWPoint.Zero && from.Distance2D(wp) > 0.05f)
                    previous = from;
                current = wp;
            }

            if (current == WoWPoint.Zero || previous == WoWPoint.Zero)
                return false;

            float dx = current.X - previous.X;
            float dy = current.Y - previous.Y;
            float dz = current.Z - previous.Z;
            float len2D = MathF.Sqrt(dx * dx + dy * dy);
            if (len2D <= 0.05f)
                return false;

            float nx = dx / len2D;
            float ny = dy / len2D;
            float boundedDistance = extensionDistance;
            if (objective != WoWPoint.Zero)
            {
                float objectiveForward = ((objective.X - current.X) * nx) + ((objective.Y - current.Y) * ny);
                if (objectiveForward <= 0.05f)
                    return false;
                boundedDistance = MathF.Min(boundedDistance, objectiveForward);
            }

            float scale = boundedDistance / len2D;
            partialEnd = current;
            extendedEnd = new WoWPoint(
                current.X + (dx * scale),
                current.Y + (dy * scale),
                current.Z + (dz * scale));
            return true;
        }

        internal static bool DoesPathCrossAnyClosedDoor(
            WoWPoint from,
            IReadOnlyList<WoWPoint>? pathPoints,
            WoWPoint destination,
            IReadOnlyList<ClosedDoorObstacleCandidate>? closedDoors,
            float tolerance = DoorCorridorCrossTolerance,
            float heightTolerance = DoorCorridorHeightTolerance)
        {
            if (closedDoors == null || closedDoors.Count == 0)
                return false;

            bool checkFinalApproach = pathPoints != null && pathPoints.Count > 0 &&
                destination != WoWPoint.Zero &&
                pathPoints[pathPoints.Count - 1] != WoWPoint.Zero &&
                pathPoints[pathPoints.Count - 1].Distance(destination) <= HotspotArrivalDistance;
            WoWPoint endpoint = checkFinalApproach ? pathPoints![pathPoints.Count - 1] : WoWPoint.Zero;

            foreach (var door in closedDoors)
            {
                bool crosses = checkFinalApproach
                    ? DoesDetourCrossDoor(from, pathPoints!, endpoint, destination, door.Location, tolerance, heightTolerance)
                    : DoesPathCrossPoint(from, pathPoints, destination, door.Location, tolerance, heightTolerance);
                if (crosses)
                    return true;
            }

            return false;
        }

        private const GameObjectFlags NonOpenableDoorFlags =
            GameObjectFlags.InUse |
            GameObjectFlags.ConditionInteract |
            GameObjectFlags.NotSelectable |
            GameObjectFlags.Destroyed;

        internal static bool IsDoorReachableOrApproachable(
            bool withinInteractRange,
            bool allowApproach,
            WoWPoint around,
            WoWPoint doorLocation,
            float interactRange)
        {
            if (withinInteractRange)
                return true;
            if (!allowApproach || around == WoWPoint.Zero || doorLocation == WoWPoint.Zero)
                return false;

            float verticalReach = MathF.Max(interactRange, 5.5f);
            return MathF.Abs(around.Z - doorLocation.Z) <= verticalReach;
        }

        internal static bool IsDoorPotentiallyOpenable(
            WoWGameObjectState state,
            GameObjectFlags flags,
            bool hasDoorSubObject,
            bool reachable,
            uint requiredItem = 0U,
            int carriedItemCount = 0)
        {
            if (state != WoWGameObjectState.Ready || !hasDoorSubObject || !reachable)
                return false;
            if ((flags & NonOpenableDoorFlags) != 0)
                return false;
            if ((flags & GameObjectFlags.Locked) == 0)
                return true;
            return requiredItem != 0U && carriedItemCount > 0;
        }

        internal static bool IsCanUseNowSatisfiedForApproach(
            bool canUseNow,
            GameError reason,
            bool allowApproach,
            bool withinInteractRange)
        {
            if (canUseNow)
                return true;

            return allowApproach &&
                   !withinInteractRange &&
                   (reason == GameError.OutOfRange ||
                    reason == GameError.UseTooFar ||
                    reason == GameError.TooFarToInteract);
        }

        internal static bool IsDoorOpenableForNavigation(
            WoWGameObjectState state,
            GameObjectFlags flags,
            bool hasDoorSubObject,
            bool withinInteractRange,
            bool canUse,
            bool canUseNow,
            uint requiredItem = 0U,
            int carriedItemCount = 0)
        {
            return IsDoorOpenableForNavigation(
                state,
                flags,
                hasDoorSubObject,
                withinInteractRange,
                () => canUse,
                () => canUseNow,
                requiredItem,
                carriedItemCount);
        }

        internal static bool IsDoorOpenableForNavigation(
            WoWGameObjectState state,
            GameObjectFlags flags,
            bool hasDoorSubObject,
            bool withinInteractRange,
            Func<bool> canUse,
            Func<bool> canUseNow,
            uint requiredItem = 0U,
            int carriedItemCount = 0)
        {
            return IsDoorPotentiallyOpenable(
                       state,
                       flags,
                       hasDoorSubObject,
                       withinInteractRange,
                       requiredItem,
                       carriedItemCount) &&
                   canUse() &&
                   canUseNow();
        }

        private static bool CanPlayerOpenDoorObject(
            WoWGameObject go,
            WoWPoint around,
            LocalPlayer? me,
            bool allowApproach,
            out bool inspectionFailed)
        {
            inspectionFailed = false;
            try
            {
                if (go.SubType != WoWGameObjectType.Door)
                    return false;
                WoWGameObjectState state = go.State;
                if (state != WoWGameObjectState.Ready)
                    return false;

                GameObjectFlags flags = go.Flags;
                if ((flags & NonOpenableDoorFlags) != 0)
                    return false;

                uint requiredItem = 0U;
                int carriedItemCount = 0;
                if ((flags & GameObjectFlags.Locked) != 0)
                {
                    LockEntry? lockRecord = go.LockRecord;
                    if (lockRecord.HasValue)
                    {
                        LockEntry lockEntry = lockRecord.Value;
                        for (int i = 0; i < lockEntry.Type.Length; i++)
                        {
                            if (lockEntry.Type[i] == 1 && lockEntry.LockProperties[i] != 0)
                            {
                                uint itemId = lockEntry.LockProperties[i];
                                if (requiredItem == 0U)
                                    requiredItem = itemId;
                                int count = me != null ? me.GetCarriedItemCount(itemId) : 0;
                                if (count > 0)
                                {
                                    requiredItem = itemId;
                                    carriedItemCount = count;
                                    break;
                                }
                            }
                        }
                    }
                }

                bool withinInteractRange = go.WithinInteractRange;
                bool reachable = IsDoorReachableOrApproachable(
                    withinInteractRange,
                    allowApproach,
                    around,
                    go.Location,
                    go.InteractRange);
                return IsDoorOpenableForNavigation(
                    state,
                    flags,
                    go.SubObj is WoWDoor,
                    reachable,
                    () => go.CanUse(),
                    () => IsCanUseNowSatisfiedForApproach(
                        go.CanUseNow(out GameError reason),
                        reason,
                        allowApproach,
                        withinInteractRange),
                    requiredItem,
                    carriedItemCount);
            }
            catch
            {
                inspectionFailed = true;
                return false;
            }
        }

        internal static bool ShouldRemoveObservedClosedDoor(WoWGameObjectState state, bool canPlayerOpenDoor) =>
            state != WoWGameObjectState.Ready || canPlayerOpenDoor;

        internal static IReadOnlyList<ClosedDoorObstacleCandidate> CollectClosedNonOpenableDoors(
            WoWPoint around,
            float maxDistance = DoorObservationRadius)
        {
            if (around == WoWPoint.Zero)
                return Array.Empty<ClosedDoorObstacleCandidate>();

            LocalPlayer? me = StyxWoW.Me;
            var doors = new List<ClosedDoorObstacleCandidate>();
            foreach (var go in ObjectManager.GetObjectsOfType<WoWGameObject>())
            {
                try
                {
                    if (go == null || !go.IsValid)
                        continue;
                    if (go.SubType != WoWGameObjectType.Door || go.State != WoWGameObjectState.Ready)
                        continue;
                    if (around.Distance(go.Location) > maxDistance)
                        continue;
                    if (CanPlayerOpenDoorObject(go, around, me, allowApproach: true, out bool inspectionFailed) || inspectionFailed)
                        continue;

                    doors.Add(new ClosedDoorObstacleCandidate(go.Entry, go.Name ?? string.Empty, go.Location));
                }
                catch
                {
                }
            }

            return doors;
        }

        internal ClosedDoorObstacleCandidate? TryRecordBlockingClosedDoor(
            uint mapId,
            WoWPoint from,
            WoWPoint step,
            WoWPoint objective,
            IReadOnlyList<WoWPoint>? pathPoints,
            long nowUtcMs,
            long durationMs = DoorBlockedStepBlacklistCooldownMs)
        {
            return TryRecordBlockingClosedDoor(
                mapId,
                from,
                step,
                objective,
                pathPoints,
                nowUtcMs,
                out _,
                durationMs);
        }

        internal static bool HasCandidateClosedDoorWithinReach(
            WoWPoint from,
            IReadOnlyList<ClosedDoorObstacleCandidate>? closedDoors,
            float maxPlayerDistance = DoorPlayerMaxDistance,
            float heightTolerance = DoorCorridorHeightTolerance)
        {
            if (from == WoWPoint.Zero || closedDoors == null || closedDoors.Count == 0)
                return false;

            for (int i = 0; i < closedDoors.Count; i++)
            {
                WoWPoint doorLoc = closedDoors[i].Location;
                if (doorLoc != WoWPoint.Zero &&
                    from.Distance2D(doorLoc) <= maxPlayerDistance &&
                    MathF.Abs(from.Z - doorLoc.Z) <= heightTolerance)
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool ShouldBlacklistStepForClosedDoor(
            WoWPoint from,
            WoWPoint step,
            bool detourAvailable,
            IReadOnlyList<WoWPoint>? detourPath)
        {
            if (step == WoWPoint.Zero)
                return false;
            if (!detourAvailable || detourPath == null || detourPath.Count == 0)
                return true;

            WoWPoint cursor = from;
            for (int i = 0; i < detourPath.Count; i++)
            {
                WoWPoint wp = detourPath[i];
                if (wp == WoWPoint.Zero)
                    continue;
                if (wp.Distance(step) <= 0.35f ||
                    (cursor != WoWPoint.Zero && DistanceToPointSegment3D(step, cursor, wp) <= 0.35f))
                {
                    return false;
                }
                cursor = wp;
            }

            return true;
        }

        internal bool IsObservedClosedDoorActive(uint mapId, ClosedDoorObstacleCandidate door, long nowUtcMs)
        {
            if (door.Location == WoWPoint.Zero)
                return false;

            var q = QuantizeNavPoint(mapId, door.Location);
            var key = (door.Entry, q.X, q.Y, q.Z, mapId);
            return _observedClosedDoors.TryGetValue(key, out var tracked) && nowUtcMs < tracked.UntilUtcMs;
        }

        internal ClosedDoorObstacleCandidate? TryRecordBlockingClosedDoor(
            uint mapId,
            WoWPoint from,
            WoWPoint step,
            WoWPoint objective,
            IReadOnlyList<WoWPoint>? pathPoints,
            long nowUtcMs,
            out bool detourAvailable,
            long durationMs = DoorBlockedStepBlacklistCooldownMs,
            IReadOnlyList<WoWPoint>? objectivePathPoints = null,
            IReadOnlyList<ClosedDoorObstacleCandidate>? precollectedDoors = null,
            IReadOnlyList<WoWPoint>? fallbackObjectivePathPoints = null)
        {
            detourAvailable = false;
            RestoreSuspendedExitDoorBlackspots(mapId);
            var doors = precollectedDoors ?? CollectClosedNonOpenableDoors(from);
            ClosedDoorObstacleCandidate? blocker = FindBlockingClosedDoor(
                from,
                step,
                objective,
                pathPoints,
                doors,
                objectivePathPoints: objectivePathPoints,
                fallbackObjectivePathPoints: fallbackObjectivePathPoints);
            if (!blocker.HasValue)
                return null;

            RecordObservedClosedDoor(_observedClosedDoors, mapId, blocker.Value, nowUtcMs, durationMs, WoWPoint.Zero, WoWPoint.Zero, blacklistObjective: false);
            bool blackspotAdded = EnsureObservedDoorBlackspot(mapId, from, blocker.Value);
            if (blackspotAdded && Navigator.NavigationProvider != null)
            {
                DynamicBlackspotManager.Pulse();
                Navigator.Clear();
            }

            IReadOnlyList<WoWPoint>? detourPath = null;
            if (objective != WoWPoint.Zero && Navigator.NavigationProvider != null)
            {
                var validationDoors = GetObservedClosedDoorCandidates(mapId, nowUtcMs).ToList();
                foreach (var candidateDoor in doors)
                {
                    if (!validationDoors.Contains(candidateDoor))
                        validationDoors.Add(candidateDoor);
                }

                for (int attempt = 0; attempt <= 2; attempt++)
                {
                    bool canNavigate = Navigator.CanNavigateFully(from, objective);
                    detourPath = Navigator.GeneratePath(from, objective);
                    if (canNavigate && IsValidClosedDoorDetour(from, objective, detourPath, validationDoors))
                    {
                        detourAvailable = true;
                        break;
                    }

                    if (detourPath == null || detourPath.Count == 0 || attempt == 2)
                        break;

                    WoWPoint endpoint = detourPath[detourPath.Count - 1];
                    bool addedAnyBlackspot = false;
                    foreach (var candidateDoor in validationDoors)
                    {
                        bool crosses = endpoint != WoWPoint.Zero && endpoint.Distance(objective) <= HotspotArrivalDistance
                            ? DoesDetourCrossDoor(from, detourPath, endpoint, objective, candidateDoor.Location)
                            : DoesPathCrossPoint(from, detourPath, objective, candidateDoor.Location);
                        if (!crosses)
                            continue;

                        RecordObservedClosedDoor(_observedClosedDoors, mapId, candidateDoor, nowUtcMs, durationMs, WoWPoint.Zero, WoWPoint.Zero, blacklistObjective: false);
                        if (EnsureObservedDoorBlackspot(mapId, from, candidateDoor))
                            addedAnyBlackspot = true;
                    }

                    if (!addedAnyBlackspot)
                        break;

                    DynamicBlackspotManager.Pulse();
                    Navigator.Clear();
                }
            }

            WoWPoint stepToBlacklist = ShouldBlacklistStepForClosedDoor(from, step, detourAvailable, detourPath)
                ? step
                : WoWPoint.Zero;
            if (detourAvailable)
                ClearDoorBlacklistEntriesOnDetour(_observedClosedDoors, mapId, from, step, detourPath, objective);
            RecordObservedClosedDoor(
                _observedClosedDoors,
                mapId,
                blocker.Value,
                nowUtcMs,
                durationMs,
                objective,
                stepToBlacklist,
                blacklistObjective: !detourAvailable);

            ClearLeaderTargetCache();
            return blocker;
        }

        internal static void ClearDoorBlacklistEntriesOnDetour(
            IDictionary<(uint Entry, int X, int Y, int Z, uint MapId), ObservedClosedDoor> store,
            uint mapId,
            WoWPoint from,
            WoWPoint step,
            IReadOnlyList<WoWPoint>? detourPath,
            WoWPoint objective = default)
        {
            if (store.Count == 0)
                return;

            var usableKeys = new List<(int X, int Y, int Z, uint MapId)>();
            if (objective != WoWPoint.Zero)
                usableKeys.Add(QuantizeNavPoint(mapId, objective));

            if (step != WoWPoint.Zero && !ShouldBlacklistStepForClosedDoor(from, step, detourAvailable: true, detourPath))
                usableKeys.Add(QuantizeNavPoint(mapId, step));

            if (detourPath != null)
            {
                for (int i = 0; i < detourPath.Count; i++)
                {
                    WoWPoint wp = detourPath[i];
                    if (wp != WoWPoint.Zero)
                        usableKeys.Add(QuantizeNavPoint(mapId, wp));
                }
            }

            if (usableKeys.Count == 0)
                return;

            foreach (var kv in store)
            {
                if (kv.Key.MapId != mapId || kv.Value.BlockedPoints.Count == 0)
                    continue;

                foreach (var usableKey in usableKeys)
                    kv.Value.BlockedPoints.Remove(usableKey);
            }
        }

        internal void RecordClosedDoorObjectiveBlacklist(
            uint mapId,
            ClosedDoorObstacleCandidate door,
            WoWPoint objective,
            WoWPoint step,
            long nowUtcMs,
            long durationMs = DoorBlockedStepBlacklistCooldownMs)
        {
            RecordObservedClosedDoor(_observedClosedDoors, mapId, door, nowUtcMs, durationMs, objective, step, blacklistObjective: true);
            ClearLeaderTargetCache();
        }

        private bool EnsureObservedDoorBlackspot(uint mapId, WoWPoint playerLocation, ClosedDoorObstacleCandidate door)
        {
            if (door.Location == WoWPoint.Zero)
                return false;

            var q = QuantizeNavPoint(mapId, door.Location);
            var key = (door.Entry, q.X, q.Y, q.Z, mapId);
            if (_observedDoorBlackspots.ContainsKey(key))
                return false;

            WoWPoint blackspotPoint = ComputeDoorBlackspotPoint(playerLocation, door.Location);
            string blackspotName = string.IsNullOrWhiteSpace(door.Name) ? $"ClosedDoor:{door.Entry}" : door.Name;
            var blackspot = new DynamicBlackspot(
                () => _observedClosedDoors.TryGetValue(key, out var tracked) &&
                      DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < tracked.UntilUtcMs,
                () => blackspotPoint,
                (int)mapId,
                DoorBlackspotRadius,
                DoorBlackspotHeight,
                blackspotName,
                isBlocking: true);
            _observedDoorBlackspots[key] = blackspot;
            DynamicBlackspotManager.AddBlackspot(blackspot);
            return true;
        }

        internal static void RecordObservedClosedDoor(
            IDictionary<(uint Entry, int X, int Y, int Z, uint MapId), ObservedClosedDoor> store,
            uint mapId,
            ClosedDoorObstacleCandidate door,
            long nowUtcMs,
            long durationMs = DoorBlockedStepBlacklistCooldownMs,
            WoWPoint objective = default,
            WoWPoint step = default,
            bool blacklistObjective = true)
        {
            if (door.Location == WoWPoint.Zero || durationMs <= 0L)
                return;

            var q = QuantizeNavPoint(mapId, door.Location);
            var key = (door.Entry, q.X, q.Y, q.Z, mapId);
            var blockedPoints = store.TryGetValue(key, out var previous) ? previous.BlockedPoints : new();
            PruneExpiredNavBlacklist(blockedPoints, nowUtcMs);
            if (blacklistObjective)
                BlacklistNavPoint(blockedPoints, mapId, objective, nowUtcMs, durationMs);
            if (step != WoWPoint.Zero &&
                (!blacklistObjective
                    ? (objective == WoWPoint.Zero || QuantizeNavPoint(mapId, step) != QuantizeNavPoint(mapId, objective))
                    : (objective == WoWPoint.Zero || step.Distance(objective) > HotspotArrivalDistance)))
            {
                BlacklistNavPoint(blockedPoints, mapId, step, nowUtcMs, durationMs);
            }
            store[key] = new ObservedClosedDoor(door.Entry, door.Name, door.Location, mapId, nowUtcMs + durationMs)
            {
                BlockedPoints = blockedPoints,
            };
        }

        private void PruneAndRefreshObservedClosedDoors(uint mapId, WoWPoint playerLocation, long nowUtcMs)
        {
            if (_observedClosedDoors.Count == 0)
                return;

            List<(uint Entry, int X, int Y, int Z, uint MapId)>? toRemove = null;
            List<WoWGameObject>? nearbyDoors = null;

            foreach (var kv in _observedClosedDoors)
            {
                var tracked = kv.Value;
                if (nowUtcMs >= tracked.UntilUtcMs || tracked.MapId != mapId)
                {
                    (toRemove ??= new()).Add(kv.Key);
                    continue;
                }

                if (playerLocation.Distance(tracked.Location) <= DoorClearedConfirmRadius)
                {
                    nearbyDoors ??= ObjectManager.GetObjectsOfType<WoWGameObject>()
                        .Where(go => go != null && go.IsValid && go.SubType == WoWGameObjectType.Door)
                        .ToList();

                    var match = nearbyDoors.FirstOrDefault(go =>
                        go.Entry == tracked.Entry && QuantizeNavPoint(mapId, go.Location) == (kv.Key.X, kv.Key.Y, kv.Key.Z, mapId));
                    if (match != null && ShouldRemoveObservedClosedDoor(match.State, CanPlayerOpenDoorObject(match, playerLocation, StyxWoW.Me, allowApproach: true, out _)))
                        (toRemove ??= new()).Add(kv.Key);
                }
            }

            if (toRemove == null)
                return;

            List<DynamicBlackspot>? removedBlackspots = null;
            foreach (var key in toRemove)
            {
                _observedClosedDoors.Remove(key);
                _suspendedExitDoorBlackspots.Remove(key);
                if (_observedDoorBlackspots.Remove(key, out var spot))
                    (removedBlackspots ??= new()).Add(spot);
            }

            if (removedBlackspots != null)
            {
                DynamicBlackspotManager.RemoveBlackspots(removedBlackspots);
                if (Navigator.NavigationProvider != null)
                {
                    DynamicBlackspotManager.Pulse();
                    Navigator.Clear();
                }
            }
            ClearLeaderTargetCache();
        }

        private IReadOnlyList<ClosedDoorObstacleCandidate> GetObservedClosedDoorCandidates(uint mapId, long nowUtcMs)
        {
            if (_observedClosedDoors.Count == 0)
                return Array.Empty<ClosedDoorObstacleCandidate>();

            var result = new List<ClosedDoorObstacleCandidate>();
            foreach (var tracked in _observedClosedDoors.Values)
            {
                if (tracked.MapId == mapId && nowUtcMs < tracked.UntilUtcMs)
                    result.Add(new ClosedDoorObstacleCandidate(tracked.Entry, tracked.Name, tracked.Location));
            }
            return result;
        }

        private void ClearLeaderTargetCache()
        {
            _cachedLeaderTargetUtcMs = 0;
            _cachedLeaderTargetResult = WoWPoint.Zero;
            _lastUnreachableBossMapId = 0U;
            _lastUnreachableBossLocation = WoWPoint.Zero;
        }

        internal WoWPoint GetUnreachableCurrentBossProfileLocation(uint mapId) =>
            _lastUnreachableBossMapId == mapId ? _lastUnreachableBossLocation : WoWPoint.Zero;

        public bool IsDungeonNavigationPointBlacklisted(uint mapId, WoWPoint point, long nowUtcMs) =>
            IsNavPointBlacklisted(_blacklistedNavPoints, mapId, point, nowUtcMs) ||
            _observedClosedDoors.Values.Any(door =>
                door.MapId == mapId && nowUtcMs < door.UntilUtcMs &&
                IsNavPointBlacklisted(door.BlockedPoints, mapId, point, nowUtcMs));

        internal static WoWPoint ResolvePolylineAdvanceStep(
            WoWPoint from,
            IReadOnlyList<WoWPoint>? pathPoints,
            WoWPoint fallbackDestination,
            IReadOnlyList<WoWPoint>? hostileLocations,
            float maxStep = DungeonAdvanceStepDistance,
            float clearance = DungeonAdvanceTrashClearance)
        {
            if (from == WoWPoint.Zero)
                return WoWPoint.Zero;

            if (pathPoints != null && pathPoints.Count > 0)
            {
                WoWPoint cursor = from;
                float remaining = maxStep > 0f ? maxStep : float.MaxValue;
                WoWPoint selected = WoWPoint.Zero;

                for (int i = 0; i < pathPoints.Count; i++)
                {
                    WoWPoint wp = pathPoints[i];
                    if (wp == WoWPoint.Zero)
                        continue;

                    float segLen = cursor.Distance(wp);
                    if (segLen <= 0.25f)
                        continue;

                    WoWPoint segmentEnd = wp;
                    if (remaining < segLen)
                    {
                        float ratio = remaining / segLen;
                        segmentEnd = new WoWPoint(
                            cursor.X + (wp.X - cursor.X) * ratio,
                            cursor.Y + (wp.Y - cursor.Y) * ratio,
                            cursor.Z + (wp.Z - cursor.Z) * ratio);
                    }

                    if (HasTrashOnSegment(cursor, segmentEnd, hostileLocations, clearance))
                        return WoWPoint.Zero;

                    selected = segmentEnd;
                    remaining -= cursor.Distance(segmentEnd);
                    cursor = segmentEnd;

                    if (remaining <= 0.1f)
                        break;
                }

                if (selected != WoWPoint.Zero && from.Distance(selected) > 0.01f)
                    return selected;
            }

            return ResolveDungeonAdvanceStep(from, fallbackDestination, hostileLocations, maxStep, clearance);
        }

        /// <summary>
        /// Resolves the next leader step along the dungeon corridor. The step is always clamped to
        /// <paramref name="maxStep"/> so the tank never charges a distant boss through several packs,
        /// and it is refused (Zero) while live hostile trash still sits inside
        /// <paramref name="clearance"/> of the corridor, so the pull logic clears that pack first.
        /// </summary>
        internal static WoWPoint ResolveDungeonAdvanceStep(
            WoWPoint from,
            WoWPoint destination,
            IReadOnlyList<WoWPoint>? hostileLocations,
            float maxStep = DungeonAdvanceStepDistance,
            float clearance = DungeonAdvanceTrashClearance)
        {
            if (from == WoWPoint.Zero || destination == WoWPoint.Zero)
                return WoWPoint.Zero;

            float distance = from.Distance(destination);
            if (distance <= 0.01f)
                return WoWPoint.Zero;

            WoWPoint step = destination;
            if (maxStep > 0f && distance > maxStep)
            {
                float ratio = maxStep / distance;
                step = new WoWPoint(
                    from.X + (destination.X - from.X) * ratio,
                    from.Y + (destination.Y - from.Y) * ratio,
                    from.Z + (destination.Z - from.Z) * ratio);
            }

            if (HasTrashOnSegment(from, step, hostileLocations, clearance))
                return WoWPoint.Zero;

            return step;
        }

        private bool IsReachableDungeonCandidate(uint mapId, WoWPoint from, WoWPoint candidate, long nowUtcMs)
        {
            if (candidate == WoWPoint.Zero)
                return false;
            if (IsDungeonNavigationPointBlacklisted(mapId, candidate, nowUtcMs))
                return false;
            return Navigator.NavigationProvider != null && Navigator.CanNavigateFully(from, candidate);
        }

        internal static bool ShouldTimeOutDungeonObjectHandler(
            long runningSinceMs,
            long nowUtcMs,
            bool isCastingOrChanneling)
        {
            return !isCastingOrChanneling &&
                   runningSinceMs > 0L &&
                   nowUtcMs - runningSinceMs >= ObjectRunningTimeoutMs;
        }

        internal static bool ShouldReuseLeaderTargetCache(
            long cachedUtcMs,
            uint cachedMapId,
            WoWPoint cachedOrigin,
            uint cachedBossEntry,
            PoiType cachedPoiType,
            WoWPoint cachedPoiLoc,
            int cachedBlacklistCount,
            WoWPoint cachedResult,
            long nowUtcMs,
            uint currentMapId,
            WoWPoint currentLocation,
            uint currentBossEntry,
            PoiType currentPoiType,
            WoWPoint currentPoiLoc,
            int currentBlacklistCount)
        {
            return cachedUtcMs > 0 &&
                   nowUtcMs >= cachedUtcMs &&
                   nowUtcMs - cachedUtcMs < LeaderTargetCacheTtlMs &&
                   cachedMapId == currentMapId &&
                   cachedOrigin.Distance(currentLocation) <= LeaderTargetCacheMoveTolerance &&
                   cachedBossEntry == currentBossEntry &&
                   cachedPoiType == currentPoiType &&
                   cachedPoiLoc == currentPoiLoc &&
                   cachedBlacklistCount == currentBlacklistCount &&
                   (cachedResult == WoWPoint.Zero ||
                    currentLocation.Distance(cachedResult) > HotspotArrivalDistance);
        }

        public WoWPoint ComputeLeaderNextDungeonPoint()
        {
            var me = StyxWoW.Me;
            if (me == null || Navigator.NavigationProvider == null)
                return WoWPoint.Zero;

            long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            PruneExpiredNavBlacklist(_blacklistedNavPoints, nowUtcMs);

            var currentBoss = BossManager.CurrentBoss;
            uint currentBossEntry = currentBoss?.Entry ?? 0U;
            PoiType currentPoiType = BotPoi.Current.Type;
            WoWPoint currentPoiLoc = BotPoi.Current.Location;
            if (currentPoiType == PoiType.Hotspot &&
                currentPoiLoc != WoWPoint.Zero &&
                me.Location.Distance(currentPoiLoc) <= HotspotArrivalDistance)
            {
                BotPoi.Clear("Reached dungeon hotspot");
                currentPoiType = BotPoi.Current.Type;
                currentPoiLoc = BotPoi.Current.Location;
                ClearLeaderTargetCache();
            }
            int blacklistCount = CountLiveBlacklistEntries(nowUtcMs);

            if (ShouldReuseLeaderTargetCache(
                    _cachedLeaderTargetUtcMs,
                    _cachedLeaderTargetMapId,
                    _cachedLeaderTargetOrigin,
                    _cachedLeaderTargetBossEntry,
                    _cachedLeaderTargetPoiType,
                    _cachedLeaderTargetPoiLoc,
                    _cachedLeaderTargetBlacklistCount,
                    _cachedLeaderTargetResult,
                    nowUtcMs,
                    me.MapId,
                    me.Location,
                    currentBossEntry,
                    currentPoiType,
                    currentPoiLoc,
                    blacklistCount))
            {
                return _cachedLeaderTargetResult;
            }

            WoWPoint result = ComputeLeaderNextDungeonPointUncached(me, currentBoss?.Entry, nowUtcMs);
            if (result != WoWPoint.Zero)
            {
                _lastUnreachableBossMapId = 0U;
                _lastUnreachableBossLocation = WoWPoint.Zero;
            }
            if (_targetDiagnostic.TryAcquire(Environment.TickCount64))
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] leader objective: map={0} position={1} bossBefore={2}:{3} bossAfter={4}:{5} target={6} targetDistance={7:F1} poi={8}:{9} blacklistCount={10}",
                    me.MapId, me.Location, currentBossEntry, currentBoss?.Name ?? "-",
                    BossManager.CurrentBoss?.Entry ?? 0U, BossManager.CurrentBoss?.Name ?? "-", result,
                    result == WoWPoint.Zero ? -1f : me.Location.Distance(result), BotPoi.Current.Type, BotPoi.Current.Location, blacklistCount));
            if ((BossManager.CurrentBoss?.Entry ?? 0U) == currentBossEntry)
            {
                _cachedLeaderTargetUtcMs = nowUtcMs;
                _cachedLeaderTargetMapId = me.MapId;
                _cachedLeaderTargetOrigin = me.Location;
                _cachedLeaderTargetBossEntry = currentBossEntry;
                _cachedLeaderTargetPoiType = BotPoi.Current.Type;
                _cachedLeaderTargetPoiLoc = BotPoi.Current.Location;
                _cachedLeaderTargetBlacklistCount = CountLiveBlacklistEntries(nowUtcMs);
                _cachedLeaderTargetResult = result;
            }
            else
            {
                ClearLeaderTargetCache();
            }
            return result;
        }

        internal static WoWPoint ResolveProfileBossNavTarget(global::Bots.DungeonBuddy.Profiles.Handlers.Boss? boss)
        {
            int breadcrumbIndex = 0;
            return ResolveProfileBossNavTarget(boss, WoWPoint.Zero, ref breadcrumbIndex);
        }

        internal static WoWPoint ResolveProfileBossNavTarget(
            global::Bots.DungeonBuddy.Profiles.Handlers.Boss? boss,
            WoWPoint meLocation,
            ref int breadcrumbIndex)
        {
            if (boss == null)
                return WoWPoint.Zero;
            if (boss.Location != WoWPoint.Zero)
                return boss.Location;
            if (boss.Path == null || boss.Path.Count == 0)
                return WoWPoint.Zero;

            WoWPoint encounterEndpoint = WoWPoint.Zero;
            for (int i = 0; i < boss.Path.Count; i++)
            {
                if (boss.Path[i] != WoWPoint.Zero)
                    encounterEndpoint = boss.Path[i];
            }

            bool canTrackProgress = meLocation != WoWPoint.Zero;
            for (int i = breadcrumbIndex; i < boss.Path.Count; i++)
            {
                WoWPoint crumb = boss.Path[i];
                if (crumb == WoWPoint.Zero || (canTrackProgress && meLocation.Distance(crumb) <= HotspotArrivalDistance))
                {
                    breadcrumbIndex = i + 1;
                    continue;
                }
                breadcrumbIndex = i;
                return crumb;
            }

            return encounterEndpoint;
        }

        internal static bool ShouldMarkMissingProfileBossDead(
            bool liveBossPresent,
            bool breadcrumbRouteComplete,
            WoWPoint arrivalPoint,
            WoWPoint meLocation,
            float arrivalDistance,
            long arrivedSinceUtcMs,
            long nowUtcMs,
            bool isBlockedByCombatOrCast,
            bool hasActiveObjectHandler)
        {
            if (liveBossPresent || !breadcrumbRouteComplete || arrivalPoint == WoWPoint.Zero)
                return false;
            if (meLocation.Distance(arrivalPoint) > arrivalDistance)
                return false;
            if (isBlockedByCombatOrCast || hasActiveObjectHandler)
                return false;
            return arrivedSinceUtcMs > 0L && nowUtcMs - arrivedSinceUtcMs >= EmptyBossArrivalGraceMs;
        }

        internal static (List<uint> ToMarkDead, List<uint> ToRevive) ReconcileLeaderKilledBosses(
            IReadOnlyCollection<uint>? leaderKilledBosses,
            ISet<uint> localKilledBosses,
            ISet<uint> leaderImportedKilledBosses)
        {
            var leaderSet = new HashSet<uint>();
            var toMarkDead = new List<uint>();
            if (leaderKilledBosses != null)
            {
                foreach (uint entry in leaderKilledBosses)
                {
                    if (entry == 0)
                        continue;
                    leaderSet.Add(entry);
                    if (!localKilledBosses.Contains(entry))
                        toMarkDead.Add(entry);
                }
            }

            var toRevive = new List<uint>();
            foreach (uint imported in leaderImportedKilledBosses)
            {
                if (!leaderSet.Contains(imported))
                    toRevive.Add(imported);
            }

            return (toMarkDead, toRevive);
        }

        internal static bool IsEventBoss(uint entryId) => EventBossEntries.Contains(entryId);

        internal static bool ShouldAllowEmptyBossArrivalMarkDead(uint bossEntry) => !IsEventBoss(bossEntry);

        private bool UpdateEmptyBossArrivalAndCheckExpired(
            uint bossEntry,
            long nowUtcMs,
            bool isBlockedByCombatOrCast,
            bool hasActiveObjectHandler)
        {
            long requiredGraceMs = BossManager.IsMultiPhaseBoss(bossEntry)
                ? BossManager.MultiPhaseDeadBossGraceMs
                : EmptyBossArrivalGraceMs;
            bool tickGapExceeded = _lastEmptyBossArrivalTickUtcMs == 0L ||
                nowUtcMs - _lastEmptyBossArrivalTickUtcMs > 2000L;
            _lastEmptyBossArrivalTickUtcMs = nowUtcMs;
            if (_emptyBossArrivalEntry != bossEntry || _emptyBossArrivalSinceUtcMs == 0L ||
                tickGapExceeded || isBlockedByCombatOrCast || hasActiveObjectHandler)
            {
                _emptyBossArrivalEntry = bossEntry;
                _emptyBossArrivalSinceUtcMs = nowUtcMs;
                return false;
            }

            if (nowUtcMs - _emptyBossArrivalSinceUtcMs < requiredGraceMs)
                return false;

            _emptyBossArrivalEntry = 0;
            _emptyBossArrivalSinceUtcMs = 0L;
            _lastEmptyBossArrivalTickUtcMs = 0L;
            return true;
        }

        public void ClearEmptyBossArrival(uint bossEntry = 0U)
        {
            if (bossEntry == 0U || _emptyBossArrivalEntry == bossEntry)
            {
                _emptyBossArrivalEntry = 0;
                _emptyBossArrivalSinceUtcMs = 0L;
                _lastEmptyBossArrivalTickUtcMs = 0L;
            }
        }

        private int CountLiveBlacklistEntries(long nowUtcMs)
        {
            int count = _blacklistedNavPoints.Count;
            foreach (var door in _observedClosedDoors.Values)
            {
                if (nowUtcMs >= door.UntilUtcMs)
                    continue;

                count++;
                foreach (long untilUtcMs in door.BlockedPoints.Values)
                {
                    if (nowUtcMs < untilUtcMs)
                        count++;
                }
            }

            return count;
        }

        private WoWPoint ComputeLeaderNextDungeonPointUncached(LocalPlayer me, uint? currentBossEntry, long nowUtcMs)
        {
            _lastUnreachableBossMapId = 0U;
            _lastUnreachableBossLocation = WoWPoint.Zero;
            RestoreSuspendedExitDoorBlackspots(me.MapId);
            PruneAndRefreshObservedClosedDoors(me.MapId, me.Location, nowUtcMs);
            IReadOnlyList<ClosedDoorObstacleCandidate> activeClosedDoors = GetObservedClosedDoorCandidates(me.MapId, nowUtcMs);
            if (BotPoi.Current.Type == PoiType.Hotspot && BotPoi.Current.Location != WoWPoint.Zero)
            {
                WoWPoint hs = BotPoi.Current.Location;
                if (me.Location.Distance(hs) <= HotspotArrivalDistance)
                    BotPoi.Clear("Reached dungeon hotspot");
                else if (IsDungeonNavigationPointBlacklisted(me.MapId, hs, nowUtcMs))
                    BotPoi.Clear("Dungeon hotspot blacklisted");
                else if (activeClosedDoors.Count == 0 ||
                         !IsPrimaryTargetBlockedByObservedDoors(me.Location, hs, activeClosedDoors))
                    return hs;
            }

            var profile = DbProfileManager.CurrentProfile;
            if (profile != null && profile.BossEncounters.Count > 0)
            {
                var profileBoss = !currentBossEntry.HasValue
                    ? null
                    : profile.BossEncounters.FirstOrDefault(b => b.Entry == currentBossEntry.Value);
                bool profileBossMissingNav = profileBoss == null ||
                    (profileBoss.Path.Count == 0 && profileBoss.Location == WoWPoint.Zero);
                int? currentKillOrder = profileBossMissingNav ? null : profileBoss!.KillOrder;
                bool isBlockedByCombatOrCast = me.Combat || me.IsCasting || me.IsChanneling;
                bool hasActiveObjectHandler = _activeObjectHandler != null;

                bool currentBossBlocked = false;
                if (profileBoss != null)
                {
                    if (_breadcrumbBossEntry != profileBoss.Entry)
                    {
                        _breadcrumbBossEntry = profileBoss.Entry;
                        _breadcrumbIndex = 0;
                        _selectedBreadcrumbIndex = -1;
                        ClearEmptyBossArrival();
                        if (profileBoss.Path.Count > 1)
                        {
                            int closestIdx = 0;
                            float closestDist = float.MaxValue;
                            for (int i = 0; i < profileBoss.Path.Count; i++)
                            {
                                float d = me.Location.Distance(profileBoss.Path[i]);
                                if (d < closestDist)
                                {
                                    closestDist = d;
                                    closestIdx = i;
                                }
                            }
                            if (closestDist <= 30f && (closestIdx == 0 || Navigator.CanNavigateFully(me.Location, profileBoss.Path[closestIdx])))
                                _breadcrumbIndex = closestIdx;
                        }
                    }

                    WoWUnit? liveCurrentBoss = ObjectManager.GetObjectsOfType<WoWUnit>()
                        .FirstOrDefault(u => u != null && u.IsValid && u.IsAlive && u.Entry == profileBoss.Entry);
                    WoWPoint? rawLiveBossLocation = liveCurrentBoss?.Location;
                    WoWPoint? eligibleLiveBossLocation = liveCurrentBoss != null &&
                        !SquadTankBridge.IsUnitTemporarilyUnattackable(liveCurrentBoss) &&
                        !IsDungeonNavigationPointBlacklisted(me.MapId, liveCurrentBoss.Location, nowUtcMs)
                        ? liveCurrentBoss.Location
                        : null;
                    float? livePathDist = eligibleLiveBossLocation.HasValue
                        ? Navigator.PathDistance(me.Location, eligibleLiveBossLocation.Value, 100f)
                        : null;

                    WoWPoint primaryTarget = SelectPrimaryBossNavigationTarget(
                        me.Location,
                        profileBoss.Path,
                        profileBoss.Location,
                        eligibleLiveBossLocation,
                        livePathDist,
                        rawLiveBossLocation,
                        activeClosedDoors,
                        ref _breadcrumbIndex,
                        ref _selectedBreadcrumbIndex,
                        pt => IsDungeonNavigationPointBlacklisted(me.MapId, pt, nowUtcMs),
                        pt => IsReachableDungeonCandidate(me.MapId, me.Location, pt, nowUtcMs),
                        out currentBossBlocked,
                        out bool breadcrumbRouteComplete);
                    if (_navigationDiagnostic.TryAcquire(Environment.TickCount64))
                    {
                        bool profileCanNav = profileBoss.Location != WoWPoint.Zero &&
                            Navigator.CanNavigateFully(me.Location, profileBoss.Location);
                        bool profilePartial = false;
                        WoWPoint profilePathEnd = WoWPoint.Zero;
                        int profilePathPts = 0;
                        if (!profileCanNav && profileBoss.Location != WoWPoint.Zero)
                        {
                            WoWPoint[] partialPath = Navigator.ComputeRawPath(me.Location, profileBoss.Location, out profilePartial);
                            profilePathPts = partialPath.Length;
                            if (partialPath.Length > 0)
                                profilePathEnd = partialPath[partialPath.Length - 1];
                        }
                        DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] boss navigation: map={0} position={1} boss={2}:{3} markedDead={4} liveGuid={5} liveLocation={6} profileLocation={7} profileDistance={8:F1} breadcrumb={9}/{10} routeComplete={11} target={12} blocked={13} closedDoors={14} combatOrCast={15} objectHandler={16} emptyArrivalMs={17} poi={18}:{19} livePathDist={20} profileCanNav={21} profilePartial={22} profilePathEnd={23} profilePathPts={24}",
                            me.MapId, me.Location, profileBoss.Entry, profileBoss.Name,
                            BossManager.Bosses.FirstOrDefault(b => b.Entry == profileBoss.Entry)?.IsDead,
                            liveCurrentBoss?.Guid ?? 0UL, rawLiveBossLocation?.ToString() ?? "-", profileBoss.Location,
                            me.Location.Distance(profileBoss.Location), _breadcrumbIndex, profileBoss.Path.Count,
                            breadcrumbRouteComplete, primaryTarget, currentBossBlocked, activeClosedDoors.Count,
                            isBlockedByCombatOrCast, _activeObjectHandler != null ? _activeObjectHandlerName : "-",
                            _emptyBossArrivalEntry == profileBoss.Entry && _emptyBossArrivalSinceUtcMs > 0L ? Math.Max(0L, nowUtcMs - _emptyBossArrivalSinceUtcMs) : 0L,
                            BotPoi.Current.Type, BotPoi.Current.Location,
                            livePathDist.HasValue ? livePathDist.Value.ToString("F1") : "null",
                            profileCanNav, profilePartial, profilePathEnd, profilePathPts));
                    }
                    if (primaryTarget != WoWPoint.Zero)
                    {
                        ClearEmptyBossArrival(profileBoss.Entry);
                        return primaryTarget;
                    }
                    if (liveCurrentBoss == null &&
                        !currentBossBlocked &&
                        profileBoss.Location != WoWPoint.Zero &&
                        me.Location.Distance(profileBoss.Location) > HotspotArrivalDistance &&
                        !isBlockedByCombatOrCast &&
                        !hasActiveObjectHandler)
                    {
                        _lastUnreachableBossMapId = me.MapId;
                        _lastUnreachableBossLocation = profileBoss.Location;
                    }

                    WoWPoint arrivalPoint = profileBoss.Location != WoWPoint.Zero
                        ? profileBoss.Location
                        : (profileBoss.Path.Count > 0 ? profileBoss.Path[profileBoss.Path.Count - 1] : WoWPoint.Zero);
                    if (liveCurrentBoss == null &&
                        breadcrumbRouteComplete &&
                        arrivalPoint != WoWPoint.Zero &&
                        me.Location.Distance(arrivalPoint) <= HotspotArrivalDistance)
                    {
                        if (!ShouldAllowEmptyBossArrivalMarkDead(profileBoss.Entry))
                        {
                            ClearEmptyBossArrival(profileBoss.Entry);
                            if (!isBlockedByCombatOrCast && !hasActiveObjectHandler)
                                return WoWPoint.Zero;
                        }
                        else if (UpdateEmptyBossArrivalAndCheckExpired(profileBoss.Entry, nowUtcMs, isBlockedByCombatOrCast, hasActiveObjectHandler))
                        {
                            DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] marking missing profile boss dead after arrival grace: entry={0} name={1} map={2} position={3} arrival={4} graceMs={5}",
                                profileBoss.Entry, profileBoss.Name, me.MapId, me.Location, arrivalPoint, EmptyBossArrivalGraceMs));
                            BossManager.MarkBossDead(profileBoss.Entry);
                            _currentRunKilledBosses.Add(profileBoss.Entry);
                            ClearLeaderTargetCache();
                        }
                        else if (!isBlockedByCombatOrCast && !hasActiveObjectHandler)
                        {
                            return WoWPoint.Zero;
                        }
                    }
                    else
                    {
                        ClearEmptyBossArrival(profileBoss.Entry);
                    }
                }

                bool? isHorde = BossManager.TryGetLocalIsHorde();
                bool killOptionalBosses = BossManager.KillOptionalBossesEnabled;

                var fallbackBoss = ObjectManager.GetObjectsOfType<WoWUnit>()
                    .Where(u => u != null && u.IsValid && u.IsAlive &&
                                profile.BossEncounters.Any(b => b.Entry == u.Entry &&
                                    !_manuallySkippedBosses.Contains(b.Entry) &&
                                    IsAlternativeBossEligible(b, currentKillOrder, currentBossBlocked, killOptionalBosses, isHorde) &&
                                    BossManager.Bosses.All(bm => bm.Entry != b.Entry || BossManager.IsBossAvailableToFaction(bm, isHorde))))
                    .Where(u => !IsDungeonNavigationPointBlacklisted(me.MapId, u.Location, nowUtcMs))
                    .Where(u => Navigator.PathDistance(me.Location, u.Location, BossFallbackApproachDistance) is float pd &&
                                pd < BossFallbackApproachDistance)
                    .Where(u => activeClosedDoors.Count == 0 ||
                                !DoesPathCrossAnyClosedDoor(me.Location, Navigator.GeneratePath(me.Location, u.Location), u.Location, activeClosedDoors))
                    .OrderBy(u => profile.BossEncounters.FirstOrDefault(b => b.Entry == u.Entry)?.KillOrder ?? int.MaxValue)
                    .ThenBy(u => u.DistanceSqr)
                    .FirstOrDefault();

                if (fallbackBoss != null)
                    return fallbackBoss.Location;

                var orderedAltBosses = profile.BossEncounters
                    .OrderBy(b => currentKillOrder.HasValue && b.KillOrder > currentKillOrder.Value ? 1 : 0)
                    .ThenBy(b => b.KillOrder);
                foreach (var altBoss in orderedAltBosses)
                {
                    if (profileBoss != null && altBoss.Entry == profileBoss.Entry)
                        continue;
                    if (!IsAlternativeBossEligible(altBoss, currentKillOrder, currentBossBlocked, killOptionalBosses, isHorde))
                        continue;
                    var altBmBoss = BossManager.Bosses.FirstOrDefault(b => b.Entry == altBoss.Entry);
                    if (altBmBoss != null && !BossManager.IsBossAvailableToFaction(altBmBoss, isHorde))
                        continue;
                    if (_visitedEmptyAltBosses.Contains(altBoss.Entry))
                        continue;
                    if (BossManager.Bosses.Any(b => b.Entry == altBoss.Entry && b.IsDead))
                        continue;

                    int altBreadcrumbIndex = _altBossBreadcrumbIndex.TryGetValue(altBoss.Entry, out int storedAltBreadcrumbIndex)
                        ? storedAltBreadcrumbIndex
                        : 0;
                    WoWPoint altTarget = ResolveProfileBossNavTarget(altBoss, me.Location, ref altBreadcrumbIndex);
                    _altBossBreadcrumbIndex[altBoss.Entry] = altBreadcrumbIndex;
                    if (altTarget == WoWPoint.Zero)
                        continue;

                    if (me.Location.Distance(altTarget) <= HotspotArrivalDistance)
                    {
                        bool liveAlt = ObjectManager.GetObjectsOfType<WoWUnit>()
                            .Any(u => u != null && u.IsValid && u.IsAlive && u.Entry == altBoss.Entry);
                        if (!liveAlt && !IsEventBoss(altBoss.Entry))
                        {
                            if (UpdateEmptyBossArrivalAndCheckExpired(
                                    altBoss.Entry,
                                    nowUtcMs,
                                    isBlockedByCombatOrCast,
                                    hasActiveObjectHandler))
                            {
                                _visitedEmptyAltBosses.Add(altBoss.Entry);
                                ClearLeaderTargetCache();
                            }
                            else if (!isBlockedByCombatOrCast && !hasActiveObjectHandler)
                            {
                                return WoWPoint.Zero;
                            }
                        }
                        continue;
                    }

                    if (!IsDungeonNavigationPointBlacklisted(me.MapId, altTarget, nowUtcMs) &&
                        Navigator.CanNavigateFully(me.Location, altTarget))
                    {
                        if (activeClosedDoors.Count > 0 &&
                            DoesPathCrossAnyClosedDoor(
                                me.Location,
                                Navigator.GeneratePath(me.Location, altTarget),
                                altTarget,
                                activeClosedDoors))
                        {
                            continue;
                        }
                        ClearEmptyBossArrival(altBoss.Entry);
                        return altTarget;
                    }
                }

                WoWPoint fallbackHotspot = SelectFallbackHotspot(
                    me.Location,
                    profile.HotSpots,
                    ref _hotspotIndex,
                    _visitedFallbackHotspots,
                    pt => IsDungeonNavigationPointBlacklisted(me.MapId, pt, nowUtcMs),
                    activeClosedDoors);
                if (fallbackHotspot != WoWPoint.Zero)
                    return fallbackHotspot;
            }

            return WoWPoint.Zero;
        }

        internal static int GetBossReadinessManaPercent(SquadSettings settings) =>
            Math.Min(100, Math.Max(45, settings.TriggerRestManaPct + 15));

        public static bool IsBossPrePullBarrierBlocking(
            SquadSettings settings,
            SquadLeaderState? leader,
            float distanceToBoss)
        {
            if (leader == null || distanceToBoss > 40f || leader.InCombat)
                return false;

            if (leader.Members == null || leader.Members.Count == 0)
                return false;

            var leaderPos = new WoWPoint(leader.X, leader.Y, leader.Z);
            foreach (var m in leader.Members)
            {
                if (!m.IsConnected)
                    continue;
                if (m.IsDead || m.IsGhost || m.NeedsRest || m.MapId != leader.MapId)
                    return true;
                if (leaderPos.Distance(new WoWPoint(m.X, m.Y, m.Z)) > Math.Min(25f, settings.MaxPullGatherDistance))
                    return true;
                if ((m.Role == SquadRole.Healer || m.Role == SquadRole.HybridOffHeal) &&
                    m.PowerType == WoWPowerType.Mana &&
                    m.PowerPercent < GetBossReadinessManaPercent(settings))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsKnownBoss(bool unitIsBoss, uint entry, bool knownInDungeonProfileOrManager) =>
            unitIsBoss || knownInDungeonProfileOrManager || (entry != 0 && KnownBossEntries.Contains(entry));

        public static bool IsKnownBossUnit(WoWUnit? unit)
        {
            if (unit == null || !unit.IsValid)
                return false;

            uint entry = unit.Entry;
            if (IsKnownBoss(unit.IsBoss, entry, knownInDungeonProfileOrManager: false))
                return true;

            bool registered = entry != 0 &&
                (BossManager.Bosses.Any(b => b.Entry == entry) ||
                 DbProfileManager.CurrentProfile?.BossEncounters?.Any(b => b.Entry == entry) == true);
            return registered;
        }

        internal static bool ShouldCaptureOutsideEntrance(WoWPoint playerLocation, WoWPoint referenceEntrance) =>
            playerLocation.IsValid && playerLocation != WoWPoint.Zero &&
            referenceEntrance.IsValid && referenceEntrance != WoWPoint.Zero &&
            playerLocation.Distance(referenceEntrance) <= 80f;

        public WoWPoint GetRecentOutsideEntrance(uint dungeonId, uint? expectedMapId = null) =>
            dungeonId != 0 &&
            _lastOutsideEntranceDungeonId == dungeonId &&
            (!expectedMapId.HasValue || _lastOutsideEntranceMapId == expectedMapId.Value) &&
            _lastOutsideEntrancePoint.IsValid &&
            _lastOutsideEntrancePoint != WoWPoint.Zero
                ? _lastOutsideEntrancePoint
                : WoWPoint.Zero;

        public WoWPoint GetGhostDungeonEntranceTarget()
        {
            var current = DungeonManager.CurrentDungeon;
            if (current != null)
            {
                var portal = ObjectManager.GetObjectsOfType<WoWGameObject>()
                    .FirstOrDefault(o => o != null && o.IsValid && (o.Entry == 192507U || o.Entry == 207896U));
                if (portal != null)
                    return portal.Location;
                if (current.Entrance != WoWPoint.Zero)
                    return current.Entrance;
                var meOutside = StyxWoW.Me;
                uint? expectedMapId = meOutside != null && !IsInDungeonMap(meOutside) ? meOutside.MapId : null;
                var recent = GetRecentOutsideEntrance(current.DungeonId, expectedMapId);
                if (recent != WoWPoint.Zero)
                    return recent;
            }

            var leader = SquadContext.GetLeaderStateSnapshot();
            if (leader != null && (leader.DungeonPortalX != 0f || leader.DungeonPortalY != 0f))
                return new WoWPoint(leader.DungeonPortalX, leader.DungeonPortalY, leader.DungeonPortalZ);

            return WoWPoint.Zero;
        }
    }
}
