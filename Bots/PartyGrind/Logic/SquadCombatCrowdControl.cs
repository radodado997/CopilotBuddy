using System;
using System.Collections.Generic;
using System.Linq;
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
    internal static class SquadCombatCrowdControl
    {
        private sealed class CombatAssignment
        {
            public ulong MemberGuid;
            public string SpellName = string.Empty;
            public ulong TargetGuid;
        }

        private static readonly Dictionary<ulong, long> CastAttemptUtcMs = new();
        private static readonly Dictionary<string, long> DecisionLogTimes = new(StringComparer.Ordinal);
        private static readonly HashSet<ulong> LastReservedTargetGuids = new();
        private static readonly HashSet<ulong> LastReservedBreakableTargetGuids = new();
        private static long _lastReservedUpdatedUtcMs;
        private static ulong _localCcTargetGuid;
        private static string _localCcSpellName = string.Empty;
        private static long _localCcCastUtcMs;
        private static long _localCcCastLastSeenActiveUtcMs;
        private static long _localCcExpectedCastMs;
        private static bool _localCcCastObservedActive;
        private const long FailedCastRetryMs = 8000L;
        private const long ReservedTargetTtlMs = 2000L;
        private const long WaitEntryRetentionMs = 60000L;
        private const float CombatScanRadius = 45f;

        public static void Reset()
        {
            CastAttemptUtcMs.Clear();
            DecisionLogTimes.Clear();
            LastReservedTargetGuids.Clear();
            LastReservedBreakableTargetGuids.Clear();
            _lastReservedUpdatedUtcMs = 0;
            ClearLocalCastState();
        }

        internal static int ResolveActiveMobThreshold(int configuredThreshold) =>
            Math.Max(2, configuredThreshold);

        internal static int ResolveMaxActiveTargetsAllowed(int configuredThreshold) =>
            ResolveActiveMobThreshold(configuredThreshold) - 1;

        internal static bool IsFeatureActive(
            bool squadActive,
            bool dungeonModeActive,
            bool enableCombatCc,
            int configuredThreshold) =>
            squadActive && dungeonModeActive && enableCombatCc && ResolveActiveMobThreshold(configuredThreshold) >= 2;

        internal static bool CanActAsCombatCcCaster(SquadRole role) =>
            role != SquadRole.TankLeader && role != SquadRole.Healer;

        internal static int ComputeExcessCcCount(int activeEngagedCount, int configuredThreshold)
        {
            int threshold = ResolveActiveMobThreshold(configuredThreshold);
            if (activeEngagedCount < threshold)
                return 0;
            return activeEngagedCount - ResolveMaxActiveTargetsAllowed(configuredThreshold);
        }

        internal static int ComputeEffectiveExcessCcCount(
            int activeEngagedCount,
            int configuredThreshold,
            bool bossEncounterActive) =>
            bossEncounterActive ? 0 : ComputeExcessCcCount(activeEngagedCount, configuredThreshold);

        internal static bool DoesDamageBreakCrowdControl(string spellName) =>
            !string.Equals(spellName, "Banish", StringComparison.OrdinalIgnoreCase);

        internal static bool IsCandidateEligibleForCombatCc(
            ulong unitGuid,
            ulong focusGuid,
            bool isAliveAttackableHostile,
            bool isBoss,
            bool isCrowdControlled,
            bool isEngagedWithSquad,
            bool hasActiveDamagingDot,
            string spellName,
            bool isDeprioritizedFrayer = false)
        {
            if (unitGuid == 0 || unitGuid == focusGuid)
                return false;
            if (!isAliveAttackableHostile || isBoss || isCrowdControlled || !isEngagedWithSquad || isDeprioritizedFrayer)
                return false;
            if (hasActiveDamagingDot && DoesDamageBreakCrowdControl(spellName))
                return false;
            return true;
        }

        internal static ulong GetLocalControlledTargetGuid()
        {
            if (!SquadContext.ActiveDungeonCombatCcEnabled)
            {
                var currentMe = StyxWoW.Me;
                if (currentMe != null)
                    StopLocalCcCastIfActive(currentMe);
                ClearLocalCastState();
                return 0UL;
            }

            if (_localCcCastUtcMs <= 0 || _localCcTargetGuid == 0UL)
                return 0UL;

            WoWUnit? target = ObjectManager.GetObjectByGuid<WoWUnit>(_localCcTargetGuid);
            if (SquadTankBridge.IsExcludedNexusFrayerUnit(target))
            {
                ClearLocalCastState();
                return 0UL;
            }

            return _localCcTargetGuid;
        }

        internal static bool IsCastingLocalCrowdControlSpell(string spellName) =>
            _localCcTargetGuid != 0 && _localCcCastUtcMs > 0 &&
            string.Equals(spellName, _localCcSpellName, StringComparison.OrdinalIgnoreCase);

        internal static bool IsTargetReservedForCombatCc(
            ulong targetGuid,
            ulong excludedFocusGuid = 0UL,
            bool aoeBreakableOnly = false)
        {
            if (!SquadContext.ActiveDungeonCombatCcEnabled || targetGuid == 0 || targetGuid == excludedFocusGuid)
                return false;
            if (SquadTankBridge.IsExcludedNexusFrayerUnit(ObjectManager.GetObjectByGuid<WoWUnit>(targetGuid)))
                return false;
            if (_localCcTargetGuid == targetGuid && _localCcCastUtcMs > 0 &&
                (!aoeBreakableOnly || DoesDamageBreakCrowdControl(_localCcSpellName)))
                return true;

            SquadLeaderState? leader = SquadContext.GetLeaderStateSnapshot();
            if (leader?.Members != null)
            {
                foreach (SquadMemberSummary member in leader.Members)
                {
                    if (member.IsConnected && !member.IsDead && !member.IsGhost &&
                        (!leader.HasValidMap || member.MapId == leader.MapId) &&
                        member.CombatCcTargetGuid == targetGuid)
                    {
                        if (!aoeBreakableOnly)
                            return true;

                        string spellName = SquadPrePullCrowdControl.ResolveSpell(
                            member.Class,
                            member.KnownCrowdControlSpells,
                            allowReservedFallback: false);
                        if (string.IsNullOrEmpty(spellName) || DoesDamageBreakCrowdControl(spellName))
                            return true;
                    }
                }
            }

            if (_lastReservedUpdatedUtcMs > 0 &&
                Environment.TickCount64 - _lastReservedUpdatedUtcMs <= ReservedTargetTtlMs &&
                (aoeBreakableOnly ? LastReservedBreakableTargetGuids : LastReservedTargetGuids).Contains(targetGuid))
            {
                return true;
            }

            return false;
        }

        internal static bool TryRunLocalTick(ulong focusGuid)
        {
            var me = StyxWoW.Me;
            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            if (me == null || !me.IsValid || me.Dead || me.IsGhost || me.IsMounted)
            {
                LastReservedTargetGuids.Clear();
                LastReservedBreakableTargetGuids.Clear();
                ClearLocalCastState();
                return false;
            }

            var leader = SquadContext.GetLeaderStateSnapshot();
            bool combatCcEnabled = SquadContext.ResolveDungeonCombatCcEnabled(leader, settings);
            int combatCcThreshold = SquadContext.ResolveDungeonCombatCcThreshold(leader, settings);
            if (!IsFeatureActive(
                    SquadContext.IsActive,
                    SquadContext.IsDungeonModeActive,
                    combatCcEnabled,
                    combatCcThreshold) ||
                !SquadDungeonService.IsInDungeonMap(me) ||
                !CanActAsCombatCcCaster(settings.Role))
            {
                if (!combatCcEnabled)
                    StopLocalCcCastIfActive(me);
                LastReservedTargetGuids.Clear();
                LastReservedBreakableTargetGuids.Clear();
                _lastReservedUpdatedUtcMs = 0;
                ClearLocalCastState();
                return false;
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            CleanupExpiredEntries(now);

            if (leader == null || leader.Members == null || leader.Members.Count == 0)
            {
                ClearLocalCastState();
                return false;
            }

            if (SquadTankBridge.IsExcludedNexusFrayerUnit(ObjectManager.GetObjectByGuid<WoWUnit>(focusGuid)))
                focusGuid = 0UL;

            List<WoWUnit> activeEnemies = CollectEngagedActiveEnemies(me, leader, focusGuid);
            WoWUnit? activeFocusUnit = focusGuid != 0 ? ObjectManager.GetObjectByGuid<WoWUnit>(focusGuid) : null;
            bool bossEncounterActive = SquadDungeonService.IsKnownBossUnit(activeFocusUnit) ||
                                       activeEnemies.Any(SquadDungeonService.IsKnownBossUnit);
            int excessNeeded = ComputeEffectiveExcessCcCount(
                activeEnemies.Count,
                combatCcThreshold,
                bossEncounterActive);
            if (excessNeeded <= 0)
            {
                StopLocalCcCastIfActive(me);
                LastReservedTargetGuids.Clear();
                LastReservedBreakableTargetGuids.Clear();
                ClearLocalCastState();
                return false;
            }

            if (_localCcTargetGuid != 0)
            {
                if (focusGuid != 0 && _localCcTargetGuid == focusGuid)
                {
                    StopLocalCcCastIfActive(me);
                    LastReservedTargetGuids.Remove(_localCcTargetGuid);
                    LastReservedBreakableTargetGuids.Remove(_localCcTargetGuid);
                    ClearLocalCastState();
                    return false;
                }

                var castingTarget = ObjectManager.GetObjectByGuid<WoWUnit>(_localCcTargetGuid);
                bool castingAssigned = me.IsCasting &&
                    (me.CastingSpell == null ||
                     string.Equals(me.CastingSpell.Name, _localCcSpellName, StringComparison.OrdinalIgnoreCase));
                if (castingAssigned)
                {
                    _localCcCastLastSeenActiveUtcMs = now;
                    _localCcCastObservedActive = true;
                }

                var activeOutcome = SquadPrePullCrowdControl.EvaluateLocalCastOutcome(
                    castingTarget != null && castingTarget.IsValid && !castingTarget.Dead,
                    _localCcCastUtcMs,
                    _localCcCastLastSeenActiveUtcMs,
                    SquadCcSafety.IsCrowdControlDisqualifyingTarget(castingTarget),
                    castingAssigned,
                    now,
                    _localCcExpectedCastMs,
                    _localCcCastObservedActive);

                switch (activeOutcome)
                {
                    case SquadPrePullCrowdControl.LocalCcCastOutcome.HoldDuringCastOrGrace:
                        return true;
                    case SquadPrePullCrowdControl.LocalCcCastOutcome.Succeeded:
                        if (castingTarget != null)
                            CastAttemptUtcMs.Remove(castingTarget.Guid);
                        ClearLocalCastState();
                        return false;
                    case SquadPrePullCrowdControl.LocalCcCastOutcome.FailedOrTimedOut:
                        bool observed = _localCcCastObservedActive;
                        CastAttemptUtcMs[_localCcTargetGuid] =
                            SquadPrePullCrowdControl.ComputeRetryAttemptStamp(now, observed);
                        Trace("combat-cc-timeout:" + _localCcTargetGuid,
                            "member={0} action=backoff reason=cc-aura-not-observed spell={1} target={2} castObserved={3}",
                            me.Name, _localCcSpellName, _localCcTargetGuid, observed);
                        ClearLocalCastState();
                        break;
                    default:
                        ClearLocalCastState();
                        break;
                }
            }

            List<CombatAssignment> plan = BuildCombatPlan(me, leader, focusGuid, activeEnemies, combatCcThreshold, now);
            LastReservedTargetGuids.Clear();
            LastReservedBreakableTargetGuids.Clear();
            foreach (CombatAssignment item in plan)
            {
                LastReservedTargetGuids.Add(item.TargetGuid);
                if (DoesDamageBreakCrowdControl(item.SpellName))
                    LastReservedBreakableTargetGuids.Add(item.TargetGuid);
            }
            _lastReservedUpdatedUtcMs = Environment.TickCount64;

            CombatAssignment? local = plan.FirstOrDefault(a => a.MemberGuid == me.Guid);
            if (local == null)
                return false;

            WoWUnit? target = activeEnemies.FirstOrDefault(u => u.Guid == local.TargetGuid) ??
                              ObjectManager.GetObjectByGuid<WoWUnit>(local.TargetGuid);
            if (target == null || !target.IsValid || target.Dead ||
                SquadCcSafety.IsCrowdControlDisqualifyingTarget(target))
                return false;

            if (me.Class == WoWClass.Druid && me.Shapeshift != ShapeshiftForm.Normal)
            {
                Lua.DoString("CancelShapeshiftForm()");
                return true;
            }

            float castRange = SquadPrePullCrowdControl.GetCcAssignmentRange(local.SpellName);
            float distToTarget = target.Location.Distance(me.Location);
            bool withinSpellRangeWithLos = distToTarget <= castRange && target.InLineOfSpellSight;
            if (!withinSpellRangeWithLos &&
                (!target.InLineOfSpellSight || distToTarget > Math.Max(1f, castRange - 2f)))
            {
                WoWUnit? focusUnit = focusGuid != 0 ? ObjectManager.GetObjectByGuid<WoWUnit>(focusGuid) : null;
                WoWPoint approachPoint = SquadPrePullCrowdControl.GetPrePullCcApproachDestination(
                    me.Location, target.Location, local.SpellName, target.InLineOfSpellSight, 0.5f);
                if (approachPoint.Distance(me.Location) <= 0.5f)
                {
                    CastAttemptUtcMs[target.Guid] = now;
                    return false;
                }

                if (!SquadTankBridge.EvaluateSafeTankMove(
                        approachPoint,
                        focusUnit?.Guid ?? target.Guid,
                        "combat-cc",
                        out var ccBlockReason,
                        focusUnit,
                        target.Guid))
                {
                    WoWPoint safePartialPoint = WoWPoint.Zero;
                    if (ccBlockReason == SquadTankBridge.TankMoveBlockReason.PathUnavailable ||
                        ccBlockReason == SquadTankBridge.TankMoveBlockReason.IdleHostileOnPath)
                    {
                        WoWPoint TryResolveSafeCcPrefix(WoWPoint candidateTarget)
                        {
                            WoWPoint[] candidatePath = Navigator.GeneratePath(me.Location, candidateTarget);
                            return SquadDungeonService.ResolveSafePartialAdvanceStep(
                                me.Location,
                                candidatePath,
                                candidateTarget,
                                candidate => candidate != WoWPoint.Zero &&
                                             SquadTankBridge.IsSafeTankMove(
                                                 candidate,
                                                 focusUnit?.Guid ?? target.Guid,
                                                 "combat-cc",
                                                 focusUnit,
                                                 target.Guid),
                                minProgressYards: 1.5f,
                                sampleIntervalYards: 1.0f,
                                isEligibleDestination: candidate => candidate.Distance(target.Location) < distToTarget - 1.0f);
                        }

                        var (tankKnown, tankPos) = PartyGrindBot.TryGetEffectiveTankPosition(leader, me.MapId);
                        bool tankImprovesTargetDistance = tankKnown &&
                            tankPos != WoWPoint.Zero &&
                            tankPos.Distance(me.Location) > 2.0f &&
                            tankPos.Distance(target.Location) < distToTarget - 1.5f;
                        if (tankImprovesTargetDistance)
                            safePartialPoint = TryResolveSafeCcPrefix(tankPos);
                        if (safePartialPoint == WoWPoint.Zero)
                            safePartialPoint = TryResolveSafeCcPrefix(approachPoint);
                    }
                    if (safePartialPoint == WoWPoint.Zero)
                    {
                        CastAttemptUtcMs[target.Guid] = now;
                        return false;
                    }
                    approachPoint = safePartialPoint;
                }

                MoveResult moveResult = Navigator.MoveTo(approachPoint, "Approaching combat CC target");
                if (moveResult == MoveResult.ReachedDestination ||
                    moveResult == MoveResult.PathGenerationFailed ||
                    moveResult == MoveResult.Failed)
                {
                    CastAttemptUtcMs[target.Guid] = now;
                    return false;
                }

                Trace("combat-cc-approach:" + target.Guid,
                    "member={0} action=move reason=combat-cc-approach spell={1} target={2}:{3} distance={4:F1}",
                    me.Name, local.SpellName, target.Name, target.Guid, distToTarget);
                return true;
            }

            if (CastAttemptUtcMs.TryGetValue(target.Guid, out long lastAttempt) && now - lastAttempt < FailedCastRetryMs)
                return false;

            if (IsTargetReservedByOtherCaster(leader, me.Guid, target.Guid))
                return false;

            if (!SquadPrePullCrowdControl.TryPrepareAndDispatchCcCast(
                me,
                target,
                local.SpellName,
                now,
                CastAttemptUtcMs,
                out bool holdTick,
                out long expectedCastMs))
            {
                return holdTick;
            }

            _localCcTargetGuid = target.Guid;
            _localCcSpellName = local.SpellName;
            _localCcCastUtcMs = now;
            _localCcCastLastSeenActiveUtcMs = now;
            _localCcExpectedCastMs = expectedCastMs;
            _localCcCastObservedActive = false;
            Trace("combat-cc-cast:" + target.Guid,
                "member={0} action=combat-cc spell={1} target={2}:{3} activeCount={4} threshold={5}",
                me.Name, local.SpellName, target.Name, target.Guid, activeEnemies.Count, combatCcThreshold);
            return true;
        }

        private static List<WoWUnit> CollectEngagedActiveEnemies(LocalPlayer me, SquadLeaderState leader, ulong focusGuid)
        {
            var result = new List<WoWUnit>();
            var memberGuids = SquadContext.GetKnownMemberGuids();
            WoWUnit? focusUnit = focusGuid != 0 ? ObjectManager.GetObjectByGuid<WoWUnit>(focusGuid) : null;
            WoWPoint anchor = focusUnit != null && focusUnit.IsValid
                ? focusUnit.Location
                : (leader.LeaderGuid != 0 ? new WoWPoint(leader.X, leader.Y, leader.Z) : me.Location);

            bool anySquadCombat = me.Combat || leader.InCombat;
            foreach (WoWUnit? unit in ObjectManager.CachedUnits)
            {
                if (unit == null || !IsHostileEnemy(unit) ||
                    SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit) ||
                    SquadTankBridge.IsUnitTemporarilyUnattackable(unit))
                    continue;
                if (unit.Location.Distance(anchor) > CombatScanRadius && unit.Location.Distance(me.Location) > CombatScanRadius)
                    continue;

                bool engaged = unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet ||
                               (unit.CurrentTargetGuid != 0 && memberGuids.Contains(unit.CurrentTargetGuid)) ||
                               unit.Guid == focusGuid ||
                               (SquadContext.ActivePullCommitGuid != 0 && unit.Guid == SquadContext.ActivePullCommitGuid) ||
                               (unit.Combat && (unit.CurrentTargetGuid == 0 || unit.TaggedByMe));
                if (!engaged)
                    continue;

                if (unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet ||
                    (unit.CurrentTargetGuid != 0 && memberGuids.Contains(unit.CurrentTargetGuid)) ||
                    (unit.Combat && (unit.CurrentTargetGuid == 0 || unit.TaggedByMe)))
                    anySquadCombat = true;

                result.Add(unit);
            }

            return anySquadCombat ? result : new List<WoWUnit>();
        }

        private static List<CombatAssignment> BuildCombatPlan(
            LocalPlayer me,
            SquadLeaderState leader,
            ulong focusGuid,
            List<WoWUnit> activeEnemies,
            int configuredThreshold,
            long nowUtcMs)
        {
            int maxActive = ResolveMaxActiveTargetsAllowed(configuredThreshold);
            int excessNeeded = ComputeExcessCcCount(activeEnemies.Count, configuredThreshold);
            if (excessNeeded <= 0)
                return new List<CombatAssignment>();

            var actors = (leader.Members ?? new List<SquadMemberSummary>())
                .Where(member => member.IsConnected && !member.IsDead && !member.IsGhost &&
                                 member.MapId == me.MapId &&
                                 CanActAsCombatCcCaster(member.Role))
                .Select(member => new
                {
                    Member = member,
                    Spell = SquadPrePullCrowdControl.ResolveSpell(
                        member.Class,
                        member.KnownCrowdControlSpells,
                        allowReservedFallback: false)
                })
                .Where(item => !string.IsNullOrEmpty(item.Spell) &&
                               !IsCasterAlreadyMaintainingCc(item.Member.Guid, item.Spell))
                .OrderBy(item => SquadPrePullCrowdControl.ClassOrder(item.Member.Class))
                .ThenBy(item => item.Member.Guid)
                .ToList();
            if (actors.Count == 0)
                return new List<CombatAssignment>();

            WoWPoint tankPos = leader.LeaderGuid != 0 ? new WoWPoint(leader.X, leader.Y, leader.Z) : me.Location;
            var keptGuids = new HashSet<ulong>();
            if (focusGuid != 0 && activeEnemies.Any(u => u.Guid == focusGuid))
                keptGuids.Add(focusGuid);

            foreach (WoWUnit enemy in activeEnemies
                .Where(u => !keptGuids.Contains(u.Guid))
                .OrderByDescending(SquadDungeonService.IsKnownBossUnit)
                .ThenBy(u => SquadCcSafety.IsExcludedFromCrowdControlUnit(u) ? 0 : 1)
                .ThenBy(u => SquadTankBridge.IsRegeneratingNexusFrayerUnit(u) ? 1 : 0)
                .ThenByDescending(u => actors.Any(a =>
                    SquadPrePullCrowdControl.IsCompatibleTarget(a.Member.Class, a.Spell, u.CreatureType)) ? 0 : 1)
                .ThenByDescending(HasActiveDamagingDot)
                .ThenByDescending(u => u.Guid == leader.SecondaryTargetGuid)
                .ThenBy(u => u.HealthPercent)
                .ThenBy(u => u.Location.Distance(tankPos))
                .ThenBy(u => u.Guid))
            {
                if (keptGuids.Count >= maxActive)
                    break;
                keptGuids.Add(enemy.Guid);
            }

            List<WoWUnit> excessCandidates = activeEnemies
                .Where(u => !keptGuids.Contains(u.Guid) &&
                            !SquadDungeonService.IsKnownBossUnit(u) &&
                            !SquadTankBridge.IsRegeneratingNexusFrayerUnit(u) &&
                            !SquadCcSafety.IsExcludedFromCrowdControlUnit(u))
                .OrderByDescending(u => u.HealthPercent)
                .ThenByDescending(u => u.Location.Distance(tankPos))
                .ThenBy(u => u.Guid)
                .ToList();

            if (excessCandidates.Count == 0)
                return new List<CombatAssignment>();

            var assignedTargets = new HashSet<ulong>();
            var plan = new List<CombatAssignment>();
            var planByMember = new Dictionary<ulong, CombatAssignment>();

            foreach (var actor in actors)
            {
                if (planByMember.Count >= excessNeeded)
                    break;

                ulong advertisedGuid = actor.Member.CombatCcTargetGuid;
                if (advertisedGuid == 0 || assignedTargets.Contains(advertisedGuid))
                    continue;

                WoWUnit? reservedUnit = excessCandidates.FirstOrDefault(u => u.Guid == advertisedGuid);
                if (reservedUnit == null ||
                    !SquadPrePullCrowdControl.IsCompatibleTarget(actor.Member.Class, actor.Spell, reservedUnit.CreatureType))
                    continue;

                assignedTargets.Add(advertisedGuid);
                planByMember[actor.Member.Guid] = new CombatAssignment
                {
                    MemberGuid = actor.Member.Guid,
                    SpellName = actor.Spell,
                    TargetGuid = advertisedGuid
                };
            }

            for (int actorIndex = 0; actorIndex < actors.Count; actorIndex++)
            {
                if (planByMember.Count >= excessNeeded)
                    break;

                var actor = actors[actorIndex];
                if (planByMember.ContainsKey(actor.Member.Guid))
                    continue;
                WoWPoint actorLocation = SquadPrePullCrowdControl.GetMemberLocation(actor.Member, me);
                WoWUnit? chosen = null;
                int chosenCompatCount = int.MaxValue;
                float chosenScore = float.MaxValue;
                foreach (WoWUnit unit in excessCandidates)
                {
                    if (assignedTargets.Contains(unit.Guid))
                        continue;
                    if (actor.Member.Guid == me.Guid &&
                        CastAttemptUtcMs.TryGetValue(unit.Guid, out long lastFail) &&
                        nowUtcMs - lastFail < FailedCastRetryMs)
                        continue;
                    if (!SquadPrePullCrowdControl.IsCompatibleTarget(actor.Member.Class, actor.Spell, unit.CreatureType))
                        continue;

                    bool hasDot = DoesDamageBreakCrowdControl(actor.Spell) &&
                                  HasActiveDamagingDot(unit);
                    if (!IsCandidateEligibleForCombatCc(
                            unit.Guid,
                            focusGuid,
                            isAliveAttackableHostile: true,
                            isBoss: SquadDungeonService.IsKnownBossUnit(unit),
                            isCrowdControlled: SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit),
                            isEngagedWithSquad: true,
                            hasActiveDamagingDot: hasDot,
                            actor.Spell,
                            isDeprioritizedFrayer: SquadTankBridge.IsExcludedNexusFrayerUnit(unit) ||
                                SquadTankBridge.IsRegeneratingNexusFrayerUnit(unit) ||
                                SquadCcSafety.IsExcludedFromCrowdControlUnit(unit)))
                    {
                        continue;
                    }

                    if (!SquadPrePullCrowdControl.IsCcTargetApproachable(actorLocation, unit.Location))
                        continue;

                    int compatibleActors = 0;
                    for (int otherIndex = actorIndex + 1; otherIndex < actors.Count; otherIndex++)
                    {
                        var other = actors[otherIndex];
                        if (!planByMember.ContainsKey(other.Member.Guid) &&
                            SquadPrePullCrowdControl.IsCompatibleTarget(other.Member.Class, other.Spell, unit.CreatureType))
                            compatibleActors++;
                    }

                    float dist = actorLocation.Distance(unit.Location);
                    float range = SquadPrePullCrowdControl.GetCcAssignmentRange(actor.Spell);
                    float score = dist <= range ? dist : dist + 60f;
                    if (chosen == null ||
                        compatibleActors < chosenCompatCount ||
                        (compatibleActors == chosenCompatCount &&
                         (score < chosenScore || (MathF.Abs(score - chosenScore) < 0.01f && unit.Guid < chosen.Guid))))
                    {
                        chosen = unit;
                        chosenCompatCount = compatibleActors;
                        chosenScore = score;
                    }
                }

                if (chosen == null)
                    continue;

                assignedTargets.Add(chosen.Guid);
                planByMember[actor.Member.Guid] = new CombatAssignment
                {
                    MemberGuid = actor.Member.Guid,
                    SpellName = actor.Spell,
                    TargetGuid = chosen.Guid
                };
            }

            foreach (var actor in actors)
            {
                if (planByMember.TryGetValue(actor.Member.Guid, out CombatAssignment? assignment))
                    plan.Add(assignment);
            }

            return plan;
        }

        private static bool IsTargetReservedByOtherCaster(SquadLeaderState? leader, ulong localGuid, ulong targetGuid)
        {
            if (targetGuid == 0 || leader?.Members == null)
                return false;

            foreach (SquadMemberSummary member in leader.Members)
            {
                if (member.Guid != localGuid && member.IsConnected && !member.IsDead && !member.IsGhost &&
                    (!leader.HasValidMap || member.MapId == leader.MapId) &&
                    member.CombatCcTargetGuid == targetGuid)
                    return true;
            }

            return false;
        }

        private static bool IsHostileEnemy(WoWUnit unit) =>
            unit.IsValid && !unit.Dead && unit.Attackable && !unit.IsFriendly &&
            !SquadTankBridge.IsExcludedNexusFrayerUnit(unit) &&
            !SquadTankBridge.IsTrivialDungeonSwarmUnit(unit) &&
            !unit.IsPlayer && !unit.IsPet && !unit.IsNonCombatPet && !unit.IsCritter &&
            unit.ControllingPlayer == null;

        private static bool IsCasterAlreadyMaintainingCc(ulong casterGuid, string spellName)
        {
            if (casterGuid == 0 || string.IsNullOrEmpty(spellName))
                return false;

            foreach (WoWUnit? unit in ObjectManager.CachedUnits)
            {
                if (unit == null || !unit.IsValid || unit.Dead ||
                    SquadTankBridge.IsExcludedNexusFrayerUnit(unit) ||
                    !SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit))
                    continue;
                if (unit.GetAllAuras().Any(aura =>
                    aura != null && aura.IsActive &&
                    aura.CreatorGuid == casterGuid &&
                    string.Equals(aura.Name, spellName, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasActiveDamagingDot(WoWUnit unit)
        {
            foreach (WoWAura aura in unit.GetAllAuras())
            {
                if (aura == null || !aura.IsHarmful || !aura.IsActive || aura.Spell == null)
                    continue;

                foreach (SpellEffect effect in aura.Spell.SpellEffects)
                {
                    if (effect != null &&
                        (effect.AuraType == WoWApplyAuraType.PeriodicDamage ||
                         effect.AuraType == WoWApplyAuraType.PeriodicDamagePercent))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static void StopLocalCcCastIfActive(LocalPlayer me)
        {
            if (_localCcTargetGuid != 0 &&
                !string.IsNullOrEmpty(_localCcSpellName) &&
                me.IsCasting &&
                (me.CastingSpell == null ||
                 string.Equals(me.CastingSpell.Name, _localCcSpellName, StringComparison.OrdinalIgnoreCase)))
            {
                SpellManager.StopCasting();
            }
        }

        private static void ClearLocalCastState()
        {
            bool hadTarget = _localCcTargetGuid != 0;
            _localCcTargetGuid = 0;
            _localCcSpellName = string.Empty;
            _localCcCastUtcMs = 0;
            _localCcCastLastSeenActiveUtcMs = 0;
            _localCcExpectedCastMs = 0;
            _localCcCastObservedActive = false;
            if (hadTarget)
                SquadPartySyncService.MarkActivity();
        }

        private static void CleanupExpiredEntries(long now)
        {
            foreach (ulong guid in CastAttemptUtcMs.Where(e => now >= e.Value && now - e.Value > WaitEntryRetentionMs)
                .Select(e => e.Key).ToArray())
            {
                CastAttemptUtcMs.Remove(guid);
            }

            long tickNow = Environment.TickCount64;
            foreach (string key in DecisionLogTimes.Where(e => tickNow >= e.Value && tickNow - e.Value > WaitEntryRetentionMs)
                .Select(e => e.Key).ToArray())
            {
                DecisionLogTimes.Remove(key);
            }
        }

        private static void Trace(string key, string format, params object[] args)
        {
            long now = Environment.TickCount64;
            if (DecisionLogTimes.TryGetValue(key, out long last) && now >= last && now - last < 5000L)
                return;
            DecisionLogTimes[key] = now;
            Logging.WriteDebug("[PartyGrind Combat CC] " + format, args);
        }
    }
}
