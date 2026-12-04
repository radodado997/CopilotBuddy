using System;
using System.Collections.Generic;
using System.Linq;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Helpers;
using Styx.Logic;
using Styx.Logic.Combat;
using Styx.Logic.Pathing;
using Styx.Logic.POI;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;

namespace CopilotBuddy.Bots.PartyGrind.Logic
{
    internal static class SquadPrePullCrowdControl
    {
        private sealed class Assignment
        {
            public ulong MemberGuid;
            public string SpellName = string.Empty;
            public ulong TargetGuid;
            public int Marker;
        }

        private static readonly Dictionary<ulong, (int Marker, long ExpiresUtcMs)> MarkerCache = new();
        private static readonly Dictionary<ulong, (int Marker, long SinceUtcMs)> OwnMarkers = new();
        private static readonly Dictionary<ulong, long> CastAttemptUtcMs = new();
        private static readonly Dictionary<ulong, long> PullWaitStartedUtcMs = new();
        private static readonly Dictionary<string, long> DecisionLogTimes = new(StringComparer.Ordinal);
        private static ulong _localCcTargetGuid;
        private static long _localCcCastUtcMs;
        private static bool _localCcAuraObserved;
        private const long MarkerCacheMs = 250L;
        private const long FailedCastRetryMs = 8000L;
        private const long CcCombatGraceMs = 6000L;
        private const long PullBarrierTimeoutMs = 10000L;
        private const float CcCandidateApproachRange = 60f;
        private const float CcTargetPackRadius = 10f;

        internal static bool CountsAsActiveCombat(bool isInCombat, ulong prePullCcTargetGuid) =>
            isInCombat && prePullCcTargetGuid == 0;

        internal static bool IsCompatibleTarget(WoWClass actorClass, string spellName, WoWCreatureType creatureType)
        {
            if (string.Equals(spellName, "Polymorph", StringComparison.OrdinalIgnoreCase))
                return actorClass == WoWClass.Mage && (creatureType == WoWCreatureType.Humanoid || creatureType == WoWCreatureType.Beast);
            if (string.Equals(spellName, "Hibernate", StringComparison.OrdinalIgnoreCase))
                return actorClass == WoWClass.Druid && (creatureType == WoWCreatureType.Beast || creatureType == WoWCreatureType.Dragon);
            if (string.Equals(spellName, "Banish", StringComparison.OrdinalIgnoreCase))
                return actorClass == WoWClass.Warlock && (creatureType == WoWCreatureType.Demon || creatureType == WoWCreatureType.Elemental);
            if (string.Equals(spellName, "Repentance", StringComparison.OrdinalIgnoreCase))
                return actorClass == WoWClass.Paladin && creatureType == WoWCreatureType.Humanoid;
            if (string.Equals(spellName, "Shackle Undead", StringComparison.OrdinalIgnoreCase))
                return actorClass == WoWClass.Priest && creatureType == WoWCreatureType.Undead;
            return false;
        }

        internal static ulong GetLocalControlledTargetGuid()
        {
            ulong guid = _localCcTargetGuid;
            if (guid == 0)
                return 0;

            var leader = SquadContext.GetLeaderStateSnapshot();
            var pullFocus = leader != null && leader.FocusTargetGuid != 0
                ? ObjectManager.GetObjectByGuid<WoWUnit>(leader.FocusTargetGuid)
                : null;
            if (pullFocus != null && pullFocus.Guid != guid &&
                (pullFocus.Combat || pullFocus.IsTargetingMyPartyMember || pullFocus.IsTargetingMeOrPet))
            {
                _localCcTargetGuid = 0;
                _localCcCastUtcMs = 0;
                _localCcAuraObserved = false;
                return 0;
            }

            var target = ObjectManager.GetObjectByGuid<WoWUnit>(guid);
            if (target == null || !target.IsValid || target.Dead)
            {
                _localCcTargetGuid = 0;
                _localCcCastUtcMs = 0;
                _localCcAuraObserved = false;
                return 0;
            }

            if (target.IsCrowdControlled)
            {
                _localCcAuraObserved = true;
                return guid;
            }

            if (_localCcAuraObserved || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _localCcCastUtcMs > CcCombatGraceMs)
            {
                _localCcTargetGuid = 0;
                _localCcCastUtcMs = 0;
                _localCcAuraObserved = false;
                return 0;
            }

            return guid;
        }

        public static bool TryRunLocalTick(ulong focusGuid)
        {
            var me = StyxWoW.Me;
            var leader = SquadContext.GetLeaderStateSnapshot();
            ulong localCcTargetGuid = GetLocalControlledTargetGuid();
            bool localCcSetupActive = localCcTargetGuid != 0;
            bool partyAlreadyEngaged = leader?.Members?.Any(member =>
                CountsAsActiveCombat(member.IsInCombat, member.PrePullCcTargetGuid)) == true;
            if (!SquadContext.IsActive || me == null || me.Dead || me.IsGhost ||
                (me.Combat && !localCcSetupActive) || SquadContext.ActivePullCommitGuid != 0 || partyAlreadyEngaged ||
                (leader?.Phase != SquadPhase.Grinding && leader?.Phase != SquadPhase.DungeonClearing))
                return false;

            CleanupExpiredMarkers();
            if (focusGuid == 0)
                focusGuid = ResolvePullFocus(leader);
            if (focusGuid == 0)
            {
                Trace("no-focus:" + me.Guid, "member={0} action=skip reason=no-pull-focus", me.Name);
                return false;
            }

            List<Assignment> plan = BuildPlan(focusGuid, leader);
            if (SquadContext.IsCoordinator)
                EnsurePlannedMarkers(plan);
            Assignment? local = plan.FirstOrDefault(a => a.MemberGuid == me.Guid);
            if (local == null)
            {
                SquadMemberSummary? localMember = leader?.Members?.FirstOrDefault(member => member.Guid == me.Guid);
                string spell = ResolveSpell(me.Class, localMember?.KnownCrowdControlSpells);
                Trace("no-assignment:" + me.Guid,
                    "member={0} action=skip reason=no-compatible-nearby-mob focus={1} class={2} spell={3} range={4}",
                    me.Name, focusGuid, me.Class, spell.Length == 0 ? "none" : spell,
                    spell.Length == 0 ? 0f : GetCcAssignmentRange(spell));
                return false;
            }

            WoWUnit? target = ObjectManager.GetObjectByGuid<WoWUnit>(local.TargetGuid);
            if (target == null || !target.IsValid || target.Dead)
                return false;

            if (me.Class == WoWClass.Druid && me.Shapeshift != ShapeshiftForm.Normal)
            {
                Lua.DoString("CancelShapeshiftForm()");
                return true;
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Trace("assignment:" + me.Guid, "member={0} class={1} assignment={2} marker={3} spell={4} focus={5} memberPosition={6} targetPosition={7}",
                me.Name, me.Class, target.Name + ":" + target.Guid, local.Marker, local.SpellName, focusGuid,
                me.Location, target.Location);

            int marker = ReadMarker(target, fresh: false);
            if (marker != local.Marker)
            {
                _localCcTargetGuid = target.Guid;
                _localCcCastUtcMs = now;
                _localCcAuraObserved = false;
                bool barrierExpired = IsBarrierExpired(focusGuid, now);
                if (marker != 0)
                {
                    Trace("marker-conflict:" + me.Guid,
                        "member={0} action=hold reason=marker-conflict target={1}:{2} currentMarker={3} wantedMarker={4}",
                        me.Name, target.Name, target.Guid, marker, local.Marker);
                    if (!barrierExpired)
                        return true;
                }
                else if (!SquadContext.IsCoordinator)
                {
                    Trace("marker-await:" + me.Guid,
                        "member={0} action=hold reason=await-coordinator-marker target={1}:{2} wantedMarker={3}",
                        me.Name, target.Name, target.Guid, local.Marker);
                    if (!barrierExpired)
                        return true;
                }
                else
                {
                    if (!SetMarker(target, local.Marker))
                    {
                        Trace("marker-failed:" + me.Guid,
                            "member={0} action=hold reason=marker-set-failed target={1}:{2} wantedMarker={3}",
                            me.Name, target.Name, target.Guid, local.Marker);
                        if (!barrierExpired)
                            return true;
                    }
                    else
                    {
                        OwnMarkers[target.Guid] = (local.Marker, now);
                        Trace("marker-set:" + me.Guid,
                            "member={0} action=marker-set target={1}:{2} marker={3}",
                            me.Name, target.Name, target.Guid, local.Marker);
                        return true;
                    }
                }

                Trace("marker-timeout-continue:" + me.Guid,
                    "member={0} action=continue reason=marker-timeout-without-assignment-icon target={1}:{2}",
                    me.Name, target.Name, target.Guid);
            }

            if (_localCcTargetGuid != target.Guid)
            {
                _localCcTargetGuid = target.Guid;
                _localCcCastUtcMs = now;
                _localCcAuraObserved = false;
            }
            else
            {
                _localCcCastUtcMs = now;
            }
            if (!AllAssignmentsReserved(plan, leader, me.Guid, _localCcTargetGuid))
            {
                if (!IsBarrierExpired(focusGuid, now))
                    return true;
                Trace("marker-barrier-fallback:" + me.Guid,
                    "member={0} action=continue reason=marker-barrier-timeout focus={1}", me.Name, focusGuid);
            }
            PullWaitStartedUtcMs.Remove(focusGuid);

            if (target.IsCrowdControlled)
            {
                _localCcTargetGuid = target.Guid;
                _localCcCastUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _localCcAuraObserved = true;
                return false;
            }

            float castRange = GetCcAssignmentRange(local.SpellName);
            if (target.Location.Distance(me.Location) > Math.Max(1f, castRange - 2f))
            {
                WoWPoint approachPoint = GetCcApproachPoint(me.Location, target.Location, local.SpellName);
                _localCcCastUtcMs = now;
                if (approachPoint.Distance(me.Location) <= Navigator.PathPrecision)
                {
                    Trace("approach-standoff:" + me.Guid,
                        "member={0} action=wait reason=cc-standoff-too-close spell={1} target={2}:{3} distance={4:F1} range={5:F1}",
                        me.Name, local.SpellName, target.Name, target.Guid, target.Distance, castRange);
                    return true;
                }
                if (!SquadTankBridge.IsSafeTankMove(approachPoint, target.Guid, "prepull-cc"))
                {
                    Trace("approach-unsafe:" + me.Guid,
                        "member={0} action=wait reason=cc-approach-path-unsafe spell={1} target={2}:{3} destination={4}",
                        me.Name, local.SpellName, target.Name, target.Guid, approachPoint);
                    return true;
                }

                MoveResult moveResult = Navigator.MoveTo(approachPoint, "Approaching pre-pull CC target");
                if (moveResult == MoveResult.PathGenerationFailed || moveResult == MoveResult.Failed)
                    Trace("approach-failed:" + me.Guid,
                        "member={0} action=wait reason=cc-approach-failed spell={1} target={2}:{3} destination={4}",
                        me.Name, local.SpellName, target.Name, target.Guid, approachPoint);
                else
                    Trace("approach-issued:" + me.Guid,
                        "member={0} action=move reason=prepull-cc-approach spell={1} target={2}:{3} distance={4:F1} destination={5}",
                        me.Name, local.SpellName, target.Name, target.Guid, target.Distance, approachPoint);
                return true;
            }

            if (CastAttemptUtcMs.TryGetValue(target.Guid, out long lastAttempt) && now - lastAttempt < FailedCastRetryMs)
                return false;
            if (!SpellManager.HasSpell(local.SpellName) || !SpellManager.CanCast(local.SpellName, target, true, false))
            {
                Trace("not-castable:" + me.Guid, "member={0} action=wait reason=spell-not-castable spell={1} target={2}:{3} distance={4:F1} lineOfSight={5}",
                    me.Name, local.SpellName, target.Name, target.Guid, target.Distance, target.InLineOfSpellSight);
                return false;
            }

            CastAttemptUtcMs[target.Guid] = now;
            if (!SpellManager.Cast(local.SpellName, target))
            {
                Trace("cast-failed:" + me.Guid, "member={0} action=wait reason=cast-dispatch-failed spell={1} target={2}:{3}",
                    me.Name, local.SpellName, target.Name, target.Guid);
                return false;
            }

            _localCcTargetGuid = target.Guid;
            _localCcCastUtcMs = now;
            _localCcAuraObserved = false;
            Trace("cast-sent:" + me.Guid, "member={0} action=cc-cast spell={1} target={2}:{3}",
                me.Name, local.SpellName, target.Name, target.Guid);
            return true;
        }

        public static bool ShouldHoldPull(ulong pullTargetGuid, long nowUtcMs)
        {
            if (!SquadContext.IsActive || pullTargetGuid == 0)
                return false;

            var leader = SquadContext.GetLeaderStateSnapshot();
            List<Assignment> plan = BuildPlan(pullTargetGuid, leader);
            if (plan.Count == 0)
            {
                PullWaitStartedUtcMs.Remove(pullTargetGuid);
                return false;
            }

            bool anyAssignmentControlled = HasAnyAssignmentControlled(plan);
            bool allAssignmentsControlled = AllAssignmentsControlled(plan);
            if (allAssignmentsControlled)
            {
                PullWaitStartedUtcMs.Remove(pullTargetGuid);
                return false;
            }

            bool barrierExpired = IsBarrierExpired(pullTargetGuid, nowUtcMs);
            bool shouldHold = ShouldHoldForPrePullAssignments(
                true, anyAssignmentControlled, allAssignmentsControlled, barrierExpired);
            if (!shouldHold)
                PullWaitStartedUtcMs.Remove(pullTargetGuid);
            return shouldHold;
        }

        internal static bool ShouldHoldForPrePullAssignments(
            bool hasAssignments, bool anyAssignmentControlled, bool allAssignmentsControlled, bool barrierExpired) =>
            hasAssignments && !allAssignmentsControlled && (anyAssignmentControlled || !barrierExpired);

        internal static bool HasPrePullBarrierExpired(long startedUtcMs, long nowUtcMs) =>
            startedUtcMs > 0 && nowUtcMs >= startedUtcMs && nowUtcMs - startedUtcMs >= PullBarrierTimeoutMs;

        private static bool IsBarrierExpired(ulong pullTargetGuid, long nowUtcMs)
        {
            if (!PullWaitStartedUtcMs.TryGetValue(pullTargetGuid, out long started))
            {
                PullWaitStartedUtcMs[pullTargetGuid] = nowUtcMs;
                return false;
            }

            return HasPrePullBarrierExpired(started, nowUtcMs);
        }

        private static ulong ResolvePullFocus(SquadLeaderState? leader)
        {
            if (leader != null && leader.FocusTargetGuid != 0)
            {
                var focus = ObjectManager.GetObjectByGuid<WoWUnit>(leader.FocusTargetGuid);
                if (IsEligibleFocus(focus))
                    return focus!.Guid;
            }

            return Targeting.Instance.TargetList.FirstOrDefault(IsEligibleFocus)?.Guid ?? 0;
        }

        private static bool IsEligibleFocus(WoWUnit? unit) =>
            unit != null && unit.IsValid && !unit.Dead && unit.Attackable && !unit.IsFriendly &&
            !unit.IsPlayer && !unit.IsPet && !unit.IsNonCombatPet && unit.ControllingPlayer == null &&
            !unit.IsCrowdControlled;

        private static List<Assignment> BuildPlan(ulong focusGuid, SquadLeaderState? leader)
        {
            var me = StyxWoW.Me;
            if (me == null || leader?.Members == null)
                return new List<Assignment>();

            WoWUnit? pullFocus = ObjectManager.GetObjectByGuid<WoWUnit>(focusGuid);
            if (pullFocus == null || !pullFocus.IsValid || pullFocus.Dead)
                return new List<Assignment>();

            var actors = leader.Members.Where(member => member.IsConnected && member.HasTelemetry &&
                    !member.IsDead && !member.IsGhost && member.Guid != 0 &&
                    (member.Guid == me.Guid || member.MapId == me.MapId) &&
                    CanActAsPrePullCcCaster(member.Role) && member.KnownCrowdControlSpells != null)
                .Select(member => new
                {
                    Member = member,
                    Spell = ResolveSpell(member.Class, member.KnownCrowdControlSpells)
                })
                .Where(actor => actor.Spell.Length > 0)
                .OrderBy(actor => ClassOrder(actor.Member.Class))
                .ThenBy(actor => actor.Member.CharacterName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var freeMarkers = new List<int> { 2, 3, 4, 5, 7 };
            var usedMarkers = new HashSet<int>();
            var assignedTargets = new HashSet<ulong>();
            var plan = new List<Assignment>();

            foreach (var actor in actors)
            {
                int preferredMarker = PreferredMarker(actor.Member.Class);
                int marker = !usedMarkers.Contains(preferredMarker)
                    ? preferredMarker
                    : freeMarkers.FirstOrDefault(index => !usedMarkers.Contains(index));
                if (marker == 0)
                    continue;
                usedMarkers.Add(marker);

                WoWPoint actorLocation = GetMemberLocation(actor.Member, me);
                ulong reservedGuid = actor.Member.PrePullCcTargetGuid;
                if (reservedGuid != 0 && !assignedTargets.Contains(reservedGuid))
                {
                    WoWUnit? reservedTarget = ObjectManager.GetObjectByGuid<WoWUnit>(reservedGuid);
                    if (reservedTarget != null && reservedTarget.IsValid && !reservedTarget.Dead &&
                        reservedTarget.Guid != focusGuid &&
                        IsCompatibleTarget(actor.Member.Class, actor.Spell, reservedTarget.CreatureType) &&
                        IsCcTargetInPullPack(reservedTarget.Location, pullFocus.Location))
                    {
                        assignedTargets.Add(reservedGuid);
                        plan.Add(new Assignment
                        {
                            MemberGuid = actor.Member.Guid,
                            SpellName = actor.Spell,
                            TargetGuid = reservedGuid,
                            Marker = marker
                        });
                        continue;
                    }
                }

                WoWUnit? candidate = null;
                float candidateDistance = float.MaxValue;
                int availableCount = 0;
                int compatibleCount = 0;
                int packCount = 0;
                int inRangeCount = 0;
                int approachableCount = 0;
                foreach (WoWUnit? unit in ObjectManager.CachedUnits)
                {
                    if (unit == null || !IsAvailableCcTarget(unit, focusGuid, assignedTargets))
                        continue;
                    availableCount++;
                    if (!IsCompatibleTarget(actor.Member.Class, actor.Spell, unit.CreatureType))
                        continue;
                    compatibleCount++;
                    if (!IsCcTargetInPullPack(unit.Location, pullFocus.Location))
                        continue;
                    packCount++;
                    if (!IsCcTargetApproachable(actorLocation, unit.Location))
                        continue;
                    approachableCount++;

                    float distance = actorLocation.Distance(unit.Location);
                    if (distance <= GetCcAssignmentRange(actor.Spell))
                        inRangeCount++;
                    float candidateScore = distance <= GetCcAssignmentRange(actor.Spell) ? distance : distance + CcCandidateApproachRange;
                    float currentScore = candidate == null ? float.MaxValue :
                        (candidateDistance <= GetCcAssignmentRange(actor.Spell)
                            ? candidateDistance
                            : candidateDistance + CcCandidateApproachRange);
                    if (candidate == null || candidateScore < currentScore ||
                        (MathF.Abs(candidateScore - currentScore) < 0.01f && unit.Guid < candidate.Guid))
                    {
                        candidate = unit;
                        candidateDistance = distance;
                    }
                }

                if (candidate == null)
                {
                    Trace("plan-none:" + actor.Member.Guid + ":" + focusGuid,
                        "member={0} action=skip reason=no-cc-candidate class={1} spell={2} focus={3} idleAvailable={4} typeCompatible={5} inPullPack={6} approachable={7} inRange={8} castRange={9} approachRange={10}",
                        actor.Member.CharacterName, actor.Member.Class, actor.Spell, focusGuid,
                        availableCount, compatibleCount, packCount, approachableCount, inRangeCount,
                        GetCcAssignmentRange(actor.Spell), CcCandidateApproachRange);
                    continue;
                }

                assignedTargets.Add(candidate.Guid);
                plan.Add(new Assignment
                {
                    MemberGuid = actor.Member.Guid,
                    SpellName = actor.Spell,
                    TargetGuid = candidate.Guid,
                    Marker = marker
                });
            }

            return plan;
        }

        private static void EnsurePlannedMarkers(List<Assignment> plan)
        {
            if (plan.Count == 0)
                return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (Assignment assignment in plan)
            {
                WoWUnit? target = ObjectManager.GetObjectByGuid<WoWUnit>(assignment.TargetGuid);
                if (target == null || !target.IsValid || target.Dead)
                    continue;

                int currentMarker = ReadMarker(target, fresh: false);
                if (currentMarker == assignment.Marker)
                    continue;
                if (currentMarker != 0)
                {
                    Trace("coordinator-marker-conflict:" + target.Guid,
                        "member={0} action=hold reason=marker-conflict target={1}:{2} currentMarker={3} wantedMarker={4}",
                        StyxWoW.Me?.Name ?? "Coordinator", target.Name, target.Guid, currentMarker, assignment.Marker);
                    continue;
                }

                if (!SetMarker(target, assignment.Marker))
                {
                    Trace("coordinator-marker-failed:" + target.Guid,
                        "member={0} action=hold reason=marker-set-failed target={1}:{2} wantedMarker={3}",
                        StyxWoW.Me?.Name ?? "Coordinator", target.Name, target.Guid, assignment.Marker);
                    continue;
                }

                OwnMarkers[target.Guid] = (assignment.Marker, now);
                Trace("coordinator-marker-set:" + target.Guid,
                    "member={0} action=marker-set target={1}:{2} marker={3}",
                    StyxWoW.Me?.Name ?? "Coordinator", target.Name, target.Guid, assignment.Marker);
            }
        }

        private static bool IsAvailableCcTarget(WoWUnit? unit, ulong focusGuid, HashSet<ulong> assignedTargets)
        {
            if (unit == null || !unit.IsValid || unit.Dead || unit.Guid == focusGuid ||
                assignedTargets.Contains(unit.Guid) || !unit.Attackable || unit.IsFriendly || unit.IsPlayer ||
                unit.IsPet || unit.IsNonCombatPet || unit.IsCritter || unit.ControllingPlayer != null ||
                unit.IsBoss)
                return false;

            return !unit.Combat && unit.CurrentTargetGuid == 0 && !unit.IsTargetingMyPartyMember &&
                !unit.IsTargetingMeOrPet && !unit.IsCrowdControlled;
        }

        private static WoWPoint GetMemberLocation(SquadMemberSummary member, LocalPlayer me) =>
            member.Guid == me.Guid ? me.Location : new WoWPoint(member.X, member.Y, member.Z);

        internal static bool IsCcTargetInPullPack(WoWPoint targetLocation, WoWPoint focusLocation) =>
            MathF.Abs(targetLocation.Z - focusLocation.Z) <= 6f &&
            targetLocation.Distance(focusLocation) <= CcTargetPackRadius;

        internal static bool IsCcTargetApproachable(WoWPoint casterLocation, WoWPoint targetLocation) =>
            MathF.Abs(casterLocation.Z - targetLocation.Z) <= 6f &&
            casterLocation.Distance(targetLocation) <= CcCandidateApproachRange;

        internal static WoWPoint GetCcApproachPoint(WoWPoint from, WoWPoint target, string spellName)
        {
            float maxRange = GetCcAssignmentRange(spellName);
            float standoff = Math.Max(1f, maxRange - 2f);
            float distance = from.Distance(target);
            if (maxRange <= 0f || distance <= standoff || distance <= 0.01f)
                return from;

            float fraction = Math.Clamp((distance - standoff) / distance, 0f, 1f);
            return new WoWPoint(from.X + (target.X - from.X) * fraction,
                from.Y + (target.Y - from.Y) * fraction,
                from.Z + (target.Z - from.Z) * fraction);
        }

        internal static bool CanActAsPrePullCcCaster(SquadRole role) => role != SquadRole.TankLeader;

        internal static float GetCcAssignmentRange(string spellName) => spellName switch
        {
            "Repentance" => 20f,
            "Polymorph" or "Hibernate" or "Banish" or "Shackle Undead" => 30f,
            _ => 0f
        };

        internal static bool IsSameLevelAndNear(WoWPoint memberLocation, WoWPoint unitLocation,
            float maxDistance = 25f, float maxVerticalDifference = 6f) =>
            Math.Abs(memberLocation.Z - unitLocation.Z) <= maxVerticalDifference &&
            memberLocation.Distance(unitLocation) <= maxDistance;

        private static string ResolveSpell(WoWClass actorClass, IReadOnlyCollection<string>? knownSpells)
        {
            string? spell = actorClass switch
            {
                WoWClass.Mage => "Polymorph",
                WoWClass.Druid => "Hibernate",
                WoWClass.Warlock => "Banish",
                WoWClass.Paladin => "Repentance",
                WoWClass.Priest => "Shackle Undead",
                _ => null
            };
            return spell != null && knownSpells?.Any(known => string.Equals(known, spell, StringComparison.OrdinalIgnoreCase)) == true
                ? spell
                : string.Empty;
        }

        private static int ClassOrder(WoWClass actorClass) => actorClass switch
        {
            WoWClass.Warlock => 0,
            WoWClass.Mage => 1,
            WoWClass.Druid => 2,
            WoWClass.Paladin => 3,
            WoWClass.Priest => 4,
            _ => 5
        };

        private static int PreferredMarker(WoWClass actorClass) => actorClass switch
        {
            WoWClass.Warlock => 3,
            WoWClass.Mage => 2,
            WoWClass.Druid => 4,
            WoWClass.Paladin => 5,
            WoWClass.Priest => 7,
            _ => 0
        };

        private static bool AllAssignmentsReserved(List<Assignment> plan, SquadLeaderState? leader,
            ulong localMemberGuid, ulong localTargetGuid)
        {
            if (plan.Count == 0 || leader?.Members == null)
                return false;

            return plan.All(assignment => assignment.MemberGuid == localMemberGuid
                ? localTargetGuid == assignment.TargetGuid
                : leader.Members.FirstOrDefault(member => member.Guid == assignment.MemberGuid)?.PrePullCcTargetGuid == assignment.TargetGuid);
        }

        private static bool AllAssignmentsControlled(List<Assignment> plan) =>
            plan.Count > 0 && plan.All(IsAssignmentControlled);

        private static bool HasAnyAssignmentControlled(List<Assignment> plan) =>
            plan.Any(IsAssignmentControlled);

        private static bool IsAssignmentControlled(Assignment assignment)
        {
            var target = ObjectManager.GetObjectByGuid<WoWUnit>(assignment.TargetGuid);
            return target != null && target.IsValid && !target.Dead && target.IsCrowdControlled;
        }

        private static void Trace(string key, string format, params object[] args)
        {
            long now = Environment.TickCount64;
            if (DecisionLogTimes.TryGetValue(key, out long last) && now >= last && now - last < 5000L)
                return;
            DecisionLogTimes[key] = now;
            Logging.WriteDebug("[PartyGrind PrePull CC] " + format, args);
        }

        private static int ReadMarker(WoWUnit unit, bool fresh)
        {
            if (!IsMarkableHostile(unit))
                return 0;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!fresh && MarkerCache.TryGetValue(unit.Guid, out var cached) && cached.ExpiresUtcMs >= now)
                return cached.Marker;

            var me = StyxWoW.Me;
            if (me == null)
                return 0;

            ulong previousTargetGuid = me.CurrentTargetGuid;
            int marker = 0;
            try
            {
                if (previousTargetGuid != unit.Guid)
                    unit.Target();
                if (me.CurrentTargetGuid != unit.Guid)
                    return 0;
                marker = Lua.GetReturnVal<int>("return GetRaidTargetIndex('target') or 0", 0);
            }
            catch
            {
                marker = 0;
            }
            finally
            {
                if (previousTargetGuid != unit.Guid)
                    RestoreTarget(previousTargetGuid);
            }

            MarkerCache[unit.Guid] = (marker, now + MarkerCacheMs);
            return marker;
        }

        private static bool SetMarker(WoWUnit unit, int marker)
        {
            if (!IsMarkableHostile(unit))
                return false;

            int current = ReadMarker(unit, fresh: true);
            if (current != 0 && marker != 0 && current != marker)
                return false;
            if (current == marker)
                return true;

            var me = StyxWoW.Me;
            if (me == null)
                return false;

            ulong previousTargetGuid = me.CurrentTargetGuid;
            try
            {
                if (previousTargetGuid != unit.Guid)
                    unit.Target();
                if (me.CurrentTargetGuid != unit.Guid)
                    return false;
                string expectedGuid = "0X" + unit.Guid.ToString("X16");
                int appliedMarker = Lua.GetReturnVal<int>(
                    "if string.upper(UnitGUID('target') or '') == '" + expectedGuid + "' then " +
                    "SetRaidTarget('target', " + marker + "); return GetRaidTargetIndex('target') or 0 end; return 0", 0);
                MarkerCache[unit.Guid] = (appliedMarker, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + MarkerCacheMs);
                return appliedMarker == marker;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (previousTargetGuid != unit.Guid)
                    RestoreTarget(previousTargetGuid);
            }
        }

        private static bool IsMarkableHostile(WoWUnit unit) =>
            unit != null && unit.IsValid && !unit.Dead && unit.Attackable && !unit.IsFriendly &&
            !unit.IsPlayer && !unit.IsPet && !unit.IsNonCombatPet && !unit.IsCritter &&
            unit.ControllingPlayer == null;

        private static void RestoreTarget(ulong guid)
        {
            try
            {
                var previousTarget = guid == 0 ? null : ObjectManager.GetObjectByGuid<WoWUnit>(guid);
                if (previousTarget != null && previousTarget.IsValid && !previousTarget.Dead)
                    previousTarget.Target();
                else
                    Lua.DoString("ClearTarget()");
            }
            catch
            {
                // Target restoration is best-effort; marker inspection must not break the bot tick.
            }
        }

        private static void CleanupExpiredMarkers()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (ulong guid in MarkerCache.Where(entry => entry.Value.ExpiresUtcMs < now).Select(entry => entry.Key).ToArray())
                MarkerCache.Remove(guid);
            foreach (ulong guid in CastAttemptUtcMs.Where(entry => now >= entry.Value && now - entry.Value > 60000L)
                .Select(entry => entry.Key).ToArray())
                CastAttemptUtcMs.Remove(guid);

            foreach (var entry in OwnMarkers.ToArray())
            {
                if (now - entry.Value.SinceUtcMs < CcCombatGraceMs)
                    continue;

                var target = ObjectManager.GetObjectByGuid<WoWUnit>(entry.Key);
                if (target == null || !target.IsValid || target.Dead)
                {
                    OwnMarkers.Remove(entry.Key);
                    continue;
                }
                if (target.Combat || target.IsCrowdControlled)
                    continue;

                if (ReadMarker(target, fresh: true) == entry.Value.Marker)
                    SetMarker(target, 0);
                OwnMarkers.Remove(entry.Key);
            }
        }
    }
}
