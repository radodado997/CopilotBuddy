using System;
using System.Linq;
using System.Collections.Generic;
using CopilotBuddy.Bots.PartyGrind;
using Styx;
using Styx.Helpers;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;

namespace CopilotBuddy.Bots.PartyGrind.Logic
{
    public static class SquadPetGuard
    {
        private static long _lastPulse;
        private static readonly Dictionary<string, long> LastLogTimes = new();
        private static ulong _lastPet;
        private static ulong _lastPetTargetGuid;
        private static long _lastSummonLog;
        private static long _lastTankLostFollowMs;

        public static void Reset()
        {
            _lastPulse = 0;
            LastLogTimes.Clear();
            _lastPet = 0;
            _lastPetTargetGuid = 0;
            _lastSummonLog = 0;
            _lastTankLostFollowMs = 0;
        }

        public static bool Active => SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(StyxWoW.Me);

        internal const float PetAttackPathClearance = 15f;
        internal const float MirrorImageSummonSafetyRadius = 15f;
        internal const float DefaultPetMaxTankDistance = 12f;
        internal const float RangedPetMaxTankDistance = 18f;
        internal const float PetIdleBossClearance = 15f;
        private const uint WaterElementalEntry = 510U;
        private const uint ShadowfiendEntry = 19668U;

        internal static bool IsRangedPet(uint petEntry) => petEntry == WaterElementalEntry;

        internal static bool IsAutonomousManaPet(uint petEntry, string? petName) =>
            petEntry == ShadowfiendEntry ||
            string.Equals(petName, "Shadowfiend", StringComparison.OrdinalIgnoreCase);

        internal static bool IsTargetNearIdleBoss(
            WoWPoint targetLocation,
            IReadOnlyList<WoWPoint> idleBossLocations,
            float clearance = PetIdleBossClearance)
        {
            foreach (WoWPoint bossLocation in idleBossLocations)
            {
                if (MathF.Abs(bossLocation.Z - targetLocation.Z) <= SquadTankBridge.TankChaseHeight &&
                    bossLocation.Distance2D(targetLocation) < clearance)
                    return true;
            }
            return false;
        }

        internal static float ResolvePetMaxTankDistance(bool isRangedPet, bool targetTargetingSquadAndRanged) =>
            isRangedPet || targetTargetingSquadAndRanged ? RangedPetMaxTankDistance : DefaultPetMaxTankDistance;

        internal static bool IsSafeTarget(bool validTarget, bool engaged, bool tankKnown, float tankDistance, bool pathSafe) =>
            IsSafeTarget(validTarget, engaged, tankKnown, tankDistance, pathSafe, DefaultPetMaxTankDistance);

        internal static bool IsSafeTarget(bool validTarget, bool engaged, bool tankKnown, float tankDistance, bool pathSafe, float maxTankDistance)
        {
            return validTarget && engaged && tankKnown && tankDistance <= maxTankDistance && pathSafe;
        }

        internal static bool IsLeaderStateFresh(bool coordinator, long lastSyncMs, long nowMs) =>
            coordinator || (lastSyncMs > 0 && nowMs >= lastSyncMs && nowMs - lastSyncMs <= 5000);

        public static bool CanAttack(WoWUnit? target)
        {
            if (SquadTankBridge.IsExcludedNexusFrayerUnit(target))
            {
                Log("attack-hold:nexus-frayer", target, false, -1f, false);
                return false;
            }
            if (!Active)
                return true;

            var me = StyxWoW.Me;
            if (me == null)
                return false;
            var pet = me.Pet;
            if (pet != null && pet.IsValid && !pet.Dead && GetEnabledCleaveSlot() > 0)
            {
                Log("attack-hold:cleave-autocast-enabled", target, false, -1f, false);
                return false;
            }
            var leader = SquadContext.GetLeaderStateSnapshot();
            ulong focusGuid = leader?.FocusTargetGuid ?? 0UL;
            bool reservedForCc = target != null &&
                (SquadPrePullCrowdControl.IsTargetReservedForPrePullCc(target.Guid, focusGuid) ||
                 SquadCombatCrowdControl.IsTargetReservedForCombatCc(target.Guid, focusGuid));
            bool valid = target != null && target.IsValid && !target.Dead && !target.IsCrowdControlled &&
                !SquadTankBridge.IsExcludedNexusFrayerUnit(target) && !reservedForCc && target.Attackable && !target.IsFriendly &&
                !target.IsPlayer && !target.IsCritter && !target.IsNonCombatPet && target.ControllingPlayer == null;
            bool engaged = valid && (target!.Combat || target.IsTargetingMyPartyMember || target.IsTargetingMeOrPet);
            var (tankKnown, tankPosition) = PartyGrindBot.TryGetEffectiveTankPosition(leader, me.MapId);
            if (!IsLeaderStateFresh(SquadContext.IsCoordinator, SquadContext.LastSyncTimestampUtcMs,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                tankKnown = false;
            float tankDistance = valid && tankKnown ? tankPosition.Distance(target!.Location) : -1f;
            bool isRangedPet = pet != null && pet.IsValid && IsRangedPet(pet.Entry);
            bool targetTargetingSquadAndRanged = valid && engaged &&
                (target!.IsTargetingMyPartyMember || target.IsTargetingMeOrPet) &&
                (target.MaxMana > 0 || target.IsCasting);
            float maxTankDistance = ResolvePetMaxTankDistance(isRangedPet, targetTargetingSquadAndRanged);
            bool pathSafe = false;
            if (valid && engaged && tankKnown && tankDistance <= maxTankDistance && pet != null && pet.IsValid && !pet.Dead)
            {
                bool partial = false;
                WoWPoint[] path = pet.Location.Distance(target!.Location) <= 3f
                    ? new[] { target.Location }
                    : Navigator.ComputeRawPath(pet.Location, target.Location, out partial);
                if (path.Length > 0 && !partial && path[path.Length - 1].Distance(target.Location) <= 3f)
                {
                    var idle = ObjectManager.CachedUnits.Where(u => u != null && u.IsValid && !u.Dead &&
                        u.Guid != target.Guid && !u.Combat && u.Attackable && !u.IsFriendly && !u.IsPlayer &&
                        !u.IsCritter && !u.IsNonCombatPet && u.ControllingPlayer == null &&
                        !SquadTankBridge.IsExcludedNexusFrayerUnit(u) &&
                        !u.IsTargetingMeOrPet && !u.IsTargetingMyPartyMember).ToList();
                    pathSafe = SquadTankBridge.IsTankChasePathSafe(pet.Location, path, idle.Select(u => u.Location).ToList(), PetAttackPathClearance);
                    if (pathSafe && !isRangedPet)
                    {
                        var idleBossLocations = idle
                            .Where(u => SquadDungeonService.IsKnownBossUnit(u))
                            .Select(u => u.Location)
                            .ToList();
                        if (idleBossLocations.Count > 0 && IsTargetNearIdleBoss(target.Location, idleBossLocations))
                            pathSafe = false;
                    }
                }
            }
            bool allowed = IsSafeTarget(valid, engaged, tankKnown, tankDistance, pathSafe, maxTankDistance);
            Log(allowed ? "attack-allowed" : "attack-hold", target, tankKnown, tankDistance, pathSafe);
            return allowed;
        }

        public static bool AllowPetAreaAction(string action)
        {
            var petTarget = StyxWoW.Me?.Pet?.CurrentTarget ?? StyxWoW.Me?.CurrentTarget;
            if (SquadTankBridge.IsExcludedNexusFrayerUnit(petTarget))
                return false;
            if (!Active || ((!string.Equals(action, "Cleave", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(action, "Freeze", StringComparison.OrdinalIgnoreCase)) ||
                !SquadCcSafety.ShouldBlockPetAreaAction(action)))
                return true;
            Log("pet-area-action-hold:" + action, StyxWoW.Me?.CurrentTarget, false, -1f, false);
            return false;
        }

        internal static float GetTemporarySummonSafetyRadius(string? spell) =>
            string.Equals(spell, "Shadowfiend", StringComparison.OrdinalIgnoreCase)
                ? 12f
                : (string.Equals(spell, "Mirror Image", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(spell, "Mirror", StringComparison.OrdinalIgnoreCase))
                    ? MirrorImageSummonSafetyRadius
                    : SquadTankBridge.TankChaseClearance;

        internal static bool IsSafeTemporarySummon(bool validTarget, bool engaged, bool tankKnown,
            float tankDistance, float spawnToTarget, bool idleNearby) =>
            validTarget && engaged && tankKnown && tankDistance >= 0f && tankDistance <= 12f &&
            spawnToTarget >= 0f && spawnToTarget <= 30f && !idleNearby;

        internal static bool IsIdleHostileBlockingSummon(
            WoWPoint spawn, WoWPoint targetLocation, WoWPoint idleLocation, float clearance)
        {
            bool nearSpawn = MathF.Abs(idleLocation.Z - spawn.Z) <= SquadTankBridge.TankChaseHeight &&
                             idleLocation.Distance2D(spawn) < clearance;
            bool nearTarget = MathF.Abs(idleLocation.Z - targetLocation.Z) <= SquadTankBridge.TankChaseHeight &&
                              idleLocation.Distance2D(targetLocation) < clearance;
            return nearSpawn || nearTarget;
        }

        public static bool AllowTemporarySummon(string spell, WoWUnit? target, WoWPoint spawn)
        {
            if (SquadTankBridge.IsExcludedNexusFrayerUnit(target))
                return false;
            if (!Active)
                return true;
            var me = StyxWoW.Me;
            if (me == null)
                return false;
            var leader = SquadContext.GetLeaderStateSnapshot();
            ulong focusGuid = leader?.FocusTargetGuid ?? 0UL;
            bool reservedForCc = target != null &&
                (SquadPrePullCrowdControl.IsTargetReservedForPrePullCc(target.Guid, focusGuid) ||
                 SquadCombatCrowdControl.IsTargetReservedForCombatCc(target.Guid, focusGuid));
            bool valid = target != null && target.IsValid && !target.Dead && !target.IsCrowdControlled &&
                !SquadTankBridge.IsExcludedNexusFrayerUnit(target) && !reservedForCc && target.Attackable && !target.IsFriendly &&
                !target.IsPlayer && !target.IsCritter && !target.IsNonCombatPet && target.ControllingPlayer == null;
            bool engaged = valid && (target!.Combat || target.IsTargetingMyPartyMember || target.IsTargetingMeOrPet);
            var (tankKnown, tankPosition) = PartyGrindBot.TryGetEffectiveTankPosition(leader, me.MapId);
            tankKnown &= IsLeaderStateFresh(SquadContext.IsCoordinator, SquadContext.LastSyncTimestampUtcMs,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            float tankDistance = valid && tankKnown ? tankPosition.Distance(target!.Location) : -1f;
            float spawnToTarget = valid ? spawn.Distance(target!.Location) : float.MaxValue;
            float clearance = GetTemporarySummonSafetyRadius(spell);
            bool idleNearby = !valid || spawn == WoWPoint.Zero || ObjectManager.CachedUnits.Any(u =>
                u != null && u.IsValid && !u.Dead && u.Guid != target!.Guid && !u.Combat && u.Attackable &&
                !u.IsFriendly && !u.IsPlayer && !u.IsCritter && !u.IsNonCombatPet && u.ControllingPlayer == null &&
                !SquadTankBridge.IsExcludedNexusFrayerUnit(u) &&
                !u.IsTargetingMeOrPet && !u.IsTargetingMyPartyMember &&
                IsIdleHostileBlockingSummon(spawn, target.Location, u.Location, clearance));
            bool allowed = IsSafeTemporarySummon(valid, engaged, tankKnown, tankDistance, spawnToTarget, idleNearby);
            Log((allowed ? "temporary-summon-allowed:" : "temporary-summon-hold:") + spell,
                target, tankKnown, tankDistance, !idleNearby);
            return allowed;
        }

        public static bool AllowTemporarySummon(string spell)
        {
            var me = StyxWoW.Me;
            if (me != null && SquadTankBridge.IsExcludedNexusFrayerUnit(me.CurrentTarget))
                return false;
            return !Active || (me != null && AllowTemporarySummon(spell, me.CurrentTarget, me.Location));
        }

        public static bool AllowGroundSummon(string spell, WoWPoint location)
        {
            if (!Active)
                return true;
            var target = ObjectManager.CachedUnits.Where(u => u != null && u.IsValid && !u.Dead &&
                !SquadTankBridge.IsExcludedNexusFrayerUnit(u) &&
                !u.IsCrowdControlled && u.Attackable && !u.IsFriendly && u.Location.Distance(location) <= 5f &&
                (u.Combat || u.IsTargetingMyPartyMember || u.IsTargetingMeOrPet))
                .OrderBy(u => u.Location.Distance(location)).FirstOrDefault();
            return AllowTemporarySummon(spell, target, location);
        }

        private static int GetEnabledCleaveSlot() => Lua.GetReturnVal<int>(
            "local cleave=GetSpellInfo(30213); if not cleave then return 0 end; for i=1,10 do local n,_,_,token,_,allowed,enabled=GetPetActionInfo(i); if not token and n==cleave and allowed and enabled then return i end end return 0", 0);

        internal static bool? DecodePassiveState(string? value) =>
            value == "1" ? true : value == "0" ? false : null;

        internal static bool ShouldRunPetPulse(
            ulong petGuid, ulong lastPetGuid, ulong petTargetGuid, ulong lastPetTargetGuid, long elapsedMs) =>
            petGuid != 0 &&
            (petGuid != lastPetGuid ||
             petTargetGuid != lastPetTargetGuid ||
             petTargetGuid != 0 && elapsedMs >= 300L ||
             elapsedMs >= 2000L);

        internal static bool ShouldRecallRangedPetToTarget(
            bool isRangedPet,
            ulong petTargetGuid,
            float distancePetToTarget,
            float distancePetToOwner) =>
            isRangedPet && petTargetGuid != 0UL && distancePetToTarget > 30f && distancePetToOwner > 8f;

        internal static bool ShouldThrottleTankLostFollow(
            bool tankKnown,
            bool inCombat,
            bool followIssued,
            long nowMs,
            long lastTankLostFollowMs) =>
            !tankKnown && inCombat && followIssued && lastTankLostFollowMs > 0 && nowMs >= lastTankLostFollowMs && nowMs - lastTankLostFollowMs < 2000L;

        internal static bool ShouldIssuePetFollow(
            bool mustFollow, bool hasPetTarget, bool stateChanged, bool? passiveBefore, float distanceToOwner) =>
            mustFollow && (hasPetTarget || stateChanged || passiveBefore != true || distanceToOwner > 8f);

        internal static bool ShouldLogObservedPetState(
            bool stateChanged, bool? passiveBefore, int cleaveSlot, bool followIssued) =>
            stateChanged || passiveBefore != true || cleaveSlot > 0 || followIssued;

        public static void Pulse()
        {
            if (!Active)
                return;
            var me = StyxWoW.Me;
            if (me == null)
            {
                _lastPet = 0;
                _lastPetTargetGuid = 0;
                return;
            }
            long now = Environment.TickCount64;
            if (now - _lastSummonLog >= 5000)
            {
                _lastSummonLog = now;
                var summons = ObjectManager.CachedUnits.Where(u => u != null && u.IsValid &&
                    u.Guid != me.Pet?.Guid && (u.SummonedByGuid == me.Guid || u.CreatedByGuid == me.Guid))
                    .Take(12).Select(u => $"{u.Name}:{u.Guid}@{u.Location}->target:{u.CurrentTargetGuid}").ToArray();
                if (summons.Length != 0)
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Pet Decision] owner={0}:{1} observed-summons={2}",
                        me.Name, me.Guid, string.Join(", ", summons)));
            }
            var pet = me.Pet;
            if (pet == null || !pet.IsValid || pet.Dead)
            {
                if (_lastPet != 0)
                {
                    ulong lostPetGuid = _lastPet;
                    ulong lostPetTarget = _lastPetTargetGuid;
                    string attackers = string.Join(",", ObjectManager.CachedUnits
                        .Where(u => u != null && u.IsValid && !u.Dead && u.CurrentTargetGuid == lostPetGuid)
                        .Take(5)
                        .Select(u => u.Name + ":" + u.Guid));
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                        "[Dungeon Pet Decision] decision=pet-lost owner={0}:{1} lastPet={2} lastPetTarget={3} attackers={4}",
                        me.Name, me.Guid, lostPetGuid, lostPetTarget, attackers));
                }
                _lastPet = 0;
                _lastPetTargetGuid = 0;
                _lastTankLostFollowMs = 0;
                return;
            }
            ulong petTargetGuid = pet.CurrentTargetGuid;
            if (!ShouldRunPetPulse(pet.Guid, _lastPet, petTargetGuid, _lastPetTargetGuid, now - _lastPulse))
                return;
            bool stateChanged = pet.Guid != _lastPet || petTargetGuid != _lastPetTargetGuid;
            if (pet.Guid != _lastPet)
                _lastTankLostFollowMs = 0;
            _lastPet = pet.Guid;
            _lastPetTargetGuid = petTargetGuid;
            _lastPulse = now;
            string passiveResult = Lua.GetReturnVal<string>("for i=1,10 do local n,_,_,_,a=GetPetActionInfo(i); if n == 'PET_MODE_PASSIVE' or (n and n == PET_MODE_PASSIVE) then if a then return '1' else return '0' end end end return 'unknown'", 0);
            bool? passive = DecodePassiveState(passiveResult);
            int cleaveSlot = GetEnabledCleaveSlot();
            if (cleaveSlot > 0 && cleaveSlot <= 10)
            {
                Lua.DoString($"local n,_,_,token,_,allowed,enabled=GetPetActionInfo({cleaveSlot}); if not token and n==GetSpellInfo(30213) and allowed and enabled then TogglePetAutocast({cleaveSlot}) end");
                Log("cleave-autocast-disable-requested", pet.CurrentTarget, false, -1f, false);
            }
            var leaderSnapshot = SquadContext.GetLeaderStateSnapshot();
            var (effectiveTankKnown, effectiveTankPos) = PartyGrindBot.TryGetEffectiveTankPosition(leaderSnapshot, me.MapId);
            effectiveTankKnown &= IsLeaderStateFresh(SquadContext.IsCoordinator, SquadContext.LastSyncTimestampUtcMs,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (effectiveTankKnown || !me.Combat)
                _lastTankLostFollowMs = 0;
            float tankToTargetDist = effectiveTankKnown && petTargetGuid != 0 && pet.CurrentTarget != null && pet.CurrentTarget.IsValid
                ? effectiveTankPos.Distance(pet.CurrentTarget.Location)
                : -1f;
            if (IsAutonomousManaPet(pet.Entry, pet.Name))
            {
                ulong manaFocusGuid = leaderSnapshot?.FocusTargetGuid ?? 0UL;
                bool forbiddenManaTarget = pet.CurrentTarget != null && pet.CurrentTarget.IsValid &&
                    (SquadTankBridge.IsExcludedNexusFrayerUnit(pet.CurrentTarget) ||
                     pet.CurrentTarget.IsCrowdControlled ||
                     SquadPrePullCrowdControl.IsTargetReservedForPrePullCc(pet.CurrentTarget.Guid, manaFocusGuid) ||
                     SquadCombatCrowdControl.IsTargetReservedForCombatCc(pet.CurrentTarget.Guid, manaFocusGuid));
                if (!forbiddenManaTarget)
                    return;
            }
            bool mustFollow = petTargetGuid == 0 || !CanAttack(pet.CurrentTarget);
            float distanceToOwner = pet.Location.Distance(me.Location);
            float distanceToTarget = petTargetGuid != 0 && pet.CurrentTarget != null && pet.CurrentTarget.IsValid
                ? pet.Location.Distance(pet.CurrentTarget.Location)
                : 0f;
            if (!mustFollow && ShouldRecallRangedPetToTarget(IsRangedPet(pet.Entry), petTargetGuid, distanceToTarget, distanceToOwner))
                mustFollow = true;
            bool followIssued = ShouldIssuePetFollow(mustFollow, petTargetGuid != 0, stateChanged, passive, distanceToOwner);
            if (ShouldThrottleTankLostFollow(effectiveTankKnown, me.Combat, followIssued, now, _lastTankLostFollowMs))
                followIssued = false;
            if (ShouldLogObservedPetState(stateChanged, passive, cleaveSlot, followIssued))
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                    "[Dungeon Pet Decision] observed owner={0}:{1}@{2} pet={3}:{4}@{5} petTarget={6} passiveBefore={7} followRequested={8}",
                    me.Name, me.Guid, me.Location, pet.Name, pet.Guid, pet.Location, petTargetGuid, passive?.ToString() ?? "unknown", followIssued));
            if (passive != true)
                Lua.DoString("PetPassiveMode()");
            if (followIssued)
            {
                if (!effectiveTankKnown && me.Combat)
                    _lastTankLostFollowMs = now;
                Lua.DoString("PetFollow()");
                Log("passive-follow-requested", pet.CurrentTarget, effectiveTankKnown, tankToTargetDist, false);
            }
            else if (passive != true)
                Log("passive-requested", pet.CurrentTarget, effectiveTankKnown, tankToTargetDist, true);
        }

        public static void AttackRequested(WoWUnit target) => Log("attack-requested", target, false, -1f, true);

        public static void AttackBlocked(WoWUnit target, string reason) => Log("attack-command-hold:" + reason, target, false, -1f, false);

        private static void Log(string decision, WoWUnit? target, bool tankKnown, float tankDistance, bool pathSafe)
        {
            long now = Environment.TickCount64;
            bool isNexusFrayerHold = string.Equals(decision, "attack-hold:nexus-frayer", StringComparison.Ordinal);
            string throttleKey = isNexusFrayerHold && target != null ? decision + ":" + target.Guid : decision;
            long throttleMs = isNexusFrayerHold ? 5000L : 2000L;
            if (LastLogTimes.TryGetValue(throttleKey, out long last) && now - last < throttleMs)
                return;
            LastLogTimes[throttleKey] = now;
            var me = StyxWoW.Me;
            var pet = me?.Pet;
            double petHp = pet != null && pet.IsValid ? pet.HealthPercent : -1.0;
            string petAttackers = string.Empty;
            if (pet != null && pet.IsValid && (decision.StartsWith("attack-command-hold:", StringComparison.Ordinal) || petHp < 95.0))
            {
                petAttackers = string.Join(",", ObjectManager.CachedUnits
                    .Where(u => u != null && u.IsValid && !u.Dead && u.CurrentTargetGuid == pet.Guid)
                    .Take(5)
                    .Select(u => u.Name + ":" + u.Guid));
            }
            DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                "[Dungeon Pet Decision] decision={0} owner={1}:{2}@{3} pet={4}:{5}@{6} petHp={14:F0} petTarget={7} petAttackers={15} requestedTarget={8}:{9}@{10} tankKnown={11} tankDistance={12:F1} pathSafe={13}",
                decision, me?.Name, me?.Guid ?? 0UL, me?.Location, pet?.Name, pet?.Guid ?? 0UL, pet?.Location,
                pet?.CurrentTargetGuid ?? 0UL, target?.Name, target?.Guid ?? 0UL, target?.Location,
                tankKnown, tankDistance, pathSafe, petHp, petAttackers));
        }
    }
}
