using System;
using System.Collections.Generic;
using System.Linq;
using Bots.Grind;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Helpers;
using Styx.Logic;
using Styx.Logic.Combat;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;

namespace CopilotBuddy.Bots.PartyGrind.Logic
{
    /// <summary>
    /// Integrates Targeting filters, Tank peel/taunt priority, pull readiness gating,
    /// defensive aura enforcement, and wild-pull prevention for non-tank squadmates.
    /// </summary>
    public static class SquadTankBridge
    {
        private static bool _filtersAttached;
        private static readonly SquadApproach PeelApproach = new();

        internal const float TankChaseClearance = 25f;
        internal const float TankCombatMeleeClearance = 18f;
        internal const float TankCombatMeleeEngagedRangedClearance = 13f;
        internal const float DungeonAdvanceBypassClearance = 20f;
        internal const float DungeonFollowPathClearance = 14f;
        internal const float DungeonFollowPointClearance = 15f;
        internal const float DungeonFollowMinLevelScaledClearance = 11f;
        internal const float PrePullCcApproachClearance = 20f;
        internal const float PrePullCcPackMemberMinClearance = 13f;
        internal const float TankChaseHeight = 8f;

        internal static float GetTankMoveClearance(string source) =>
            string.Equals(source, "combat-melee", StringComparison.Ordinal) ||
            string.Equals(source, "avoidance", StringComparison.Ordinal)
                ? TankCombatMeleeClearance
                : string.Equals(source, "advance", StringComparison.Ordinal)
                    ? DungeonAdvanceBypassClearance
                    : (string.Equals(source, "prepull-cc", StringComparison.Ordinal) ||
                       string.Equals(source, "combat-cc", StringComparison.Ordinal))
                        ? PrePullCcApproachClearance
                        : TankChaseClearance;

        internal static float ResolveLevelAdjustedClearance(
            float baseClearance,
            int playerLevel,
            int hostileLevel,
            float minClearance = DungeonFollowMinLevelScaledClearance)
        {
            if (playerLevel <= 0 || hostileLevel <= 0)
                return baseClearance;
            int levelAdvantage = playerLevel - hostileLevel;
            if (levelAdvantage < 3)
                return baseClearance;
            float reduction = MathF.Min(4f, levelAdvantage - 1f);
            return MathF.Max(minClearance, baseClearance - reduction);
        }

        internal static float ResolvePrePullCcPackMemberClearance(int playerLevel, int hostileLevel)
        {
            if (playerLevel <= 0 || hostileLevel <= 0)
                return PrePullCcPackMemberMinClearance;
            if (hostileLevel >= playerLevel)
                return PrePullCcApproachClearance;
            return ResolveLevelAdjustedClearance(
                PrePullCcPackMemberMinClearance,
                playerLevel,
                hostileLevel,
                SquadDungeonService.DungeonAdvanceTrashClearance);
        }

        internal static bool ShouldUseReducedCombatMeleeClearance(
            uint targetEntry,
            int targetMaxMana,
            bool targetIsCasting,
            int targetChanneledCastingSpellId) =>
            targetMaxMana > 0 || targetIsCasting || targetChanneledCastingSpellId != 0 || IsPriorityEncounterTrap(targetEntry);

        internal static float ResolveCombatMeleeClearance(
            string source,
            bool targetEngaged,
            bool targetIsRangedOrCaster,
            int playerLevel = 0,
            int minHostileLevel = 0)
        {
            float clearance = GetTankMoveClearance(source);
            if (!string.Equals(source, "combat-melee", StringComparison.Ordinal) ||
                !targetEngaged ||
                !targetIsRangedOrCaster)
            {
                return clearance;
            }

            float reduced = MathF.Min(clearance, TankCombatMeleeEngagedRangedClearance);
            return ResolveLevelAdjustedClearance(reduced, playerLevel, minHostileLevel, SquadDungeonService.DungeonAdvanceTrashClearance);
        }

        internal static bool IsTankChasePathSafe(
            WoWPoint from,
            IReadOnlyList<WoWPoint> path,
            IReadOnlyList<WoWPoint> idleHostiles,
            float clearance = TankChaseClearance)
        {
            foreach (WoWPoint hostile in idleHostiles)
            {
                if (!IsPathSafeFromSingleHostile(from, path, hostile, clearance))
                    return false;
            }
            return true;
        }

        internal static bool IsPathSafeFromSingleHostile(
            WoWPoint from,
            IReadOnlyList<WoWPoint> path,
            WoWPoint hostile,
            float clearance)
        {
            WoWPoint cursor = from;
            float initialDistance = from.Distance2D(hostile);
            bool sameFloorStart = MathF.Abs(hostile.Z - from.Z) <= TankChaseHeight;
            bool leftClearance = !(sameFloorStart && initialDistance < clearance);
            foreach (WoWPoint step in path)
            {
                if (TryClipSegmentToHeightBand(cursor, step, hostile.Z, TankChaseHeight, out WoWPoint bandStart, out WoWPoint bandEnd))
                {
                    float distance = SquadDungeonService.DistanceToCorridorSegment(hostile, bandStart, bandEnd, out _, out _);
                    if (distance < clearance &&
                        (leftClearance || distance < initialDistance - 0.5f))
                        return false;
                }
                if (step.Distance2D(hostile) >= clearance || MathF.Abs(hostile.Z - step.Z) > TankChaseHeight)
                    leftClearance = true;
                cursor = step;
            }
            return true;
        }

        private static bool TryClipSegmentToHeightBand(
            WoWPoint start,
            WoWPoint end,
            float targetZ,
            float maxDeltaZ,
            out WoWPoint clippedStart,
            out WoWPoint clippedEnd)
        {
            float dz = end.Z - start.Z;
            if (MathF.Abs(dz) <= 0.001f)
            {
                if (MathF.Abs(targetZ - start.Z) <= maxDeltaZ)
                {
                    clippedStart = start;
                    clippedEnd = end;
                    return true;
                }
                clippedStart = WoWPoint.Zero;
                clippedEnd = WoWPoint.Zero;
                return false;
            }

            float minZ = targetZ - maxDeltaZ;
            float maxZ = targetZ + maxDeltaZ;
            float t0 = (minZ - start.Z) / dz;
            float t1 = (maxZ - start.Z) / dz;
            float tMin = MathF.Max(0f, MathF.Min(t0, t1));
            float tMax = MathF.Min(1f, MathF.Max(t0, t1));
            if (tMin > tMax)
            {
                clippedStart = WoWPoint.Zero;
                clippedEnd = WoWPoint.Zero;
                return false;
            }

            clippedStart = new WoWPoint(
                start.X + (end.X - start.X) * tMin,
                start.Y + (end.Y - start.Y) * tMin,
                start.Z + dz * tMin);
            clippedEnd = new WoWPoint(
                start.X + (end.X - start.X) * tMax,
                start.Y + (end.Y - start.Y) * tMax,
                start.Z + dz * tMax);
            return true;
        }

        private static readonly Dictionary<string, long> TankDecisionLogTimes = new();
        private const long RawPathCacheTtlMs = 50L;
        private static readonly List<(long TimestampMs, uint MapId, WoWPoint From, WoWPoint Destination, WoWPoint[] Path, bool Partial)> RawPathCache = new();
        private static ulong _pullApproachBlockedGuid;
        private static long _pullApproachBlockedSinceMs;
        private static ulong _meleeFallbackTriedGuid;
        private static ulong _meleeFallbackActiveGuid;
        private const long PullApproachBlockedTimeoutMs = 8000L;
        private static WoWPoint _lastAvoidanceEscapeDestination;
        private static long _lastAvoidanceEscapeUntilMs;
        private const long AvoidanceEscapeProtectionMs = 2500L;

        public static void Reset()
        {
            TankDecisionLogTimes.Clear();
            RawPathCache.Clear();
            LastMobTauntUtcMs.Clear();
            _lastGlobalTauntUtcMs = 0;
            _pullApproachBlockedGuid = 0;
            _pullApproachBlockedSinceMs = 0;
            _meleeFallbackTriedGuid = 0;
            _meleeFallbackActiveGuid = 0;
            lock (VioletHoldCellCacheLock)
            {
                _violetHoldCellDoorsCachedAtMs = -1000L;
                _violetHoldCellDoorsCache = new List<(uint Entry, WoWPoint Location, WoWGameObjectState State)>();
                VioletHoldBossDiagStates.Clear();
            }
            _lastAvoidanceEscapeDestination = WoWPoint.Zero;
            _lastAvoidanceEscapeUntilMs = 0;
            _xevozzTankMoveUntilMs = 0L;
            lock (PullStateLock)
            {
                _lastDungeonPullCastUtcMs = 0;
                _stationaryPullTargetGuid = 0;
                _stationaryPullSinceMs = 0;
                _stationaryPullPosition = WoWPoint.Zero;
                _lastDungeonPullTargetGuid = 0;
                _lastDungeonPullSpellId = 0;
                _lastDungeonPullSpellName = string.Empty;
                _pullFailureCountForTarget = 0;
                _lastPullCastCountedFailure = false;
                _pullLosErrorSinceLastCast = false;
                PullBlacklistedUntilMs.Clear();
                DeprioritizedFrayerPullUntilMs.Clear();
                ObservedEngagedNexusFrayerGuids.Clear();
                PullNavCache.Clear();
            }
            _nextLocalizedLosRetryUtcMs = 0;
            lock (PullStateLock)
            {
                DeprioritizedFrayerPullUntilMs.Clear();
                ObservedEngagedNexusFrayerGuids.Clear();
            }
        }

        private static void LogTankDecision(string key, string details)
        {
            long now = Environment.TickCount64;
            if (TankDecisionLogTimes.TryGetValue(key, out long last) && now - last < 2000L)
                return;
            TankDecisionLogTimes[key] = now;
            DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Tank Decision] {0}", details));
        }

        internal static WoWPoint GetPullApproachPoint(WoWPoint from, WoWPoint target, float maxRange, bool inRange)
        {
            float distance = from.Distance(target);
            if (distance <= 0.01f)
                return from;
            float minimumDistance = Math.Max(1f, Math.Min(25f, maxRange - 2f));
            float advance = inRange ? Math.Min(3f, Math.Max(0f, distance - minimumDistance))
                : Math.Max(0f, distance - Math.Max(1f, maxRange - 2f));
            float fraction = Math.Clamp(advance / distance, 0f, 1f);
            return new WoWPoint(from.X + (target.X - from.X) * fraction,
                from.Y + (target.Y - from.Y) * fraction, from.Z + (target.Z - from.Z) * fraction);
        }

        internal static HashSet<ulong> ExpectedPullPackMembers(
            ulong targetGuid,
            WoWPoint targetLocation,
            IReadOnlyList<(ulong Guid, WoWPoint Location)> idleUnits,
            int packSize,
            int maxComfortablePackSize = MaxComfortablePackSize)
        {
            var result = new HashSet<ulong>();
            if (targetGuid == 0 || packSize < 1 || packSize > maxComfortablePackSize)
                return result;

            var frontier = new Queue<WoWPoint>();
            frontier.Enqueue(targetLocation);
            while (frontier.Count > 0)
            {
                WoWPoint anchor = frontier.Dequeue();
                foreach (var unit in idleUnits)
                {
                    if (unit.Guid == targetGuid || result.Contains(unit.Guid))
                        continue;
                    if (unit.Location.Distance(anchor) > PullPackNeighbourRadius)
                        continue;
                    if (result.Count + 1 >= maxComfortablePackSize)
                        return new HashSet<ulong>();
                    result.Add(unit.Guid);
                    frontier.Enqueue(unit.Location);
                }
            }

            return result;
        }

        internal static HashSet<ulong> ExpectedTargetAdjacentIdleMembers(
            string source,
            ulong targetGuid,
            uint targetEntry,
            bool targetEngaged,
            WoWPoint targetLocation,
            IReadOnlyList<(ulong Guid, WoWPoint Location)> nonCcIdleUnits,
            int packSize)
        {
            bool isPullApproach = string.Equals(source, "pull-approach", StringComparison.Ordinal);
            bool isPrePullCc = string.Equals(source, "prepull-cc", StringComparison.Ordinal);
            bool isCombatMelee = string.Equals(source, "combat-melee", StringComparison.Ordinal);
            if (!isPullApproach && !isPrePullCc && !(isCombatMelee && IsPriorityEncounterTrap(targetEntry)))
                return new HashSet<ulong>();

            return ExpectedPullPackMembers(targetGuid, targetLocation, nonCcIdleUnits, packSize, MaxBlockedPackSize);
        }

        internal enum TankMoveBlockReason
        {
            None,
            PathUnavailable,
            IdleHostileOnPath
        }

        internal static bool IsSafeTankMove(
            WoWPoint destination,
            ulong excludedGuid,
            string source,
            WoWUnit? pullTarget = null,
            ulong secondaryExcludedGuid = 0UL) =>
            EvaluateSafeTankMove(destination, excludedGuid, source, out _, pullTarget, secondaryExcludedGuid);

        private const uint UtgardeKeepMapId = 574U;
        private const uint IngvarThrowDummyEntry = 23997U;
        private const uint UtgardeProtoDrakeRiderEntry = 24849U;
        private const uint DrakTharonKeepMapId = 600U;
        private const uint DarkwebVictimEntry = 27909U;
        internal const uint GundrakMapId = 604U;
        internal const uint FangedPitViperEntry = 29630U;
        internal const uint AzjolNerubMapId = 601U;
        internal const uint SkitteringSwarmerEntry = 28735U;
        internal const uint SkitteringSwarmerGauntletEntry = 32593U;
        private const uint HallsOfStoneMapId = 599U;
        internal const uint VioletHoldMapId = 608U;
        internal const uint IchoronBossEntry = 29313U;
        internal const uint IchorGlobuleEntry = 29321U;
        internal const int IchoronDrainedSpellId = 59820;
        internal const uint VioletHoldActivationCrystalEntry = 193611U;
        internal const float VioletHoldCrystalMaxDistance = 40f;
        internal const long VioletHoldCrystalCooldownMs = 15000L;
        internal const long VioletHoldCrystalAttemptTimeoutMs = 8000L;
        internal const double VioletHoldIchorGlobuleTankBonus = 16000.0;
        internal const double VioletHoldIchorGlobuleDpsBonus = 65000.0;
        internal const double VioletHoldPortalTankBonus = 8000.0;
        internal const double VioletHoldPortalDpsBonus = 55000.0;
        internal const long VioletHoldPortalRetryBlacklistMs = 5000L;
        internal const uint HallsOfLightningMapId = SquadCcSafety.HallsOfLightningMapId;
        internal const uint SlagEntry = SquadCcSafety.SlagEntry;
        internal const uint VolkhanEntry = 28587U;
        internal const uint LokenEntry = 28923U;
        internal const int LokenLightningNovaNormalSpellId = 52960;
        internal const int LokenLightningNovaHeroicSpellId = 59835;
        internal const float SlagCorridorMaxZ = 45f;
        internal const int SlagPushThroughMaxEngagedEnemies = 6;
        internal const float SlagPushThroughMinMemberHpPercent = 50f;

        internal static bool IsRespawningGauntletCorridor(
            bool dungeonMode,
            uint mapId,
            float meZ,
            uint? currentBossEntry) =>
            dungeonMode &&
            mapId == HallsOfLightningMapId &&
            currentBossEntry == VolkhanEntry &&
            meZ < SlagCorridorMaxZ;

        internal static bool IsRespawningGauntletMob(
            bool dungeonMode,
            uint mapId,
            uint entry,
            float meZ,
            uint? currentBossEntry) =>
            IsRespawningGauntletCorridor(dungeonMode, mapId, meZ, currentBossEntry) &&
            entry == SlagEntry;

        public static bool IsRespawningGauntletMobUnit(WoWUnit? unit)
        {
            if (unit == null || !unit.IsValid || unit.Dead)
                return false;

            var me = StyxWoW.Me;
            if (me == null)
                return false;

            return IsRespawningGauntletMob(
                SquadContext.IsDungeonModeActive,
                me.MapId,
                unit.Entry,
                me.Z,
                global::Bots.DungeonBuddy.BossManager.CurrentBoss?.Entry);
        }

        internal static bool IsTrivialDungeonSwarm(
            bool dungeonMode,
            uint mapId,
            uint entry,
            int unitLevel,
            int playerLevel,
            WoWUnitClassificationType rank,
            bool isBoss,
            bool isPriorityTrap)
        {
            if (!dungeonMode || isBoss || isPriorityTrap)
                return false;

            if (mapId == GundrakMapId && entry == FangedPitViperEntry)
                return true;

            if (mapId == AzjolNerubMapId &&
                (entry == SkitteringSwarmerEntry || entry == SkitteringSwarmerGauntletEntry))
                return true;

            return unitLevel == 1 && playerLevel >= 20 && rank == WoWUnitClassificationType.Normal;
        }

        public static bool IsTrivialDungeonSwarmUnit(WoWUnit? unit)
        {
            if (unit == null || !unit.IsValid || unit.Dead)
                return false;

            var me = StyxWoW.Me;
            if (me == null)
                return false;

            return IsTrivialDungeonSwarm(
                SquadContext.IsDungeonModeActive,
                me.MapId,
                unit.Entry,
                unit.Level,
                me.Level,
                unit.CreatureRank,
                SquadDungeonService.IsKnownBossUnit(unit),
                IsPriorityEncounterTrapUnit(unit));
        }

        internal static bool IsIgnoredTechnicalIdleHostile(
            bool dungeonMode,
            uint mapId,
            uint entry,
            bool inCombat,
            bool targetingSquad)
        {
            if (!dungeonMode)
                return false;

            if (mapId == DrakTharonKeepMapId)
                return entry == DarkwebVictimEntry && !inCombat && !targetingSquad;

            if (mapId != UtgardeKeepMapId)
                return false;

            if (entry == IngvarThrowDummyEntry)
                return true;

            return entry == UtgardeProtoDrakeRiderEntry && !inCombat && !targetingSquad;
        }

        internal static bool IsIdleHostileUnit(
            bool isValid,
            bool isDead,
            bool inCombat,
            bool attackable,
            bool isFriendly,
            bool isPlayer,
            bool isPet,
            bool isCritter,
            bool isNonCombatPet,
            bool hasControllingPlayer,
            bool targetingSquad,
            ulong guid,
            ulong excludedGuid,
            ulong secondaryExcludedGuid,
            bool dungeonMode,
            uint mapId,
            uint entry,
            bool isHorde,
            NpcFlags npcFlags,
            WoWUnitReaction myReaction) =>
            IsIdleHostileUnit(
                isValid, isDead, inCombat, attackable, isFriendly, isPlayer, isPet, isCritter,
                isNonCombatPet, hasControllingPlayer, targetingSquad, guid, excludedGuid, secondaryExcludedGuid,
                dungeonMode, mapId, entry, isHorde, npcFlags, myReaction, canSelect: true, isFlying: false, isNonAttackable: false);

        internal static bool IsIdleHostileUnit(
            bool isValid,
            bool isDead,
            bool inCombat,
            bool attackable,
            bool isFriendly,
            bool isPlayer,
            bool isPet,
            bool isCritter,
            bool isNonCombatPet,
            bool hasControllingPlayer,
            bool targetingSquad,
            ulong guid,
            ulong excludedGuid,
            ulong secondaryExcludedGuid,
            bool dungeonMode,
            uint mapId,
            uint entry,
            bool isHorde,
            NpcFlags npcFlags,
            WoWUnitReaction myReaction,
            bool canSelect,
            bool isFlying,
            bool isNonAttackable)
        {
            if (IsExcludedNexusFrayer(mapId, entry))
                return false;

            if (!isValid || isDead || inCombat || !attackable || isNonAttackable || !canSelect ||
                isFriendly || isPlayer || isPet || isCritter || isNonCombatPet || hasControllingPlayer ||
                targetingSquad || guid == excludedGuid ||
                (secondaryExcludedGuid != 0UL && guid == secondaryExcludedGuid))
            {
                return false;
            }

            if (isFlying)
                return false;

            if (myReaction >= WoWUnitReaction.Friendly)
                return false;

            if (IsIgnoredTechnicalIdleHostile(dungeonMode, mapId, entry, inCombat, targetingSquad))
                return false;

            return !PartyGrindBot.IsNonThreateningDungeonRestNpc(
                dungeonMode, mapId, entry, isHorde, inCombat, targetingSquad, npcFlags, myReaction);
        }

        internal static List<WoWUnit> GetIdleHostileUnits(
            ulong excludedGuid = 0UL,
            ulong secondaryExcludedGuid = 0UL,
            bool excludeIdleRegeneratingFrayers = false)
        {
            var me = StyxWoW.Me;
            bool dungeonMode = SquadContext.IsDungeonModeActive;
            uint mapId = me?.MapId ?? 0U;
            bool isHorde = me?.IsHorde ?? false;
            bool hasLocalReactionReader = ObjectManager.Me != null;
            return ObjectManager.CachedUnits
                .Where(u => u != null && u.IsValid &&
                    !IsUnitTemporarilyUnattackable(u) &&
                    !IsTrivialDungeonSwarmUnit(u) &&
                    !IsRespawningGauntletMobUnit(u) &&
                    (!excludeIdleRegeneratingFrayers || !IsRegeneratingNexusFrayerUnit(u)) &&
                    IsIdleHostileUnit(
                        isValid: true,
                        u.Dead,
                        u.Combat,
                        u.Attackable,
                        u.IsFriendly,
                        u.IsPlayer,
                        u.IsPet,
                        u.IsCritter,
                        u.IsNonCombatPet,
                        u.ControllingPlayer != null,
                        u.IsTargetingMeOrPet || u.IsTargetingMyPartyMember,
                        u.Guid,
                        excludedGuid,
                        secondaryExcludedGuid,
                        dungeonMode,
                        mapId,
                        u.Entry,
                        isHorde,
                        (NpcFlags)u.NpcFlags,
                        hasLocalReactionReader ? u.MyReaction : WoWUnitReaction.Hostile,
                        u.CanSelect,
                        u.IsFlying,
                        u.IsNonAttackable))
                .ToList();
        }

        internal static bool IsPointSafeFromIdleHostiles(
            WoWPoint candidate,
            IReadOnlyList<WoWPoint> idleHostiles,
            float clearance = 22f,
            WoWPoint? origin = null)
        {
            if (candidate == WoWPoint.Zero)
                return false;
            if (idleHostiles == null || idleHostiles.Count == 0)
                return true;

            foreach (var idle in idleHostiles)
            {
                if (!IsPointSafeFromSingleHostile(candidate, idle, clearance, origin))
                    return false;
            }

            return true;
        }

        internal static bool IsPointSafeFromSingleHostile(
            WoWPoint candidate,
            WoWPoint idle,
            float clearance = 22f,
            WoWPoint? origin = null)
        {
            if (candidate == WoWPoint.Zero)
                return false;
            if (idle == WoWPoint.Zero || MathF.Abs(idle.Z - candidate.Z) > TankChaseHeight)
                return true;

            float candDist = candidate.Distance2D(idle);
            if (candDist >= clearance)
                return true;

            if (origin.HasValue &&
                origin.Value != WoWPoint.Zero &&
                MathF.Abs(idle.Z - origin.Value.Z) <= TankChaseHeight)
            {
                float originDist = origin.Value.Distance2D(idle);
                if (originDist < clearance && candDist >= originDist + 0.5f)
                    return true;
            }

            return false;
        }

        internal static bool HasUnsafeVerticalDrop(
            WoWPoint from,
            IReadOnlyList<WoWPoint> path,
            float maxDropPerStep = 6f,
            float maxDropSlope = 1.5f)
        {
            if (path == null || path.Count == 0)
                return false;

            WoWPoint cursor = from;
            for (int i = 0; i < path.Count; i++)
            {
                WoWPoint next = path[i];
                if (next == WoWPoint.Zero)
                    continue;
                float drop = cursor.Z - next.Z;
                if (drop > maxDropPerStep)
                {
                    float dist2D = cursor.Distance2D(next);
                    if (dist2D < 1f || drop / dist2D > maxDropSlope)
                        return true;
                }
                cursor = next;
            }
            return false;
        }

        internal static bool EvaluateSafeTankMove(
            WoWPoint destination,
            ulong excludedGuid,
            string source,
            out TankMoveBlockReason blockReason,
            WoWUnit? pullTarget = null,
            ulong secondaryExcludedGuid = 0UL) =>
            EvaluateSafeTankMove(destination, excludedGuid, source, out blockReason, out _, pullTarget, secondaryExcludedGuid);

        internal static bool EvaluateSafeTankMove(
            WoWPoint destination,
            ulong excludedGuid,
            string source,
            out TankMoveBlockReason blockReason,
            out WoWUnit? blockingUnit,
            WoWUnit? pullTarget = null,
            ulong secondaryExcludedGuid = 0UL)
        {
            blockReason = TankMoveBlockReason.None;
            blockingUnit = null;
            var me = StyxWoW.Me;
            if (me == null || destination == WoWPoint.Zero ||
                !SquadContext.IsDungeonModeActive || !SquadDungeonService.IsInDungeonMap(me))
                return true;

            if (me.IsFalling)
            {
                LogTankDecision(source + ":falling", $"move=hold source={source} reason=falling from={me.Location} destination={destination}");
                blockReason = TankMoveBlockReason.PathUnavailable;
                return false;
            }

            var idleUnits = GetIdleHostileUnits(
                excludedGuid,
                secondaryExcludedGuid,
                ShouldExcludeIdleUnitFromTankMoveSafety(source, isRegeneratingFrayer: true));
            WoWUnit? packAnchor = pullTarget != null && pullTarget.IsValid && pullTarget.Guid == excludedGuid
                ? pullTarget
                : (string.Equals(source, "combat-melee", StringComparison.Ordinal) ||
                   string.Equals(source, "combat", StringComparison.Ordinal)
                    ? ResolveTankCombatMoveAnchor(me, excludedGuid, source)
                    : null);
            if (packAnchor != null && packAnchor.IsValid && !packAnchor.Dead &&
                ShouldBypassIdleHostileSafetyForVioletHoldPortal(me.MapId, packAnchor.Entry, source))
            {
                idleUnits.Clear();
            }
            HashSet<ulong>? prePullCcPackMembers = null;
            if (idleUnits.Count != 0 && packAnchor != null && packAnchor.IsValid && !packAnchor.Dead)
            {
                var snapshots = idleUnits.Where(u => !u.IsCrowdControlled).Select(u => (u.Guid, u.Location)).ToList();
                bool engaged = packAnchor.Combat || packAnchor.IsTargetingMeOrPet || packAnchor.IsTargetingMyPartyMember;
                var expectedPack = ExpectedTargetAdjacentIdleMembers(
                    source, packAnchor.Guid, packAnchor.Entry, engaged, packAnchor.Location, snapshots, CountPullPackSize(packAnchor));
                if (expectedPack.Count != 0)
                {
                    LogTankDecision(source + ":pack", $"move=consider-small-pack target={packAnchor.Name}:{packAnchor.Guid}@{packAnchor.Location} members={string.Join(",", expectedPack)}");
                    if (string.Equals(source, "prepull-cc", StringComparison.Ordinal))
                        prePullCcPackMembers = expectedPack;
                    else
                        idleUnits.RemoveAll(u => !u.IsCrowdControlled && expectedPack.Contains(u.Guid));
                }
            }
            if (Navigator.IsRidingElevator && idleUnits.Count == 0 && pullTarget == null)
                return true;

            WoWPoint from = me.Location;
            long nowCacheMs = Environment.TickCount64;
            bool hasActiveNav = Navigator.HasActivePath;
            WoWPoint navDest = hasActiveNav ? Navigator.Destination : WoWPoint.Zero;
            if (!TryGetCachedRawPath(nowCacheMs, me.MapId, from, destination, out WoWPoint[] path, out bool partial))
            {
                path = Navigator.ComputeRawPath(from, destination, out partial);
                CacheRawPath(nowCacheMs, me.MapId, from, destination, path, partial);
            }
            if (path.Length == 0 || partial || path[path.Length - 1].Distance(destination) > 3f)
            {
                LogTankDecision(source + ":path", $"move=hold source={source} reason=path-unavailable from={from} destination={destination} points={path.Length} partial={partial}");
                blockReason = TankMoveBlockReason.PathUnavailable;
                return false;
            }

            WoWPoint[] activePath = hasActiveNav && navDest.Distance(destination) < 1f
                ? Navigator.GetRemainingNavPath() : Array.Empty<WoWPoint>();
            if (HasUnsafeVerticalDrop(from, path) || (activePath.Length != 0 && HasUnsafeVerticalDrop(from, activePath)))
            {
                LogTankDecision(source + ":drop", $"move=hold source={source} reason=unsafe-vertical-drop from={from} destination={destination} points={path.Length}");
                blockReason = TankMoveBlockReason.PathUnavailable;
                return false;
            }

            if (idleUnits.Count == 0 && pullTarget == null)
                return true;

            float pathClearance = GetTankMoveClearance(source);
            bool combatMeleePerHostileClearance = false;
            if (packAnchor != null && packAnchor.IsValid && !packAnchor.Dead &&
                string.Equals(source, "combat-melee", StringComparison.Ordinal))
            {
                bool targetEngaged = packAnchor.Combat || packAnchor.IsTargetingMeOrPet || packAnchor.IsTargetingMyPartyMember;
                bool targetIsRangedOrCaster = ShouldUseReducedCombatMeleeClearance(
                    packAnchor.Entry,
                    packAnchor.MaxMana,
                    packAnchor.IsCasting,
                    packAnchor.ChanneledCastingSpellId);
                if (targetEngaged && targetIsRangedOrCaster)
                {
                    combatMeleePerHostileClearance = true;
                    pathClearance = ResolveCombatMeleeClearance(source, targetEngaged: true, targetIsRangedOrCaster: true);
                }
            }

            var idleSnapshots = idleUnits.Select(u => (Unit: u, Location: u.Location, Clearance: combatMeleePerHostileClearance
                ? ResolveCombatMeleeClearance(source, targetEngaged: true, targetIsRangedOrCaster: true, me.Level, u.Level)
                : (prePullCcPackMembers != null && !u.IsCrowdControlled && prePullCcPackMembers.Contains(u.Guid)
                    ? ResolvePrePullCcPackMemberClearance(me.Level, u.Level)
                    : pathClearance))).ToList();
            var blocker = idleSnapshots
                .Where(u => !IsPathSafeFromSingleHostile(from, path, u.Location, u.Clearance) ||
                            (activePath.Length != 0 && !IsPathSafeFromSingleHostile(from, activePath, u.Location, u.Clearance)))
                .OrderBy(u => u.Location.Distance(from))
                .FirstOrDefault();
            if (blocker.Unit != null)
            {
                LogTankDecision(source + ":hostiles", $"move=hold source={source} reason=idle-hostile-on-path clearance={blocker.Clearance:0.#} blockerDist={blocker.Location.Distance(from):F1} from={from} destination={destination} focus={me.CurrentTargetGuid} idleCount={idleUnits.Count} blocker={blocker.Unit.Name}:{blocker.Unit.Guid}@{blocker.Location}");
                blockReason = TankMoveBlockReason.IdleHostileOnPath;
                blockingUnit = blocker.Unit;
                return false;
            }
            return true;
        }

        internal static bool CanClearBacktrackPathBlocker(
            SquadLeaderState? leader,
            float maxPullGatherDistance,
            string? trailingMemberName,
            bool blockerFound,
            int blockerPackSize,
            bool blockerIsBoss = false,
            bool bossPullBlocked = false,
            bool blockerIsDeprioritizedFrayer = false)
        {
            if (leader == null || !blockerFound || blockerPackSize < 1 || blockerPackSize > MaxBlockedPackSize ||
                (blockerIsBoss && bossPullBlocked) || blockerIsDeprioritizedFrayer ||
                leader.IsLootWindowActive || !string.IsNullOrEmpty(leader.ActiveProvisionerName))
                return false;

            if (leader.Members == null || leader.Members.Count == 0)
                return false;

            var leaderPos = new WoWPoint(leader.X, leader.Y, leader.Z);
            bool leaderReady = false;
            int gatheredReadyAllies = 0;
            bool gatheredHasHealer = false;
            int trailingCount = 0;
            foreach (var m in leader.Members)
            {
                if (!m.IsConnected)
                    continue;
                bool isSelf = leader.LeaderGuid != 0UL
                    ? m.Guid == leader.LeaderGuid
                    : string.Equals(m.CharacterName, leader.LeaderName, StringComparison.OrdinalIgnoreCase);
                if (isSelf)
                {
                    if (!m.HasTelemetry || m.IsDead || m.IsGhost || m.NeedsRest || m.MapId != leader.MapId)
                        return false;
                    leaderReady = true;
                    continue;
                }

                float dist = leaderPos.Distance(new WoWPoint(m.X, m.Y, m.Z));
                if (m.HasTelemetry && !m.IsDead && !m.IsGhost && m.MapId == leader.MapId &&
                    !SquadPrePullCrowdControl.CountsAsActiveCombat(m.IsInCombat, m.PrePullCcTargetGuid) &&
                    !m.NeedsRest &&
                    dist > maxPullGatherDistance)
                {
                    trailingCount++;
                    continue;
                }

                if (!m.HasTelemetry || m.IsDead || m.IsGhost || m.MapId != leader.MapId ||
                    SquadPrePullCrowdControl.CountsAsActiveCombat(m.IsInCombat, m.PrePullCcTargetGuid) ||
                    m.NeedsRest || dist > maxPullGatherDistance)
                    return false;

                gatheredReadyAllies++;
                if (m.Role == SquadRole.Healer || m.Role == SquadRole.HybridOffHeal)
                    gatheredHasHealer = true;
            }

            if (!leaderReady)
                return false;
            if (gatheredReadyAllies >= 2)
                return true;
            return trailingCount > 0 && blockerPackSize <= 2 && gatheredHasHealer;
        }

        private static bool TryGetCachedRawPath(
            long nowMs, uint mapId, WoWPoint from, WoWPoint destination, out WoWPoint[] path, out bool partial)
        {
            for (int i = RawPathCache.Count - 1; i >= 0; i--)
            {
                var entry = RawPathCache[i];
                if (nowMs < entry.TimestampMs || nowMs - entry.TimestampMs > RawPathCacheTtlMs)
                {
                    RawPathCache.RemoveAt(i);
                    continue;
                }

                if (entry.MapId == mapId &&
                    entry.From.Distance(from) <= 0.35f &&
                    entry.Destination.Distance(destination) <= 0.35f)
                {
                    path = entry.Path;
                    partial = entry.Partial;
                    return true;
                }
            }

            path = Array.Empty<WoWPoint>();
            partial = false;
            return false;
        }

        private static void CacheRawPath(
            long nowMs, uint mapId, WoWPoint from, WoWPoint destination, WoWPoint[] path, bool partial)
        {
            if (RawPathCache.Count >= 16)
                RawPathCache.RemoveAt(0);
            RawPathCache.Add((nowMs, mapId, from, destination, path, partial));
        }

        internal static (string Source, ulong ExcludedGuid, ulong SecondaryExcludedGuid) ResolveTankCombatMoveGuard(
            WoWPoint destination,
            ulong currentTargetGuid,
            WoWPoint currentTargetLocation,
            float currentTargetMeleeReach,
            bool currentTargetIsValidEngaged,
            ulong focusGuid,
            bool inCombat)
        {
            if (currentTargetGuid != 0UL &&
                currentTargetIsValidEngaged &&
                destination.Distance(currentTargetLocation) <= currentTargetMeleeReach + 2.0f)
            {
                return ("combat-melee", currentTargetGuid, inCombat ? focusGuid : 0UL);
            }

            return ("combat", 0UL, inCombat ? focusGuid : 0UL);
        }

        internal static bool IsSafeTankCombatMove(WoWPoint destination)
        {
            var me = StyxWoW.Me;
            if (me == null)
                return IsSafeTankMove(destination, 0UL, "combat");

            var target = me.CurrentTarget;
            var focusGuid = SquadContext.GetLeaderStateSnapshot()?.FocusTargetGuid ?? 0UL;
            bool focusEngaged = focusGuid != 0UL &&
                ObjectManager.GetObjectByGuid<WoWUnit>(focusGuid) is { IsValid: true, Dead: false } focusUnit &&
                (focusUnit.Combat || focusUnit.IsTargetingMeOrPet || focusUnit.IsTargetingMyPartyMember);
            bool engaged = target != null && target.IsValid && !target.Dead &&
                (target.Combat || target.IsTargetingMeOrPet || target.IsTargetingMyPartyMember || (target.Guid == focusGuid && focusEngaged));
            float meleeReach = target != null && target.IsValid
                ? Math.Max(5f, me.CombatReach + 1.3333334f + target.CombatReach)
                : 5f;
            var (source, excludedGuid, secondaryExcludedGuid) = ResolveTankCombatMoveGuard(
                destination,
                me.CurrentTargetGuid,
                target != null && target.IsValid ? target.Location : WoWPoint.Zero,
                meleeReach,
                engaged,
                focusEngaged ? focusGuid : 0UL,
                me.Combat);
            return IsSafeTankMove(destination, excludedGuid, source, null, secondaryExcludedGuid);
        }

        internal static void NotifyAvoidanceMove(WoWPoint destination, long nowMs)
        {
            if (destination == WoWPoint.Zero)
                return;
            _lastAvoidanceEscapeDestination = destination;
            _lastAvoidanceEscapeUntilMs = nowMs + AvoidanceEscapeProtectionMs;
        }

        internal static bool ShouldSuppressUnsafeTankStopForAvoidance(
            WoWPoint currentLocation,
            WoWPoint destination,
            bool isInAvoidance,
            IReadOnlyList<global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.AvoidZone> avoids,
            WoWPoint latchedEscapeDestination,
            long latchedEscapeUntilMs,
            long nowMs)
        {
            if (isInAvoidance)
                return true;

            if (nowMs < latchedEscapeUntilMs &&
                latchedEscapeDestination != WoWPoint.Zero &&
                destination != WoWPoint.Zero &&
                destination.Distance2D(latchedEscapeDestination) <= 2f)
                return true;

            foreach (var avoid in avoids)
            {
                if (avoid.Location == WoWPoint.Zero || avoid.Radius <= 0f)
                    continue;
                if (MathF.Abs(avoid.Location.Z - currentLocation.Z) > TankChaseHeight)
                    continue;
                float currentDist = currentLocation.Distance2D(avoid.Location);
                if (currentDist <= avoid.Radius + 3.5f &&
                    destination != WoWPoint.Zero &&
                    destination.Distance2D(avoid.Location) > currentDist)
                    return true;
            }

            return false;
        }

        internal static bool ShouldSuppressUnsafeTankStopForRejoinOrMelee(
            WoWPoint currentLocation,
            WoWPoint destination,
            bool inCombat,
            bool hasEngagedCurrentTarget,
            WoWPoint currentTargetLocation,
            float currentTargetMeleeReach,
            bool healerKnown,
            WoWPoint healerLocation,
            IReadOnlyList<WoWPoint> idleHostiles,
            float clearance,
            IReadOnlyList<WoWPoint>? routeWaypoints = null)
        {
            if (!inCombat || destination == WoWPoint.Zero)
                return false;

            if (!IsPointSafeFromIdleHostiles(destination, idleHostiles, clearance, currentLocation))
                return false;

            IReadOnlyList<WoWPoint> pathToCheck = routeWaypoints is { Count: > 0 }
                ? routeWaypoints
                : new[] { destination };
            if (!IsTankChasePathSafe(currentLocation, pathToCheck, idleHostiles, clearance))
                return false;

            if (healerKnown && healerLocation != WoWPoint.Zero)
            {
                float currentHealerDist = currentLocation.Distance2D(healerLocation);
                if (currentHealerDist > 25f && destination.Distance2D(healerLocation) <= currentHealerDist - 1f)
                    return true;
            }

            if (hasEngagedCurrentTarget &&
                currentTargetLocation != WoWPoint.Zero &&
                currentLocation.Distance2D(currentTargetLocation) <= 20f &&
                destination.Distance2D(currentTargetLocation) <= currentTargetMeleeReach + 2f)
                return true;

            return false;
        }

        internal static void StopUnsafeTankCombatMove()
        {
            var me = StyxWoW.Me;
            if (me == null || !(me.Combat || me.CurrentTarget?.Combat == true ||
                me.CurrentTarget?.IsTargetingMyPartyMember == true || me.CurrentTarget?.IsTargetingMeOrPet == true) ||
                !me.IsMoving)
                return;

            var ctm = WoWMovement.ClickToMoveInfo;
            bool hasDestination = Navigator.HasActivePath || ctm.Type == WoWMovement.ClickToMoveType.Move;
            if (!hasDestination)
                return;

            WoWPoint destination = Navigator.HasActivePath ? Navigator.Destination : ctm.ClickPos;
            var avoids = global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.Avoids
                .Where(a => a != null && a.IsValid && a.Radius > 0f && a.Location != WoWPoint.Zero)
                .Select(a => new global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.AvoidZone(a.Location, a.Radius))
                .ToArray();
            if (ShouldSuppressUnsafeTankStopForAvoidance(
                    me.Location,
                    destination,
                    global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(me.Location),
                    avoids,
                    _lastAvoidanceEscapeDestination,
                    _lastAvoidanceEscapeUntilMs,
                    Environment.TickCount64))
                return;

            if (!IsSafeTankCombatMove(destination))
            {
                var target = me.CurrentTarget;
                bool hasEngagedTarget = target != null && target.IsValid && !target.Dead &&
                    (target.Combat || target.IsTargetingMeOrPet || target.IsTargetingMyPartyMember);
                float meleeReach = target != null && target.IsValid
                    ? Math.Max(5f, me.CombatReach + 1.3333334f + target.CombatReach)
                    : 5f;
                var leader = SquadContext.GetLeaderStateSnapshot();
                var healerMember = leader?.Members?.FirstOrDefault(m =>
                    m.IsConnected && m.HasTelemetry && !m.IsDead && !m.IsGhost &&
                    m.MapId == me.MapId && m.Role == SquadRole.Healer);
                WoWPoint healerLocation = healerMember != null
                    ? new WoWPoint(healerMember.X, healerMember.Y, healerMember.Z)
                    : WoWPoint.Zero;
                var idleLocations = GetIdleHostileUnits(hasEngagedTarget ? target!.Guid : 0UL, leader?.FocusTargetGuid ?? 0UL)
                    .Select(u => u.Location)
                    .ToArray();
                float clearance = hasEngagedTarget &&
                    destination.Distance(target!.Location) <= meleeReach + 2f
                    ? TankCombatMeleeClearance
                    : TankChaseClearance;
                long nowCacheMs = Environment.TickCount64;
                if (!TryGetCachedRawPath(nowCacheMs, me.MapId, me.Location, destination, out WoWPoint[] rawPath, out bool partial))
                {
                    rawPath = Navigator.ComputeRawPath(me.Location, destination, out partial);
                    CacheRawPath(nowCacheMs, me.MapId, me.Location, destination, rawPath, partial);
                }
                WoWPoint[] activePath = Navigator.HasActivePath && Navigator.Destination.Distance(destination) < 1f
                    ? Navigator.GetRemainingNavPath()
                    : Array.Empty<WoWPoint>();
                bool routeAvailable = rawPath.Length > 0 && !partial && rawPath[rawPath.Length - 1].Distance(destination) <= 3f;
                bool activePathSafe = activePath.Length == 0 ||
                    IsTankChasePathSafe(me.Location, activePath, idleLocations, clearance);
                bool noVerticalDrop = !me.IsFalling &&
                    !HasUnsafeVerticalDrop(me.Location, rawPath) &&
                    (activePath.Length == 0 || !HasUnsafeVerticalDrop(me.Location, activePath));
                if (routeAvailable && activePathSafe && noVerticalDrop &&
                    ShouldSuppressUnsafeTankStopForRejoinOrMelee(
                        me.Location,
                        destination,
                        me.Combat,
                        hasEngagedTarget,
                        hasEngagedTarget ? target!.Location : WoWPoint.Zero,
                        meleeReach,
                        healerMember != null,
                        healerLocation,
                        idleLocations,
                        clearance,
                        rawPath))
                    return;

                LogTankDecision("combat:stop", $"move=stop reason=unsafe-active-path position={me.Location} destination={destination} ctm={ctm.Type} navActive={Navigator.HasActivePath}");
                Navigator.Clear();
                WoWMovement.MoveStop();
                SquadPartySyncService.LogAction("Holding tank position to avoid idle hostiles");
            }
        }

        internal static bool IsShieldBounceSafe(WoWPoint target, IReadOnlyList<WoWPoint> firstBounces, IReadOnlyList<WoWPoint> idleHostiles)
        {
            return !idleHostiles.Any(idle => idle.Distance(target) <= PullPackNeighbourRadius ||
                firstBounces.Any(first => first.Distance(idle) <= PullPackNeighbourRadius));
        }

        public static bool CanUseTankShieldOnTarget(WoWUnit target)
        {
            if (target != null && IsExcludedNexusFrayerUnit(target))
                return false;
            if (!SquadContext.IsDungeonModeActive || !SquadDungeonService.IsInDungeonMap(StyxWoW.Me) ||
                (SquadContext.ActiveSettings ?? SquadSettings.Instance).Role != SquadRole.TankLeader || target == null)
                return true;

            var me = StyxWoW.Me;
            bool dungeonMode = SquadContext.IsDungeonModeActive;
            uint mapId = me?.MapId ?? 0U;
            var idleUnits = GetIdleHostileUnits(target.Guid);
            var ccIdleLocations = ObjectManager.CachedUnits
                .Where(u => u != null && u.IsValid && !u.Dead &&
                    u.Attackable && !u.IsNonAttackable && !u.IsFlying && u.CanSelect &&
                    !u.IsFriendly && !u.IsPlayer && !u.IsPet && !u.IsCritter && !u.IsNonCombatPet &&
                    u.ControllingPlayer == null && u.Guid != target.Guid && !IsExcludedNexusFrayerUnit(u) &&
                    u.IsCrowdControlled)
                .Select(u => u.Location)
                .ToList();
            var firstBounces = ObjectManager.CachedUnits
                .Where(u => u != null && u.IsValid && !u.Dead &&
                    u.Attackable && u.CanSelect && !u.IsNonAttackable && !u.IsFlying &&
                    ((dungeonMode && mapId == DrakTharonKeepMapId && u.Entry == DarkwebVictimEntry) ||
                     !IsIgnoredTechnicalIdleHostile(dungeonMode, mapId, u.Entry, u.Combat, u.IsTargetingMeOrPet || u.IsTargetingMyPartyMember)) &&
                    !u.IsFriendly && !u.IsPlayer && !u.IsPet && !u.IsCritter && !u.IsNonCombatPet &&
                    u.ControllingPlayer == null && u.Guid != target.Guid && !IsExcludedNexusFrayerUnit(u) &&
                    u.Location.Distance(target.Location) <= PullPackNeighbourRadius)
                .Select(u => u.Location)
                .ToList();
            var idleHostiles = idleUnits.Select(u => u.Location).Concat(ccIdleLocations).ToList();
            bool safe = IsShieldBounceSafe(target.Location, firstBounces, idleHostiles);
            if (!safe)
                LogTankDecision("shield:bounce", $"shield=hold reason=idle-hostile-in-bounce-range target={target.Name}:{target.Guid}@{target.Location} firstBounces={firstBounces.Count} idleCount={idleHostiles.Count}");
            else
                LogTankDecision("shield:allow", $"shield=allow-evaluation target={target.Name}:{target.Guid}@{target.Location} firstBounces={firstBounces.Count} idleCount={idleHostiles.Count}");
            return safe;
        }

        private static bool TrySafePeelMove(WoWUnit target, string reason)
        {
            if (StyxWoW.Me?.IsFalling == true)
                return false;
            if (StyxWoW.Me != null && IsXevozzTankMoveActive(StyxWoW.Me.MapId, Environment.TickCount64))
                return false;
            if (!IsSafeTankMove(target.Location, 0UL, "peel"))
                return false;
            return PeelApproach.TryMove(target, reason);
        }

        public static void AttachTargetingFilters()
        {
            if (_filtersAttached)
                return;

            Targeting.Instance.IncludeTargetsFilter += SquadIncludeTargetsFilter;
            Targeting.Instance.RemoveTargetsFilter += SquadRemoveTargetsFilter;
            Targeting.Instance.WeighTargetsFilter += SquadWeighTargetsFilter;
            _filtersAttached = true;
        }

        public static void DetachTargetingFilters()
        {
            if (!_filtersAttached)
                return;

            Targeting.Instance.IncludeTargetsFilter -= SquadIncludeTargetsFilter;
            Targeting.Instance.RemoveTargetsFilter -= SquadRemoveTargetsFilter;
            Targeting.Instance.WeighTargetsFilter -= SquadWeighTargetsFilter;
            _filtersAttached = false;
        }

        /// <summary>
        /// Pure testable readiness gate verifying whether the TankLeader may initiate a new pull.
        /// </summary>
        public static bool CanInitiatePull(SquadLeaderState? leader, float maxPullGatherDistance)
        {
            if (leader == null)
                return true;

            if (leader.Phase != SquadPhase.Grinding && leader.Phase != SquadPhase.DungeonClearing)
                return false;

            if (!string.IsNullOrEmpty(leader.ActiveProvisionerName))
                return false;

            // Use the coordinator's authoritative loot window instead of a possibly
            // stale follower IsLooting flag; an expired window must not veto pulls.
            if (leader.IsLootWindowActive)
                return false;

            if (leader.Members == null || leader.Members.Count == 0)
                return true;

            var leaderPos = new WoWPoint(leader.X, leader.Y, leader.Z);
            foreach (var m in leader.Members)
            {
                if (!m.IsConnected)
                    continue;
                if (!m.HasTelemetry || m.IsDead || m.IsGhost ||
                    SquadPrePullCrowdControl.CountsAsActiveCombat(m.IsInCombat, m.PrePullCcTargetGuid) ||
                    m.NeedsRest ||
                    (m.NeedsTown && !m.TownTasksComplete && leader.BotMode != SquadBotMode.Dungeon))
                    return false;
                if (m.MapId != leader.MapId)
                    return false;
                float dist = leaderPos.Distance(new WoWPoint(m.X, m.Y, m.Z));
                if (dist > maxPullGatherDistance)
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Pure testable target whitelist for non-tank squadmates to forbid wild pulls.
        /// </summary>
        public static bool IsAllowedDpsTarget(
            ulong unitGuid,
            bool unitInCombat,
            bool targetingMeOrPet,
            bool targetingPartyMember,
            ulong myAggroGuid,
            SquadLeaderState? leader,
            float distanceToTank,
            bool tankAlive)
        {
            return IsAllowedDpsTarget(
                unitGuid,
                unitInCombat,
                targetingMeOrPet,
                targetingPartyMember,
                myAggroGuid,
                leader,
                distanceToTank,
                tankAlive,
                isPriorityTrap: false);
        }

        internal const uint NexusMapId = 576U;
        internal const uint CrystallineFrayerEntry = 26793U;
        internal const uint OrmorokBossEntry = 26794U;
        internal static bool IsNexusFrayer(uint mapId, uint entry) =>
            mapId == NexusMapId && entry == CrystallineFrayerEntry;

        internal static bool IsExcludedNexusFrayer(
            uint mapId,
            uint entry,
            bool inCombat,
            bool targetingSquad,
            bool isSeedPod,
            bool hasEngagedNonFrayerInCombat)
        {
            if (!IsNexusFrayer(mapId, entry))
                return false;
            if (isSeedPod)
                return true;
            bool engagedWithSquad = inCombat || targetingSquad;
            if (!engagedWithSquad)
                return true;
            return hasEngagedNonFrayerInCombat;
        }

        internal static bool IsExcludedNexusFrayer(uint mapId, uint entry) =>
            IsNexusFrayer(mapId, entry);

        public static bool IsExcludedNexusFrayerUnit(WoWUnit? unit)
        {
            if (unit == null)
                return false;
            uint mapId = StyxWoW.Me?.MapId ?? 0U;
            if (!IsNexusFrayer(mapId, unit.Entry))
                return false;
            if (!unit.IsValid || unit.Dead || IsNexusSeedPodUnit(unit))
                return true;

            bool targetingSquad = unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet ||
                (unit.CurrentTargetGuid != 0UL && SquadContext.GetKnownMemberGuids().Contains(unit.CurrentTargetGuid));
            bool inCombat = unit.Combat;
            if (!inCombat && !targetingSquad)
                return true;

            return HasEngagedNonFrayerInCombat(mapId);
        }
        internal const int SeedPodSpellId = 48082;
        internal const string SeedPodAuraName = "Seed Pod";
        internal const uint AnomalusBossEntry = 26763U;
        internal const double RegeneratingFrayerPeelPenalty = 4000.0;
        internal const double RegeneratingFrayerNonPeelPenalty = 16000.0;
        internal const long RegeneratingFrayerPullCooldownMs = 120000L;

        private static readonly HashSet<string> EnemyHealSpellNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "Flash Heal", "Heal", "Lesser Heal", "Greater Heal",
            "Holy Light", "Flash of Light",
            "Healing Wave", "Lesser Healing Wave",
            "Healing Touch", "Regrowth", "Nourish",
            "Chain Heal", "Prayer of Healing",
            "Renew", "Rejuvenation"
        };

        internal const double EnemyHealerDpsBonus = 65000.0;
        internal const double EnemyHealerTankBonus = 14000.0;

        public static bool IsEnemyCastingHealSpell(string? spellName) =>
            !string.IsNullOrEmpty(spellName) && EnemyHealSpellNames.Contains(spellName);

        public static bool IsEnemyHealerUnitName(string? name) =>
            string.Equals(name, "Alliance Cleric", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "Horde Cleric", StringComparison.OrdinalIgnoreCase);

        internal static bool ShouldPrioritizeEnemyHealerForDps(
            bool isBoss,
            bool unitInCombat,
            bool isEnemyHealerUnit,
            bool isCastingHeal) =>
            !isBoss && unitInCombat && (isEnemyHealerUnit || isCastingHeal);

        internal static bool IsEnemyHealerConnectedToSquad(
            bool taggedByMe,
            bool taggedByOther,
            bool targetingSquad,
            bool isLeaderTarget,
            bool currentTargetConnectedToSquad)
        {
            if (targetingSquad || isLeaderTarget)
                return true;
            if (taggedByOther && !taggedByMe)
                return false;
            return taggedByMe || currentTargetConnectedToSquad;
        }

        internal static bool ShouldIncludeEngagedEnemyHealer(
            bool squadEngaged,
            bool isPriorityEnemyHealerAdd,
            bool connectedToSquad,
            float distanceToPlayer,
            float maxDistance = 60f) =>
            squadEngaged && isPriorityEnemyHealerAdd && connectedToSquad && distanceToPlayer <= maxDistance;

        private static bool IsEnemyHealerUnitConnectedToSquad(
            WoWUnit unit,
            HashSet<ulong> memberGuids,
            SquadLeaderState? leader,
            bool squadEngaged)
        {
            ulong unitTargetGuid = unit.CurrentTargetGuid;
            bool targetingSquad = unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet ||
                (unitTargetGuid != 0 && memberGuids.Contains(unitTargetGuid));
            bool isLeaderTarget = leader != null &&
                (unit.Guid == leader.FocusTargetGuid ||
                 (leader.SecondaryTargetGuid != 0 && unit.Guid == leader.SecondaryTargetGuid));
            bool taggedByMe = unit.TaggedByMe;
            bool taggedByOther = unit.TaggedByOther;
            bool currentTargetConnected = false;

            if (!targetingSquad && !isLeaderTarget && !(taggedByOther && !taggedByMe) && !taggedByMe &&
                unitTargetGuid != 0 && unitTargetGuid != unit.Guid)
            {
                WoWUnit? healTarget = unit.CurrentTarget;
                if (healTarget != null && healTarget.IsValid && !healTarget.Dead && healTarget.Combat)
                {
                    ulong healTargetTargetGuid = healTarget.CurrentTargetGuid;
                    bool healTargetTargetingSquad = healTarget.IsTargetingMyPartyMember || healTarget.IsTargetingMeOrPet ||
                        (healTargetTargetGuid != 0 && memberGuids.Contains(healTargetTargetGuid));
                    bool healTargetIsLeaderTarget = leader != null &&
                        (healTarget.Guid == leader.FocusTargetGuid ||
                         (leader.SecondaryTargetGuid != 0 && healTarget.Guid == leader.SecondaryTargetGuid));
                    currentTargetConnected = IsEnemyHealerConnectedToSquad(
                        healTarget.TaggedByMe,
                        healTarget.TaggedByOther,
                        healTargetTargetingSquad,
                        healTargetIsLeaderTarget,
                        IsBossOrTrapEngagedWithSquad(healTarget, squadEngaged));
                }
            }

            return IsEnemyHealerConnectedToSquad(
                taggedByMe,
                taggedByOther,
                targetingSquad,
                isLeaderTarget,
                currentTargetConnected);
        }

        internal static bool ShouldPrioritizeEnemyHealerForTank(
            bool isBoss,
            bool unitInCombat,
            bool isEnemyHealerUnit,
            bool isCastingHeal,
            float distanceToTank,
            bool tankInCombat) =>
            ShouldPrioritizeEnemyHealerForTank(
                isBoss,
                unitInCombat,
                isEnemyHealerUnit,
                isCastingHeal,
                distanceToTank,
                tankInCombat,
                isCurrentFocus: false);

        internal static bool ShouldPrioritizeEnemyHealerForTank(
            bool isBoss,
            bool unitInCombat,
            bool isEnemyHealerUnit,
            bool isCastingHeal,
            float distanceToTank,
            bool tankInCombat,
            bool isCurrentFocus)
        {
            if (isBoss || !unitInCombat)
                return false;

            if (isCurrentFocus && (isEnemyHealerUnit || isCastingHeal))
                return distanceToTank <= 36f;

            return distanceToTank <= 28f &&
                   (isCastingHeal || (isEnemyHealerUnit && (distanceToTank <= 22f || !tankInCombat)));
        }

        public static bool IsPriorityEnemyHealerAddUnit(WoWUnit? unit)
        {
            if (unit == null || !unit.IsValid || unit.Dead || !unit.Combat ||
                !unit.Attackable || unit.IsFriendly || unit.IsPlayer || unit.IsPet ||
                unit.ControllingPlayer != null || SquadDungeonService.IsKnownBossUnit(unit))
                return false;

            if (SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit))
                return false;

            return IsEnemyHealerUnitName(unit.Name) ||
                   IsEnemyCastingHealSpell(unit.CurrentCastingSpell?.Name);
        }

        internal static bool IsPriorityEncounterTrap(uint entry) => entry == 23965U || entry == 26918U || entry == 28619U;

        public static bool IsPriorityEncounterTrapUnit(WoWUnit? unit) =>
            unit != null && unit.IsValid && !unit.Dead && IsPriorityEncounterTrap(unit.Entry);

        internal static bool IsVioletHoldPrisonBossEntry(uint entry) =>
            entry is 29315U or 29395U or 29316U or 29313U or 29266U or 29312U or 29314U;

        private static readonly object VioletHoldCellCacheLock = new();
        private static long _violetHoldCellDoorsCachedAtMs = -1000L;
        private static List<(uint Entry, WoWPoint Location, WoWGameObjectState State)> _violetHoldCellDoorsCache = new();
        private const long VioletHoldBossDiagUnchangedIntervalMs = 60000L;
        private static readonly Dictionary<ulong, (long LastLogMs, bool Locked, bool NonAttackable, bool Attackable, WoWGameObjectState CellState, bool Combat)> VioletHoldBossDiagStates = new();

        internal static bool IsLockedVioletHoldBoss(
            uint mapId,
            uint entry,
            bool combat,
            bool targetingParty,
            bool targetingMeOrPet,
            ulong currentTargetGuid,
            bool taggedByMe,
            bool isNonAttackable = false,
            bool canSelect = true,
            bool attackable = true,
            bool hasAnyCellDoorNearby = false,
            bool nearestCellDoorWithinRange = false,
            bool nearestCellDoorOpen = false)
        {
            if (mapId != VioletHoldMapId || !IsVioletHoldPrisonBossEntry(entry))
                return false;
            if (combat || targetingParty || targetingMeOrPet || currentTargetGuid != 0UL || taggedByMe)
                return false;
            if (isNonAttackable || !canSelect || !attackable)
                return true;
            if (hasAnyCellDoorNearby)
                return nearestCellDoorWithinRange && !nearestCellDoorOpen;
            return true;
        }

        internal static bool IsVioletHoldPortalUnit(uint mapId, uint entry) =>
            mapId == VioletHoldMapId && entry is 30893U or 30695U or 30660U;

        internal static bool ShouldPrioritizeVioletHoldPortalMob(
            uint mapId,
            uint entry,
            bool unitCombat,
            bool squadInCombat) =>
            IsVioletHoldPortalUnit(mapId, entry) && (unitCombat || squadInCombat);

        internal static bool ShouldBypassIdleHostileSafetyForVioletHoldPortal(
            uint mapId,
            uint anchorEntry,
            string source) =>
            mapId == VioletHoldMapId &&
            IsVioletHoldPortalUnit(mapId, anchorEntry) &&
            (string.Equals(source, "pull-approach", StringComparison.Ordinal) ||
             string.Equals(source, "combat", StringComparison.Ordinal) ||
             string.Equals(source, "combat-melee", StringComparison.Ordinal));

        private static WoWUnit? ResolveTankCombatMoveAnchor(LocalPlayer me, ulong excludedGuid, string source)
        {
            ulong anchorGuid = excludedGuid;
            if (anchorGuid == 0UL && string.Equals(source, "combat", StringComparison.Ordinal))
            {
                anchorGuid = SquadContext.GetLeaderStateSnapshot()?.FocusTargetGuid ?? 0UL;
                if (anchorGuid == 0UL)
                    anchorGuid = me.CurrentTargetGuid;
            }
            return anchorGuid != 0UL ? ObjectManager.GetObjectByGuid<WoWUnit>(anchorGuid) : null;
        }

        public static bool IsVioletHoldPriorityUnit(WoWUnit? unit) =>
            unit != null &&
            unit.IsValid &&
            !unit.Dead &&
            IsVioletHoldPortalUnit(StyxWoW.Me?.MapId ?? 0U, unit.Entry);

        internal static bool IsIchoronDrained(uint mapId, uint entry, bool hasDrainedAura) =>
            mapId == VioletHoldMapId && entry == IchoronBossEntry && hasDrainedAura;

        public static bool IsIchoronDrainedUnit(WoWUnit? unit) =>
            unit != null &&
            unit.IsValid &&
            IsIchoronDrained(
                StyxWoW.Me?.MapId ?? 0U,
                unit.Entry,
                unit.HasAura(IchoronDrainedSpellId) || unit.HasAura("Drained"));

        internal static bool ShouldPrioritizeIchorGlobule(uint mapId, uint entry, bool unitCombat, bool squadInCombat) =>
            mapId == VioletHoldMapId && entry == IchorGlobuleEntry && (unitCombat || squadInCombat);

        public static bool IsIchorGlobulePriorityUnit(WoWUnit? unit) =>
            unit != null &&
            unit.IsValid &&
            !unit.Dead &&
            ShouldPrioritizeIchorGlobule(
                StyxWoW.Me?.MapId ?? 0U,
                unit.Entry,
                unit.Combat,
                StyxWoW.Me?.Combat == true || SquadContext.GetLeaderStateSnapshot()?.InCombat == true);

        internal static bool IsDesignatedVioletHoldCrystalClicker(
            SquadRole localRole,
            string? localName,
            SquadLeaderState? leader,
            uint localMapId = VioletHoldMapId)
        {
            if (localRole is not (SquadRole.DpsRanged or SquadRole.DpsMelee or SquadRole.HybridOffHeal))
                return false;
            if (string.IsNullOrEmpty(localName) || leader?.Members == null || leader.Members.Count == 0)
                return leader?.Members == null || leader.Members.Count == 0;

            var eligible = leader.Members
                .Where(m => m != null && m.IsConnected && !m.IsDead && !m.IsGhost &&
                            (!leader.HasValidMap || m.MapId == localMapId) &&
                            m.Role is SquadRole.DpsRanged or SquadRole.DpsMelee)
                .OrderBy(m => m.CharacterName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(m => m.Guid)
                .ToList();

            if (eligible.Count == 0)
            {
                eligible = leader.Members
                    .Where(m => m != null && m.IsConnected && !m.IsDead && !m.IsGhost &&
                                (!leader.HasValidMap || m.MapId == localMapId) &&
                                m.Role == SquadRole.HybridOffHeal)
                    .OrderBy(m => m.CharacterName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(m => m.Guid)
                    .ToList();
            }

            if (eligible.Count == 0)
                return false;

            return string.Equals(eligible[0].CharacterName, localName, StringComparison.OrdinalIgnoreCase);
        }

        public static bool ShouldTriggerVioletHoldCrystal(
            bool isDesignatedClicker,
            bool isDrained,
            bool clickedThisDrainedPhase,
            long lastAttemptMs,
            long nowMs,
            long cooldownMs = VioletHoldCrystalCooldownMs) =>
            isDesignatedClicker &&
            isDrained &&
            !clickedThisDrainedPhase &&
            (lastAttemptMs == 0L || nowMs - lastAttemptMs >= cooldownMs);

        public static bool CanLocalPlayerUseVioletHoldCrystal()
        {
            var me = StyxWoW.Me;
            if (me == null || !me.IsValid || !me.IsAlive || me.MapId != VioletHoldMapId)
                return false;
            if (me.IsTank() || me.IsHealer())
                return false;
            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            var leader = SquadContext.GetLeaderStateSnapshot();
            return IsDesignatedVioletHoldCrystalClicker(settings.Role, me.Name, leader, me.MapId);
        }

        public const uint VioletHoldXevozzEntry = 29266U;
        public const uint VioletHoldEtherealSphereEntry = 29271U;
        public const int VioletHoldArcaneBuffetNormalSpellId = 54226;
        public const int VioletHoldArcaneBuffetHeroicSpellId = 59485;
        public const float XevozzSphereTriggerRadius = 18f;
        public const float XevozzSphereAvoidRadius = 16f;
        public const float XevozzRangedMaxTankDistance = 28f;
        public const float XevozzWaypointPrecision = 5f;
        public const float XevozzAnchorPrecision = 6f;
        public const long XevozzMinHoldAfterArrivalMs = 2000L;
        public const long XevozzTankMoveLeaseMs = 500L;
        private static long _xevozzTankMoveUntilMs;

        public static void MarkXevozzTankMoveActive(long nowMs) =>
            _xevozzTankMoveUntilMs = nowMs + XevozzTankMoveLeaseMs;

        public static void ClearXevozzTankMoveActive() =>
            _xevozzTankMoveUntilMs = 0L;

        internal static bool IsXevozzTankMoveActive(uint mapId, long nowMs) =>
            mapId == VioletHoldMapId && nowMs < _xevozzTankMoveUntilMs;

        public static readonly WoWPoint[] XevozzKiteWaypoints =
        {
            new(1915.66f, 818.90f, 39.44f),
            new(1922.25f, 819.63f, 43.21f),
            new(1928.23f, 813.63f, 50.52f),
            new(1933.41f, 809.48f, 52.41f),
            new(1937.88f, 793.63f, 52.41f),
            new(1935.46f, 779.48f, 52.41f),
            new(1930.77f, 763.38f, 51.49f),
            new(1919.13f, 760.30f, 50.40f),
            new(1895.80f, 753.40f, 47.70f)
        };

        internal static bool IsArcaneBuffetMatch(uint mapId, bool hasNormalId, bool hasHeroicId, bool hasName) =>
            hasNormalId || hasHeroicId || (mapId == VioletHoldMapId && hasName);

        public static bool HasArcaneBuffetAura(WoWUnit? unit, uint mapId)
        {
            if (unit == null || !unit.IsValid)
                return false;
            return IsArcaneBuffetMatch(
                mapId,
                unit.HasAura(VioletHoldArcaneBuffetNormalSpellId),
                unit.HasAura(VioletHoldArcaneBuffetHeroicSpellId),
                mapId == VioletHoldMapId && unit.HasAura("Arcane Buffet"));
        }

        public static bool PrepareXevozzCastStop(bool isCasting, long nowMs, System.Action stopCast, ref long lastStopRequestMs)
        {
            if (!isCasting)
            {
                lastStopRequestMs = 0L;
                return true;
            }
            if (lastStopRequestMs == 0L || nowMs < lastStopRequestMs || nowMs - lastStopRequestMs >= 250L)
            {
                lastStopRequestMs = nowMs;
                stopCast();
            }
            return false;
        }

        public sealed class XevozzKiteTracker
        {
            private int _targetAnchorIndex;
            private int _waypointIndex;
            private bool _isKiting;
            private bool _hasArrivedAtAnchor;
            private long _arrivedAtMs;
            private readonly HashSet<ulong> _seenSphereGuids = new();

            public int TargetAnchorIndex => _targetAnchorIndex;
            public int WaypointIndex => _waypointIndex;
            public bool IsKiting => _isKiting;

            public void Reset()
            {
                _targetAnchorIndex = 0;
                _waypointIndex = 0;
                _isKiting = false;
                _hasArrivedAtAnchor = false;
                _arrivedAtMs = 0L;
                _seenSphereGuids.Clear();
            }

            public bool TryUpdateTankTarget(
                WoWPoint tankLocation,
                IReadOnlyList<(ulong Guid, WoWPoint Location)> spheres,
                long nowMs,
                out WoWPoint destination,
                out bool isKiting,
                out bool skipRadialAvoidance)
            {
                int lastIndex = XevozzKiteWaypoints.Length - 1;

                if (_isKiting)
                {
                    int dir = _targetAnchorIndex > _waypointIndex ? 1 : -1;
                    int nearestIdx = FindNearestXevozzWaypointIndex(tankLocation);
                    if ((nearestIdx - _waypointIndex) * dir > 0 && (nearestIdx - _targetAnchorIndex) * dir <= 0)
                        _waypointIndex = nearestIdx;
                    while (_waypointIndex != _targetAnchorIndex &&
                           tankLocation.Distance(XevozzKiteWaypoints[_waypointIndex]) <= XevozzWaypointPrecision)
                    {
                        _waypointIndex += dir;
                    }

                    if (_waypointIndex == _targetAnchorIndex &&
                        tankLocation.Distance(XevozzKiteWaypoints[_targetAnchorIndex]) <= XevozzAnchorPrecision)
                    {
                        _isKiting = false;
                        _hasArrivedAtAnchor = true;
                        _arrivedAtMs = nowMs;
                        RecordSphereGuids(spheres);
                        destination = XevozzKiteWaypoints[_targetAnchorIndex];
                        isKiting = false;
                        skipRadialAvoidance = false;
                        return false;
                    }

                    destination = XevozzKiteWaypoints[_waypointIndex];
                    isKiting = true;
                    skipRadialAvoidance = true;
                    return true;
                }

                float distToAnchor = tankLocation.Distance(XevozzKiteWaypoints[_targetAnchorIndex]);
                if (!_hasArrivedAtAnchor)
                {
                    if (distToAnchor > XevozzAnchorPrecision)
                    {
                        destination = XevozzKiteWaypoints[_targetAnchorIndex];
                        isKiting = false;
                        skipRadialAvoidance = true;
                        return true;
                    }

                    _hasArrivedAtAnchor = true;
                    _arrivedAtMs = nowMs;
                    RecordSphereGuids(spheres);
                    if (!HasSphereWithin(tankLocation, spheres, 12f))
                    {
                        destination = XevozzKiteWaypoints[_targetAnchorIndex];
                        isKiting = false;
                        skipRadialAvoidance = false;
                        return false;
                    }
                }

                bool newSphereSeen = false;
                bool closeSphere = false;
                for (int i = 0; i < spheres.Count; i++)
                {
                    if (!_seenSphereGuids.Contains(spheres[i].Guid))
                        newSphereSeen = true;
                    if (tankLocation.Distance(spheres[i].Location) < XevozzSphereTriggerRadius)
                        closeSphere = true;
                }

                bool holdElapsed = nowMs < _arrivedAtMs || nowMs - _arrivedAtMs >= XevozzMinHoldAfterArrivalMs;
                bool veryCloseSphere = HasSphereWithin(tankLocation, spheres, 12f);
                if (newSphereSeen || veryCloseSphere || (holdElapsed && closeSphere))
                {
                    int currentAnchor = _targetAnchorIndex;
                    _targetAnchorIndex = currentAnchor == 0 ? lastIndex : 0;
                    _waypointIndex = currentAnchor + (_targetAnchorIndex > currentAnchor ? 1 : -1);
                    _isKiting = true;
                    destination = XevozzKiteWaypoints[_waypointIndex];
                    isKiting = true;
                    skipRadialAvoidance = true;
                    return true;
                }

                if (distToAnchor > XevozzAnchorPrecision)
                {
                    destination = XevozzKiteWaypoints[_targetAnchorIndex];
                    isKiting = false;
                    skipRadialAvoidance = true;
                    return true;
                }

                destination = XevozzKiteWaypoints[_targetAnchorIndex];
                isKiting = false;
                skipRadialAvoidance = false;
                return false;
            }

            public bool TryHandleMoveFailure()
            {
                if (!_isKiting || _waypointIndex == _targetAnchorIndex)
                    return false;
                _waypointIndex += _targetAnchorIndex > _waypointIndex ? 1 : -1;
                return true;
            }

            private void RecordSphereGuids(IReadOnlyList<(ulong Guid, WoWPoint Location)> spheres)
            {
                _seenSphereGuids.Clear();
                for (int i = 0; i < spheres.Count; i++)
                    _seenSphereGuids.Add(spheres[i].Guid);
            }

            private static bool HasSphereWithin(
                WoWPoint location,
                IReadOnlyList<(ulong Guid, WoWPoint Location)> spheres,
                float radius)
            {
                float radiusSqr = radius * radius;
                for (int i = 0; i < spheres.Count; i++)
                {
                    if (location.DistanceSqr(spheres[i].Location) < radiusSqr)
                        return true;
                }
                return false;
            }
        }

        private static int FindNearestXevozzWaypointIndex(WoWPoint location)
        {
            int bestIdx = 0;
            float bestDistSqr = float.MaxValue;
            for (int i = 0; i < XevozzKiteWaypoints.Length; i++)
            {
                float distSqr = location.DistanceSqr(XevozzKiteWaypoints[i]);
                if (distSqr < bestDistSqr)
                {
                    bestDistSqr = distSqr;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        private static float GetMinDistanceToPoints(WoWPoint location, IReadOnlyList<WoWPoint> points)
        {
            float min = float.MaxValue;
            for (int i = 0; i < points.Count; i++)
            {
                float d = location.Distance(points[i]);
                if (d < min)
                    min = d;
            }
            return min;
        }

        public static bool IsXevozzPathSafeFromSpheres(
            WoWPoint from,
            IReadOnlyList<WoWPoint> path,
            IReadOnlyList<WoWPoint> sphereLocations) =>
            sphereLocations.Count == 0 || IsTankChasePathSafe(from, path, sphereLocations, XevozzSphereAvoidRadius);

        private static bool TryPickSafeXevozzRecoveryWaypoint(
            WoWPoint meLocation,
            WoWPoint tankLocation,
            int tankIdx,
            IReadOnlyList<WoWPoint> sphereLocations,
            float maxTankDistance,
            out WoWPoint destination)
        {
            int bestIdx = -1;
            int bestTankStepDist = int.MaxValue;
            float bestMeDistSqr = float.MaxValue;

            for (int i = 0; i < XevozzKiteWaypoints.Length; i++)
            {
                WoWPoint wp = XevozzKiteWaypoints[i];
                if (wp.Distance(tankLocation) > maxTankDistance)
                    continue;
                if (GetMinDistanceToPoints(wp, sphereLocations) < XevozzSphereAvoidRadius + 0.5f)
                    continue;
                int tankStepDist = Math.Abs(i - tankIdx);
                float meDistSqr = meLocation.DistanceSqr(wp);
                if (bestIdx < 0 || tankStepDist < bestTankStepDist || (tankStepDist == bestTankStepDist && meDistSqr < bestMeDistSqr))
                {
                    bestIdx = i;
                    bestTankStepDist = tankStepDist;
                    bestMeDistSqr = meDistSqr;
                }
            }

            if (bestIdx >= 0)
            {
                destination = XevozzKiteWaypoints[bestIdx];
                return true;
            }
            destination = WoWPoint.Zero;
            return false;
        }

        private static bool TryPickSafeXevozzEscapeWaypoint(
            WoWPoint meLocation,
            WoWPoint tankLocation,
            int meIdx,
            int preferredDir,
            IReadOnlyList<WoWPoint> sphereLocations,
            float currentClosestSphereDist,
            float maxTankDistance,
            out WoWPoint destination)
        {
            int bestIdx = -1;
            bool bestFullySafe = false;
            int bestDirMatch = -1;
            float bestMinSphereDist = currentClosestSphereDist + 1f;
            int bestStepDist = int.MaxValue;

            for (int i = 0; i < XevozzKiteWaypoints.Length; i++)
            {
                WoWPoint wp = XevozzKiteWaypoints[i];
                if (wp.Distance(tankLocation) > maxTankDistance)
                    continue;
                if (meLocation.Distance(wp) < 2f)
                    continue;
                float minSphereDist = GetMinDistanceToPoints(wp, sphereLocations);
                bool fullySafe = minSphereDist >= XevozzSphereAvoidRadius + 0.5f;
                if (!fullySafe && minSphereDist <= currentClosestSphereDist + 1f)
                    continue;

                int dirMatch = (i - meIdx) * preferredDir > 0 ? 1 : 0;
                int stepDist = Math.Abs(i - meIdx);
                bool better = bestIdx < 0 ||
                    (fullySafe && !bestFullySafe) ||
                    (fullySafe == bestFullySafe && dirMatch > bestDirMatch) ||
                    (fullySafe == bestFullySafe && dirMatch == bestDirMatch &&
                     ((fullySafe && stepDist < bestStepDist) || (!fullySafe && minSphereDist > bestMinSphereDist)));
                if (better)
                {
                    bestIdx = i;
                    bestFullySafe = fullySafe;
                    bestDirMatch = dirMatch;
                    bestMinSphereDist = minSphereDist;
                    bestStepDist = stepDist;
                }
            }

            if (bestIdx >= 0)
            {
                destination = XevozzKiteWaypoints[bestIdx];
                return true;
            }
            destination = WoWPoint.Zero;
            return false;
        }

        public static bool TrySelectXevozzRangedDestination(
            bool isHealer,
            bool isMeleeDps,
            WoWPoint meLocation,
            WoWPoint tankLocation,
            bool hasTankLos,
            IReadOnlyList<WoWPoint> sphereLocations,
            out WoWPoint destination,
            out bool urgentSphereEscape)
        {
            int lastIndex = XevozzKiteWaypoints.Length - 1;
            int meIdx = FindNearestXevozzWaypointIndex(meLocation);
            int tankIdx = FindNearestXevozzWaypointIndex(tankLocation);

            bool hasSphere = sphereLocations.Count > 0;
            float closestSphereDist = float.MaxValue;
            int closestSphereIdx = tankIdx;
            for (int i = 0; i < sphereLocations.Count; i++)
            {
                float d = meLocation.Distance(sphereLocations[i]);
                if (d < closestSphereDist)
                {
                    closestSphereDist = d;
                    closestSphereIdx = FindNearestXevozzWaypointIndex(sphereLocations[i]);
                }
            }

            if (hasSphere && closestSphereDist < XevozzSphereAvoidRadius)
            {
                urgentSphereEscape = true;
                int escapeDir = closestSphereIdx <= meIdx ? 1 : -1;
                if (TryPickSafeXevozzEscapeWaypoint(meLocation, tankLocation, meIdx, escapeDir, sphereLocations, closestSphereDist, XevozzRangedMaxTankDistance, out destination) ||
                    TryPickSafeXevozzEscapeWaypoint(meLocation, tankLocation, meIdx, escapeDir, sphereLocations, closestSphereDist, 34f, out destination))
                {
                    return true;
                }
                destination = WoWPoint.Zero;
                return false;
            }

            urgentSphereEscape = false;
            if (isMeleeDps)
            {
                destination = WoWPoint.Zero;
                return false;
            }
            int aheadDir = hasSphere
                ? (closestSphereIdx <= tankIdx ? 1 : -1)
                : (tankIdx <= XevozzKiteWaypoints.Length / 2 ? 1 : -1);

            int targetIdx = tankIdx;
            for (int step = 1; step <= 2; step++)
            {
                int candidateIdx = tankIdx + aheadDir * step;
                if (candidateIdx < 0 || candidateIdx > lastIndex)
                    break;
                WoWPoint candidate = XevozzKiteWaypoints[candidateIdx];
                if (candidate.Distance(tankLocation) <= XevozzRangedMaxTankDistance &&
                    GetMinDistanceToPoints(candidate, sphereLocations) >= XevozzSphereAvoidRadius + 0.5f)
                {
                    targetIdx = candidateIdx;
                }
                else
                {
                    break;
                }
            }

            WoWPoint targetWp = XevozzKiteWaypoints[targetIdx];
            float distToTank = meLocation.Distance(tankLocation);
            bool outOfRangeOrLos = distToTank > XevozzRangedMaxTankDistance || !hasTankLos;
            bool onTrailingSide = hasSphere && (closestSphereIdx <= tankIdx ? meIdx < tankIdx : meIdx > tankIdx);
            bool targetSafe = GetMinDistanceToPoints(targetWp, sphereLocations) >= XevozzSphereAvoidRadius + 0.5f;

            if (!targetSafe)
            {
                if (!outOfRangeOrLos)
                {
                    destination = WoWPoint.Zero;
                    return false;
                }
                if (TryPickSafeXevozzRecoveryWaypoint(meLocation, tankLocation, tankIdx, sphereLocations, XevozzRangedMaxTankDistance, out destination) ||
                    TryPickSafeXevozzRecoveryWaypoint(meLocation, tankLocation, tankIdx, sphereLocations, 34f, out destination))
                {
                    return meLocation.Distance(destination) > 2.5f;
                }
                urgentSphereEscape = hasSphere;
                destination = WoWPoint.Zero;
                return false;
            }

            if (!hasTankLos &&
                !onTrailingSide &&
                GetMinDistanceToPoints(tankLocation, sphereLocations) >= XevozzSphereAvoidRadius + 0.5f)
            {
                destination = tankLocation;
                return meLocation.Distance(destination) > 2.5f;
            }

            if (isHealer)
            {
                if (!outOfRangeOrLos && !(onTrailingSide && closestSphereDist < 24f))
                {
                    destination = WoWPoint.Zero;
                    return false;
                }
                destination = targetWp;
                return meLocation.Distance(destination) > 2.5f;
            }

            if (!outOfRangeOrLos && !onTrailingSide && meLocation.Distance(targetWp) <= 8f)
            {
                destination = WoWPoint.Zero;
                return false;
            }

            destination = targetWp;
            return meLocation.Distance(destination) > 2.5f;
        }

        internal static bool IsVioletHoldCellDoorEntry(uint entry) =>
            entry is 191556U or 191562U or 191563U or 191564U or 191565U or 191566U or 191606U or 191722U;

        internal static bool IsCellDoorForVioletHoldBoss(uint bossEntry, uint doorEntry) =>
            bossEntry switch
            {
                29266U => doorEntry == 191556U,
                29312U => doorEntry == 191566U,
                29313U => doorEntry == 191722U,
                29314U => doorEntry == 191565U,
                29315U => doorEntry == 191564U,
                29395U => doorEntry is 191562U or 191563U,
                29316U => doorEntry == 191606U,
                _ => false
            };

        internal static bool IsVioletHoldCellDoor(uint entry, WoWGameObjectType subType, string? name) =>
            subType == WoWGameObjectType.Door &&
            (IsVioletHoldCellDoorEntry(entry) ||
             string.Equals(name, "Cell", StringComparison.OrdinalIgnoreCase));

        private static List<(uint Entry, WoWPoint Location, WoWGameObjectState State)> GetVioletHoldCellDoors(long nowMs)
        {
            lock (VioletHoldCellCacheLock)
            {
                if (_violetHoldCellDoorsCachedAtMs >= 0L && nowMs - _violetHoldCellDoorsCachedAtMs < 500L)
                    return _violetHoldCellDoorsCache;

                var doors = new List<(uint Entry, WoWPoint Location, WoWGameObjectState State)>();
                foreach (var go in ObjectManager.GetObjectsOfType<WoWGameObject>())
                {
                    if (go != null && go.IsValid)
                    {
                        uint entry = go.Entry;
                        WoWGameObjectType subType = go.SubType;
                        if (IsVioletHoldCellDoor(
                                entry,
                                subType,
                                subType == WoWGameObjectType.Door && !IsVioletHoldCellDoorEntry(entry) ? go.Name : null))
                        {
                            doors.Add((entry, go.Location, go.State));
                        }
                    }
                }
                _violetHoldCellDoorsCache = doors;
                _violetHoldCellDoorsCachedAtMs = nowMs;
                return doors;
            }
        }

        internal static bool EvaluateVioletHoldBossCellDoors(
            uint bossEntry,
            WoWPoint unitLoc,
            IReadOnlyList<(uint Entry, WoWPoint Location, WoWGameObjectState State)> doors,
            out bool ownDoorFound,
            out uint nearestCellEntry,
            out WoWGameObjectState nearestCellState,
            out float nearestCellDist,
            out bool nearestCellDoorWithinRange,
            out bool nearestCellDoorOpen)
        {
            bool hasAnyCellDoorNearby = false;
            ownDoorFound = false;
            nearestCellEntry = 0U;
            nearestCellState = WoWGameObjectState.Ready;
            nearestCellDist = float.MaxValue;
            nearestCellDoorWithinRange = false;
            nearestCellDoorOpen = false;

            foreach (var door in doors)
            {
                float dist = door.Location.Distance(unitLoc);
                if (dist <= 100f)
                    hasAnyCellDoorNearby = true;
                if (!IsCellDoorForVioletHoldBoss(bossEntry, door.Entry))
                    continue;
                ownDoorFound = true;
                if (dist < nearestCellDist)
                {
                    nearestCellDist = dist;
                    nearestCellEntry = door.Entry;
                    nearestCellState = door.State;
                }
            }

            if (hasAnyCellDoorNearby && ownDoorFound && nearestCellDist <= 25f)
            {
                nearestCellDoorWithinRange = true;
                nearestCellDoorOpen = nearestCellState == WoWGameObjectState.Active;
            }

            return hasAnyCellDoorNearby;
        }

        public static bool IsLockedVioletHoldBossUnit(WoWUnit? unit)
        {
            if (unit == null || !unit.IsValid)
                return false;
            uint mapId = StyxWoW.Me?.MapId ?? 0U;
            if (mapId != VioletHoldMapId || !IsVioletHoldPrisonBossEntry(unit.Entry))
                return false;

            bool combat = unit.Combat;
            bool targetingParty = unit.IsTargetingMyPartyMember;
            bool targetingMeOrPet = unit.IsTargetingMeOrPet;
            ulong currentTargetGuid = unit.CurrentTargetGuid;
            bool taggedByMe = unit.TaggedByMe;
            bool isNonAttackable = unit.IsNonAttackable;
            bool canSelect = unit.CanSelect;
            bool attackable = unit.Attackable;

            bool hasAnyCellDoorNearby = false;
            bool ownDoorFound = false;
            bool nearestCellDoorWithinRange = false;
            bool nearestCellDoorOpen = false;
            uint nearestCellEntry = 0U;
            WoWGameObjectState nearestCellState = WoWGameObjectState.Ready;
            float nearestCellDist = float.MaxValue;

            long nowMs = Environment.TickCount64;
            if (!combat && !targetingParty && !targetingMeOrPet && currentTargetGuid == 0UL && !taggedByMe)
            {
                var doors = GetVioletHoldCellDoors(nowMs);
                hasAnyCellDoorNearby = EvaluateVioletHoldBossCellDoors(
                    unit.Entry,
                    unit.Location,
                    doors,
                    out ownDoorFound,
                    out nearestCellEntry,
                    out nearestCellState,
                    out nearestCellDist,
                    out nearestCellDoorWithinRange,
                    out nearestCellDoorOpen);
            }

            bool locked = IsLockedVioletHoldBoss(
                mapId,
                unit.Entry,
                combat,
                targetingParty,
                targetingMeOrPet,
                currentTargetGuid,
                taggedByMe,
                isNonAttackable,
                canSelect,
                attackable,
                hasAnyCellDoorNearby,
                nearestCellDoorWithinRange,
                nearestCellDoorOpen);

            lock (VioletHoldCellCacheLock)
            {
                bool hasPrev = VioletHoldBossDiagStates.TryGetValue(unit.Guid, out var prev);
                bool stateChanged = !hasPrev ||
                    prev.Locked != locked ||
                    prev.NonAttackable != isNonAttackable ||
                    prev.Attackable != attackable ||
                    prev.CellState != nearestCellState ||
                    prev.Combat != combat;
                if (stateChanged || nowMs - prev.LastLogMs >= VioletHoldBossDiagUnchangedIntervalMs)
                {
                    VioletHoldBossDiagStates[unit.Guid] = (nowMs, locked, isNonAttackable, attackable, nearestCellState, combat);
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                        "[Violet Hold Boss] entry={0} name={1} pos={2} combat={3} uFlags=0x{4:X} nonAttackable={5} canSelect={6} attackable={7} cellEntry={8} cellState={9} cellDist={10:F1} ownDoor={11} locked={12}",
                        unit.Entry, unit.Name, unit.Location, combat, (uint)unit.UFlags,
                        isNonAttackable, canSelect, attackable, nearestCellEntry, nearestCellState,
                        nearestCellDist < float.MaxValue ? nearestCellDist : -1f, ownDoorFound, locked));
                }
            }

            return locked;
        }

        internal static bool IsRegeneratingNexusFrayer(uint mapId, uint entry, bool ormorokDead) =>
            mapId == NexusMapId && entry == CrystallineFrayerEntry && !ormorokDead;

        public static bool IsRegeneratingNexusFrayerUnit(WoWUnit? unit) =>
            unit != null &&
            unit.IsValid &&
            !unit.Dead &&
            IsRegeneratingNexusFrayer(
                StyxWoW.Me?.MapId ?? 0U,
                unit.Entry,
                global::Bots.DungeonBuddy.BossManager.IsBossDead(OrmorokBossEntry));

        public static bool IsNexusSeedPodUnit(WoWUnit? unit) =>
            unit != null &&
            unit.IsValid &&
            unit.Entry == CrystallineFrayerEntry &&
            (unit.HasAura(SeedPodSpellId) || unit.HasAura(SeedPodAuraName) || unit.IsNonAttackable);

        private static bool IsHallsOfStoneTribunalStatue(WoWUnit unit) =>
            StyxWoW.Me?.MapId == HallsOfStoneMapId &&
            (string.Equals(unit.Name, "Kaddrak", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(unit.Name, "Marnak", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(unit.Name, "Abedneum", StringComparison.OrdinalIgnoreCase));

        public static bool IsUnitTemporarilyUnattackable(WoWUnit? unit) =>
            unit != null &&
            unit.IsValid &&
            (IsNexusSeedPodUnit(unit) ||
             IsHallsOfStoneTribunalStatue(unit) ||
             IsLockedVioletHoldBossUnit(unit) ||
             IsIchoronDrainedUnit(unit) ||
             (unit.Entry == AnomalusBossEntry && unit.HasAura("Rift Shield")) ||
             unit.HasAuraWithMechanic(WoWSpellMechanic.Banished) ||
             unit.HasAura("Banish") ||
             unit.HasAura("Cyclone"));

        public static bool HasTemporarySpellImmunityAura(WoWUnit? unit) =>
            unit != null &&
            unit.IsValid &&
            (IsUnitTemporarilyUnattackable(unit) ||
             unit.HasAura("Divine Shield") ||
             unit.HasAura("Ice Block"));

        internal static bool ShouldSkipRegeneratingNexusFrayerForTrashOrPull(
            bool isRegeneratingFrayer,
            bool inCombat,
            bool targetingSquad) =>
            isRegeneratingFrayer && !inCombat && !targetingSquad;

        public static bool ShouldSkipRegeneratingNexusFrayerUnit(WoWUnit? unit) =>
            unit != null &&
            unit.IsValid &&
            ShouldSkipRegeneratingNexusFrayerForTrashOrPull(
                IsRegeneratingNexusFrayerUnit(unit),
                unit.Combat,
                unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet);

        internal static bool ShouldExcludeIdleUnitFromTankMoveSafety(string source, bool isRegeneratingFrayer) =>
            (string.Equals(source, "advance", StringComparison.Ordinal) ||
             string.Equals(source, "follow", StringComparison.Ordinal)) &&
            isRegeneratingFrayer;

        public static bool IsEngagedNonFrayerUnit(WoWUnit? unit, uint mapId)
        {
            if (unit == null || !unit.IsValid || unit.Dead || !unit.CanSelect || !unit.Attackable ||
                IsNexusFrayer(mapId, unit.Entry))
                return false;
            if (unit.IsFriendly || unit.IsPlayer || unit.IsPet || unit.IsCritter || unit.IsNonCombatPet ||
                unit.ControllingPlayer != null)
                return false;
            bool ormorokDead = mapId != NexusMapId ||
                               global::Bots.DungeonBuddy.BossManager.IsBossDead(OrmorokBossEntry);
            if (IsRegeneratingNexusFrayer(mapId, unit.Entry, ormorokDead))
                return false;
            if (IsUnitTemporarilyUnattackable(unit) || SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit))
                return false;
            if (unit.Distance > 60f)
                return false;

            if (unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet || unit.TaggedByMe)
                return true;

            var memberGuids = SquadContext.GetKnownMemberGuids();
            if (unit.CurrentTargetGuid != 0 && memberGuids.Contains(unit.CurrentTargetGuid))
                return true;

            return unit.Combat && SquadDungeonService.IsKnownBossUnit(unit) && StyxWoW.Me?.Combat == true;
        }

        public static bool HasEngagedNonFrayerInUnits(IEnumerable<Targeting.TargetPriority>? units, uint mapId) =>
            units != null && units.Any(tp => IsEngagedNonFrayerUnit(tp.Object as WoWUnit, mapId));

        public static bool HasEngagedNonFrayerInCombat(uint mapId)
        {
            if (!SquadContext.IsDungeonModeActive || mapId != NexusMapId ||
                global::Bots.DungeonBuddy.BossManager.IsBossDead(OrmorokBossEntry))
                return false;

            if (Targeting.Instance.TargetList.Any(u => IsEngagedNonFrayerUnit(u, mapId)))
                return true;

            return ObjectManager.CachedUnits.Any(u => IsEngagedNonFrayerUnit(u, mapId));
        }

        public static bool ShouldDeprioritizeNexusFrayerOffTarget(WoWUnit? unit)
        {
            if (unit == null || !unit.IsValid || unit.Dead || IsExcludedNexusFrayerUnit(unit))
                return true;
            if (IsUnitTemporarilyUnattackable(unit))
                return true;
            if (!IsRegeneratingNexusFrayerUnit(unit))
                return false;

            uint mapId = StyxWoW.Me?.MapId ?? 0U;
            if (HasEngagedNonFrayerInCombat(mapId))
                return true;

            var leader = SquadContext.GetLeaderStateSnapshot();
            if (leader != null && leader.FocusTargetGuid != 0 && leader.FocusTargetGuid != unit.Guid)
            {
                var focus = ObjectManager.GetObjectByGuid<WoWUnit>(leader.FocusTargetGuid);
                if (focus != null && focus.IsValid && !focus.Dead && !IsRegeneratingNexusFrayerUnit(focus))
                    return true;
            }

            return false;
        }

        public static bool ShouldPreserveSquadTankFocusTarget()
        {
            if (!SquadContext.IsActive || SquadContext.ActiveSettings?.Role != SquadRole.TankLeader)
                return false;

            var leader = SquadContext.GetLeaderStateSnapshot();
            var me = StyxWoW.Me;
            if (leader == null || leader.FocusTargetGuid == 0 || me == null)
                return false;

            WoWUnit? current = me.CurrentTarget;
            return current != null &&
                   current.IsValid &&
                   !current.Dead &&
                   current.Attackable &&
                   !current.IsFriendly &&
                   !IsExcludedNexusFrayerUnit(current) &&
                   !IsUnitTemporarilyUnattackable(current) &&
                   me.CurrentTargetGuid == leader.FocusTargetGuid;
        }

        public static bool IsIdleDeprioritizedFrayerUnit(WoWUnit? unit, long nowUtcMs) =>
            unit != null &&
            unit.IsValid &&
            !unit.Dead &&
            !unit.Combat &&
            !unit.IsTargetingMyPartyMember &&
            !unit.IsTargetingMeOrPet &&
            IsRegeneratingNexusFrayerUnit(unit) &&
            IsFrayerPullDeprioritized(unit.Guid, nowUtcMs);

        private static bool IsBossOrTrapEngagedWithSquad(WoWUnit unit, bool squadEngaged) =>
            (squadEngaged || unit.TaggedByMe) &&
            ((unit.Combat && SquadDungeonService.IsKnownBossUnit(unit)) ||
             (IsPriorityEncounterTrapUnit(unit) && (unit.Combat || (unit.Entry == 28619U && unit.Distance <= 50f))));

        public static bool IsAllowedDpsTarget(
            ulong unitGuid,
            bool unitInCombat,
            bool targetingMeOrPet,
            bool targetingPartyMember,
            ulong myAggroGuid,
            SquadLeaderState? leader,
            float distanceToTank,
            bool tankAlive,
            bool isPriorityTrap)
        {
            if (unitGuid == 0)
                return false;

            if (isPriorityTrap && unitInCombat)
                return true;

            if (leader != null)
            {
                if (unitGuid == leader.FocusTargetGuid || (leader.SecondaryTargetGuid != 0 && unitGuid == leader.SecondaryTargetGuid))
                    return true;
            }

            if (unitInCombat && (targetingPartyMember || unitGuid == myAggroGuid))
                return true;

            if (unitInCombat && targetingMeOrPet && (!tankAlive || distanceToTank > 50f))
                return true;

            return false;
        }

        /// <summary>
        /// Pure testable weight bonus used by TankLeader to peel mobs off healers and allies first.
        /// </summary>
        public static double ComputeTankTargetBonus(
            bool isTargetingNonTankPartyMember,
            bool isTargetingHealer,
            bool alreadyInCombatWithSquad)
        {
            return ComputeTankTargetBonus(
                isTargetingNonTankPartyMember,
                isTargetingHealer,
                alreadyInCombatWithSquad,
                distanceToTank: 0f,
                tankInCombat: false);
        }

        public static double ComputeTankTargetBonus(
            bool isTargetingNonTankPartyMember,
            bool isTargetingHealer,
            bool alreadyInCombatWithSquad,
            float distanceToTank,
            bool tankInCombat)
        {
            return ComputeTankTargetBonus(
                isTargetingNonTankPartyMember,
                isTargetingHealer,
                alreadyInCombatWithSquad,
                distanceToTank,
                tankInCombat,
                isBoss: false,
                isPriorityTrap: false);
        }

        public static double ComputeTankTargetBonus(
            bool isTargetingNonTankPartyMember,
            bool isTargetingHealer,
            bool alreadyInCombatWithSquad,
            float distanceToTank,
            bool tankInCombat,
            bool isBoss,
            bool isPriorityTrap) =>
            ComputeTankTargetBonus(
                isTargetingNonTankPartyMember,
                isTargetingHealer,
                alreadyInCombatWithSquad,
                distanceToTank,
                tankInCombat,
                isBoss,
                isPriorityTrap,
                isDeprioritizedFrayer: false);

        public static double ComputeTankTargetBonus(
            bool isTargetingNonTankPartyMember,
            bool isTargetingHealer,
            bool alreadyInCombatWithSquad,
            float distanceToTank,
            bool tankInCombat,
            bool isBoss,
            bool isPriorityTrap,
            bool isDeprioritizedFrayer)
        {
            if (isPriorityTrap)
                return tankInCombat ? -2000.0 : 0.0;

            if (isBoss && alreadyInCombatWithSquad)
            {
                double bossBonus = 12000.0;
                if (tankInCombat && distanceToTank > 10f)
                    bossBonus -= Math.Min(1500.0, (distanceToTank - 10f) * 20.0);
                return bossBonus;
            }

            double bonus = 0.0;
            if (isTargetingNonTankPartyMember)
                bonus = isTargetingHealer ? 10500.0 : 10000.0;
            else if (alreadyInCombatWithSquad)
                bonus = 2000.0;

            if (tankInCombat && distanceToTank > 10f)
                bonus -= 9500.0 + (distanceToTank - 10f) * 100.0;

            if (isDeprioritizedFrayer)
                bonus -= isTargetingHealer
                    ? RegeneratingFrayerPeelPenalty
                    : RegeneratingFrayerNonPeelPenalty;

            return bonus;
        }

        private static void SquadIncludeTargetsFilter(List<WoWObject> incomingUnits, HashSet<WoWObject> outgoingUnits)
        {
            if (!SquadContext.IsActive || StyxWoW.Me == null)
                return;

            var settings = SquadContext.ActiveSettings;
            if (settings == null)
                return;

            var leader = SquadContext.GetLeaderStateSnapshot();
            var memberGuids = SquadContext.GetKnownMemberGuids();
            bool isDungeon = SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(StyxWoW.Me);
            bool pugIsTank = isDungeon && leader != null && leader.EffectiveTankGuid != 0 &&
                             leader.EffectiveTankGuid != StyxWoW.Me.Guid &&
                             leader.HasRandomPartyMembers;

            if (settings.Role == SquadRole.TankLeader && !pugIsTank)
            {
                ulong committedGuid = SquadContext.ActivePullCommitGuid;
                if (isDungeon)
                {
                    WoWPoint meLoc = StyxWoW.Me.Location;
                    uint meMapId = StyxWoW.Me.MapId;
                    bool ormorokDead = meMapId != NexusMapId || global::Bots.DungeonBuddy.BossManager.IsBossDead(OrmorokBossEntry);
                    long filterNowMs = Environment.TickCount64;
                    ObserveNexusFrayerTransitions(incomingUnits, meMapId, ormorokDead, filterNowMs);
                    bool canPull = StyxWoW.Me.Combat || committedGuid != 0 || CanInitiatePull(leader, settings.MaxPullGatherDistance);
                    foreach (WoWObject obj in incomingUnits)
                    {
                        if (obj is not WoWUnit unit || !unit.IsValid || unit.Dead || !unit.CanSelect || !unit.Attackable ||
                            IsExcludedNexusFrayerUnit(unit))
                            continue;
                        if (unit.IsFriendly || unit.IsPlayer || unit.IsPet || unit.IsCritter || unit.IsNonCombatPet ||
                            unit.ControllingPlayer != null || IsUnitTemporarilyUnattackable(unit))
                            continue;

                        bool squadEngaged = StyxWoW.Me.Combat || leader?.InCombat == true;
                        bool isPriorityEnemyHealer = squadEngaged && IsPriorityEnemyHealerAddUnit(unit);
                        bool partyThreat = unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet ||
                                           (unit.Combat && unit.CurrentTargetGuid != 0 && memberGuids.Contains(unit.CurrentTargetGuid)) ||
                                           IsBossOrTrapEngagedWithSquad(unit, squadEngaged) ||
                                           ShouldIncludeEngagedEnemyHealer(
                                               squadEngaged,
                                               isPriorityEnemyHealer,
                                               isPriorityEnemyHealer &&
                                                   IsEnemyHealerUnitConnectedToSquad(unit, memberGuids, leader, squadEngaged),
                                               (float)unit.Location.Distance(meLoc));

                        if (ShouldIncludePartyThreatUnit(
                                Blacklist.Contains(unit.Guid),
                                IsTrivialDungeonSwarmUnit(unit),
                                MathF.Abs(unit.Location.Z - meLoc.Z),
                                unit.Location.Distance(meLoc)) &&
                            partyThreat)
                        {
                            if (unit.Combat && IsRegeneratingNexusFrayer(meMapId, unit.Entry, ormorokDead))
                                ObserveActiveNexusFrayer(unit.Guid);
                            outgoingUnits.Add(unit);
                            continue;
                        }

                        if (committedGuid != 0 && unit.Guid == committedGuid)
                        {
                            if (!IsTrivialDungeonSwarmUnit(unit) &&
                                !IsTemporarilyPullBlacklisted(unit.Guid, filterNowMs) &&
                                !ShouldSkipRegeneratingNexusFrayerUnit(unit))
                                outgoingUnits.Add(unit);
                            continue;
                        }

                        if (!StyxWoW.Me.Combat && canPull)
                        {
                            if (IsTrivialDungeonSwarmUnit(unit))
                                continue;
                            if (!unit.IsHostile || unit.IsNonAttackable || unit.DistanceSqr > 1225.0)
                                continue;
                            if (unit.HasAura("Frozen Prison"))
                                continue;
                            if (Blacklist.Contains(unit.Guid) || IsTemporarilyPullBlacklisted(unit.Guid, filterNowMs))
                                continue;
                            if (IsRegeneratingNexusFrayer(meMapId, unit.Entry, ormorokDead))
                                continue;
                            if (global::Bots.DungeonBuddy.Profiles.ProfileManager.IsNpcInPullBlackspot(unit))
                                continue;
                            bool isNavigatorLoaded = Navigator.IsNavigatorLoaded;
                            bool canNavigateWithinDistance = unit.IsFlying ||
                                CanNavigateWithinDistanceCached(meMapId, meLoc, unit.Guid, unit.Location, 35f, filterNowMs);
                            if (!IsDungeonPullLineOfSightOrNavigable(
                                unit.InLineOfSight,
                                unit.IsFlying,
                                isNavigatorLoaded,
                                canNavigateWithinDistance))
                                continue;
                            outgoingUnits.Add(unit);
                        }
                    }
                    return;
                }

                // Include standard LevelBot targets when we're ready to pull or already fighting.
                if (StyxWoW.Me.Combat || committedGuid != 0 || CanInitiatePull(leader, settings.MaxPullGatherDistance))
                {
                    LevelBot.LevelBotIncludeTargetsFilter(incomingUnits, outgoingUnits);
                }

                // Always include hostile mobs currently attacking any squad member (peel priority).
                WoWPoint meLocWorld = StyxWoW.Me.Location;
                foreach (WoWObject obj in incomingUnits)
                {
                    if (obj is not WoWUnit unit || !unit.IsValid || !unit.CanSelect || !unit.Attackable ||
                        unit.Dead || IsExcludedNexusFrayerUnit(unit))
                        continue;
                    if (unit.IsFriendly || unit.IsPlayer || IsUnitTemporarilyUnattackable(unit))
                        continue;
                    if (committedGuid != 0 && unit.Guid == committedGuid)
                    {
                        outgoingUnits.Add(unit);
                        continue;
                    }
                    if (unit.Location.Distance(meLocWorld) > 60f)
                        continue;

                    if (unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet ||
                        (unit.Combat && unit.CurrentTargetGuid != 0 && memberGuids.Contains(unit.CurrentTargetGuid)))
                    {
                        outgoingUnits.Add(unit);
                    }
                }
            }
            else
            {
                ulong pugTankTargetGuid = GetPugTankTargetGuid(leader);

                // Non-tank members: include the leader's focus/secondary targets and active party threats.
                foreach (WoWObject obj in incomingUnits)
                {
                    if (obj is not WoWUnit unit || !unit.IsValid || unit.Dead || !unit.CanSelect || !unit.Attackable ||
                        IsExcludedNexusFrayerUnit(unit))
                        continue;
                    if (unit.IsFriendly || unit.IsPlayer || IsUnitTemporarilyUnattackable(unit))
                        continue;

                    if (pugTankTargetGuid != 0UL && unit.Guid == pugTankTargetGuid)
                    {
                        outgoingUnits.Add(unit);
                        continue;
                    }

                    if (leader != null &&
                        (unit.Guid == leader.FocusTargetGuid ||
                         (leader.SecondaryTargetGuid != 0 && unit.Guid == leader.SecondaryTargetGuid)))
                    {
                        outgoingUnits.Add(unit);
                        continue;
                    }

                    bool squadEngaged = StyxWoW.Me.Combat || leader?.InCombat == true;
                    bool isPriorityEnemyHealer = squadEngaged && IsPriorityEnemyHealerAddUnit(unit);
                    if (unit.Combat &&
                        (unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet ||
                         (unit.CurrentTargetGuid != 0 && memberGuids.Contains(unit.CurrentTargetGuid))) ||
                        IsBossOrTrapEngagedWithSquad(unit, squadEngaged) ||
                        ShouldIncludeEngagedEnemyHealer(
                            squadEngaged,
                            isPriorityEnemyHealer,
                            isPriorityEnemyHealer &&
                                IsEnemyHealerUnitConnectedToSquad(unit, memberGuids, leader, squadEngaged),
                            (float)unit.Location.Distance(StyxWoW.Me.Location)))
                    {
                        outgoingUnits.Add(unit);
                    }
                }
            }
        }

        private static ulong GetPugTankTargetGuid(SquadLeaderState? leader)
        {
            if (!SquadContext.IsDungeonModeActive || !SquadDungeonService.IsInDungeonMap(StyxWoW.Me) ||
                leader == null || !leader.HasRandomPartyMembers || leader.EffectiveTankGuid == 0 ||
                leader.EffectiveTankGuid == StyxWoW.Me.Guid)
                return 0UL;

            var tank = ObjectManager.GetObjectByGuid<WoWPlayer>(leader.EffectiveTankGuid);
            return tank != null && tank.IsValid && tank.Combat && tank.CurrentTarget != null
                ? tank.CurrentTargetGuid
                : 0UL;
        }

        private static void SquadRemoveTargetsFilter(List<WoWObject> units)
        {
            if (StyxWoW.Me != null)
                units.RemoveAll(obj => obj is WoWUnit unit &&
                    (IsExcludedNexusFrayerUnit(unit) ||
                     ((IsTrivialDungeonSwarmUnit(unit) || IsRespawningGauntletMobUnit(unit)) &&
                      !unit.Combat && !unit.IsTargetingMyPartyMember && !unit.IsTargetingMeOrPet)));

            if (!SquadContext.IsActive || StyxWoW.Me == null)
                return;

            var settings = SquadContext.ActiveSettings;
            if (settings == null)
                return;

            if (settings.Role == SquadRole.TankLeader)
            {
                units.RemoveAll(obj => obj is WoWUnit tankUnit && IsUnitTemporarilyUnattackable(tankUnit));
                return;
            }

            var leader = SquadContext.GetLeaderStateSnapshot();
            var memberGuids = SquadContext.GetKnownMemberGuids();
            ulong myAggroGuid = SquadContext.GetLocalMemberStateSnapshot()?.AggroAttackerGuid ?? 0UL;

            bool tankAlive = leader != null && !leader.IsDead && !leader.IsGhost;
            float distToTank = leader != null
                ? StyxWoW.Me.Location.Distance(new WoWPoint(leader.X, leader.Y, leader.Z))
                : 999f;

            ulong pugTankTargetGuid = GetPugTankTargetGuid(leader);
            ulong leaderFocusGuid = leader?.FocusTargetGuid ?? 0UL;
            bool squadEngaged = StyxWoW.Me.Combat || leader?.InCombat == true;
            units.RemoveAll(obj =>
            {
                if (obj is not WoWUnit unit || !unit.IsValid || unit.Dead || IsUnitTemporarilyUnattackable(unit))
                    return true;

                if (unit.Guid != leaderFocusGuid &&
                    (SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit) ||
                     SquadPrePullCrowdControl.IsTargetReservedForPrePullCc(unit.Guid, leaderFocusGuid) ||
                     SquadCombatCrowdControl.IsTargetReservedForCombatCc(unit.Guid, leaderFocusGuid)))
                {
                    return true;
                }

                bool targetingParty = unit.IsTargetingMyPartyMember ||
                    (unit.CurrentTargetGuid != 0 && memberGuids.Contains(unit.CurrentTargetGuid));
                bool bossOrTrapEngaged = IsBossOrTrapEngagedWithSquad(unit, squadEngaged);
                bool isPriorityGlobule = ShouldPrioritizeIchorGlobule(StyxWoW.Me.MapId, unit.Entry, unit.Combat, squadEngaged);

                return unit.Guid != pugTankTargetGuid &&
                    !bossOrTrapEngaged &&
                    !isPriorityGlobule &&
                    !IsAllowedDpsTarget(
                        unit.Guid,
                        unit.Combat,
                        unit.IsTargetingMeOrPet,
                        targetingParty,
                        myAggroGuid,
                        leader,
                        distToTank,
                        tankAlive,
                        IsPriorityEncounterTrapUnit(unit) ||
                        (unit.Combat && IsVioletHoldPriorityUnit(unit)) ||
                        (squadEngaged && IsPriorityEnemyHealerAddUnit(unit) &&
                         IsEnemyHealerUnitConnectedToSquad(unit, memberGuids, leader, squadEngaged)));
            });
        }

        private static void SquadWeighTargetsFilter(List<Targeting.TargetPriority> units)
        {
            var me = StyxWoW.Me;
            if (me != null)
                units.RemoveAll(priority => priority.Object is WoWUnit unit &&
                    (IsExcludedNexusFrayerUnit(unit) ||
                     ((IsTrivialDungeonSwarmUnit(unit) || IsRespawningGauntletMobUnit(unit)) &&
                      !unit.Combat && !unit.IsTargetingMyPartyMember && !unit.IsTargetingMeOrPet)));

            if (!SquadContext.IsActive || me == null)
                return;

            var settings = SquadContext.ActiveSettings;
            if (settings == null)
                return;

            var leader = SquadContext.GetLeaderStateSnapshot();
            var memberGuids = SquadContext.GetKnownMemberGuids();
            bool isDungeon = SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(me);

            if (settings.Role == SquadRole.TankLeader)
            {
                ulong myGuid = me.Guid;
                WoWPoint meLoc = me.Location;
                bool tankInCombat = me.Combat;
                bool hasNonFrayerCombatTarget = isDungeon && HasEngagedNonFrayerInUnits(units, me.MapId);
                foreach (var tp in units)
                {
                    if (tp.Object is not WoWUnit unit || !unit.IsValid)
                        continue;

                    ulong targetGuid = unit.CurrentTargetGuid;
                    bool targetingOtherParty = targetGuid != 0 && targetGuid != myGuid &&
                        (unit.IsTargetingMyPartyMember || memberGuids.Contains(targetGuid));
                    bool targetingHealer = targetingOtherParty && SquadContext.IsMemberRole(targetGuid, SquadRole.Healer);
                    bool isBoss = SquadDungeonService.IsKnownBossUnit(unit);
                    bool isPriorityTrap = IsPriorityEncounterTrapUnit(unit);
                    bool inCombatWithSquad = unit.Combat && (unit.IsTargetingMeOrPet || unit.IsTargetingMyPartyMember || unit.TaggedByMe ||
                                                             (isBoss && tankInCombat && unit.Distance <= 60f));
                    bool isDeprioritizedFrayer = hasNonFrayerCombatTarget && IsRegeneratingNexusFrayerUnit(unit);
                    float distToTank = (float)unit.Location.Distance(meLoc);

                    tp.Score += ComputeTankTargetBonus(
                        targetingOtherParty,
                        targetingHealer,
                        inCombatWithSquad,
                        distToTank,
                        tankInCombat,
                        isBoss,
                        isPriorityTrap,
                        isDeprioritizedFrayer);
                    bool isCurrentLeaderFocus = leader != null && unit.Guid == leader.FocusTargetGuid;
                    bool healerInCombat = inCombatWithSquad ||
                        (isDungeon && tankInCombat && IsPriorityEnemyHealerAddUnit(unit) &&
                         IsEnemyHealerUnitConnectedToSquad(unit, memberGuids, leader, tankInCombat));
                    if (isDungeon && ShouldPrioritizeIchorGlobule(me.MapId, unit.Entry, unit.Combat, tankInCombat))
                        tp.Score += VioletHoldIchorGlobuleTankBonus;
                    else if (isDungeon && IsVioletHoldPriorityUnit(unit))
                        tp.Score += VioletHoldPortalTankBonus;
                    else if (isDungeon && ShouldPrioritizeEnemyHealerForTank(
                        isBoss,
                        healerInCombat,
                        IsEnemyHealerUnitName(unit.Name),
                        IsEnemyCastingHealSpell(unit.CurrentCastingSpell?.Name),
                        distToTank,
                        tankInCombat,
                        isCurrentLeaderFocus))
                        tp.Score += isCurrentLeaderFocus ? EnemyHealerTankBonus + 6000.0 : EnemyHealerTankBonus;
                    if (isDungeon && !tankInCombat)
                    {
                        tp.Score -= unit.Distance * 2.0;
                        tp.Score += ComputeDungeonPullElevationPenalty(unit.Location.Z, meLoc.Z);
                        tp.Score += ComputeDungeonPullLineOfSightPenalty(unit.InLineOfSight);
                    }
                }
            }
            else if (leader != null)
            {
                bool leaderFocusIsEnemyHealer = leader.FocusTargetGuid != 0 &&
                    units.Any(p => p.Object is WoWUnit candidate && candidate.IsValid &&
                        candidate.Guid == leader.FocusTargetGuid &&
                        IsPriorityEnemyHealerAddUnit(candidate));
                foreach (var tp in units)
                {
                    if (tp.Object is not WoWUnit unit || !unit.IsValid)
                        continue;

                    if (ShouldPrioritizeIchorGlobule(me.MapId, unit.Entry, unit.Combat, leader.InCombat || me.Combat))
                        tp.Score += VioletHoldIchorGlobuleDpsBonus;
                    else if (ShouldPrioritizeEnemyHealerForDps(
                        SquadDungeonService.IsKnownBossUnit(unit),
                        unit.Combat,
                        IsEnemyHealerUnitName(unit.Name),
                        IsEnemyCastingHealSpell(unit.CurrentCastingSpell?.Name)))
                        tp.Score += leaderFocusIsEnemyHealer && unit.Guid == leader.FocusTargetGuid
                            ? EnemyHealerDpsBonus + 10000.0
                            : EnemyHealerDpsBonus;
                    else if (unit.Combat && IsPriorityEncounterTrapUnit(unit))
                        tp.Score += 60000.0;
                    else if (unit.Combat && IsVioletHoldPriorityUnit(unit))
                        tp.Score += VioletHoldPortalDpsBonus;
                    else if (unit.Guid == leader.FocusTargetGuid)
                        tp.Score += 50000.0;
                    else if (unit.Combat && SquadDungeonService.IsKnownBossUnit(unit))
                        tp.Score += 25000.0;
                    else if (leader.SecondaryTargetGuid != 0 && unit.Guid == leader.SecondaryTargetGuid)
                        tp.Score += 10000.0;

                }
            }
        }

        /// <summary>
        /// Ensures the TankLeader keeps its tanking stance, form, aura, or presence active.
        /// </summary>
        public static bool EnsureTankDefensiveStanceOrAura(SquadSettings settings)
        {
            var me = StyxWoW.Me;
            if (me == null || !settings.ForceTankDefensiveStanceOrAura || me.Mounted)
                return false;

            switch (me.Class)
            {
                case WoWClass.Warrior:
                    if (!me.HasAura("Defensive Stance") && SpellManager.CanCast("Defensive Stance", me, false, false))
                        return SpellManager.Cast("Defensive Stance", me);
                    break;

                case WoWClass.Druid:
                    if (!me.HasAura("Dire Bear Form") && !me.HasAura("Bear Form"))
                    {
                        if (SpellManager.CanCast("Dire Bear Form", me, false, false))
                            return SpellManager.Cast("Dire Bear Form", me);
                        if (SpellManager.CanCast("Bear Form", me, false, false))
                            return SpellManager.Cast("Bear Form", me);
                    }
                    break;

                case WoWClass.Paladin:
                    if (!me.HasAura("Righteous Fury") && SpellManager.CanCast("Righteous Fury", me, false, false))
                        return SpellManager.Cast("Righteous Fury", me);
                    break;

                case WoWClass.DeathKnight:
                    if (!me.HasAura("Frost Presence") && SpellManager.CanCast("Frost Presence", me, false, false))
                        return SpellManager.Cast("Frost Presence", me);
                    break;
            }

            return false;
        }

        public static bool HasAvailableTauntSpell(WoWClass playerClass, Func<string, bool> hasSpell)
        {
            return playerClass switch
            {
                WoWClass.Warrior => hasSpell("Taunt") || hasSpell("Challenging Shout") || hasSpell("Mocking Blow"),
                WoWClass.Druid => hasSpell("Growl") || hasSpell("Challenging Roar"),
                WoWClass.Paladin => hasSpell("Hand of Reckoning") || hasSpell("Righteous Defense"),
                WoWClass.DeathKnight => hasSpell("Dark Command") || hasSpell("Death Grip"),
                _ => false
            };
        }

        internal const float MaxTauntVerticalDelta = 15.0f;

        internal static bool ShouldConsiderLooseMobForTaunt(
            bool isBlacklisted,
            bool isTrivialSwarm,
            float verticalDelta,
            float mobDistance,
            bool requireAllyProxyReach) =>
            !isBlacklisted &&
            !isTrivialSwarm &&
            (!requireAllyProxyReach || (mobDistance <= 60f && verticalDelta <= MaxTauntVerticalDelta));

        internal static bool ShouldIncludePartyThreatUnit(
            bool isBlacklisted,
            bool isTrivialSwarm,
            float verticalDelta,
            float mobDistance) =>
            !isBlacklisted &&
            mobDistance <= 60f &&
            (!isTrivialSwarm || (verticalDelta <= MaxTauntVerticalDelta && mobDistance <= 40f));

        private static long _lastGlobalTauntUtcMs;
        private static readonly Dictionary<ulong, long> LastMobTauntUtcMs = new();

        internal static bool CanAttemptTauntPeel(long lastGlobalTauntMs, long lastMobTauntMs, long nowMs)
        {
            return nowMs - lastGlobalTauntMs >= 2000L && nowMs - lastMobTauntMs >= 4000L;
        }

        private static bool RecordTauntCast(ulong mobGuid, long nowMs)
        {
            _lastGlobalTauntUtcMs = nowMs;
            LastMobTauntUtcMs[mobGuid] = nowMs;
            return true;
        }

        private static bool RecordAreaTauntCast(IEnumerable<WoWUnit> looseMobs, long nowMs)
        {
            _lastGlobalTauntUtcMs = nowMs;
            foreach (WoWUnit mob in looseMobs)
            {
                if (mob.Distance <= 9f)
                    LastMobTauntUtcMs[mob.Guid] = nowMs;
            }
            return true;
        }

        private static bool IsSquadOrPartyHealer(LocalPlayer me, ulong guid)
        {
            if (guid == 0UL)
                return false;
            if (SquadContext.IsMemberRole(guid, SquadRole.Healer))
                return true;
            return me.GroupInfo.AllMembers.Any(pm => pm.Guid == guid && pm.HasRole(WoWPartyMember.GroupRole.Healer));
        }

        /// <summary>
        /// Scans for hostile mobs attacking non-tank party members and casts a class taunt to peel them.
        /// </summary>
        public static bool TryTauntLooseMob()
        {
            var me = StyxWoW.Me;
            if (me == null || !me.IsAlive)
                return false;

            var leader = SquadContext.GetLeaderStateSnapshot();
            if (SquadContext.IsDungeonModeActive &&
                SquadDungeonService.IsInDungeonMap(me) &&
                leader != null &&
                leader.EffectiveTankGuid != 0 &&
                leader.EffectiveTankGuid != me.Guid)
            {
                return false;
            }

            if (!HasAvailableTauntSpell(me.Class, SpellManager.HasSpell))
                return false;

            long nowMs = Environment.TickCount64;
            if (nowMs - _lastGlobalTauntUtcMs < 2000L)
                return false;

            if (LastMobTauntUtcMs.Count > 16)
            {
                foreach (ulong staleGuid in LastMobTauntUtcMs.Where(kv => nowMs - kv.Value > 15000L).Select(kv => kv.Key).ToList())
                    LastMobTauntUtcMs.Remove(staleGuid);
            }

            var memberGuids = SquadContext.GetKnownMemberGuids();
            ulong myGuid = me.Guid;

            var looseMobs = ObjectManager.CachedUnits
                .Where(u => u != null && u.IsValid && !u.Dead && u.Combat && u.Attackable && !u.IsFriendly && !u.IsPlayer &&
                            ShouldConsiderLooseMobForTaunt(
                                Blacklist.Contains(u.Guid),
                                IsTrivialDungeonSwarmUnit(u),
                                MathF.Abs(u.Location.Z - me.Location.Z),
                                u.Location.Distance(me.Location),
                                requireAllyProxyReach: false) &&
                            !IsExcludedNexusFrayerUnit(u) &&
                            !IsUnitTemporarilyUnattackable(u) && !SquadCcSafety.IsCrowdControlDisqualifyingTarget(u))
                .Where(u => u.CurrentTargetGuid != 0 && u.CurrentTargetGuid != myGuid &&
                            (u.IsTargetingMyPartyMember || memberGuids.Contains(u.CurrentTargetGuid)))
                .OrderByDescending(u => IsSquadOrPartyHealer(me, u.CurrentTargetGuid) ? 1 : 0)
                .ThenBy(u => u.Location.Distance(me.Location))
                .ToList();

            if (looseMobs.Count == 0)
                return false;

            int unthrottledAreaCount = looseMobs.Count(u =>
                u.Distance <= 9f &&
                CanAttemptTauntPeel(
                    _lastGlobalTauntUtcMs,
                    LastMobTauntUtcMs.TryGetValue(u.Guid, out long areaMobMs) ? areaMobMs : 0L,
                    nowMs));

            foreach (WoWUnit loose in looseMobs)
            {
                long lastMobMs = LastMobTauntUtcMs.TryGetValue(loose.Guid, out long recordedMs) ? recordedMs : 0L;
                if (!CanAttemptTauntPeel(_lastGlobalTauntUtcMs, lastMobMs, nowMs))
                    continue;

                bool attackingHealer = IsSquadOrPartyHealer(me, loose.CurrentTargetGuid);
                float verticalDelta = MathF.Abs(loose.Location.Z - me.Location.Z);
                float mobDistance = loose.Location.Distance(me.Location);
                bool mobInAllyProxyReach = ShouldConsiderLooseMobForTaunt(
                    isBlacklisted: false,
                    isTrivialSwarm: false,
                    verticalDelta,
                    mobDistance,
                    requireAllyProxyReach: true);

                if (me.Class == WoWClass.Paladin)
                {
                    bool mobInHandRange = loose.Distance <= 30f && loose.InLineOfSpellSight;
                    if (mobInHandRange && SpellManager.CanCast("Hand of Reckoning", loose, true, false))
                    {
                        WoWUnit? prevTarget = me.CurrentTarget;
                        if (me.CurrentTargetGuid != loose.Guid)
                            loose.Target();
                        if (!me.IsFacing(loose))
                            loose.Face();
                        bool castOk = SpellManager.Cast("Hand of Reckoning", loose);
                        RestorePreviousTankTarget(me, prevTarget);
                        if (castOk)
                            return RecordTauntCast(loose.Guid, nowMs);
                    }

                    WoWUnit? paladinAlly = ObjectManager.GetObjectByGuid<WoWUnit>(loose.CurrentTargetGuid);
                    if (mobInAllyProxyReach && paladinAlly != null && paladinAlly.IsValid && !paladinAlly.Dead &&
                        SpellManager.CanCast("Righteous Defense", paladinAlly, false, false))
                    {
                        if (paladinAlly.Distance <= 38f && paladinAlly.InLineOfSpellSight)
                        {
                            if (SpellManager.CanCast("Righteous Defense", paladinAlly, true, false) &&
                                SpellManager.Cast("Righteous Defense", paladinAlly))
                            {
                                return RecordTauntCast(loose.Guid, nowMs);
                            }
                        }
                        else if ((!me.Combat || attackingHealer) && TrySafePeelMove(paladinAlly, "Peeling for " + paladinAlly.Name))
                        {
                            return true;
                        }
                    }

                    if (!mobInHandRange && verticalDelta <= MaxTauntVerticalDelta && (!me.Combat || attackingHealer) && TrySafePeelMove(loose, "Peeling " + loose.Name))
                        return true;
                    continue;
                }

                bool canTauntThisMob = me.Class switch
                {
                    WoWClass.Warrior =>
                        (unthrottledAreaCount >= 2 && SpellManager.CanCast("Challenging Shout", me, false, false)) ||
                        SpellManager.CanCast("Taunt", loose, false, false) ||
                        SpellManager.CanCast("Mocking Blow", loose, false, false),
                    WoWClass.Druid =>
                        (unthrottledAreaCount >= 2 && SpellManager.CanCast("Challenging Roar", me, false, false)) ||
                        SpellManager.CanCast("Growl", loose, false, false),
                    WoWClass.Paladin =>
                        SpellManager.CanCast("Hand of Reckoning", loose, false, false) ||
                        (mobInAllyProxyReach &&
                         ObjectManager.GetObjectByGuid<WoWUnit>(loose.CurrentTargetGuid) is WoWUnit ally &&
                         ally.IsValid && !ally.Dead && SpellManager.CanCast("Righteous Defense", ally, true, false)),
                    WoWClass.DeathKnight =>
                        SpellManager.CanCast("Dark Command", loose, false, false) ||
                        SpellManager.CanCast("Death Grip", loose, false, false),
                    _ => false
                };

                if (!canTauntThisMob)
                    continue;

                if (loose.Distance > 30f || !loose.InLineOfSpellSight)
                {
                    if (verticalDelta <= MaxTauntVerticalDelta && (!me.Combat || attackingHealer) && TrySafePeelMove(loose, "Peeling " + loose.Name))
                        return true;
                    continue;
                }

                WoWUnit? prevSwitchTarget = me.CurrentTarget;
                if (me.CurrentTargetGuid != loose.Guid)
                    loose.Target();

                if (!me.IsFacing(loose))
                    loose.Face();

                switch (me.Class)
                {
                    case WoWClass.Warrior:
                        if (unthrottledAreaCount >= 2 && SpellManager.CanCast("Challenging Shout", me, false, false) &&
                            SpellManager.Cast("Challenging Shout", me))
                        {
                            RestorePreviousTankTarget(me, prevSwitchTarget);
                            return RecordAreaTauntCast(looseMobs, nowMs);
                        }
                        if (SpellManager.CanCast("Taunt", loose, true, false) && SpellManager.Cast("Taunt", loose))
                        {
                            RestorePreviousTankTarget(me, prevSwitchTarget);
                            return RecordTauntCast(loose.Guid, nowMs);
                        }
                        if (loose.Distance <= 5.5f && SpellManager.CanCast("Mocking Blow", loose, true, false) &&
                            SpellManager.Cast("Mocking Blow", loose))
                        {
                            RestorePreviousTankTarget(me, prevSwitchTarget);
                            return RecordTauntCast(loose.Guid, nowMs);
                        }
                        break;

                    case WoWClass.Druid:
                        if (unthrottledAreaCount >= 2 && SpellManager.CanCast("Challenging Roar", me, false, false) &&
                            SpellManager.Cast("Challenging Roar", me))
                        {
                            RestorePreviousTankTarget(me, prevSwitchTarget);
                            return RecordAreaTauntCast(looseMobs, nowMs);
                        }
                        if (SpellManager.CanCast("Growl", loose, true, false) && SpellManager.Cast("Growl", loose))
                        {
                            RestorePreviousTankTarget(me, prevSwitchTarget);
                            return RecordTauntCast(loose.Guid, nowMs);
                        }
                        break;

                    case WoWClass.Paladin:
                        if (SpellManager.CanCast("Hand of Reckoning", loose, true, false) && SpellManager.Cast("Hand of Reckoning", loose))
                        {
                            RestorePreviousTankTarget(me, prevSwitchTarget);
                            return RecordTauntCast(loose.Guid, nowMs);
                        }
                        WoWUnit? attackedAlly = ObjectManager.GetObjectByGuid<WoWUnit>(loose.CurrentTargetGuid);
                        if (mobInAllyProxyReach && attackedAlly != null && attackedAlly.IsValid && !attackedAlly.Dead &&
                            SpellManager.CanCast("Righteous Defense", attackedAlly, true, false) &&
                            SpellManager.Cast("Righteous Defense", attackedAlly))
                        {
                            RestorePreviousTankTarget(me, prevSwitchTarget);
                            return RecordTauntCast(loose.Guid, nowMs);
                        }
                        break;

                    case WoWClass.DeathKnight:
                        if (SpellManager.CanCast("Dark Command", loose, true, false) && SpellManager.Cast("Dark Command", loose))
                        {
                            RestorePreviousTankTarget(me, prevSwitchTarget);
                            return RecordTauntCast(loose.Guid, nowMs);
                        }
                        if (SpellManager.CanCast("Death Grip", loose, true, false) && SpellManager.Cast("Death Grip", loose))
                        {
                            RestorePreviousTankTarget(me, prevSwitchTarget);
                            return RecordTauntCast(loose.Guid, nowMs);
                        }
                        break;
                }
                RestorePreviousTankTarget(me, prevSwitchTarget);
            }
            return false;
        }

        private static void RestorePreviousTankTarget(LocalPlayer me, WoWUnit? prevTarget)
        {
            if (prevTarget != null && prevTarget.IsValid && !prevTarget.Dead &&
                !IsUnitTemporarilyUnattackable(prevTarget) &&
                me.CurrentTargetGuid != prevTarget.Guid)
            {
                prevTarget.Target();
            }
        }

        internal const long PullCastHoldWindowMs = 3500L;
        internal const long PullLosWaitBeforeAdvanceMs = 1200L;
        internal const long PullTempBlacklistMs = 8000L;
        internal const long PullBlockedApproachBlacklistMs = 25000L;
        internal const long PullStateStaleResetMs = 12000L;
        internal const float MeleePullFallbackRange = 5.5f;
        internal const float DungeonPullLedgeDeltaZ = 3.5f;

        internal enum DungeonPullAction
        {
            Approach,
            HoldAfterCast,
            CastOpener,
            AbandonAndBlacklist
        }

        private static readonly object PullStateLock = new();
        private static long _lastDungeonPullCastUtcMs;
        private static ulong _stationaryPullTargetGuid;
        private static long _stationaryPullSinceMs;
        private static WoWPoint _stationaryPullPosition;
        internal const long PullStationarySettleMs = 300L;
        private static ulong _lastDungeonPullTargetGuid;
        private static int _lastDungeonPullSpellId;
        private static string _lastDungeonPullSpellName = string.Empty;
        private static int _pullFailureCountForTarget;
        private static bool _lastPullCastCountedFailure;
        private static bool _pullLosErrorSinceLastCast;
        private static readonly Dictionary<ulong, long> PullBlacklistedUntilMs = new();
        private static readonly Dictionary<ulong, long> DeprioritizedFrayerPullUntilMs = new();
        private static readonly HashSet<ulong> ObservedEngagedNexusFrayerGuids = new();

        private static void ObserveActiveNexusFrayer(ulong guid)
        {
            if (guid == 0)
                return;
            lock (PullStateLock)
            {
                if (ObservedEngagedNexusFrayerGuids.Count >= PullNavCacheMaxEntries)
                    ObservedEngagedNexusFrayerGuids.Clear();
                ObservedEngagedNexusFrayerGuids.Add(guid);
            }
        }

        internal static bool WasObservedEngagedNexusFrayer(ulong guid)
        {
            if (guid == 0)
                return false;
            lock (PullStateLock)
            {
                return ObservedEngagedNexusFrayerGuids.Contains(guid);
            }
        }

        private static void ObserveNexusFrayerTransitions(
            List<WoWObject> incomingUnits,
            uint mapId,
            bool ormorokDead,
            long nowUtcMs)
        {
            List<ulong> tracked;
            lock (PullStateLock)
            {
                if (ObservedEngagedNexusFrayerGuids.Count == 0)
                    return;
                if (mapId != NexusMapId || ormorokDead)
                {
                    ObservedEngagedNexusFrayerGuids.Clear();
                    return;
                }
                tracked = ObservedEngagedNexusFrayerGuids.ToList();
            }

            foreach (ulong guid in tracked)
            {
                WoWUnit? unit = incomingUnits.OfType<WoWUnit>().FirstOrDefault(u => u != null && u.Guid == guid)
                    ?? ObjectManager.GetObjectByGuid<WoWUnit>(guid);
                bool downedOrDropped = unit == null || !unit.IsValid || unit.Dead || !unit.Combat ||
                    unit.IsNonAttackable || IsNexusSeedPodUnit(unit);
                if (!downedOrDropped)
                    continue;

                lock (PullStateLock)
                {
                    ObservedEngagedNexusFrayerGuids.Remove(guid);
                }
                RecordDownedFrayerPullCooldown(guid, nowUtcMs);
            }
        }

        public static void RecordDownedFrayerPullCooldown(
            ulong guid,
            long nowUtcMs,
            long durationMs = RegeneratingFrayerPullCooldownMs)
        {
            if (guid == 0 || durationMs <= 0L)
                return;

            lock (PullStateLock)
            {
                foreach (ulong expired in DeprioritizedFrayerPullUntilMs.Where(kv => kv.Value <= nowUtcMs).Select(kv => kv.Key).ToList())
                    DeprioritizedFrayerPullUntilMs.Remove(expired);
                DeprioritizedFrayerPullUntilMs[guid] = nowUtcMs + durationMs;
            }
        }

        private static bool IsFrayerPullDeprioritizedLocked(ulong guid, long nowUtcMs)
        {
            if (DeprioritizedFrayerPullUntilMs.TryGetValue(guid, out long untilMs))
            {
                if (nowUtcMs < untilMs)
                    return true;
                DeprioritizedFrayerPullUntilMs.Remove(guid);
            }
            return false;
        }

        public static bool IsFrayerPullDeprioritized(ulong guid, long nowUtcMs)
        {
            if (guid == 0)
                return false;

            lock (PullStateLock)
            {
                return IsFrayerPullDeprioritizedLocked(guid, nowUtcMs);
            }
        }
        internal const long PullNavCacheTtlMs = 500L;
        internal const float PullNavCacheMoveTolerance = 1.5f;
        private const int PullNavCacheMaxEntries = 64;

        private readonly struct PullNavCacheEntry
        {
            public PullNavCacheEntry(uint mapId, WoWPoint from, WoWPoint to, float maxDistance, bool reachable, long timestampUtcMs)
            {
                MapId = mapId;
                From = from;
                To = to;
                MaxDistance = maxDistance;
                Reachable = reachable;
                TimestampUtcMs = timestampUtcMs;
            }

            public uint MapId { get; }
            public WoWPoint From { get; }
            public WoWPoint To { get; }
            public float MaxDistance { get; }
            public bool Reachable { get; }
            public long TimestampUtcMs { get; }
        }

        private static readonly Dictionary<ulong, PullNavCacheEntry> PullNavCache = new();
        private static readonly SquadApproach PullApproach = new();

        private static string? _localizedLosErrorText;
        private static long _nextLocalizedLosRetryUtcMs;

        private static string? GetLocalizedLineOfSightErrorText()
        {
            if (!string.IsNullOrEmpty(_localizedLosErrorText))
                return _localizedLosErrorText;
            if (ObjectManager.Executor == null)
                return null;

            long now = Environment.TickCount64;
            if (now < _nextLocalizedLosRetryUtcMs)
                return null;

            try
            {
                string? localized = Lua.GetReturnVal<string>("return tostring(SPELL_FAILED_LINE_OF_SIGHT or '')", 0);
                if (!string.IsNullOrWhiteSpace(localized))
                {
                    _localizedLosErrorText = localized.Trim();
                    return _localizedLosErrorText;
                }
            }
            catch
            {
            }

            _nextLocalizedLosRetryUtcMs = now + 5000L;
            return null;
        }

        internal static bool IsLineOfSightErrorMessage(string? message, string? localizedLosError = null)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;

            if (message.IndexOf("line of sight", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            string? resolvedLocalized = localizedLosError ?? GetLocalizedLineOfSightErrorText();
            return !string.IsNullOrEmpty(resolvedLocalized) &&
                   message.IndexOf(resolvedLocalized, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static long ExpectedPullCastEnd(long now, uint castTimeMs) =>
            now + Math.Min((long)castTimeMs, PullStateStaleResetMs - PullCastHoldWindowMs);

        public static void NotifyPullLineOfSightError(string? message = null, long? nowUtcMs = null)
        {
            long now = nowUtcMs ?? Environment.TickCount64;
            lock (PullStateLock)
            {
                if (_lastDungeonPullTargetGuid == 0 ||
                    _lastDungeonPullCastUtcMs <= 0 ||
                    now - _lastDungeonPullCastUtcMs >= PullCastHoldWindowMs)
                    return;

                _pullLosErrorSinceLastCast = true;
                if (!_lastPullCastCountedFailure)
                {
                    _lastPullCastCountedFailure = true;
                    _pullFailureCountForTarget++;
                }
            }
        }

        internal static bool IsTemporarilyPullBlacklisted(ulong guid, long nowUtcMs)
        {
            if (guid == 0)
                return false;

            lock (PullStateLock)
            {
                if (PullBlacklistedUntilMs.TryGetValue(guid, out long untilMs))
                {
                    if (nowUtcMs < untilMs)
                        return true;
                    PullBlacklistedUntilMs.Remove(guid);
                }
                return false;
            }
        }

        internal static bool ShouldRejectIdlePullTarget(bool isTemporarilyBlacklisted, bool targetEngaged)
        {
            return isTemporarilyBlacklisted && !targetEngaged;
        }

        internal static void BlacklistPullTarget(ulong guid, long nowUtcMs, long durationMs = PullTempBlacklistMs)
        {
            if (guid == 0 || durationMs <= 0L)
                return;

            lock (PullStateLock)
            {
                foreach (ulong expired in PullBlacklistedUntilMs.Where(kv => kv.Value <= nowUtcMs).Select(kv => kv.Key).ToList())
                    PullBlacklistedUntilMs.Remove(expired);

                PullBlacklistedUntilMs[guid] = nowUtcMs + durationMs;
                if (_meleeFallbackTriedGuid == guid)
                    _meleeFallbackTriedGuid = 0;
                if (_meleeFallbackActiveGuid == guid)
                    _meleeFallbackActiveGuid = 0;
                if (_lastDungeonPullTargetGuid == guid)
                {
                    _lastDungeonPullTargetGuid = 0;
                    _lastDungeonPullCastUtcMs = 0;
                    _lastDungeonPullSpellId = 0;
                    _lastDungeonPullSpellName = string.Empty;
                    _pullFailureCountForTarget = 0;
                    _lastPullCastCountedFailure = false;
                    _pullLosErrorSinceLastCast = false;
                }
            }
        }

        internal static bool ShouldReusePullNavCache(
            uint cachedMapId,
            WoWPoint cachedFrom,
            WoWPoint cachedTo,
            float cachedMaxDistance,
            long cachedUtcMs,
            uint currentMapId,
            WoWPoint currentFrom,
            WoWPoint currentTo,
            float currentMaxDistance,
            long nowUtcMs)
        {
            return cachedUtcMs > 0 &&
                   nowUtcMs >= cachedUtcMs &&
                   nowUtcMs - cachedUtcMs < PullNavCacheTtlMs &&
                   cachedMapId == currentMapId &&
                   MathF.Abs(cachedMaxDistance - currentMaxDistance) <= 0.01f &&
                   cachedFrom.Distance(currentFrom) <= PullNavCacheMoveTolerance &&
                   cachedTo.Distance(currentTo) <= PullNavCacheMoveTolerance;
        }

        private static bool CanNavigateWithinDistanceCached(
            uint mapId,
            WoWPoint from,
            ulong unitGuid,
            WoWPoint to,
            float maxDistance,
            long nowUtcMs)
        {
            if (unitGuid != 0)
            {
                lock (PullStateLock)
                {
                    if (PullNavCache.TryGetValue(unitGuid, out var cached) &&
                        ShouldReusePullNavCache(
                            cached.MapId,
                            cached.From,
                            cached.To,
                            cached.MaxDistance,
                            cached.TimestampUtcMs,
                            mapId,
                            from,
                            to,
                            maxDistance,
                            nowUtcMs))
                    {
                        return cached.Reachable;
                    }
                }
            }

            bool reachable = Navigator.CanNavigateWithinDistance(from, to, maxDistance);
            if (unitGuid != 0)
            {
                lock (PullStateLock)
                {
                    if (PullNavCache.Count >= PullNavCacheMaxEntries)
                    {
                        foreach (ulong expired in PullNavCache
                            .Where(kv => nowUtcMs < kv.Value.TimestampUtcMs || nowUtcMs - kv.Value.TimestampUtcMs >= PullNavCacheTtlMs)
                            .Select(kv => kv.Key)
                            .ToList())
                        {
                            PullNavCache.Remove(expired);
                        }
                        if (PullNavCache.Count >= PullNavCacheMaxEntries)
                            PullNavCache.Clear();
                    }

                    PullNavCache[unitGuid] = new PullNavCacheEntry(mapId, from, to, maxDistance, reachable, nowUtcMs);
                }
            }

            return reachable;
        }

        internal static void ResetPullStateForTests()
        {
            lock (PullStateLock)
            {
                _lastDungeonPullTargetGuid = 0;
                _lastDungeonPullCastUtcMs = 0;
                _stationaryPullTargetGuid = 0;
                _stationaryPullSinceMs = 0;
                _stationaryPullPosition = WoWPoint.Zero;
                _lastDungeonPullSpellId = 0;
                _lastDungeonPullSpellName = string.Empty;
                _pullFailureCountForTarget = 0;
                _lastPullCastCountedFailure = false;
                _pullLosErrorSinceLastCast = false;
                PullBlacklistedUntilMs.Clear();
                DeprioritizedFrayerPullUntilMs.Clear();
                ObservedEngagedNexusFrayerGuids.Clear();
                PullNavCache.Clear();
            }
        }

        internal static double ComputeDungeonPullElevationPenalty(float targetZ, float tankZ)
        {
            float absDz = MathF.Abs(targetZ - tankZ);
            return absDz > DungeonPullLedgeDeltaZ ? -(120.0 + absDz * 15.0) : 0.0;
        }

        internal static double ComputeDungeonPullLineOfSightPenalty(bool inLineOfSight) =>
            inLineOfSight ? 0.0 : -80.0;

        internal static bool IsDungeonPullLineOfSightOrNavigable(
            bool inLineOfSight,
            bool isFlying,
            bool isNavigatorLoaded,
            bool canNavigateWithinDistance) =>
            isFlying
                ? inLineOfSight
                : (inLineOfSight ? canNavigateWithinDistance : (isNavigatorLoaded && canNavigateWithinDistance));

        internal static WoWPoint GetDungeonPullApproachDestination(
            WoWPoint from,
            WoWPoint target,
            float approachRange,
            bool inApproachRange,
            bool forceMeleeFallback,
            bool inLineOfSpellSight,
            float pathPrecision)
        {
            WoWPoint pullPoint = GetPullApproachPoint(from, target, approachRange, inApproachRange);
            if (!forceMeleeFallback && !inLineOfSpellSight && pullPoint.Distance(from) <= pathPrecision)
                return GetPullApproachPoint(from, target, MeleePullFallbackRange, false);
            return pullPoint;
        }

        internal static WoWPoint ResolvePathBackedPullApproachPoint(
            IReadOnlyList<WoWPoint>? rawPathToTarget,
            WoWPoint targetLocation,
            float approachRange,
            float pathPrecision,
            bool targetInLineOfSpellSight)
        {
            if (rawPathToTarget == null || rawPathToTarget.Count < 2)
                return WoWPoint.Zero;
            if (rawPathToTarget[rawPathToTarget.Count - 1].Distance(targetLocation) > 3f)
                return WoWPoint.Zero;

            WoWPoint from = rawPathToTarget[0];
            float minProgress = Math.Max(0.5f, pathPrecision);
            float desiredRange = Math.Max(1f, approachRange - 2f);

            if (from.Distance(targetLocation) > desiredRange || targetInLineOfSpellSight)
            {
                for (int i = 0; i < rawPathToTarget.Count - 1; i++)
                {
                    WoWPoint a = rawPathToTarget[i];
                    WoWPoint b = rawPathToTarget[i + 1];
                    float distA = a.Distance(targetLocation);
                    float distB = b.Distance(targetLocation);
                    if (distB <= desiredRange)
                    {
                        WoWPoint candidate = b;
                        if (distA > desiredRange)
                        {
                            float segmentDist = a.Distance(b);
                            if (segmentDist > 0.01f)
                            {
                                int steps = Math.Max(2, (int)MathF.Ceiling(segmentDist));
                                for (int s = 1; s <= steps; s++)
                                {
                                    float t = (float)s / steps;
                                    WoWPoint sample = new WoWPoint(
                                        a.X + (b.X - a.X) * t,
                                        a.Y + (b.Y - a.Y) * t,
                                        a.Z + (b.Z - a.Z) * t);
                                    if (sample.Distance(targetLocation) <= desiredRange)
                                    {
                                        candidate = sample;
                                        break;
                                    }
                                }
                            }
                        }
                        if (candidate.Distance(from) > minProgress)
                            return candidate;
                        break;
                    }
                }
            }

            for (int i = 1; i < rawPathToTarget.Count; i++)
            {
                if (rawPathToTarget[i].Distance(from) > minProgress)
                    return rawPathToTarget[i];
            }

            return targetLocation.Distance(from) > minProgress ? targetLocation : WoWPoint.Zero;
        }

        internal static IReadOnlyList<WoWPoint> ResolvePathBackedPullApproachCandidates(
            IReadOnlyList<WoWPoint>? rawPathToTarget,
            WoWPoint targetLocation,
            float approachRange,
            float pathPrecision,
            bool targetInLineOfSpellSight)
        {
            var candidates = new List<WoWPoint>();
            if (rawPathToTarget == null || rawPathToTarget.Count < 2)
                return candidates;
            if (rawPathToTarget[rawPathToTarget.Count - 1].Distance(targetLocation) > 3f)
                return candidates;

            WoWPoint from = rawPathToTarget[0];
            float minProgress = Math.Max(0.5f, pathPrecision);
            float desiredRange = Math.Max(1f, approachRange - 2f);

            void AddCandidate(WoWPoint pt)
            {
                if (pt == WoWPoint.Zero || pt.Distance(from) <= minProgress)
                    return;
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (candidates[i].Distance(pt) <= 0.25f)
                        return;
                }
                candidates.Add(pt);
            }

            AddCandidate(ResolvePathBackedPullApproachPoint(
                rawPathToTarget,
                targetLocation,
                approachRange,
                pathPrecision,
                targetInLineOfSpellSight));

            int firstInRangeIdx = -1;
            for (int i = 1; i < rawPathToTarget.Count; i++)
            {
                if (rawPathToTarget[i].Distance(targetLocation) <= desiredRange)
                {
                    firstInRangeIdx = i;
                    break;
                }
            }

            if (firstInRangeIdx >= 1)
            {
                AddCandidate(rawPathToTarget[firstInRangeIdx]);
                for (int i = firstInRangeIdx - 1; i >= 1; i--)
                    AddCandidate(rawPathToTarget[i]);
                for (int i = firstInRangeIdx + 1; i < rawPathToTarget.Count; i++)
                    AddCandidate(rawPathToTarget[i]);
            }
            else
            {
                for (int i = rawPathToTarget.Count - 1; i >= 1; i--)
                    AddCandidate(rawPathToTarget[i]);
            }

            AddCandidate(targetLocation);
            return candidates;
        }

        internal const int BossClearLosAbandonFailureLimit = 4;

        internal static DungeonPullAction EvaluateDungeonPullStep(
            bool targetInRange,
            bool inLineOfSpellSight,
            bool hasRecentCast,
            long elapsedSinceCastMs,
            bool losErrorAfterCast,
            int pullFailureCount,
            float distanceToTarget,
            bool isCasting = false,
            bool isBossInMeleeClearLos = false)
        {
            int abandonFailureLimit = isBossInMeleeClearLos ? BossClearLosAbandonFailureLimit : 2;
            if (pullFailureCount >= abandonFailureLimit)
                return DungeonPullAction.AbandonAndBlacklist;

            if (hasRecentCast)
            {
                if (isCasting && !losErrorAfterCast)
                    return DungeonPullAction.HoldAfterCast;

                if (!losErrorAfterCast && elapsedSinceCastMs < PullLosWaitBeforeAdvanceMs)
                    return DungeonPullAction.HoldAfterCast;

                if (pullFailureCount >= 1 && distanceToTarget > MeleePullFallbackRange)
                    return DungeonPullAction.Approach;

                if (losErrorAfterCast && distanceToTarget <= MeleePullFallbackRange)
                    return inLineOfSpellSight ? DungeonPullAction.CastOpener : DungeonPullAction.Approach;
            }

            if (pullFailureCount >= 1 && distanceToTarget > MeleePullFallbackRange)
                return DungeonPullAction.Approach;

            if (!targetInRange || !inLineOfSpellSight)
                return DungeonPullAction.Approach;

            return DungeonPullAction.CastOpener;
        }

        // Pulling a mob that already stands next to its pack with a multi-target opener
        // (Avenger's Shield bounces to three targets) drags the whole pack in one go.
        internal const float PullPackNeighbourRadius = 10f;
        internal const float MaxPullCandidateScanRadius = 40f;
        internal const float MaxPullCandidateDetour = 12f;
        internal const int MaxPullCandidateCount = 8;
        internal const int MaxComfortablePackSize = 3;
        internal const int MaxBlockedPackSize = 5;
        internal const float PackPullManaFloor = 55f;
        internal const long MaxPackPullHoldMs = 15000L;

        /// <summary>
        /// Pull opener priority per class. An isolated target may be opened with the strongest
        /// tool, while a packed target must be opened with a single-target spell so the pull stays
        /// one pack and never chains the next group behind it.
        /// </summary>
        public static string[] GetPullSpellPriority(
            WoWClass playerClass, bool isolatedTarget, bool targetIsUndeadOrDemon = false)
        {
            switch (playerClass)
            {
                case WoWClass.Paladin:
                    return isolatedTarget
                        ? new[] { "Avenger's Shield", "Exorcism", "Hand of Reckoning" }
                        : new[] { "Hand of Reckoning", "Exorcism" };
                case WoWClass.Warrior:
                    return new[] { "Heroic Throw", "Taunt", "Shoot", "Throw" };
                case WoWClass.Druid:
                    return new[] { "Faerie Fire (Feral)", "Growl", "Moonfire" };
                case WoWClass.DeathKnight:
                    return new[] { "Dark Command", "Icy Touch", "Death Coil" };
                default:
                    return Array.Empty<string>();
            }
        }

        internal static int CountPullPackSize(WoWUnit target)
        {
            if (target == null || IsExcludedNexusFrayerUnit(target))
                return 0;

            var me = StyxWoW.Me;
            bool dungeonMode = SquadContext.IsDungeonModeActive;
            uint mapId = me?.MapId ?? 0U;
            var candidates = new List<(ulong Guid, WoWPoint Location)>();
            foreach (var unit in ObjectManager.CachedUnits)
            {
                if (unit == null || !unit.IsValid || unit.Dead || unit.Guid == target.Guid ||
                    IsExcludedNexusFrayer(mapId, unit.Entry))
                    continue;
                if (!unit.IsHostile || !unit.Attackable || unit.IsNonAttackable || !unit.CanSelect || unit.IsFlying ||
                    unit.IsFriendly || unit.IsPlayer || unit.IsPet || unit.IsCritter || unit.IsNonCombatPet || unit.IsCrowdControlled)
                    continue;
                if (unit.ControllingPlayer != null)
                    continue;
                if (IsIgnoredTechnicalIdleHostile(dungeonMode, mapId, unit.Entry, unit.Combat,
                    unit.IsTargetingMeOrPet || unit.IsTargetingMyPartyMember) ||
                    IsTrivialDungeonSwarmUnit(unit))
                    continue;
                if (unit.Location.Distance(target.Location) > PullPackNeighbourRadius * (MaxBlockedPackSize + 1))
                    continue;
                candidates.Add((unit.Guid, unit.Location));
            }

            return CountConnectedPullPackSize(target.Guid, target.Location, candidates);
        }

        internal static int CountConnectedPullPackSize(
            ulong targetGuid,
            WoWPoint targetLocation,
            IReadOnlyList<(ulong Guid, WoWPoint Location)> hostileUnits)
        {
            if (targetGuid == 0)
                return 0;

            var visited = new HashSet<ulong> { targetGuid };
            var frontier = new Queue<WoWPoint>();
            frontier.Enqueue(targetLocation);
            while (frontier.Count > 0)
            {
                WoWPoint anchor = frontier.Dequeue();
                foreach (var unit in hostileUnits)
                {
                    if (visited.Contains(unit.Guid))
                        continue;
                    if (unit.Location.Distance(anchor) > PullPackNeighbourRadius)
                        continue;
                    visited.Add(unit.Guid);
                    frontier.Enqueue(unit.Location);
                }
            }

            return visited.Count;
        }

        internal static bool IsBetterPullCandidate(int candidatePack, float candidateDistance, int currentPack, float currentDistance)
        {
            if (currentPack <= MaxComfortablePackSize)
                return false;
            if (candidatePack >= currentPack)
                return false;
            if (candidatePack > MaxComfortablePackSize + 1)
                return false;
            return candidateDistance <= currentDistance + MaxPullCandidateDetour;
        }

        internal static WoWUnit? SelectIsolatedPullTarget(WoWUnit? current, WoWPoint from, float scanRadius)
        {
            if (current == null || !current.IsValid || current.Dead)
                return null;

            long nowMs = Environment.TickCount64;
            uint fromMapId = StyxWoW.Me?.MapId ?? 0U;
            bool ormorokDead = fromMapId != NexusMapId || global::Bots.DungeonBuddy.BossManager.IsBossDead(OrmorokBossEntry);
            bool currentBlacklisted = IsTemporarilyPullBlacklisted(current.Guid, nowMs) ||
                Blacklist.Contains(current.Guid) ||
                IsUnitTemporarilyUnattackable(current) ||
                IsExcludedNexusFrayer(fromMapId, current.Entry) ||
                IsRegeneratingNexusFrayer(fromMapId, current.Entry, ormorokDead);
            int currentPack = CountPullPackSize(current);
            if (!currentBlacklisted && (currentPack <= MaxComfortablePackSize || IsVioletHoldPriorityUnit(current)))
                return current;

            WoWUnit? best = null;
            int bestPack = currentBlacklisted ? int.MaxValue : currentPack;
            float bestDistance = currentBlacklisted ? float.MaxValue : from.Distance(current.Location);

            int inspected = 0;
            foreach (var unit in ObjectManager.CachedUnits)
            {
                if (inspected >= MaxPullCandidateCount)
                    break;
                if (unit == null || !unit.IsValid || unit.Dead || unit.Guid == current.Guid ||
                    IsExcludedNexusFrayer(fromMapId, unit.Entry))
                    continue;
                if (!unit.CanSelect || !unit.Attackable || unit.IsNonAttackable || unit.HasAura("Frozen Prison") ||
                    !unit.IsHostile || unit.IsFriendly || unit.IsPlayer || unit.IsPet || unit.IsCritter ||
                    unit.IsNonCombatPet || unit.IsCrowdControlled)
                    continue;
                if (unit.ControllingPlayer != null || unit.Combat)
                    continue;
                if (IsTrivialDungeonSwarmUnit(unit))
                    continue;
                if (SquadPrePullCrowdControl.IsTargetReservedForPrePullCc(unit.Guid, current.Guid) ||
                    SquadCombatCrowdControl.IsTargetReservedForCombatCc(unit.Guid, current.Guid))
                    continue;
                if (Blacklist.Contains(unit.Guid) ||
                    IsTemporarilyPullBlacklisted(unit.Guid, nowMs) ||
                    global::Bots.DungeonBuddy.Profiles.ProfileManager.IsNpcInPullBlackspot(unit))
                    continue;
                if (IsRegeneratingNexusFrayer(fromMapId, unit.Entry, ormorokDead) ||
                    IsUnitTemporarilyUnattackable(unit))
                    continue;

                float distance = from.Distance(unit.Location);
                if (distance > scanRadius)
                    continue;

                inspected++;
                bool isNavigatorLoaded = Navigator.IsNavigatorLoaded;
                bool canNavigateWithinDistance = unit.IsFlying ||
                    CanNavigateWithinDistanceCached(fromMapId, from, unit.Guid, unit.Location, 35f, nowMs);
                if (!IsDungeonPullLineOfSightOrNavigable(
                    unit.InLineOfSight,
                    unit.IsFlying,
                    isNavigatorLoaded,
                    canNavigateWithinDistance))
                    continue;
                int pack = CountPullPackSize(unit);
                if (currentBlacklisted)
                {
                    if (pack < bestPack || (pack == bestPack && distance < bestDistance))
                    {
                        best = unit;
                        bestPack = pack;
                        bestDistance = distance;
                    }
                    continue;
                }

                if (!IsBetterPullCandidate(pack, distance, bestPack, bestDistance))
                    continue;

                best = unit;
                bestPack = pack;
                bestDistance = distance;
            }

            return currentBlacklisted ? best : (best ?? current);
        }

        internal static bool IsPackPullTooRisky(int packSize, float lowestPartyManaPercent, long holdElapsedMs)
        {
            if (packSize <= MaxComfortablePackSize)
                return false;
            if (packSize > MaxBlockedPackSize)
                return false;
            if (holdElapsedMs >= MaxPackPullHoldMs)
                return false;
            return lowestPartyManaPercent < PackPullManaFloor;
        }

        private static bool TargetHasCloseNeighbours(WoWUnit target)
        {
            foreach (var unit in ObjectManager.CachedUnits)
            {
                if (unit == null || !unit.IsValid || unit.Dead || unit.Guid == target.Guid ||
                    IsExcludedNexusFrayerUnit(unit))
                    continue;
                if (!unit.Attackable || unit.IsFriendly || unit.IsPlayer)
                    continue;
                if (unit.Location.Distance(target.Location) > PullPackNeighbourRadius)
                    continue;
                return true;
            }
            return false;
        }

        internal static bool ShouldHoldPaladinDungeonPull(WoWClass playerClass, bool hasChosenSpell, DungeonPullAction action) =>
            ShouldHoldPaladinDungeonPull(playerClass, hasChosenSpell, hasWaitablePullSpell: true, action);

        internal static bool ShouldHoldPaladinDungeonPull(
            WoWClass playerClass, bool hasChosenSpell, bool hasWaitablePullSpell, DungeonPullAction action) =>
            playerClass == WoWClass.Paladin && !hasChosenSpell && hasWaitablePullSpell &&
            action != DungeonPullAction.AbandonAndBlacklist && action != DungeonPullAction.HoldAfterCast;

        private static bool IsPullSpellWaitingOnCooldownWithResources(string spellName, LocalPlayer me)
        {
            WoWSpell? spell = SpellManager.GetSpellByName(spellName);
            if (spell == null)
                return false;
            return spell.CooldownTimeLeft.TotalMilliseconds > 0d &&
                   spell.CooldownTimeLeft.TotalMilliseconds <= 15000d &&
                   me.CurrentPower >= spell.PowerCost;
        }

        internal static bool IsPullCastSettled(bool moving, long now, long stationarySince, float displacement) =>
            !moving && stationarySince > 0 && now >= stationarySince &&
            now - stationarySince >= PullStationarySettleMs && displacement <= 0.15f;

        public static bool TryExecuteSafeDungeonPull(ulong targetGuid)
        {
            var me = StyxWoW.Me;
            if (me == null || !me.IsAlive || me.Combat || targetGuid == 0)
                return false;

            WoWUnit? target = ObjectManager.GetObjectByGuid<WoWUnit>(targetGuid);
            if (target == null || !target.IsValid || target.Dead || target.IsFriendly || !target.Attackable ||
                IsExcludedNexusFrayerUnit(target))
                return false;

            if (target.Combat || target.IsTargetingMyPartyMember || target.IsTargetingMeOrPet)
            {
                if (_meleeFallbackTriedGuid == targetGuid)
                    _meleeFallbackTriedGuid = 0;
                if (_meleeFallbackActiveGuid == targetGuid)
                    _meleeFallbackActiveGuid = 0;
                return false;
            }

            if (_pullApproachBlockedGuid != 0 && _pullApproachBlockedGuid != targetGuid)
            {
                _pullApproachBlockedGuid = 0;
                _pullApproachBlockedSinceMs = 0;
            }
            if (_meleeFallbackTriedGuid != 0 && _meleeFallbackTriedGuid != targetGuid)
                _meleeFallbackTriedGuid = 0;
            if (_meleeFallbackActiveGuid != 0 && _meleeFallbackActiveGuid != targetGuid)
                _meleeFallbackActiveGuid = 0;

            long now = Environment.TickCount64;
            bool isCastingAny = me.IsCasting || me.ChanneledCastingSpellId != 0;
            int activeCastingSpellId = isCastingAny ? me.CastingSpellId : 0;
            string? activeCastingSpellName = isCastingAny ? me.CurrentCastingSpell?.Name : null;
            bool isCastingOpener;
            bool hasRecentCast;
            long elapsed;
            bool losError;
            int failureCount;
            lock (PullStateLock)
            {
                if (PullBlacklistedUntilMs.TryGetValue(targetGuid, out long untilMs))
                {
                    if (now < untilMs)
                        return false;
                    PullBlacklistedUntilMs.Remove(targetGuid);
                }
                if (IsRegeneratingNexusFrayerUnit(target) && IsFrayerPullDeprioritizedLocked(targetGuid, now))
                    return false;

                if (_lastDungeonPullTargetGuid != targetGuid ||
                    (_lastDungeonPullCastUtcMs > 0 && now - _lastDungeonPullCastUtcMs >= PullStateStaleResetMs))
                {
                    _lastDungeonPullTargetGuid = targetGuid;
                    _lastDungeonPullCastUtcMs = 0;
                    _stationaryPullTargetGuid = 0;
                    _stationaryPullSinceMs = 0;
                    _lastDungeonPullSpellId = 0;
                    _lastDungeonPullSpellName = string.Empty;
                    _pullFailureCountForTarget = 0;
                    _lastPullCastCountedFailure = false;
                    _pullLosErrorSinceLastCast = false;
                    _meleeFallbackTriedGuid = 0;
                    _meleeFallbackActiveGuid = 0;
                }

                isCastingOpener = isCastingAny && (_lastDungeonPullSpellId > 0
                    ? activeCastingSpellId == _lastDungeonPullSpellId
                    : (string.IsNullOrEmpty(_lastDungeonPullSpellName) ||
                       string.Equals(activeCastingSpellName, _lastDungeonPullSpellName, StringComparison.OrdinalIgnoreCase)));

                bool hasRecordedCast = _lastDungeonPullCastUtcMs > 0;
                if (hasRecordedCast && isCastingOpener && !_pullLosErrorSinceLastCast)
                    _lastDungeonPullCastUtcMs = Math.Max(_lastDungeonPullCastUtcMs, now);

                hasRecentCast = hasRecordedCast && now - _lastDungeonPullCastUtcMs < PullCastHoldWindowMs;
                elapsed = hasRecordedCast ? now - _lastDungeonPullCastUtcMs : long.MaxValue;
                if (hasRecordedCast && !isCastingOpener && !_pullLosErrorSinceLastCast && !_lastPullCastCountedFailure && elapsed >= PullLosWaitBeforeAdvanceMs)
                {
                    _lastPullCastCountedFailure = true;
                    _pullFailureCountForTarget++;
                }

                losError = _pullLosErrorSinceLastCast;
                failureCount = _pullFailureCountForTarget;
            }

            bool isolatedTarget = !TargetHasCloseNeighbours(target);
            string[] pullSpells = GetPullSpellPriority(
                me.Class,
                isolatedTarget: isolatedTarget,
                targetIsUndeadOrDemon: target.IsUndead || target.IsDemon);

            string? chosenSpell = pullSpells.FirstOrDefault(s =>
                SpellManager.HasSpell(s) &&
                (!string.Equals(s, "Avenger's Shield", StringComparison.OrdinalIgnoreCase) || CanUseTankShieldOnTarget(target)) &&
                SpellManager.CanCast(s, target, checkRange: false, checkMovement: false));

            bool hasWaitablePullSpell = !string.IsNullOrEmpty(chosenSpell) || pullSpells.Any(s =>
                SpellManager.HasSpell(s) &&
                (!string.Equals(s, "Avenger's Shield", StringComparison.OrdinalIgnoreCase) || CanUseTankShieldOnTarget(target)) &&
                IsPullSpellWaitingOnCooldownWithResources(s, me));

            float maxRange = 28f;
            WoWSpell? chosenSpellInfo = null;
            if (!string.IsNullOrEmpty(chosenSpell) && SpellManager.Spells.TryGetValue(chosenSpell, out chosenSpellInfo) && chosenSpellInfo.MaxRange > 5f)
                maxRange = Math.Max(8f, chosenSpellInfo.MaxRange - 1.5f);

            float targetDistance = (float)target.Distance;
            bool isBossInMeleeClearLos =
                SquadDungeonService.IsKnownBossUnit(target) &&
                targetDistance <= MeleePullFallbackRange &&
                target.InLineOfSpellSight &&
                !losError;
            DungeonPullAction action = EvaluateDungeonPullStep(
                targetDistance <= maxRange,
                target.InLineOfSpellSight,
                hasRecentCast,
                elapsed,
                losError,
                failureCount,
                targetDistance,
                isCastingOpener,
                isBossInMeleeClearLos);

            LogTankDecision("pull:" + action,
                $"pull target={target.Name}:{targetGuid} action={action} chosen={chosenSpell ?? "none"} isolated={isolatedTarget} distance={targetDistance:F1} maxRange={maxRange:F1} los={target.InLineOfSpellSight} failures={failureCount} recentCast={hasRecentCast} castingOpener={isCastingOpener} elapsedAfterExpectedCastMs={elapsed} losError={losError}");

            if (ShouldHoldPaladinDungeonPull(me.Class, !string.IsNullOrEmpty(chosenSpell), hasWaitablePullSpell, action))
            {
                if (me.IsMoving)
                    WoWMovement.MoveStop();
                return true;
            }

            switch (action)
            {
                case DungeonPullAction.AbandonAndBlacklist:
                    BlacklistPullTarget(targetGuid, now);
                    SquadPartySyncService.LogAction((!target.InLineOfSpellSight || losError
                        ? "Skipping unreachable LoS pull target "
                        : "Skipping unresponsive pull target ") + target.Name);
                    return false;

                case DungeonPullAction.HoldAfterCast:
                    if (me.IsMoving)
                        WoWMovement.MoveStop();
                    if (!me.IsFacing(target))
                        target.Face();
                    return true;

                case DungeonPullAction.Approach:
                    if (string.IsNullOrEmpty(chosenSpell) && !hasWaitablePullSpell)
                        return false;
                    if (!global::Bots.DungeonBuddy.Helpers.ScriptHelpers.MovementEnabled)
                        return me.Class == WoWClass.Paladin && hasWaitablePullSpell;
                    bool forceMeleeFallback = (failureCount >= 1 || _meleeFallbackActiveGuid == targetGuid) && targetDistance > MeleePullFallbackRange;
                    float approachRange = forceMeleeFallback ? MeleePullFallbackRange : maxRange;
                    bool inApproachRange = !forceMeleeFallback && targetDistance <= maxRange;
                    WoWPoint pullPoint = GetDungeonPullApproachDestination(
                        me.Location,
                        target.Location,
                        approachRange,
                        inApproachRange,
                        forceMeleeFallback,
                        target.InLineOfSpellSight,
                        Navigator.PathPrecision);
                    if (pullPoint.Distance(me.Location) <= Navigator.PathPrecision)
                    {
                        if (me.IsMoving)
                            WoWMovement.MoveStop();
                        if (ShouldAbandonBlockedPullApproach(targetGuid, now))
                        {
                            BlacklistPullTarget(targetGuid, now, IsVioletHoldPriorityUnit(target) ? VioletHoldPortalRetryBlacklistMs : PullBlockedApproachBlacklistMs);
                            PullApproach.ResetTarget(targetGuid);
                            SquadPartySyncService.LogAction("Skipping unreachable pull target " + target.Name);
                            return false;
                        }
                        LogTankDecision("pull:standoff", $"pull=hold reason=no-safe-standoff target={target.Name}:{target.Guid} distance={targetDistance:F1} los={target.InLineOfSpellSight}");
                        return true;
                    }
                    if (!EvaluateSafeTankMove(pullPoint, target.Guid, "pull-approach", out var pullBlockReason, target))
                    {
                        if (pullBlockReason == TankMoveBlockReason.PathUnavailable)
                        {
                            long pathCacheNowMs = Environment.TickCount64;
                            if (!TryGetCachedRawPath(pathCacheNowMs, me.MapId, me.Location, target.Location, out WoWPoint[] targetPath, out bool targetPartial))
                            {
                                targetPath = Navigator.ComputeRawPath(me.Location, target.Location, out targetPartial);
                                CacheRawPath(pathCacheNowMs, me.MapId, me.Location, target.Location, targetPath, targetPartial);
                            }
                            if (!targetPartial)
                            {
                                var pathPullCandidates = ResolvePathBackedPullApproachCandidates(
                                    targetPath,
                                    target.Location,
                                    approachRange,
                                    Navigator.PathPrecision,
                                    target.InLineOfSpellSight);
                                if (pathPullCandidates.Count > 0 &&
                                    PullApproach.TryMoveCandidates(
                                        target.Guid,
                                        me.Location,
                                        target.Location,
                                        pathPullCandidates,
                                        "Approaching dungeon pull " + target.Name,
                                        out _,
                                        isCandidateSafe: (idx, pathPullPoint) =>
                                        {
                                            if (EvaluateSafeTankMove(pathPullPoint, target.Guid, "pull-approach", out pullBlockReason, target))
                                                return true;
                                            LogTankDecision("pull-approach:fallback", $"move=skip-fallback source=pull-approach index={idx} reason={pullBlockReason} target={target.Name}:{targetGuid} destination={pathPullPoint}");
                                            return false;
                                        }))
                                {
                                    ClearPullApproachBlock(targetGuid);
                                    return true;
                                }
                            }
                        }
                        if (pullBlockReason == TankMoveBlockReason.IdleHostileOnPath && !target.InLineOfSpellSight && !me.IsFalling && !Navigator.IsRidingElevator)
                        {
                            WoWPoint[] approachPath = Navigator.GeneratePath(me.Location, pullPoint);
                            WoWPoint safePartialPoint = HasUnsafeVerticalDrop(me.Location, approachPath)
                                ? WoWPoint.Zero
                                : SquadDungeonService.ResolveSafePartialAdvanceStep(
                                    me.Location,
                                    approachPath,
                                    pullPoint,
                                    candidate => candidate != WoWPoint.Zero &&
                                                 IsSafeTankMove(candidate, target.Guid, "pull-approach", target),
                                    minProgressYards: 1.5f,
                                    sampleIntervalYards: 1.0f);
                            if (safePartialPoint != WoWPoint.Zero)
                            {
                                if (PullApproach.TryMove(target, "Approaching dungeon pull " + target.Name, out bool partialRetryDeferred, safePartialPoint))
                                {
                                    ClearPullApproachBlock(targetGuid);
                                    return true;
                                }
                                if (partialRetryDeferred)
                                    return true;
                            }
                        }
                        if (me.IsMoving)
                        {
                            Navigator.Clear();
                            WoWMovement.MoveStop();
                        }
                        if (ShouldAbandonBlockedPullApproach(targetGuid, now))
                        {
                            BlacklistPullTarget(targetGuid, now, IsVioletHoldPriorityUnit(target) ? VioletHoldPortalRetryBlacklistMs : PullBlockedApproachBlacklistMs);
                            PullApproach.ResetTarget(targetGuid);
                            SquadPartySyncService.LogAction("Skipping blocked pull target " + target.Name);
                            return false;
                        }
                        return true;
                    }
                    if (PullApproach.TryMove(target, "Approaching dungeon pull " + target.Name, out bool retryDeferred, pullPoint))
                    {
                        ClearPullApproachBlock(targetGuid);
                        return true;
                    }
                    if (retryDeferred)
                    {
                        if (failureCount == 0 && SquadDungeonService.IsKnownBossUnit(target) &&
                            target.InLineOfSpellSight && !losError && targetDistance <= maxRange + 5f &&
                            ShouldAbandonBlockedPullApproach(targetGuid, now))
                        {
                            BlacklistPullTarget(targetGuid, now, IsVioletHoldPriorityUnit(target) ? VioletHoldPortalRetryBlacklistMs : PullTempBlacklistMs);
                            PullApproach.ResetTarget(targetGuid);
                            SquadPartySyncService.LogAction("Skipping unreachable pull target " + target.Name);
                            return false;
                        }
                        return true;
                    }
                    if (failureCount == 0 && targetDistance <= maxRange && target.InLineOfSpellSight && !losError)
                        break;
                    if (!forceMeleeFallback && _meleeFallbackTriedGuid != targetGuid && !target.InLineOfSpellSight && failureCount == 0 && targetDistance <= maxRange + 5f)
                    {
                        WoWPoint meleePullPoint = GetDungeonPullApproachDestination(
                            me.Location,
                            target.Location,
                            MeleePullFallbackRange,
                            inApproachRange: false,
                            forceMeleeFallback: true,
                            inLineOfSpellSight: false,
                            Navigator.PathPrecision);
                        IReadOnlyList<WoWPoint> meleeCandidatesToTry = Array.Empty<WoWPoint>();
                        bool firstMeleeCandidatePrevalidated = false;
                        if (meleePullPoint.Distance(me.Location) > Navigator.PathPrecision &&
                            EvaluateSafeTankMove(meleePullPoint, target.Guid, "pull-approach", out _, target))
                        {
                            meleeCandidatesToTry = new[] { meleePullPoint };
                            firstMeleeCandidatePrevalidated = true;
                        }
                        else if (meleePullPoint.Distance(me.Location) > Navigator.PathPrecision)
                        {
                            long meleePathNowMs = Environment.TickCount64;
                            if (!TryGetCachedRawPath(meleePathNowMs, me.MapId, me.Location, target.Location, out WoWPoint[] meleePath, out bool meleePartial))
                            {
                                meleePath = Navigator.ComputeRawPath(me.Location, target.Location, out meleePartial);
                                CacheRawPath(meleePathNowMs, me.MapId, me.Location, target.Location, meleePath, meleePartial);
                            }
                            if (!meleePartial)
                            {
                                var pathMeleeCandidates = ResolvePathBackedPullApproachCandidates(
                                    meleePath, target.Location, MeleePullFallbackRange, Navigator.PathPrecision, false);
                                for (int i = 0; i < pathMeleeCandidates.Count; i++)
                                {
                                    WoWPoint pathMeleePoint = pathMeleeCandidates[i];
                                    if (EvaluateSafeTankMove(pathMeleePoint, target.Guid, "pull-approach", out TankMoveBlockReason meleeFallbackReason, target))
                                    {
                                        meleeCandidatesToTry = pathMeleeCandidates.Skip(i).ToArray();
                                        firstMeleeCandidatePrevalidated = true;
                                        break;
                                    }
                                    LogTankDecision("pull-approach:melee-fallback", $"move=skip-fallback source=pull-approach-melee index={i} reason={meleeFallbackReason} target={target.Name}:{targetGuid} destination={pathMeleePoint}");
                                }
                            }
                        }
                        if (meleeCandidatesToTry.Count > 0)
                        {
                            _meleeFallbackTriedGuid = targetGuid;
                            _meleeFallbackActiveGuid = targetGuid;
                            PullApproach.ResetTarget(targetGuid);
                            if (PullApproach.TryMoveCandidates(
                                target.Guid,
                                me.Location,
                                target.Location,
                                meleeCandidatesToTry,
                                "Approaching dungeon pull " + target.Name,
                                out _,
                                isCandidateSafe: (idx, pathMeleePoint) =>
                                {
                                    if (firstMeleeCandidatePrevalidated && idx == 0)
                                        return true;
                                    if (EvaluateSafeTankMove(pathMeleePoint, target.Guid, "pull-approach", out TankMoveBlockReason meleeFallbackReason, target))
                                        return true;
                                    LogTankDecision("pull-approach:melee-fallback", $"move=skip-fallback source=pull-approach-melee index={idx} reason={meleeFallbackReason} target={target.Name}:{targetGuid} destination={pathMeleePoint}");
                                    return false;
                                }))
                            {
                                ClearPullApproachBlock(targetGuid);
                                return true;
                            }
                        }
                    }
                    if (failureCount == 0 && SquadDungeonService.IsKnownBossUnit(target) && target.InLineOfSpellSight && !losError &&
                        targetDistance <= maxRange + 5f && !ShouldAbandonBlockedPullApproach(targetGuid, now))
                    {
                        return true;
                    }
                    BlacklistPullTarget(targetGuid, now, IsVioletHoldPriorityUnit(target) ? VioletHoldPortalRetryBlacklistMs : PullTempBlacklistMs);
                    PullApproach.ResetTarget(targetGuid);
                    SquadPartySyncService.LogAction("Skipping unreachable pull target " + target.Name);
                    return false;
            }
            ClearPullApproachBlock(targetGuid);

            if (string.IsNullOrEmpty(chosenSpell))
                return false;

            if (chosenSpellInfo?.CastTime > 0)
            {
                now = Environment.TickCount64;
                var clickType = WoWMovement.ClickToMoveInfo.Type;
                bool moving = me.IsMoving || Navigator.HasActivePath ||
                    clickType == WoWMovement.ClickToMoveType.Move || clickType == WoWMovement.ClickToMoveType.AttackPosition ||
                    clickType == WoWMovement.ClickToMoveType.AttackGuid ||
                    (WoWMovement.ActiveInputControl.Flags & (WoWMovement.MovementDirection.MoveMask | WoWMovement.MovementDirection.StrafeMask)) != 0;
                if (moving || _stationaryPullTargetGuid != targetGuid || _stationaryPullSinceMs == 0 ||
                    _stationaryPullPosition.Distance(me.Location) > 0.15f)
                {
                    if (moving || Navigator.HasActivePath)
                    {
                        Navigator.Clear();
                        WoWMovement.MoveStop();
                    }
                    _stationaryPullTargetGuid = targetGuid;
                    _stationaryPullSinceMs = moving ? 0 : Environment.TickCount64;
                    _stationaryPullPosition = me.Location;
                    LogTankDecision("pull:settle", $"pull=hold reason=waiting-to-stop target={target.Name}:{target.Guid} moving={moving} position={me.Location} spell={chosenSpell}");
                    return true;
                }
                if (!IsPullCastSettled(moving, now, _stationaryPullSinceMs, _stationaryPullPosition.Distance(me.Location)))
                    return true;
            }
            else if (me.IsMoving)
            {
                WoWMovement.MoveStop();
            }

            if (me.CurrentTargetGuid != target.Guid)
                target.Target();

            if (!me.IsFacing(target))
                target.Face();

            if (SpellManager.CanCast(chosenSpell, target, true, true) && SpellManager.Cast(chosenSpell, target))
            {
                lock (PullStateLock)
                {
                    _lastDungeonPullTargetGuid = targetGuid;
                    _lastDungeonPullCastUtcMs = ExpectedPullCastEnd(now, chosenSpellInfo?.CastTime ?? 0);
                    _stationaryPullTargetGuid = 0;
                    _stationaryPullSinceMs = 0;
                    _lastDungeonPullSpellId = chosenSpellInfo != null ? (int)chosenSpellInfo.Id : 0;
                    _lastDungeonPullSpellName = chosenSpell;
                    _lastPullCastCountedFailure = false;
                    _pullLosErrorSinceLastCast = false;
                    if (_meleeFallbackTriedGuid == targetGuid)
                        _meleeFallbackTriedGuid = 0;
                    if (_meleeFallbackActiveGuid == targetGuid)
                        _meleeFallbackActiveGuid = 0;
                }
                SquadPartySyncService.LogAction("Pulling " + target.Name + " with " + chosenSpell);
                return true;
            }

            return false;
        }

        private static bool ShouldAbandonBlockedPullApproach(ulong targetGuid, long nowMs)
        {
            if (_pullApproachBlockedGuid != targetGuid || _pullApproachBlockedSinceMs <= 0)
            {
                _pullApproachBlockedGuid = targetGuid;
                _pullApproachBlockedSinceMs = nowMs;
                return false;
            }

            return nowMs >= _pullApproachBlockedSinceMs && nowMs - _pullApproachBlockedSinceMs >= PullApproachBlockedTimeoutMs;
        }

        private static void ClearPullApproachBlock(ulong targetGuid)
        {
            if (_pullApproachBlockedGuid == targetGuid)
            {
                _pullApproachBlockedGuid = 0;
                _pullApproachBlockedSinceMs = 0;
            }
        }
    }
}
