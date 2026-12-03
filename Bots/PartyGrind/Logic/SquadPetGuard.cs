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
        private static long _lastSummonLog;

        public static bool Active => SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(StyxWoW.Me);

        internal static bool IsSafeTarget(bool validTarget, bool engaged, bool tankKnown, float tankDistance, bool pathSafe)
        {
            return validTarget && engaged && tankKnown && tankDistance <= 12f && pathSafe;
        }

        internal static bool IsLeaderStateFresh(bool coordinator, long lastSyncMs, long nowMs) =>
            coordinator || (lastSyncMs > 0 && nowMs >= lastSyncMs && nowMs - lastSyncMs <= 5000);

        public static bool CanAttack(WoWUnit? target)
        {
            if (!Active)
                return true;

            var me = StyxWoW.Me;
            if (me == null)
                return false;
            var pet = me.Pet;
            var leader = SquadContext.GetLeaderStateSnapshot();
            bool valid = target != null && target.IsValid && !target.Dead && target.Attackable && !target.IsFriendly;
            bool engaged = valid && (target!.Combat || target.IsTargetingMyPartyMember || target.IsTargetingMeOrPet);
            var (tankKnown, tankPosition) = PartyGrindBot.TryGetEffectiveTankPosition(leader, me.MapId);
            if (!IsLeaderStateFresh(SquadContext.IsCoordinator, SquadContext.LastSyncTimestampUtcMs,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                tankKnown = false;
            float tankDistance = valid && tankKnown ? tankPosition.Distance(target!.Location) : -1f;
            bool pathSafe = false;
            if (valid && engaged && tankKnown && tankDistance <= 12f && pet != null && pet.IsValid && !pet.Dead)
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
                        !u.IsTargetingMeOrPet && !u.IsTargetingMyPartyMember).Select(u => u.Location).ToList();
                    pathSafe = SquadTankBridge.IsTankChasePathSafe(pet.Location, path, idle);
                }
            }
            bool allowed = IsSafeTarget(valid, engaged, tankKnown, tankDistance, pathSafe);
            Log(allowed ? "attack-allowed" : "attack-hold", target, tankKnown, tankDistance, pathSafe);
            return allowed;
        }

        public static bool AllowPetAreaAction(string action)
        {
            if (!Active || (!string.Equals(action, "Cleave", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(action, "Freeze", StringComparison.OrdinalIgnoreCase)))
                return true;
            Log("pet-area-action-hold:" + action, StyxWoW.Me?.CurrentTarget, false, -1f, false);
            return false;
        }

        public static bool AllowTemporarySummon(string spell)
        {
            if (!Active)
                return true;
            Log("temporary-summon-hold:" + spell, StyxWoW.Me?.CurrentTarget, false, -1f, false);
            return false;
        }

        public static void Pulse()
        {
            if (!Active)
                return;
            var me = StyxWoW.Me;
            long now = Environment.TickCount64;
            if (me != null && now - _lastSummonLog >= 5000)
            {
                _lastSummonLog = now;
                var summons = ObjectManager.CachedUnits.Where(u => u != null && u.IsValid &&
                    u.Guid != me.Pet?.Guid && (u.SummonedByGuid == me.Guid || u.CreatedByGuid == me.Guid))
                    .Take(12).Select(u => $"{u.Name}:{u.Guid}@{u.Location}->target:{u.CurrentTargetGuid}").ToArray();
                if (summons.Length != 0)
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Pet Decision] owner={0}:{1} observed-summons={2}",
                        me.Name, me.Guid, string.Join(", ", summons)));
            }
            var pet = me?.Pet;
            if (pet == null || !pet.IsValid || pet.Dead)
            {
                _lastPet = 0;
                return;
            }
            if (_lastPet == pet.Guid && now - _lastPulse < 2000)
                return;
            _lastPet = pet.Guid;
            _lastPulse = now;
            bool passive = Lua.GetReturnVal<bool>("for i=1,10 do local n,_,_,_,a=GetPetActionInfo(i); if n == 'PET_MODE_PASSIVE' or n == PET_MODE_PASSIVE then return not not a end end return false", 0);
            bool mustFollow = pet.CurrentTargetGuid == 0 || !CanAttack(pet.CurrentTarget);
            DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                "[Dungeon Pet Decision] observed owner={0}:{1}@{2} pet={3}:{4}@{5} petTarget={6} passiveBefore={7} followRequested={8}",
                me.Name, me.Guid, me.Location, pet.Name, pet.Guid, pet.Location, pet.CurrentTargetGuid, passive, mustFollow));
            if (!passive || mustFollow)
                Lua.DoString("PetPassiveMode()");
            if (mustFollow)
            {
                Lua.DoString("PetFollow()");
                Log("passive-follow-requested", pet.CurrentTarget, false, -1f, false);
            }
            else
                Log("passive-requested", pet.CurrentTarget, false, -1f, true);
        }

        public static void AttackRequested(WoWUnit target) => Log("attack-requested", target, false, -1f, true);

        private static void Log(string decision, WoWUnit? target, bool tankKnown, float tankDistance, bool pathSafe)
        {
            long now = Environment.TickCount64;
            if (LastLogTimes.TryGetValue(decision, out long last) && now - last < 2000)
                return;
            LastLogTimes[decision] = now;
            var me = StyxWoW.Me;
            var pet = me?.Pet;
            DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                "[Dungeon Pet Decision] decision={0} owner={1}:{2}@{3} pet={4}:{5}@{6} petTarget={7} requestedTarget={8}:{9}@{10} tankKnown={11} tankDistance={12:F1} pathSafe={13}",
                decision, me?.Name, me?.Guid ?? 0UL, me?.Location, pet?.Name, pet?.Guid ?? 0UL, pet?.Location,
                pet?.CurrentTargetGuid ?? 0UL, target?.Name, target?.Guid ?? 0UL, target?.Location,
                tankKnown, tankDistance, pathSafe));
        }
    }
}
