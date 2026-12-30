using System;
using System.Collections.Generic;
using System.Linq;
using Singular.Helpers;
using Styx;
using Styx.Helpers;
using Styx.Logic;
using Styx.Logic.Combat;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;

namespace Singular.Managers
{
    /*
     * Targeting works like so, in order of being called
     * 
     * GetInitialObjectList - Return a list of initial objects for the targeting to use.
     * RemoveTargetsFilter - Remove anything that doesn't belong in the list.
     * IncludeTargetsFilter - If you want to include units regardless of the remove filter
     * WeighTargetsFilter - Weigh each target in the list.     
     *
     */

    internal class TankManager : Targeting
    {
        static TankManager()
        {
            Instance = new TankManager {NeedToTaunt = new List<WoWUnit>()};
        }

        public new static TankManager Instance { get; set; }
        public List<WoWUnit> NeedToTaunt { get; private set; }

        public static readonly WaitTimer TargetingTimer = new WaitTimer(TimeSpan.FromSeconds(1));
        private const uint NexusMapId = 576U;
        private const uint CrystallineFrayerEntry = 26793U;
        private static long _lastNexusFrayerFilterLogMs;

        internal static bool ShouldExcludeNexusFrayerFromTankTargeting(
            bool partyGrindDungeonActive,
            uint mapId,
            uint entry,
            bool inCombat = false,
            bool isSeedPod = false,
            bool hasEngagedNonFrayerInCombat = false)
        {
            if (!partyGrindDungeonActive || mapId != NexusMapId || entry != CrystallineFrayerEntry)
                return false;
            if (isSeedPod || !inCombat)
                return true;
            return hasEngagedNonFrayerInCombat;
        }

        private static void LogNexusFrayerTankTargetExcluded(WoWUnit unit)
        {
            long nowMs = Environment.TickCount64;
            if (nowMs - _lastNexusFrayerFilterLogMs < 2000L)
                return;
            _lastNexusFrayerFilterLogMs = nowMs;

            try
            {
                Logging.WriteDiagnostic(
                    "[Dungeon Tank Decision] target-filter=exclude source=TankManager guid={0} entry={1} combat={2}",
                    unit.Guid,
                    unit.Entry,
                    unit.Combat);
            }
            catch
            {
            }
        }

        protected override List<WoWObject> GetInitialObjectList()
        {
            return ObjectManager.GetObjectsOfType<WoWUnit>(false, false).Cast<WoWObject>().ToList();
        }

        protected override void DefaultRemoveTargetsFilter(List<WoWObject> units)
        {
            bool partyGrindDungeonActive = Styx.PartyGrind.SquadContext.IsActive &&
                Styx.PartyGrind.SquadContext.IsDungeonModeActive;
            uint mapId = StyxWoW.Me.MapId;
            bool hasEngagedNonFrayerInCombat = false;
            if (partyGrindDungeonActive && mapId == NexusMapId)
            {
                for (int j = 0; j < units.Count; j++)
                {
                    if (!units[j].IsValid)
                        continue;
                    WoWUnit other = units[j].ToUnit();
                    if (other.Entry != CrystallineFrayerEntry &&
                        !other.IsFriendly && !other.IsPlayer && !other.Dead && !other.IsPet &&
                        other.Attackable && other.CanSelect && !other.IsNonAttackable &&
                        other.Combat &&
                        (other.IsTargetingMyPartyMember || other.IsTargetingMeOrPet || other.TaggedByMe) &&
                        other.DistanceSqr <= 40 * 40 &&
                        !Unit.IgnoreMobs.Contains(other.Entry) &&
                        !CopilotBuddy.Bots.PartyGrind.Logic.SquadCcSafety.IsCrowdControlDisqualifyingTarget(other) &&
                        !CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.IsUnitTemporarilyUnattackable(other))
                    {
                        hasEngagedNonFrayerInCombat = true;
                        break;
                    }
                }
            }

            for (int i = units.Count - 1; i >= 0; i--)
            {
                if (!units[i].IsValid)
                {
                    units.RemoveAt(i);
                    continue;
                }

                WoWUnit u = units[i].ToUnit();

                bool isSeedPod = u.Entry == CrystallineFrayerEntry &&
                    (u.HasAura(48082) || u.HasAura("Seed Pod") || u.IsNonAttackable);
                if (ShouldExcludeNexusFrayerFromTankTargeting(
                    partyGrindDungeonActive,
                    mapId,
                    u.Entry,
                    u.Combat,
                    isSeedPod,
                    hasEngagedNonFrayerInCombat))
                {
                    units.RemoveAt(i);
                    LogNexusFrayerTankTargetExcluded(u);
                    continue;
                }

                if (u.IsFriendly || u.Dead || u.IsPet || !u.Combat ||
                    Blacklist.Contains(u) ||
                    CopilotBuddy.Bots.PartyGrind.Logic.SquadCcSafety.IsCrowdControlDisqualifyingTarget(u) ||
                    CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.IsUnitTemporarilyUnattackable(u))
                {
                    units.RemoveAt(i);
                    continue;
                }

                if (u.DistanceSqr > 40 * 40)
                {
                    units.RemoveAt(i);
                    continue;
                }

                if (Unit.IgnoreMobs.Contains(u.Entry))
                {
                    units.RemoveAt(i);
                    continue;
                }

                if (u.CurrentTarget == null) 
                    continue;

                WoWUnit tar = u.CurrentTarget;
                if (!tar.IsPlayer || !tar.IsHostile) 
                    continue;

                units.RemoveAt(i);
            }
        }

        protected override void DefaultIncludeTargetsFilter(List<WoWObject> incomingUnits, HashSet<WoWObject> outgoingUnits)
        {
            foreach (WoWObject i in incomingUnits)
            {
                var unit = i as WoWUnit;

                outgoingUnits.Add(i);
            }
        }

        protected override void DefaultTargetWeight(List<TargetPriority> units)
        {
            NeedToTaunt.Clear();
            bool squadActive = Styx.PartyGrind.SquadContext.IsActive;
            ulong squadFocusGuid = squadActive
                ? (Styx.PartyGrind.SquadContext.GetLeaderStateSnapshot()?.FocusTargetGuid ?? 0UL)
                : 0UL;
            bool hasNonFrayerCombatTarget = squadActive &&
                CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.HasEngagedNonFrayerInUnits(
                    units, StyxWoW.Me != null ? StyxWoW.Me.MapId : 0U);
            List<WoWPlayer> members = StyxWoW.Me.IsInRaid ? StyxWoW.Me.RaidMembers : StyxWoW.Me.PartyMembers;
            foreach (TargetPriority p in units)
            {
                WoWUnit u = p.Object.ToUnit();

                // I have 1M threat -> nearest party has 990k -> leaves 10k difference. Subtract 10k
                // I have 1M threat -> nearest has 400k -> Leaves 600k difference -> subtract 600k
                // The further the difference, the less the unit is weighted.
                // If they have MORE threat than I do, the number is -10k -> which subtracted = +10k weight.
                int aggroDiff = GetAggroDifferenceFor(u, members);
                p.Score -= aggroDiff;

                if (squadActive)
                {
                    if (hasNonFrayerCombatTarget &&
                        CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.IsRegeneratingNexusFrayerUnit(u))
                        p.Score -= 100000;
                    else if (squadFocusGuid != 0UL && u.Guid == squadFocusGuid)
                        p.Score += 500000;
                }

                // If we have NO threat on the mob. Taunt the fucking thing.
                // Don't taunt fleeing mobs!
                if (aggroDiff < 0 && !u.Fleeing)
                {
                    NeedToTaunt.Add(u);
                }
            }
        }

        private static int GetAggroDifferenceFor(WoWUnit unit, IEnumerable<WoWPlayer> partyMembers)
        {
            uint myThreat = unit.ThreatInfo.ThreatValue;
            uint highestParty = (from p in partyMembers
                                 let tVal = unit.GetThreatInfoFor(p).ThreatValue
                                 orderby tVal descending
                                 select tVal).FirstOrDefault();

            int result = (int)myThreat - (int)highestParty;
            return result;
        }
    }
}