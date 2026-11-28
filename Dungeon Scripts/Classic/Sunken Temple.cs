using System.Collections.Generic;
using System.Linq;
using Bots.DungeonBuddy.Avoidance;
using Styx;
using Styx.Logic;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;
using TreeSharp;

#if USE_DUNGEONBUDDY_DLL
using Bots.DungeonBuddyDll;
using Bots.DungeonBuddyDll.Profiles;
using Bots.DungeonBuddyDll.Attributes;
using Bots.DungeonBuddyDll.Helpers;
namespace Bots.DungeonBuddyDll.Dungeon_Scripts.Classic
#else
using Bots.DungeonBuddy.Profiles;
using Bots.DungeonBuddy.Attributes;
using Bots.DungeonBuddy.Helpers;
namespace Bots.DungeonBuddy.Dungeon_Scripts.Classic
#endif
{
    public class SunkenTemple : Dungeon
    {
        private const uint ForcefieldDoorEntry = 149431;
        private const uint EarthgrabTotemEntry = 6066;
        private const uint AtalaiDeathwalkerEntry = 5271;
        private const uint AtalaiDeathwalkerSpiritEntry = 8317;
        private const uint JammalanEntry = 5710;
        private const uint OgomEntry = 5711;
        private const uint ZoloEntry = 5712;
        private const uint GasherEntry = 5713;
        private const uint LoroEntry = 5714;
        private const uint HukkuEntry = 5715;
        private const uint MijanEntry = 5716;
        private const uint ZulLorEntry = 5717;
        private const uint ShadeOfEranikusEntry = 5709;
        private const uint MorphazEntry = 5719;
        private const uint WeaverEntry = 5720;
        private const uint DreamscytheEntry = 5721;
        private const uint HazzasEntry = 5722;

        private static readonly WoWPoint ForcefieldLocation = new WoWPoint(-518.0f, -85.5f, -90.8f);

        private static readonly uint[] DefenderEntries =
        {
            ZoloEntry,
            GasherEntry,
            LoroEntry,
            HukkuEntry,
            MijanEntry,
            ZulLorEntry
        };

        public override uint DungeonId { get { return 28; } }

        public override WoWPoint Entrance { get { return new WoWPoint(-10292.47, -3990.68, -70.85); } }

        public override WoWPoint ExitLocation { get { return new WoWPoint(-318.16, 94.90, -91.31); } }

        public override void OnEnter()
        {
            ClearAvoids();
            AddAvoid(new AvoidInfo(
                ctx => true,
                obj => obj != null && obj.IsValid && obj.Entry == AtalaiDeathwalkerSpiritEntry,
                () => 6f));
        }

        public override void OnExit()
        {
            ClearAvoids();
        }

        private static bool IsForcefieldClosed()
        {
            return ObjectManager.GetObjectsOfType<WoWGameObject>()
                .Any(o => o != null && o.IsValid && o.Entry == ForcefieldDoorEntry && o.State == WoWGameObjectState.Ready);
        }

        private static bool AreAnyDefendersAlive()
        {
            if (BossManager.Bosses.Any(b => !b.IsDead && DefenderEntries.Contains(b.Entry)))
                return true;

            return ObjectManager.GetObjectsOfType<WoWUnit>()
                .Any(u => u != null && u.IsValid && u.IsAlive && DefenderEntries.Contains(u.Entry));
        }

        private static bool IsInsideLairOfChosen(WoWPoint loc)
        {
            return loc.X > -519f && loc.Y < -35f && loc.Z < -78f;
        }

        private static bool IsLairSealed()
        {
            if (IsForcefieldClosed())
                return true;

            if (StyxWoW.Me != null &&
                (IsInsideLairOfChosen(StyxWoW.Me.Location) ||
                 StyxWoW.Me.Location.Distance(ForcefieldLocation) <= 45f))
                return false;

            return AreAnyDefendersAlive();
        }

        public override void RemoveTargetsFilter(List<WoWObject> units)
        {
            bool lairSealed = IsLairSealed();
            bool jammalanAlive = ScriptHelpers.IsBossAlive(JammalanEntry);

            units.RemoveAll(o =>
            {
                if (o == null || !o.IsValid)
                    return true;

                if (o is WoWPlayer)
                    return true;

                if (o.Entry == AtalaiDeathwalkerSpiritEntry)
                    return true;

                if (lairSealed && IsInsideLairOfChosen(o.Location))
                    return true;

                if (o.Entry == ShadeOfEranikusEntry && (jammalanAlive || (o is WoWUnit er && !er.Attackable)))
                    return true;

                return false;
            });
        }

        public override void IncludeTargetsFilter(List<WoWObject> incomingunits, HashSet<WoWObject> outgoingunits)
        {
            foreach (var unit in incomingunits.Select(obj => obj.ToUnit()))
            {
                if (unit == null || !unit.IsValid || unit.Dead)
                    continue;

                switch (unit.Entry)
                {
                    case EarthgrabTotemEntry:
                        outgoingunits.Add(unit);
                        break;
                }
            }
        }

        public override void WeighTargetsFilter(List<Targeting.TargetPriority> units)
        {
            bool lairOpen = !IsLairSealed();
            bool lairBossAlive = ScriptHelpers.IsBossAlive(JammalanEntry) || ScriptHelpers.IsBossAlive(OgomEntry);

            foreach (var p in units)
            {
                WoWUnit unit = p.Object.ToUnit();
                if (unit == null || !unit.IsValid)
                    continue;

                switch (unit.Entry)
                {
                    case EarthgrabTotemEntry:
                        p.Score += 100;
                        break;
                    case AtalaiDeathwalkerEntry:
                        if (lairOpen && lairBossAlive && IsInsideLairOfChosen(unit.Location))
                            p.Score += 50;
                        break;
                }
            }
        }

        [EncounterHandler(5717, "Zul'Lor")]
        [EncounterHandler(5716, "Mijan")]
        [EncounterHandler(5712, "Zolo")]
        [EncounterHandler(5713, "Gasher")]
        [EncounterHandler(5714, "Loro")]
        [EncounterHandler(5715, "Hukku")]
        public Composite DefenderEncounter()
        {
            WoWUnit boss = null;
            return new PrioritySelector(ctx => boss = ctx as WoWUnit);
        }

        [EncounterHandler(5711, "Ogom the Wretched", BossRange = 45, Mode = CallBehaviorMode.CurrentBoss)]
        [EncounterHandler(5710, "Jammal'an the Prophet", BossRange = 45, Mode = CallBehaviorMode.CurrentBoss)]
        public Composite LairOfChosenEncounter()
        {
            List<WoWUnit> targets = null;
            return new PrioritySelector(
                ctx => targets = (!SquadContext.IsDungeonModeActive &&
                                  !IsLairSealed() &&
                                  StyxWoW.Me != null &&
                                  IsInsideLairOfChosen(StyxWoW.Me.Location))
                    ? ObjectManager.GetObjectsOfType<WoWUnit>()
                        .Where(u => u != null && u.IsValid && u.IsAlive && u.Entry == AtalaiDeathwalkerEntry && IsInsideLairOfChosen(u.Location))
                        .OrderBy(u => u.DistanceSqr)
                        .ToList()
                    : null,
                new Decorator(
                    ctx => targets != null &&
                           targets.Count > 0 &&
                           StyxWoW.Me != null &&
                           Targeting.Instance.FirstUnit == null &&
                           Navigator.CanNavigateFully(StyxWoW.Me.Location, targets[0].Location),
                    new Action(ctx => ScriptHelpers.MoveTankTo(targets[0].Location))));
        }

        [EncounterHandler(5720, "Weaver")]
        [EncounterHandler(5721, "Dreamscythe")]
        [EncounterHandler(5719, "Morphaz")]
        [EncounterHandler(5722, "Hazzas")]
        [EncounterHandler(5709, "Shade of Eranikus")]
        public Composite DragonEncounter()
        {
            return new PrioritySelector(
                ScriptHelpers.CreateTankFaceAwayGroupUnit(10));
        }
    }
}
