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

        internal enum LocalCcCastOutcome
        {
            NotInProgress,
            HoldDuringCastOrGrace,
            Succeeded,
            FailedOrTimedOut
        }

        private static readonly Dictionary<ulong, (int Marker, long ExpiresUtcMs)> MarkerCache = new();
        private static readonly Dictionary<ulong, (int Marker, long ExpiresUtcMs)> ObservedMarkers = new();
        private static readonly Dictionary<ulong, (int Marker, long SinceUtcMs)> OwnMarkers = new();
        private static readonly Dictionary<ulong, (int Marker, long SentUtcMs)> MarkerSetAttempts = new();
        private static readonly Dictionary<ulong, long> MarkerSetBackoffUntilUtcMs = new();
        private const long MarkerSetRetryThrottleMs = 900L;
        private const long PendingMarkerWindowMs = 600L;
        private const long MarkerSetFailureBackoffMs = 1500L;
        private static readonly Dictionary<ulong, long> CastAttemptUtcMs = new();
        private static readonly Dictionary<ulong, long> MarkerWaitStartedUtcMs = new();
        private static readonly HashSet<(ulong FocusGuid, ulong TargetGuid)> ExpiredMarkerBarrierKeys = new();
        private static readonly Dictionary<ulong, long> PullWaitStartedUtcMs = new();
        private static readonly HashSet<ulong> ExpiredPullBarrierGuids = new();
        private static readonly Dictionary<string, long> DecisionLogTimes = new(StringComparer.Ordinal);
        private static (bool CanMark, long ExpiresUtcMs) _markerAuthorityCache;
        private static ulong _localCcTargetGuid;
        private static string _localCcSpellName = string.Empty;
        private static long _localCcCastUtcMs;
        private static long _localCcCastLastSeenActiveUtcMs;
        private static long _localCcExpectedCastMs;
        private static bool _localCcCastObservedActive;
        private static bool _localCcAuraObserved;
        private static readonly HashSet<ulong> LastReservedTargetGuids = new();
        private static readonly HashSet<ulong> LastReservedBreakableTargetGuids = new();
        private static long _lastReservedUpdatedUtcMs;
        private static ulong _pendingMarkerTargetGuid;
        private static long _pendingMarkerUntilUtcMs;
        private static ulong _lastBarrierFocusGuid;
        private const long MarkerCacheMs = 250L;
        private const long MarkerAuthorityCacheMs = 500L;
        private const long FailedCastRetryMs = 8000L;
        private const long ShortFailedCastRetryMs = 600L;
        private const long CastStartGraceMs = 600L;
        private const long AuraAppearGraceMs = 900L;
        private const long ReservedTargetTtlMs = 2000L;
        private const long CcCombatGraceMs = 6000L;
        private const long PullBarrierTimeoutMs = 10000L;
        private const long PartialPullBarrierTimeoutMs = 15000L;
        private const long WaitEntryRetentionMs = 60000L;
        private const float CcCandidateApproachRange = 60f;
        private const float CcTargetPackRadius = 14f;

        public static void Reset()
        {
            MarkerCache.Clear();
            ObservedMarkers.Clear();
            OwnMarkers.Clear();
            MarkerSetAttempts.Clear();
            MarkerSetBackoffUntilUtcMs.Clear();
            CastAttemptUtcMs.Clear();
            MarkerWaitStartedUtcMs.Clear();
            ExpiredMarkerBarrierKeys.Clear();
            PullWaitStartedUtcMs.Clear();
            ExpiredPullBarrierGuids.Clear();
            DecisionLogTimes.Clear();
            LastReservedTargetGuids.Clear();
            LastReservedBreakableTargetGuids.Clear();
            _lastReservedUpdatedUtcMs = 0;
            _pendingMarkerTargetGuid = 0;
            _pendingMarkerUntilUtcMs = 0;
            _lastBarrierFocusGuid = 0;
            _markerAuthorityCache = default;
            ClearLocalCastState();
        }

        internal static bool IsFeatureActive(bool squadActive, bool dungeonModeActive, SquadPhase? phase, bool ccEnabled = true) =>
            squadActive && dungeonModeActive && phase == SquadPhase.DungeonClearing && ccEnabled;

        internal static bool IsCrowdControlCooldownReady(double cooldownTimeLeftMs) =>
            cooldownTimeLeftMs <= 2000d;

        internal static bool IsLocalCrowdControlSpellReady(string spellName)
        {
            if (string.IsNullOrEmpty(spellName) || !SpellManager.HasSpell(spellName))
                return false;

            WoWSpell? spell = SpellManager.GetSpellByName(spellName);
            return spell != null && IsCrowdControlCooldownReady(spell.CooldownTimeLeft.TotalMilliseconds);
        }

        internal static bool ShouldAdvertiseLocalCrowdControlSpell(string spellName)
        {
            if (!SquadContext.ActiveDungeonCcEnabled || string.IsNullOrEmpty(spellName) || !SpellManager.HasSpell(spellName))
                return false;

            if ((_localCcTargetGuid != 0 && string.Equals(spellName, _localCcSpellName, StringComparison.OrdinalIgnoreCase)) ||
                SquadCombatCrowdControl.IsCastingLocalCrowdControlSpell(spellName))
                return true;

            return IsLocalCrowdControlSpellReady(spellName);
        }

        internal static LocalCcCastOutcome EvaluateLocalCastOutcome(
            bool matchesActiveTarget, long castStartedUtcMs, long lastSeenActiveUtcMs,
            bool targetCrowdControlled, bool isCastingAssignedSpell, long nowUtcMs,
            long expectedCastDurationMs = 0L, bool castObservedActive = true)
        {
            if (!matchesActiveTarget || castStartedUtcMs <= 0)
                return LocalCcCastOutcome.NotInProgress;

            if (targetCrowdControlled)
                return LocalCcCastOutcome.Succeeded;

            if (isCastingAssignedSpell)
                return LocalCcCastOutcome.HoldDuringCastOrGrace;

            if (castObservedActive && expectedCastDurationMs > 0 && nowUtcMs >= castStartedUtcMs &&
                nowUtcMs - castStartedUtcMs <= expectedCastDurationMs + AuraAppearGraceMs)
                return LocalCcCastOutcome.HoldDuringCastOrGrace;

            if (nowUtcMs - castStartedUtcMs <= CastStartGraceMs ||
                (castObservedActive && lastSeenActiveUtcMs > 0 && nowUtcMs - lastSeenActiveUtcMs <= AuraAppearGraceMs))
                return LocalCcCastOutcome.HoldDuringCastOrGrace;

            return LocalCcCastOutcome.FailedOrTimedOut;
        }

        internal static long ComputeRetryAttemptStamp(long nowUtcMs, bool castObservedActive) =>
            castObservedActive ? nowUtcMs : nowUtcMs - FailedCastRetryMs + ShortFailedCastRetryMs;

        internal static bool TryPrepareAndDispatchCcCast(
            LocalPlayer me,
            WoWUnit target,
            string spellName,
            long nowUtcMs,
            Dictionary<ulong, long> castAttemptUtcMs,
            out bool holdTick,
            out long expectedCastMs)
        {
            if (me.IsMoving)
            {
                Navigator.Clear();
                WoWMovement.MoveStop();
                holdTick = true;
                expectedCastMs = 0;
                return false;
            }

            if (!me.IsSafelyFacing(target, 70f))
                target.Face();

            if (!IsLocalCrowdControlSpellReady(spellName) || !SpellManager.CanCast(spellName, target, true, false))
            {
                holdTick = false;
                expectedCastMs = 0;
                return false;
            }

            if (!SpellManager.Cast(spellName, target))
            {
                castAttemptUtcMs[target.Guid] = ComputeRetryAttemptStamp(nowUtcMs, castObservedActive: false);
                holdTick = false;
                expectedCastMs = 0;
                return false;
            }

            holdTick = true;
            expectedCastMs = SpellManager.GetSpellByName(spellName)?.CastTime ?? 1500U;
            SquadPartySyncService.MarkActivity();
            return true;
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
            _localCcTargetGuid = 0;
            _localCcSpellName = string.Empty;
            _localCcCastUtcMs = 0;
            _localCcCastLastSeenActiveUtcMs = 0;
            _localCcExpectedCastMs = 0;
            _localCcCastObservedActive = false;
            _localCcAuraObserved = false;
        }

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

        internal static bool IsCompatibleTargetAtDistance(
            WoWClass actorClass,
            string spellName,
            WoWCreatureType creatureType,
            float distanceToTarget)
        {
            if (creatureType == WoWCreatureType.Unknown &&
                distanceToTarget > GetCcAssignmentRange(spellName) &&
                IsKnownCrowdControlSpellForClass(actorClass, spellName))
                return true;

            return IsCompatibleTarget(actorClass, spellName, creatureType);
        }

        private static bool IsKnownCrowdControlSpellForClass(WoWClass actorClass, string spellName) => actorClass switch
        {
            WoWClass.Mage => string.Equals(spellName, "Polymorph", StringComparison.OrdinalIgnoreCase),
            WoWClass.Druid => string.Equals(spellName, "Hibernate", StringComparison.OrdinalIgnoreCase),
            WoWClass.Warlock => string.Equals(spellName, "Banish", StringComparison.OrdinalIgnoreCase),
            WoWClass.Paladin => string.Equals(spellName, "Repentance", StringComparison.OrdinalIgnoreCase),
            WoWClass.Priest => string.Equals(spellName, "Shackle Undead", StringComparison.OrdinalIgnoreCase),
            _ => false
        };

        internal static ulong GetLocalControlledTargetGuid()
        {
            if (!SquadContext.ActiveDungeonCcEnabled)
            {
                var currentMe = StyxWoW.Me;
                if (currentMe != null)
                    StopLocalCcCastIfActive(currentMe);
                ClearLocalCastState();
                return 0;
            }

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
                ClearLocalCastState();
                return 0;
            }

            var me = StyxWoW.Me;
            if (me != null && HasUnrelatedHostileTargetingMe(me, guid, leader?.FocusTargetGuid ?? 0UL))
            {
                ClearLocalCastState();
                return 0;
            }

            var target = ObjectManager.GetObjectByGuid<WoWUnit>(guid);
            if (target == null || !target.IsValid || target.Dead ||
                SquadTankBridge.IsExcludedNexusFrayerUnit(target))
            {
                ClearLocalCastState();
                return 0;
            }

            if (SquadCcSafety.IsCrowdControlDisqualifyingTarget(target))
            {
                _localCcAuraObserved = true;
                return guid;
            }

            if (_localCcAuraObserved || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _localCcCastUtcMs > CcCombatGraceMs)
            {
                ClearLocalCastState();
                return 0;
            }

            return guid;
        }

        internal static bool HasUnrelatedHostileTargetingMe(LocalPlayer me, ulong ccTargetGuid, ulong focusGuid)
        {
            foreach (var unit in ObjectManager.CachedUnits)
            {
                if (unit == null || !unit.IsValid || unit.Dead || !unit.Attackable || unit.IsFriendly ||
                    SquadTankBridge.IsExcludedNexusFrayerUnit(unit) ||
                    unit.IsPlayer || unit.IsPet || unit.IsNonCombatPet || unit.IsCritter ||
                    unit.ControllingPlayer != null || unit.IsCrowdControlled)
                    continue;

                if (unit.Guid == ccTargetGuid || unit.Guid == focusGuid)
                    continue;

                if (unit.IsTargetingMeOrPet || unit.IsTargetingMyPartyMember)
                    return true;
            }

            return false;
        }

        public static bool TryRunLocalTick(ulong focusGuid)
        {
            var me = StyxWoW.Me;
            var leader = SquadContext.GetLeaderStateSnapshot();
            bool ccEnabled = SquadContext.ResolveDungeonCcEnabled(leader, SquadContext.ActiveSettings ?? SquadSettings.Instance);
            if (!IsFeatureActive(SquadContext.IsActive, SquadContext.IsDungeonModeActive, leader?.Phase, ccEnabled) ||
                me == null || me.Dead || me.IsGhost)
            {
                if (!ccEnabled)
                {
                    if (me != null)
                        StopLocalCcCastIfActive(me);
                    LastReservedTargetGuids.Clear();
                    LastReservedBreakableTargetGuids.Clear();
                    _lastReservedUpdatedUtcMs = 0;
                    PullWaitStartedUtcMs.Clear();
                    MarkerWaitStartedUtcMs.Clear();
                    ExpiredPullBarrierGuids.Clear();
                    ExpiredMarkerBarrierKeys.Clear();
                    _pendingMarkerTargetGuid = 0;
                    _pendingMarkerUntilUtcMs = 0;
                    _lastBarrierFocusGuid = 0;
                    if (SquadContext.IsCoordinator && me != null && !me.Dead && !me.IsGhost && OwnMarkers.Count > 0)
                        CleanupExpiredMarkers(null);
                }
                ClearLocalCastState();
                return false;
            }

            ulong localCcTargetGuid = GetLocalControlledTargetGuid();
            bool localCcSetupActive = localCcTargetGuid != 0;
            bool partyAlreadyEngaged = leader?.Members?.Any(member =>
                CountsAsActiveCombat(member.IsInCombat, member.PrePullCcTargetGuid)) == true;
            if ((me.Combat && !localCcSetupActive) || SquadContext.ActivePullCommitGuid != 0 || partyAlreadyEngaged)
                return false;

            if (focusGuid == 0)
                focusGuid = ResolvePullFocus(leader);
            if (SquadTankBridge.IsExcludedNexusFrayerUnit(ObjectManager.GetObjectByGuid<WoWUnit>(focusGuid)))
                focusGuid = 0UL;
            if (focusGuid == 0)
            {
                CleanupExpiredMarkers(null);
                Trace("no-focus:" + me.Guid, "member={0} action=skip reason=no-pull-focus", me.Name);
                return false;
            }

            List<Assignment> plan = BuildPlan(focusGuid, leader);
            CleanupExpiredMarkers(plan.Select(a => a.TargetGuid).ToHashSet());
            bool coordinatorCanMark = CoordinatorHasMarkerAuthority(leader);
            if (SquadContext.IsCoordinator && coordinatorCanMark)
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

            bool isCastingAssigned = me.IsCasting &&
                (me.CastingSpell == null ||
                 string.Equals(me.CastingSpell.Name, local.SpellName, StringComparison.OrdinalIgnoreCase));
            if (isCastingAssigned && _localCcTargetGuid == target.Guid)
            {
                _localCcCastLastSeenActiveUtcMs = now;
                _localCcCastObservedActive = true;
            }

            LocalCcCastOutcome activeOutcome = EvaluateLocalCastOutcome(
                _localCcTargetGuid == target.Guid,
                _localCcCastUtcMs,
                _localCcCastLastSeenActiveUtcMs,
                SquadCcSafety.IsCrowdControlDisqualifyingTarget(target),
                isCastingAssigned,
                now,
                _localCcExpectedCastMs,
                _localCcCastObservedActive);
            switch (activeOutcome)
            {
                case LocalCcCastOutcome.HoldDuringCastOrGrace:
                    return true;
                case LocalCcCastOutcome.Succeeded:
                    CastAttemptUtcMs.Remove(target.Guid);
                    _localCcAuraObserved = true;
                    _localCcCastLastSeenActiveUtcMs = now;
                    return false;
                case LocalCcCastOutcome.FailedOrTimedOut:
                    bool observed = _localCcCastObservedActive;
                    CastAttemptUtcMs[target.Guid] = ComputeRetryAttemptStamp(now, observed);
                    ClearLocalCastState();
                    Trace("cast-timeout:" + me.Guid,
                        "member={0} action=backoff reason=cc-aura-not-observed spell={1} target={2}:{3} castObserved={4}",
                        me.Name, local.SpellName, target.Name, target.Guid, observed);
                    return false;
            }

            var markerBarrierKey = (focusGuid, target.Guid);
            if (coordinatorCanMark)
            {
                if (SquadContext.IsCoordinator && _pendingMarkerTargetGuid != 0 &&
                    now < _pendingMarkerUntilUtcMs && target.Guid != _pendingMarkerTargetGuid)
                    return true;
                int marker = ReadMarker(target, fresh: false);
                if (marker != local.Marker)
                {
                    bool barrierExpired = ExpiredMarkerBarrierKeys.Contains(markerBarrierKey) ||
                        IsWaitBarrierExpired(MarkerWaitStartedUtcMs, focusGuid, now);
                    if (marker != 0)
                    {
                        int freshMarker = ReadMarker(target, fresh: true);
                        if (freshMarker == local.Marker)
                        {
                            OwnMarkers[target.Guid] = (local.Marker, now);
                            MarkerWaitStartedUtcMs.Remove(focusGuid);
                            ExpiredMarkerBarrierKeys.Remove(markerBarrierKey);
                            marker = freshMarker;
                        }
                        else if (freshMarker != 0)
                        {
                            Trace("marker-conflict:" + me.Guid,
                                "member={0} action=hold reason=marker-conflict target={1}:{2} currentMarker={3} wantedMarker={4}",
                                me.Name, target.Name, target.Guid, freshMarker, local.Marker);
                            if (!barrierExpired)
                                return true;
                        }
                        else
                        {
                            marker = 0;
                        }
                    }
                    if (marker == 0 && marker != local.Marker)
                    {
                        if (!SquadContext.IsCoordinator)
                        {
                            Trace("marker-await:" + me.Guid,
                                "member={0} action=hold reason=await-coordinator-marker target={1}:{2} wantedMarker={3}",
                                me.Name, target.Name, target.Guid, local.Marker);
                            if (!barrierExpired)
                                return true;
                        }
                        else
                        {
                            if (SetMarker(target, local.Marker, out bool markerConfirmed))
                            {
                                OwnMarkers[target.Guid] = (local.Marker, now);
                                if (markerConfirmed)
                                {
                                    MarkerWaitStartedUtcMs.Remove(focusGuid);
                                    ExpiredMarkerBarrierKeys.Remove(markerBarrierKey);
                                    Trace("marker-set:" + me.Guid,
                                        "member={0} action=marker-set target={1}:{2} marker={3}",
                                        me.Name, target.Name, target.Guid, local.Marker);
                                    return true;
                                }
                                if (!barrierExpired)
                                    return true;
                            }
                            else
                            {
                                Trace("marker-failed:" + me.Guid,
                                    "member={0} action=hold reason=marker-set-failed target={1}:{2} wantedMarker={3}",
                                    me.Name, target.Name, target.Guid, local.Marker);
                                if (!barrierExpired)
                                    return true;
                            }
                        }
                    }

                    if (marker != local.Marker)
                    {
                        ExpiredMarkerBarrierKeys.Add(markerBarrierKey);
                        Trace("marker-timeout-continue:" + me.Guid,
                            "member={0} action=continue reason=marker-timeout-without-assignment-icon target={1}:{2}",
                            me.Name, target.Name, target.Guid);
                    }
                }
                else
                {
                    ExpiredMarkerBarrierKeys.Remove(markerBarrierKey);
                }
            }
            MarkerWaitStartedUtcMs.Remove(focusGuid);

            if (SquadCcSafety.IsCrowdControlDisqualifyingTarget(target))
            {
                CastAttemptUtcMs.Remove(target.Guid);
                return false;
            }

            float castRange = GetCcAssignmentRange(local.SpellName);
            float distToTarget = target.Location.Distance(me.Location);
            bool withinSpellRangeWithLos = distToTarget <= castRange && target.InLineOfSpellSight;
            if (!withinSpellRangeWithLos)
            {
                WoWPoint approachPoint = GetPrePullCcApproachDestination(
                    me.Location,
                    target.Location,
                    local.SpellName,
                    target.InLineOfSpellSight,
                    pathPrecision: 0.5f);
                if (approachPoint.Distance(me.Location) <= 0.5f)
                {
                    CastAttemptUtcMs[target.Guid] = now;
                    Trace("approach-standoff:" + me.Guid,
                        "member={0} action=wait reason=cc-standoff-too-close spell={1} target={2}:{3} distance={4:F1} range={5:F1}",
                        me.Name, local.SpellName, target.Name, target.Guid, target.Distance, castRange);
                    return false;
                }
                WoWUnit? pullFocus = focusGuid != 0 ? ObjectManager.GetObjectByGuid<WoWUnit>(focusGuid) : null;
                if (!SquadTankBridge.EvaluateSafeTankMove(
                        approachPoint,
                        pullFocus?.Guid ?? target.Guid,
                        "prepull-cc",
                        out var ccMoveBlockReason,
                        pullFocus,
                        target.Guid))
                {
                    WoWPoint safePartialPoint = WoWPoint.Zero;
                    if (ccMoveBlockReason == SquadTankBridge.TankMoveBlockReason.IdleHostileOnPath && !target.InLineOfSpellSight)
                    {
                        WoWPoint[] ccPath = Navigator.GeneratePath(me.Location, approachPoint);
                        safePartialPoint = SquadDungeonService.ResolveSafePartialAdvanceStep(
                            me.Location,
                            ccPath,
                            approachPoint,
                            candidate => candidate != WoWPoint.Zero &&
                                         SquadTankBridge.IsSafeTankMove(
                                             candidate,
                                             pullFocus?.Guid ?? target.Guid,
                                             "prepull-cc",
                                             pullFocus,
                                             target.Guid),
                            minProgressYards: 1.5f,
                            sampleIntervalYards: 1.0f);
                    }
                    if (safePartialPoint == WoWPoint.Zero)
                    {
                        if (me.IsMoving || Navigator.HasActivePath)
                        {
                            Navigator.Clear();
                            WoWMovement.MoveStop();
                        }
                        Trace("approach-unsafe:" + me.Guid,
                            "member={0} action=wait reason=cc-approach-path-unsafe spell={1} target={2}:{3} destination={4}",
                            me.Name, local.SpellName, target.Name, target.Guid, approachPoint);
                        return true;
                    }
                    approachPoint = safePartialPoint;
                }

                MoveResult moveResult = Navigator.MoveTo(approachPoint, "Approaching pre-pull CC target");
                if (moveResult == MoveResult.ReachedDestination)
                {
                    Trace("approach-reached:" + me.Guid,
                        "member={0} action=continue reason=cc-approach-reached-without-los spell={1} target={2}:{3} distance={4:F1}",
                        me.Name, local.SpellName, target.Name, target.Guid, target.Distance);
                }
                else if (moveResult == MoveResult.PathGenerationFailed || moveResult == MoveResult.Failed)
                    Trace("approach-failed:" + me.Guid,
                        "member={0} action=wait reason=cc-approach-failed spell={1} target={2}:{3} destination={4}",
                        me.Name, local.SpellName, target.Name, target.Guid, approachPoint);
                else
                    Trace("approach-issued:" + me.Guid,
                        "member={0} action=move reason=prepull-cc-approach spell={1} target={2}:{3} distance={4:F1} destination={5}",
                        me.Name, local.SpellName, target.Name, target.Guid, target.Distance, approachPoint);
                return moveResult != MoveResult.ReachedDestination;
            }

            if (CastAttemptUtcMs.TryGetValue(target.Guid, out long lastAttempt) && now - lastAttempt < FailedCastRetryMs)
                return false;

            if (!TryPrepareAndDispatchCcCast(me, target, local.SpellName, now, CastAttemptUtcMs,
                out bool holdTick, out long expectedCastMs))
            {
                if (!holdTick)
                {
                    Trace("not-castable:" + me.Guid,
                        "member={0} action=wait reason=spell-not-castable spell={1} target={2}:{3} distance={4:F1} lineOfSight={5}",
                        me.Name, local.SpellName, target.Name, target.Guid, target.Distance, target.InLineOfSpellSight);
                }
                return holdTick;
            }

            _localCcTargetGuid = target.Guid;
            _localCcSpellName = local.SpellName;
            _localCcCastUtcMs = now;
            _localCcCastLastSeenActiveUtcMs = now;
            _localCcExpectedCastMs = expectedCastMs;
            _localCcCastObservedActive = false;
            _localCcAuraObserved = false;
            Trace("cast-sent:" + me.Guid, "member={0} action=cc-cast spell={1} target={2}:{3}",
                me.Name, local.SpellName, target.Name, target.Guid);
            return true;
        }

        public static bool ShouldHoldPull(ulong pullTargetGuid, long nowUtcMs)
        {
            var leader = SquadContext.GetLeaderStateSnapshot();
            bool ccEnabled = SquadContext.ResolveDungeonCcEnabled(leader, SquadContext.ActiveSettings ?? SquadSettings.Instance);
            if (!IsFeatureActive(SquadContext.IsActive, SquadContext.IsDungeonModeActive, leader?.Phase, ccEnabled) ||
                pullTargetGuid == 0 ||
                SquadTankBridge.IsExcludedNexusFrayerUnit(ObjectManager.GetObjectByGuid<WoWUnit>(pullTargetGuid)))
            {
                if (!ccEnabled)
                    PullWaitStartedUtcMs.Clear();
                return false;
            }

            if (_lastBarrierFocusGuid != 0 && _lastBarrierFocusGuid != pullTargetGuid)
                ExpiredPullBarrierGuids.Clear();
            _lastBarrierFocusGuid = pullTargetGuid;

            if (ExpiredPullBarrierGuids.Contains(pullTargetGuid))
                return false;

            List<Assignment> plan = BuildPlan(pullTargetGuid, leader);
            if (plan.Count == 0)
            {
                if (!HasActiveUncontrolledReservation(pullTargetGuid, leader))
                {
                    PullWaitStartedUtcMs.Remove(pullTargetGuid);
                    return false;
                }

                if (!PullWaitStartedUtcMs.TryGetValue(pullTargetGuid, out long pendingStarted))
                {
                    PullWaitStartedUtcMs[pullTargetGuid] = nowUtcMs;
                    pendingStarted = nowUtcMs;
                }

                bool pendingExpired = HasPrePullBarrierExpired(pendingStarted, nowUtcMs);
                if (pendingExpired)
                {
                    PullWaitStartedUtcMs.Remove(pullTargetGuid);
                    ExpiredPullBarrierGuids.Add(pullTargetGuid);
                    return false;
                }
                return true;
            }

            bool anyAssignmentControlled = HasAnyAssignmentControlled(plan);
            bool allAssignmentsControlled = AllAssignmentsControlled(plan);
            if (allAssignmentsControlled)
            {
                PullWaitStartedUtcMs.Remove(pullTargetGuid);
                return false;
            }

            if (!PullWaitStartedUtcMs.TryGetValue(pullTargetGuid, out long started))
            {
                PullWaitStartedUtcMs[pullTargetGuid] = nowUtcMs;
                started = nowUtcMs;
            }

            bool barrierExpired = HasPrePullBarrierExpired(started, nowUtcMs);
            bool hardExpired = HasPrePullHardBarrierExpired(started, nowUtcMs);
            bool shouldHold = ShouldHoldForPrePullAssignments(
                true, anyAssignmentControlled, allAssignmentsControlled, barrierExpired, hardExpired);
            if (!shouldHold)
            {
                PullWaitStartedUtcMs.Remove(pullTargetGuid);
                ExpiredPullBarrierGuids.Add(pullTargetGuid);
            }
            return shouldHold;
        }

        private static bool HasActiveUncontrolledReservation(ulong pullTargetGuid, SquadLeaderState? leader)
        {
            WoWUnit? pullFocus = pullTargetGuid != 0 ? ObjectManager.GetObjectByGuid<WoWUnit>(pullTargetGuid) : null;
            if (pullFocus == null || !pullFocus.IsValid || pullFocus.Dead ||
                SquadTankBridge.IsExcludedNexusFrayerUnit(pullFocus))
                return false;

            if (_localCcTargetGuid != 0 && _localCcTargetGuid != pullTargetGuid && _localCcCastUtcMs > 0)
            {
                WoWUnit? localTarget = ObjectManager.GetObjectByGuid<WoWUnit>(_localCcTargetGuid);
                if (localTarget != null && localTarget.IsValid && !localTarget.Dead && !localTarget.IsCrowdControlled &&
                    IsCcTargetInPullPack(localTarget.Location, pullFocus.Location))
                    return true;
            }

            if (leader?.Members == null)
                return false;

            foreach (SquadMemberSummary member in leader.Members)
            {
                if (!member.IsConnected || member.IsDead || member.IsGhost || member.PrePullCcTargetGuid == 0 ||
                    member.PrePullCcTargetGuid == pullTargetGuid)
                    continue;

                WoWUnit? unit = ObjectManager.GetObjectByGuid<WoWUnit>(member.PrePullCcTargetGuid);
                if (unit != null && unit.IsValid && !unit.Dead && !unit.IsCrowdControlled &&
                    IsCcTargetInPullPack(unit.Location, pullFocus.Location))
                    return true;
            }

            return false;
        }

        internal static bool ShouldHoldForPrePullAssignments(
            bool hasAssignments, bool anyAssignmentControlled, bool allAssignmentsControlled,
            bool barrierExpired, bool hardBarrierExpired = false) =>
            hasAssignments && !allAssignmentsControlled && !hardBarrierExpired &&
            (anyAssignmentControlled || !barrierExpired);

        internal static bool HasPrePullBarrierExpired(long startedUtcMs, long nowUtcMs) =>
            startedUtcMs > 0 && nowUtcMs >= startedUtcMs && nowUtcMs - startedUtcMs >= PullBarrierTimeoutMs;

        internal static bool HasPrePullHardBarrierExpired(long startedUtcMs, long nowUtcMs) =>
            startedUtcMs > 0 && nowUtcMs >= startedUtcMs && nowUtcMs - startedUtcMs >= PartialPullBarrierTimeoutMs;

        private static bool IsWaitBarrierExpired(Dictionary<ulong, long> waitStarted, ulong focusGuid, long nowUtcMs)
        {
            if (!waitStarted.TryGetValue(focusGuid, out long started))
            {
                waitStarted[focusGuid] = nowUtcMs;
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
            !SquadTankBridge.IsExcludedNexusFrayerUnit(unit) &&
            !SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit);

        internal static int ResolveCcCandidateMarkerAffinity(
            int desiredMarker,
            int knownUnitMarker,
            IReadOnlyCollection<int>? activePlanMarkers)
        {
            if (desiredMarker <= 0 || knownUnitMarker <= 0)
                return 0;
            if (knownUnitMarker == desiredMarker)
                return 2;
            if (activePlanMarkers != null && activePlanMarkers.Contains(knownUnitMarker))
                return -1;
            return 0;
        }

        internal static bool IsBetterCcCandidate(
            int candidateMarkerAffinity,
            float candidateScore,
            ulong candidateGuid,
            int currentMarkerAffinity,
            float currentScore,
            ulong currentGuid)
        {
            if (candidateMarkerAffinity != currentMarkerAffinity)
                return candidateMarkerAffinity > currentMarkerAffinity;
            if (MathF.Abs(candidateScore - currentScore) >= 0.01f)
                return candidateScore < currentScore;
            return candidateGuid < currentGuid;
        }

        private static int GetKnownUnitMarker(ulong unitGuid, long nowUtcMs)
        {
            if (MarkerCache.TryGetValue(unitGuid, out var cached) && cached.ExpiresUtcMs >= nowUtcMs)
                return cached.Marker > 0 ? cached.Marker : 0;
            if (ObservedMarkers.TryGetValue(unitGuid, out var observed) && observed.ExpiresUtcMs >= nowUtcMs && observed.Marker > 0)
                return observed.Marker;
            if (OwnMarkers.TryGetValue(unitGuid, out var owned) && owned.Marker > 0)
                return owned.Marker;
            return 0;
        }

        private static void RecordObservedMarker(ulong unitGuid, int marker, long nowUtcMs)
        {
            if (unitGuid == 0UL)
                return;
            if (marker > 0)
            {
                ObservedMarkers[unitGuid] = (marker, nowUtcMs + CcCombatGraceMs);
            }
            else
            {
                ObservedMarkers.Remove(unitGuid);
                OwnMarkers.Remove(unitGuid);
            }
        }

        private static List<Assignment> BuildPlan(ulong focusGuid, SquadLeaderState? leader)
        {
            var me = StyxWoW.Me;
            if (me == null || leader?.Members == null)
                return new List<Assignment>();

            WoWUnit? pullFocus = ObjectManager.GetObjectByGuid<WoWUnit>(focusGuid);
            if (pullFocus == null || !pullFocus.IsValid || pullFocus.Dead ||
                SquadTankBridge.IsExcludedNexusFrayerUnit(pullFocus))
                return new List<Assignment>();

            var actors = leader.Members.Where(member => member.IsConnected && member.HasTelemetry &&
                    !member.IsDead && !member.IsGhost && member.Guid != 0 &&
                    (member.Guid == me.Guid || member.MapId == me.MapId) &&
                    CanActAsPrePullCcCaster(member.Role) &&
                    (member.KnownCrowdControlSpells != null || member.PrePullCcTargetGuid != 0))
                .Select(member => new
                {
                    Member = member,
                    Spell = ResolveSpell(member.Class, member.KnownCrowdControlSpells, member.PrePullCcTargetGuid != 0)
                })
                .Where(actor => actor.Spell.Length > 0)
                .OrderBy(actor => ClassOrder(actor.Member.Class))
                .ThenBy(actor => actor.Member.CharacterName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var freeMarkers = new List<int> { 2, 3, 4, 5, 7 };
            var usedMarkers = new HashSet<int>();
            var assignedTargets = new HashSet<ulong>();
            var planByMember = new Dictionary<ulong, Assignment>();
            var memberMarkers = new Dictionary<ulong, int>();

            foreach (var actor in actors)
            {
                int preferredMarker = PreferredMarker(actor.Member.Class);
                int marker = !usedMarkers.Contains(preferredMarker)
                    ? preferredMarker
                    : freeMarkers.FirstOrDefault(index => !usedMarkers.Contains(index));
                if (marker == 0)
                    continue;
                usedMarkers.Add(marker);
                memberMarkers[actor.Member.Guid] = marker;

                ulong reservedGuid = actor.Member.PrePullCcTargetGuid;
                if (reservedGuid != 0 && !assignedTargets.Contains(reservedGuid))
                {
                    WoWUnit? reservedTarget = ObjectManager.GetObjectByGuid<WoWUnit>(reservedGuid);
                    WoWPoint actorLocation = GetMemberLocation(actor.Member, me);
                    if (reservedTarget != null && reservedTarget.IsValid && !reservedTarget.Dead &&
                        reservedTarget.Guid != focusGuid &&
                        !SquadTankBridge.IsExcludedNexusFrayerUnit(reservedTarget) &&
                        !SquadTankBridge.IsTrivialDungeonSwarmUnit(reservedTarget) &&
                        !SquadCcSafety.IsExcludedFromCrowdControlUnit(reservedTarget) &&
                        !SquadTankBridge.IsRegeneratingNexusFrayerUnit(reservedTarget) &&
                        !SquadTankBridge.IsNexusSeedPodUnit(reservedTarget) &&
                        IsCompatibleTargetAtDistance(actor.Member.Class, actor.Spell, reservedTarget.CreatureType,
                            actorLocation.Distance(reservedTarget.Location)) &&
                        IsCcTargetInPullPack(reservedTarget.Location, pullFocus.Location))
                    {
                        assignedTargets.Add(reservedGuid);
                        planByMember[actor.Member.Guid] = new Assignment
                        {
                            MemberGuid = actor.Member.Guid,
                            SpellName = actor.Spell,
                            TargetGuid = reservedGuid,
                            Marker = marker
                        };
                    }
                }
            }

            long planNowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var plannedMarkerSet = new HashSet<int>(memberMarkers.Values);

            foreach (var actor in actors)
            {
                if (planByMember.ContainsKey(actor.Member.Guid) || !memberMarkers.TryGetValue(actor.Member.Guid, out int marker))
                    continue;

                WoWPoint actorLocation = GetMemberLocation(actor.Member, me);
                WoWUnit? existingMarkedCandidate = null;
                float existingMarkedDistance = float.MaxValue;
                foreach (WoWUnit? unit in ObjectManager.CachedUnits)
                {
                    if (unit == null || !IsAvailableCcTarget(unit, focusGuid, assignedTargets))
                        continue;
                    if (GetKnownUnitMarker(unit.Guid, planNowUtcMs) != marker)
                        continue;
                    float distance = actorLocation.Distance(unit.Location);
                    if (!IsCompatibleTargetAtDistance(actor.Member.Class, actor.Spell, unit.CreatureType, distance))
                        continue;
                    if (!IsCcTargetInPullPack(unit.Location, pullFocus.Location))
                        continue;
                    if (!IsCcTargetApproachable(actorLocation, unit.Location))
                        continue;
                    if (existingMarkedCandidate == null || IsBetterCcCandidate(
                            2,
                            distance,
                            unit.Guid,
                            2,
                            existingMarkedDistance,
                            existingMarkedCandidate.Guid))
                    {
                        existingMarkedCandidate = unit;
                        existingMarkedDistance = distance;
                    }
                }

                if (existingMarkedCandidate != null)
                {
                    assignedTargets.Add(existingMarkedCandidate.Guid);
                    planByMember[actor.Member.Guid] = new Assignment
                    {
                        MemberGuid = actor.Member.Guid,
                        SpellName = actor.Spell,
                        TargetGuid = existingMarkedCandidate.Guid,
                        Marker = marker
                    };
                }
            }

            foreach (var actor in actors)
            {
                if (planByMember.ContainsKey(actor.Member.Guid) || !memberMarkers.TryGetValue(actor.Member.Guid, out int marker))
                    continue;

                WoWPoint actorLocation = GetMemberLocation(actor.Member, me);

                WoWUnit? candidate = null;
                float candidateDistance = float.MaxValue;
                int candidateMarkerAffinity = int.MinValue;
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
                    float distance = actorLocation.Distance(unit.Location);
                    if (!IsCompatibleTargetAtDistance(actor.Member.Class, actor.Spell, unit.CreatureType, distance))
                        continue;
                    compatibleCount++;
                    if (!IsCcTargetInPullPack(unit.Location, pullFocus.Location))
                        continue;
                    packCount++;
                    if (!IsCcTargetApproachable(actorLocation, unit.Location))
                        continue;
                    approachableCount++;

                    if (distance <= GetCcAssignmentRange(actor.Spell))
                        inRangeCount++;
                    float candidateScore = distance <= GetCcAssignmentRange(actor.Spell) ? distance : distance + CcCandidateApproachRange;
                    float currentScore = candidate == null ? float.MaxValue :
                        (candidateDistance <= GetCcAssignmentRange(actor.Spell)
                            ? candidateDistance
                            : candidateDistance + CcCandidateApproachRange);
                    int unitMarkerAffinity = ResolveCcCandidateMarkerAffinity(
                        marker,
                        GetKnownUnitMarker(unit.Guid, planNowUtcMs),
                        plannedMarkerSet);
                    if (candidate == null || IsBetterCcCandidate(
                            unitMarkerAffinity,
                            candidateScore,
                            unit.Guid,
                            candidateMarkerAffinity,
                            currentScore,
                            candidate.Guid))
                    {
                        candidate = unit;
                        candidateDistance = distance;
                        candidateMarkerAffinity = unitMarkerAffinity;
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
                planByMember[actor.Member.Guid] = new Assignment
                {
                    MemberGuid = actor.Member.Guid,
                    SpellName = actor.Spell,
                    TargetGuid = candidate.Guid,
                    Marker = marker
                };
            }

            List<Assignment> result = actors.Where(actor => planByMember.ContainsKey(actor.Member.Guid))
                .Select(actor => planByMember[actor.Member.Guid])
                .ToList();

            LastReservedTargetGuids.Clear();
            LastReservedBreakableTargetGuids.Clear();
            foreach (Assignment item in result)
            {
                LastReservedTargetGuids.Add(item.TargetGuid);
                if (SquadCombatCrowdControl.DoesDamageBreakCrowdControl(item.SpellName))
                    LastReservedBreakableTargetGuids.Add(item.TargetGuid);
            }
            _lastReservedUpdatedUtcMs = Environment.TickCount64;
            return result;
        }

        internal static bool IsTargetReservedForPrePullCc(
            ulong targetGuid,
            ulong excludedFocusGuid = 0UL,
            bool aoeBreakableOnly = false)
        {
            if (!SquadContext.ActiveDungeonCcEnabled || targetGuid == 0 || targetGuid == excludedFocusGuid ||
                SquadTankBridge.IsExcludedNexusFrayerUnit(ObjectManager.GetObjectByGuid<WoWUnit>(targetGuid)))
                return false;
            if (_localCcTargetGuid == targetGuid && _localCcCastUtcMs > 0 &&
                (!aoeBreakableOnly || SquadCombatCrowdControl.DoesDamageBreakCrowdControl(_localCcSpellName)))
                return true;

            SquadLeaderState? leader = SquadContext.GetLeaderStateSnapshot();
            if (leader?.Members != null)
            {
                foreach (SquadMemberSummary member in leader.Members)
                {
                    if (member.IsConnected && !member.IsDead && !member.IsGhost &&
                        (!leader.HasValidMap || member.MapId == leader.MapId) &&
                        member.PrePullCcTargetGuid == targetGuid)
                    {
                        if (!aoeBreakableOnly)
                            return true;

                        string spellName = ResolveSpell(member.Class, member.KnownCrowdControlSpells, allowReservedFallback: true);
                        if (string.IsNullOrEmpty(spellName) || SquadCombatCrowdControl.DoesDamageBreakCrowdControl(spellName))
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

        private static void EnsurePlannedMarkers(List<Assignment> plan)
        {
            if (plan.Count == 0)
                return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (Assignment assignment in plan)
            {
                if (_pendingMarkerTargetGuid != 0 && now < _pendingMarkerUntilUtcMs &&
                    assignment.TargetGuid != _pendingMarkerTargetGuid)
                    continue;
                if (MarkerSetBackoffUntilUtcMs.TryGetValue(assignment.TargetGuid, out long backoffUntil) &&
                    now < backoffUntil)
                    continue;
                WoWUnit? target = ObjectManager.GetObjectByGuid<WoWUnit>(assignment.TargetGuid);
                if (target == null || !target.IsValid || target.Dead ||
                    SquadTankBridge.IsExcludedNexusFrayerUnit(target) ||
                    SquadTankBridge.IsTrivialDungeonSwarmUnit(target) ||
                    SquadCcSafety.IsExcludedFromCrowdControlUnit(target))
                    continue;
                if (StyxWoW.Me == null || target.Location.Distance(StyxWoW.Me.Location) > 40f)
                    continue;

                int currentMarker = ReadMarker(target, fresh: false);
                if (currentMarker == assignment.Marker)
                    continue;
                if (currentMarker != 0)
                {
                    int freshMarker = ReadMarker(target, fresh: true);
                    if (freshMarker == assignment.Marker)
                    {
                        OwnMarkers[target.Guid] = (assignment.Marker, now);
                        continue;
                    }
                    if (freshMarker != 0)
                    {
                        Trace("coordinator-marker-conflict:" + target.Guid,
                            "member={0} action=hold reason=marker-conflict target={1}:{2} currentMarker={3} wantedMarker={4}",
                            StyxWoW.Me?.Name ?? "Coordinator", target.Name, target.Guid, freshMarker, assignment.Marker);
                        continue;
                    }
                }

                if (!SetMarker(target, assignment.Marker, out bool markerConfirmed))
                {
                    long failNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (_pendingMarkerTargetGuid == target.Guid && failNow < _pendingMarkerUntilUtcMs)
                        break;
                    MarkerSetBackoffUntilUtcMs[target.Guid] = failNow + MarkerSetFailureBackoffMs;
                    Trace("coordinator-marker-failed:" + target.Guid,
                        "member={0} action=hold reason=marker-set-failed target={1}:{2} wantedMarker={3}",
                        StyxWoW.Me?.Name ?? "Coordinator", target.Name, target.Guid, assignment.Marker);
                    continue;
                }
                MarkerSetBackoffUntilUtcMs.Remove(target.Guid);

                OwnMarkers[target.Guid] = (assignment.Marker, now);
                if (markerConfirmed)
                {
                    Trace("coordinator-marker-set:" + target.Guid,
                        "member={0} action=marker-set target={1}:{2} marker={3}",
                        StyxWoW.Me?.Name ?? "Coordinator", target.Name, target.Guid, assignment.Marker);
                }
            }
        }

        private static bool IsAvailableCcTarget(WoWUnit? unit, ulong focusGuid, HashSet<ulong> assignedTargets)
        {
            if (unit == null || !unit.IsValid || unit.Dead || unit.Guid == focusGuid ||
                assignedTargets.Contains(unit.Guid) || !unit.Attackable || unit.IsFriendly || unit.IsPlayer ||
                unit.IsPet || unit.IsNonCombatPet || unit.IsCritter || unit.ControllingPlayer != null ||
                SquadDungeonService.IsKnownBossUnit(unit) ||
                SquadTankBridge.IsExcludedNexusFrayerUnit(unit) ||
                SquadTankBridge.IsTrivialDungeonSwarmUnit(unit) ||
                SquadCcSafety.IsExcludedFromCrowdControlUnit(unit) ||
                SquadTankBridge.IsRegeneratingNexusFrayerUnit(unit) ||
                SquadTankBridge.IsUnitTemporarilyUnattackable(unit))
                return false;

            return !unit.Combat && unit.CurrentTargetGuid == 0 && !unit.IsTargetingMyPartyMember &&
                !unit.IsTargetingMeOrPet && !SquadCcSafety.IsCrowdControlDisqualifyingTarget(unit);
        }

        internal static WoWPoint GetMemberLocation(SquadMemberSummary member, LocalPlayer me) =>
            member.Guid == me.Guid ? me.Location : new WoWPoint(member.X, member.Y, member.Z);

        internal static bool IsCcTargetInPullPack(WoWPoint targetLocation, WoWPoint focusLocation) =>
            MathF.Abs(targetLocation.Z - focusLocation.Z) <= 6f &&
            targetLocation.Distance(focusLocation) <= CcTargetPackRadius;

        internal static bool IsCcTargetApproachable(WoWPoint casterLocation, WoWPoint targetLocation) =>
            MathF.Abs(casterLocation.Z - targetLocation.Z) <= 6f &&
            casterLocation.Distance(targetLocation) <= CcCandidateApproachRange;

        internal const float CcNonLosInnerStandoff = 12f;

        internal static WoWPoint GetCcApproachPoint(WoWPoint from, WoWPoint target, string spellName)
        {
            float maxRange = GetCcAssignmentRange(spellName);
            float standoff = Math.Max(1f, maxRange - 2f);
            return ComputeCcApproachPoint(from, target, standoff, maxRange > 0f);
        }

        internal static WoWPoint GetPrePullCcApproachDestination(
            WoWPoint from,
            WoWPoint target,
            string spellName,
            bool inLineOfSpellSight,
            float pathPrecision = 0.5f)
        {
            float maxRange = GetCcAssignmentRange(spellName);
            WoWPoint standoffPoint = GetCcApproachPoint(from, target, spellName);
            if (maxRange > 0f && !inLineOfSpellSight && standoffPoint.Distance(from) <= pathPrecision)
                return ComputeCcApproachPoint(from, target, CcNonLosInnerStandoff, true);
            return standoffPoint;
        }

        private static WoWPoint ComputeCcApproachPoint(WoWPoint from, WoWPoint target, float standoff, bool validSpell)
        {
            float distance = from.Distance(target);
            if (!validSpell || distance <= standoff || distance <= 0.01f)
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

        internal static string ResolveSpell(WoWClass actorClass, IReadOnlyCollection<string>? knownSpells, bool allowReservedFallback = false)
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
            if (spell == null)
                return string.Empty;
            if (knownSpells?.Any(known => string.Equals(known, spell, StringComparison.OrdinalIgnoreCase)) == true)
                return spell;
            return allowReservedFallback ? spell : string.Empty;
        }

        internal static int ClassOrder(WoWClass actorClass) => actorClass switch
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

        private static bool AllAssignmentsControlled(List<Assignment> plan) =>
            plan.Count > 0 && plan.All(IsAssignmentControlled);

        private static bool HasAnyAssignmentControlled(List<Assignment> plan) =>
            plan.Any(IsAssignmentControlled);

        private static bool IsAssignmentControlled(Assignment assignment)
        {
            var target = ObjectManager.GetObjectByGuid<WoWUnit>(assignment.TargetGuid);
            return target != null && target.IsValid && !target.Dead &&
                   SquadCcSafety.IsCrowdControlDisqualifyingTarget(target);
        }

        private static void Trace(string key, string format, params object[] args)
        {
            long now = Environment.TickCount64;
            if (DecisionLogTimes.TryGetValue(key, out long last) && now >= last && now - last < 5000L)
                return;
            DecisionLogTimes[key] = now;
            Logging.WriteDebug("[PartyGrind PrePull CC] " + format, args);
        }

        internal static bool ResolveMarkerAuthority(
            bool isInGroup, bool isCoordinator, bool localCanSetMarkers, ulong groupLeaderGuid, ulong coordinatorGuid)
        {
            if (!isInGroup)
                return true;
            if (isCoordinator)
                return localCanSetMarkers;
            if (groupLeaderGuid != 0 && coordinatorGuid != 0)
                return groupLeaderGuid == coordinatorGuid;
            return true;
        }

        private static bool CoordinatorHasMarkerAuthority(SquadLeaderState? leader)
        {
            var settings = SquadContext.ActiveSettings ?? SquadSettings.Instance;
            if (!settings.SetRaidTargetMarkers)
                return false;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (_markerAuthorityCache.ExpiresUtcMs >= now)
                return _markerAuthorityCache.CanMark;

            bool canMark = true;
            try
            {
                var groupInfo = WoWGroupInfo.Instance;
                bool isInGroup = groupInfo.IsInGroup;
                bool localCanMark = !SquadContext.IsCoordinator || Lua.GetReturnVal<int>(
                    "if GetNumRaidMembers() > 0 then return (IsRaidLeader() or IsRaidOfficer()) and 1 or 0 end; " +
                    "if GetNumPartyMembers() > 0 then return IsPartyLeader() and 1 or 0 end; " +
                    "return 1", 0) == 1;
                ulong groupLeaderGuid = isInGroup && !SquadContext.IsCoordinator ? groupInfo.GroupLeaderGuid : 0UL;
                canMark = ResolveMarkerAuthority(
                    isInGroup,
                    SquadContext.IsCoordinator,
                    localCanMark,
                    groupLeaderGuid,
                    leader?.LeaderGuid ?? 0UL);
            }
            catch
            {
                canMark = true;
            }

            _markerAuthorityCache = (canMark, now + MarkerAuthorityCacheMs);
            return canMark;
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

            ulong previousTargetGuid;
            using (StyxWoW.Memory.TemporaryCacheState(false))
                previousTargetGuid = me.LocalTargetGuid;
            if (_pendingMarkerTargetGuid != 0 && now < _pendingMarkerUntilUtcMs &&
                unit.Guid != _pendingMarkerTargetGuid)
                return 0;
            int marker = 0;
            bool readConfirmed = false;
            bool skipRestore = false;
            try
            {
                if (previousTargetGuid != unit.Guid)
                {
                    if (!unit.CanSelect)
                        return 0;
                    StyxWoW.ResetAfk();
                    unit.SetTarget(unit.Guid);
                    ulong syncedTargetGuid;
                    using (StyxWoW.Memory.TemporaryCacheState(false))
                        syncedTargetGuid = me.LocalTargetGuid;
                    if (syncedTargetGuid != unit.Guid)
                    {
                        skipRestore = true;
                        return 0;
                    }
                }
                using (StyxWoW.Memory.AcquireFrame(true))
                {
                    string expectedGuid = "0X" + unit.Guid.ToString("X16");
                    var values = Lua.GetReturnValues(
                        "if string.upper(UnitGUID('target') or '') ~= '" + expectedGuid + "' then return -1 end; " +
                        "return GetRaidTargetIndex('target') or 0");
                    if (values != null && values.Count > 0 &&
                        int.TryParse(values[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int raw) &&
                        raw >= 0)
                    {
                        marker = raw;
                        readConfirmed = true;
                    }
                }
            }
            catch
            {
                marker = 0;
                readConfirmed = false;
            }
            finally
            {
                if (previousTargetGuid != unit.Guid && !skipRestore)
                    RestoreTarget(previousTargetGuid);
            }

            if (readConfirmed)
            {
                MarkerCache[unit.Guid] = (marker, now + MarkerCacheMs);
                RecordObservedMarker(unit.Guid, marker, now);
            }
            return marker;
        }

        internal static bool EvaluateMarkerSetLuaResult(
            int luaResult,
            int wantedMarker,
            out int observedMarker,
            out bool markerConflict)
        {
            observedMarker = 0;
            markerConflict = false;
            if (luaResult == -99)
                return false;
            if (luaResult < 0)
            {
                observedMarker = -luaResult;
                markerConflict = true;
                return false;
            }
            if (luaResult == 100)
            {
                observedMarker = wantedMarker;
                return wantedMarker > 0;
            }

            observedMarker = luaResult;
            return luaResult == wantedMarker;
        }

        internal static bool UpdatePendingMarkerWindow(
            ulong targetGuid,
            long nowUtcMs,
            ref ulong pendingTargetGuid,
            ref long pendingUntilUtcMs,
            long windowMs = PendingMarkerWindowMs)
        {
            if (pendingTargetGuid != targetGuid)
            {
                pendingTargetGuid = targetGuid;
                pendingUntilUtcMs = nowUtcMs + windowMs;
                return true;
            }
            if (nowUtcMs >= pendingUntilUtcMs)
            {
                pendingTargetGuid = 0;
                pendingUntilUtcMs = 0;
                return false;
            }
            return true;
        }

        private static bool SetMarker(WoWUnit unit, int marker) =>
            SetMarker(unit, marker, out _);

        private static bool SetMarker(WoWUnit unit, int marker, out bool confirmed)
        {
            confirmed = false;
            if (!IsMarkableHostile(unit))
                return false;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (MarkerCache.TryGetValue(unit.Guid, out var cached) && cached.ExpiresUtcMs >= now)
            {
                if (cached.Marker == marker)
                {
                    confirmed = true;
                    return true;
                }
                if (cached.Marker != 0 && marker != 0)
                    return false;
            }
            if (marker > 0 &&
                MarkerSetAttempts.TryGetValue(unit.Guid, out var attempt) &&
                attempt.Marker == marker &&
                now >= attempt.SentUtcMs &&
                now - attempt.SentUtcMs < MarkerSetRetryThrottleMs)
            {
                return true;
            }

            var me = StyxWoW.Me;
            if (me == null)
                return false;

            ulong previousTargetGuid;
            using (StyxWoW.Memory.TemporaryCacheState(false))
                previousTargetGuid = me.LocalTargetGuid;
            bool skipRestoreOnMismatch = false;
            try
            {
                if (previousTargetGuid != unit.Guid)
                {
                    if (!unit.CanSelect)
                    {
                        Trace("marker-diag:" + unit.Guid,
                            "member={0} reason=not-selectable target={1}:{2} wantedMarker={3}",
                            me.Name, unit.Name, unit.Guid, marker);
                        return false;
                    }
                    StyxWoW.ResetAfk();
                    unit.SetTarget(unit.Guid);
                    ulong syncedTargetGuid;
                    using (StyxWoW.Memory.TemporaryCacheState(false))
                        syncedTargetGuid = me.LocalTargetGuid;
                    if (syncedTargetGuid != unit.Guid)
                    {
                        skipRestoreOnMismatch = true;
                        long syncNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        UpdatePendingMarkerWindow(unit.Guid, syncNow, ref _pendingMarkerTargetGuid, ref _pendingMarkerUntilUtcMs);
                        return false;
                    }
                }

                using (StyxWoW.Memory.AcquireFrame(true))
                {
                    string expectedGuid = "0X" + unit.Guid.ToString("X16");
                    var values = Lua.GetReturnValues(
                        "local g = UnitGUID('target') or ''; " +
                        "if string.upper(g) ~= '" + expectedGuid + "' then return -99, g end; " +
                        "local cur = GetRaidTargetIndex('target') or 0; " +
                        "if cur == " + marker + " then return cur, g end; " +
                        "if cur ~= 0 and " + marker + " ~= 0 then return -cur, g end; " +
                        "SetRaidTarget('target', " + marker + "); " +
                        "local after = GetRaidTargetIndex('target') or 0; " +
                        "if after == " + marker + " then return after, g end; " +
                        "if " + marker + " ~= 0 and after == 0 then return 100, g end; " +
                        "return after, g");
                    int result = values != null && values.Count > 0 &&
                                 int.TryParse(values[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsedResult)
                        ? parsedResult
                        : 0;
                    string actualGuid = values != null && values.Count > 1 ? values[1] : string.Empty;
                    long resultNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    long cacheExpires = resultNow + MarkerCacheMs;
                    bool applied = EvaluateMarkerSetLuaResult(result, marker, out int observedMarker, out bool conflict);
                    if (result == -99)
                    {
                        ulong liveMemGuid;
                        using (StyxWoW.Memory.TemporaryCacheState(false))
                            liveMemGuid = me.CurrentTargetGuid;
                        ulong globalTargetGuid = 0UL;
                        try
                        {
                            using (StyxWoW.Memory.TemporaryCacheState(false))
                                globalTargetGuid = StyxWoW.Memory.Read<ulong>(Styx.Offsets.GlobalOffsets.TargetGuid);
                        }
                        catch { }
                        skipRestoreOnMismatch = true;
                        UpdatePendingMarkerWindow(unit.Guid, resultNow, ref _pendingMarkerTargetGuid, ref _pendingMarkerUntilUtcMs);
                        Trace("marker-diag:" + unit.Guid,
                            "member={0} reason=lua-target-mismatch target={1}:{2} wantedMarker={3} expected={4} actual={5} memGuid=0X{6:X16} globalGuid=0X{7:X16}",
                            me.Name, unit.Name, unit.Guid, marker, expectedGuid, actualGuid, liveMemGuid, globalTargetGuid);
                        return false;
                    }
                    if (_pendingMarkerTargetGuid == unit.Guid)
                        _pendingMarkerTargetGuid = 0;
                    if (conflict)
                    {
                        MarkerCache[unit.Guid] = (observedMarker, cacheExpires);
                        RecordObservedMarker(unit.Guid, observedMarker, resultNow);
                        return false;
                    }

                    if (applied)
                    {
                        MarkerSetAttempts[unit.Guid] = (marker, resultNow);
                        if (result == marker)
                        {
                            confirmed = true;
                            MarkerCache[unit.Guid] = (marker, cacheExpires);
                        }
                        RecordObservedMarker(unit.Guid, marker, resultNow);
                        return true;
                    }

                    MarkerCache[unit.Guid] = (observedMarker, cacheExpires);
                    RecordObservedMarker(unit.Guid, observedMarker, resultNow);
                    return false;
                }
            }
            catch (Exception ex)
            {
                Trace("marker-diag:" + unit.Guid,
                    "member={0} reason=lua-exception target={1}:{2} err={3}",
                    me.Name, unit.Name, unit.Guid, ex.Message);
                return false;
            }
            finally
            {
                if (previousTargetGuid != unit.Guid && !skipRestoreOnMismatch)
                    RestoreTarget(previousTargetGuid);
            }
        }

        private static bool IsMarkableHostile(WoWUnit unit) =>
            unit != null && unit.IsValid && !unit.Dead && unit.Attackable && !unit.IsFriendly &&
            !unit.IsPlayer && !unit.IsPet && !unit.IsNonCombatPet && !unit.IsCritter &&
            !SquadTankBridge.IsTrivialDungeonSwarmUnit(unit) &&
            !SquadCcSafety.IsExcludedFromCrowdControlUnit(unit) &&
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
            }
        }

        private static bool ClearOwnedMarker(WoWUnit unit, int expectedMarker)
        {
            if (!IsMarkableHostile(unit) || expectedMarker <= 0)
                return true;

            var me = StyxWoW.Me;
            if (me == null)
                return false;

            ulong previousTargetGuid = me.LocalTargetGuid;
            try
            {
                using (StyxWoW.Memory.AcquireFrame(true))
                {
                    if (previousTargetGuid != unit.Guid)
                        unit.Target();
                    string expectedGuid = "0X" + unit.Guid.ToString("X16");
                    int result = Lua.GetReturnVal<int>(
                        "if string.upper(UnitGUID('target') or '') ~= '" + expectedGuid + "' then return 0 end; " +
                        "local cur = GetRaidTargetIndex('target') or 0; " +
                        "if cur == " + expectedMarker + " then SetRaidTarget('target', 0); return 1 end; " +
                        "return 2", 0);
                    if (result == 1)
                        MarkerCache[unit.Guid] = (0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + MarkerCacheMs);
                    return result != 0;
                }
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

        private static void CleanupExpiredMarkers(HashSet<ulong>? activePlannedTargets = null)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (ulong guid in MarkerCache.Where(entry => entry.Value.ExpiresUtcMs < now).Select(entry => entry.Key).ToArray())
                MarkerCache.Remove(guid);
            foreach (ulong guid in ObservedMarkers.Where(entry => entry.Value.ExpiresUtcMs < now).Select(entry => entry.Key).ToArray())
                ObservedMarkers.Remove(guid);
            foreach (ulong guid in MarkerSetAttempts.Where(entry => now >= entry.Value.SentUtcMs && now - entry.Value.SentUtcMs > WaitEntryRetentionMs)
                .Select(entry => entry.Key).ToArray())
                MarkerSetAttempts.Remove(guid);
            foreach (ulong guid in MarkerSetBackoffUntilUtcMs.Where(entry => now >= entry.Value)
                .Select(entry => entry.Key).ToArray())
                MarkerSetBackoffUntilUtcMs.Remove(guid);
            foreach (ulong guid in CastAttemptUtcMs.Where(entry => now >= entry.Value && now - entry.Value > WaitEntryRetentionMs)
                .Select(entry => entry.Key).ToArray())
                CastAttemptUtcMs.Remove(guid);
            foreach (ulong guid in MarkerWaitStartedUtcMs.Where(entry => now >= entry.Value && now - entry.Value > WaitEntryRetentionMs)
                .Select(entry => entry.Key).ToArray())
                MarkerWaitStartedUtcMs.Remove(guid);
            foreach (ulong guid in PullWaitStartedUtcMs.Where(entry => now >= entry.Value && now - entry.Value > WaitEntryRetentionMs)
                .Select(entry => entry.Key).ToArray())
                PullWaitStartedUtcMs.Remove(guid);
            if (ExpiredPullBarrierGuids.Count > 32)
                ExpiredPullBarrierGuids.Clear();
            if (ExpiredMarkerBarrierKeys.Count > 32)
                ExpiredMarkerBarrierKeys.Clear();
            long tickNow = Environment.TickCount64;
            foreach (string key in DecisionLogTimes.Where(entry => tickNow >= entry.Value && tickNow - entry.Value > WaitEntryRetentionMs)
                .Select(entry => entry.Key).ToArray())
                DecisionLogTimes.Remove(key);

            foreach (var entry in OwnMarkers.ToArray())
            {
                if (now - entry.Value.SinceUtcMs < CcCombatGraceMs)
                    continue;
                if (activePlannedTargets != null && activePlannedTargets.Contains(entry.Key))
                    continue;

                var target = ObjectManager.GetObjectByGuid<WoWUnit>(entry.Key);
                if (target == null || !target.IsValid || target.Dead)
                {
                    OwnMarkers.Remove(entry.Key);
                    continue;
                }
                if (target.Combat || target.IsCrowdControlled)
                    continue;

                if (ClearOwnedMarker(target, entry.Value.Marker))
                    OwnMarkers.Remove(entry.Key);
            }
        }
    }
}
