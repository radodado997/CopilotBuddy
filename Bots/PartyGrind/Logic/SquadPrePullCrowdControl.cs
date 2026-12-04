using System;
using System.Collections.Generic;
using System.Linq;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Helpers;
using Styx.Logic.Combat;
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
        private static ulong _localCcTargetGuid;
        private static long _localCcCastUtcMs;
        private static bool _localCcAuraObserved;
        private const long MarkerCacheMs = 250L;
        private const long FailedCastRetryMs = 8000L;
        private const long CcCombatGraceMs = 6000L;
        private const long PullBarrierTimeoutMs = 3500L;

        internal static bool CountsAsActiveCombat(bool isInCombat, ulong prePullCcTargetGuid) =>
            isInCombat && prePullCcTargetGuid == 0;

        public static bool IsRaidMarkerInUse(int marker)
        {
            return ObjectManager.CachedUnits.Any(unit => unit != null && unit.IsValid && !unit.Dead &&
                ReadMarker(unit, fresh: false) == marker);
        }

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
            if (!SquadContext.IsActive || me == null || me.Dead || me.IsGhost || me.Combat ||
                (leader?.Phase != SquadPhase.Grinding && leader?.Phase != SquadPhase.DungeonClearing) ||
                (SquadContext.IsDungeonModeActive && leader?.EffectiveTankGuid != 0 && leader?.EffectiveTankGuid != me.Guid))
                return false;

            CleanupExpiredMarkers();
            if (focusGuid == 0)
                focusGuid = ResolvePullFocus(leader);
            if (focusGuid == 0)
                return false;

            List<Assignment> plan = BuildPlan(focusGuid, leader);
            Assignment? local = plan.FirstOrDefault(a => a.MemberGuid == me.Guid);
            if (local == null)
                return false;

            WoWUnit? target = ObjectManager.GetObjectByGuid<WoWUnit>(local.TargetGuid);
            if (target == null || !target.IsValid || target.Dead)
                return false;

            if (me.Class == WoWClass.Druid && me.Shapeshift != ShapeshiftForm.Normal)
            {
                Lua.DoString("CancelShapeshiftForm()");
                return true;
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            int marker = ReadMarker(target, fresh: true);
            if (marker != local.Marker)
            {
                if (marker != 0)
                    return !IsBarrierExpired(focusGuid, now);
                if (!SetMarker(target, local.Marker))
                    return !IsBarrierExpired(focusGuid, now);
                OwnMarkers[target.Guid] = (local.Marker, now);
                return true;
            }

            if (!OwnMarkers.ContainsKey(target.Guid))
                OwnMarkers[target.Guid] = (local.Marker, now);
            if (!AllAssignmentsMarked(plan) && !IsBarrierExpired(focusGuid, now))
                return true;
            PullWaitStartedUtcMs.Remove(focusGuid);

            if (target.IsCrowdControlled)
            {
                _localCcTargetGuid = target.Guid;
                _localCcCastUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _localCcAuraObserved = true;
                return false;
            }

            if (CastAttemptUtcMs.TryGetValue(target.Guid, out long lastAttempt) && now - lastAttempt < FailedCastRetryMs)
                return false;
            if (!SpellManager.HasSpell(local.SpellName) || !SpellManager.CanCast(local.SpellName, target, true, false))
                return false;

            CastAttemptUtcMs[target.Guid] = now;
            if (!SpellManager.Cast(local.SpellName, target))
                return false;

            _localCcTargetGuid = target.Guid;
            _localCcCastUtcMs = now;
            _localCcAuraObserved = false;
            return true;
        }

        public static bool ShouldHoldPull(ulong pullTargetGuid, long nowUtcMs)
        {
            if (!SquadContext.IsActive || pullTargetGuid == 0)
                return false;

            var leader = SquadContext.GetLeaderStateSnapshot();
            List<Assignment> plan = BuildPlan(pullTargetGuid, leader);
            if (plan.Count == 0 || AllAssignmentsMarked(plan))
            {
                PullWaitStartedUtcMs.Remove(pullTargetGuid);
                return false;
            }

            if (!IsBarrierExpired(pullTargetGuid, nowUtcMs))
                return true;

            PullWaitStartedUtcMs.Remove(pullTargetGuid);
            return false;
        }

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
                if (focus != null && focus.IsValid && !focus.Dead && !focus.IsFriendly && !focus.IsCrowdControlled)
                    return focus.Guid;
            }

            return Targeting.Instance.TargetList.FirstOrDefault(unit => unit != null && unit.IsValid && !unit.Dead &&
                unit.Attackable && !unit.IsFriendly && !unit.IsCrowdControlled)?.Guid ?? 0;
        }

        private static List<Assignment> BuildPlan(ulong focusGuid, SquadLeaderState? leader)
        {
            var me = StyxWoW.Me;
            if (me == null || leader?.Members == null)
                return new List<Assignment>();

            var actors = leader.Members.Where(member => member.IsConnected && member.HasTelemetry &&
                    !member.IsDead && !member.IsGhost && member.Guid != 0 && member.KnownCrowdControlSpells != null)
                .Select(member => new
                {
                    Member = member,
                    Spell = ResolveSpell(member.Class, member.KnownCrowdControlSpells)
                })
                .Where(actor => actor.Spell.Length > 0)
                .OrderBy(actor => ClassOrder(actor.Member.Class))
                .ThenBy(actor => actor.Member.CharacterName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var freeMarkers = new List<int> { 2, 3, 4, 5, 6 };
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

                WoWUnit? candidate = ObjectManager.CachedUnits
                    .Where(unit => IsAvailableCcTarget(unit, focusGuid, assignedTargets, me.MapId, marker))
                    .Where(unit => IsCompatibleTarget(actor.Member.Class, actor.Spell, unit.CreatureType))
                    .Where(unit => IsNearMember(unit, actor.Member, me))
                    .Select(unit => new { Unit = unit, ExistingMarker = ReadMarker(unit, fresh: false) })
                    .Where(candidate => candidate.ExistingMarker == 0 || candidate.ExistingMarker == marker)
                    .OrderBy(candidate => candidate.ExistingMarker == marker ? 0 : 1)
                    .ThenBy(candidate => candidate.Unit.Guid)
                    .Select(candidate => candidate.Unit)
                    .FirstOrDefault();

                if (candidate == null)
                    continue;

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

        private static bool IsAvailableCcTarget(WoWUnit? unit, ulong focusGuid, HashSet<ulong> assignedTargets,
            uint mapId, int assignmentMarker)
        {
            if (unit == null || !unit.IsValid || unit.Dead || unit.Guid == focusGuid ||
                assignedTargets.Contains(unit.Guid) || !unit.Attackable || unit.IsFriendly || unit.IsPlayer ||
                unit.IsPet || unit.IsNonCombatPet || unit.IsCritter || unit.ControllingPlayer != null ||
                unit.IsBoss || unit.MapId != mapId)
                return false;

            if (ReadMarker(unit, fresh: false) == assignmentMarker)
                return true;

            return !unit.Combat && unit.CurrentTargetGuid == 0 && !unit.IsTargetingMyPartyMember &&
                !unit.IsTargetingMeOrPet && !unit.IsCrowdControlled;
        }

        private static bool IsNearMember(WoWUnit unit, SquadMemberSummary member, LocalPlayer me)
        {
            if (member.Guid != me.Guid && member.MapId != me.MapId)
                return false;
            WoWPoint location = member.Guid == me.Guid
                ? me.Location
                : new WoWPoint(member.X, member.Y, member.Z);
            return location.Distance(unit.Location) <= 30f;
        }

        private static string ResolveSpell(WoWClass actorClass, List<string> knownSpells)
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
            return spell != null && knownSpells.Any(known => string.Equals(known, spell, StringComparison.OrdinalIgnoreCase))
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
            WoWClass.Priest => 6,
            _ => 0
        };

        private static bool AllAssignmentsMarked(List<Assignment> plan)
        {
            return plan.Count > 0 && plan.All(assignment =>
            {
                var target = ObjectManager.GetObjectByGuid<WoWUnit>(assignment.TargetGuid);
                return target != null && target.IsValid && ReadMarker(target, fresh: true) == assignment.Marker;
            });
        }

        private static int ReadMarker(WoWUnit unit, bool fresh)
        {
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
