using System.Collections.Generic;
using System.Linq;
using Bots.DungeonBuddy.Avoidance;
using Styx;
using Styx.Helpers;
using Styx.Logic;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;
using Styx.WoWInternals.World;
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
        public static readonly WoWPoint SurfaceDivePoint = new WoWPoint(-10272.6f, -3844.0f, 17.5f);
        public static readonly WoWPoint DiveDoorPoint = new WoWPoint(-10272.6f, -3856.0f, -36.0f);
        public static readonly WoWPoint VestibulePoint = new WoWPoint(-10272.6f, -3871.0f, -39.0f);
        public static readonly WoWPoint StairMidPoint = new WoWPoint(-10272.6f, -3915.2f, -55.8f);
        public static readonly WoWPoint LowerHallPoint = new WoWPoint(-10282.0f, -3940.4f, -70.9f);
        public static readonly WoWPoint PortalHallPoint = new WoWPoint(-10281.0f, -3990.2f, -70.7f);
        private bool _surfaceDiveActive;
        private bool _swimDescentActive;

        public override bool IsSurfaceDiveActive => _surfaceDiveActive;

        public override void ReleaseEntranceMovement()
        {
            if (_surfaceDiveActive || _swimDescentActive)
                StopSurfaceDiveControls(StyxWoW.Me);
        }

        public enum EntranceApproachPhase
        {
            SurfaceApproach,
            BreakWaterSurface,
            SwimDiveToDoor,
            SwimToVestibule,
            TunnelNavigate,
            DirectPortal
        }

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

        public override bool HandlesEntranceApproach(WoWPoint location)
        {
            return location != WoWPoint.Zero &&
                   location.Distance(Entrance) <= 25f &&
                   (StyxWoW.Me == null || StyxWoW.Me.MapId == 0U);
        }

        public static EntranceApproachPhase ResolveEntranceApproach(
            WoWPoint currentLocation,
            bool isSwimming,
            bool hasLiquidUnderFeet,
            WoWPoint destination,
            out WoWPoint waypoint)
        {
            if (currentLocation.Distance(destination) <= 20f)
            {
                waypoint = destination;
                return EntranceApproachPhase.DirectPortal;
            }

            if (!isSwimming && currentLocation.Z <= -32f)
            {
                if (currentLocation.Y > -3910f)
                    waypoint = StairMidPoint;
                else if (currentLocation.Y > -3936f)
                    waypoint = LowerHallPoint;
                else if (currentLocation.Y > -3982f)
                    waypoint = PortalHallPoint;
                else
                    waypoint = destination;

                return EntranceApproachPhase.TunnelNavigate;
            }

            if (isSwimming)
            {
                if (currentLocation.Z <= -30f)
                {
                    if (currentLocation.Y > -3868f)
                        waypoint = VestibulePoint;
                    else if (currentLocation.Y > -3910f)
                        waypoint = StairMidPoint;
                    else if (currentLocation.Y > -3936f)
                        waypoint = LowerHallPoint;
                    else
                        waypoint = destination;
                    return EntranceApproachPhase.SwimToVestibule;
                }

                if (currentLocation.Z > -5f &&
                    (currentLocation.Y < -3875f ||
                     currentLocation.Y > -3822f ||
                     currentLocation.X < -10292f ||
                     currentLocation.X > -10253f))
                {
                    waypoint = SurfaceDivePoint;
                    return EntranceApproachPhase.SurfaceApproach;
                }

                waypoint = DiveDoorPoint;
                return EntranceApproachPhase.SwimDiveToDoor;
            }

            bool inDiveZone =
                currentLocation.X >= -10282f &&
                currentLocation.X <= -10263f &&
                currentLocation.Y >= -3862f &&
                currentLocation.Y <= -3836f;

            if (inDiveZone &&
                (hasLiquidUnderFeet ||
                 (currentLocation.Z <= 18.8f && currentLocation.Distance2D(SurfaceDivePoint) <= 6f)))
            {
                waypoint = DiveDoorPoint;
                return EntranceApproachPhase.BreakWaterSurface;
            }

            waypoint = SurfaceDivePoint;
            return EntranceApproachPhase.SurfaceApproach;
        }

        private static bool HasLiquidUnderFeet(LocalPlayer me)
        {
            WoWPoint from = me.GetTraceLinePos();
            WoWPoint to = new WoWPoint(me.Location.X, me.Location.Y, me.Location.Z - 3.0f);
            return GameWorld.TraceLine(
                from,
                to,
                GameWorld.CGWorldFrameHitFlags.HitTestLiquid | GameWorld.CGWorldFrameHitFlags.HitTestLiquid2);
        }

        private void StopSurfaceDiveControls(LocalPlayer me)
        {
            bool hasInput = (WoWMovement.ActiveInputControl.Flags &
                             (WoWMovement.MovementDirection.PitchDown | WoWMovement.MovementDirection.Descend)) != WoWMovement.MovementDirection.None;
            bool descending = me != null && !me.IsSwimming && !me.IsFlying && me.MovementInfo.IsDescending;
            if (!_surfaceDiveActive && !_swimDescentActive && !hasInput && !descending)
                return;

            _surfaceDiveActive = false;
            _swimDescentActive = false;
            WoWMovement.MoveStop(
                WoWMovement.MovementDirection.PitchDown |
                WoWMovement.MovementDirection.Forward |
                WoWMovement.MovementDirection.Descend);
        }

        public override WoWPoint GetEntranceApproachWaypoint(WoWPoint currentLocation, WoWPoint destination)
        {
            if (currentLocation == WoWPoint.Zero ||
                destination == WoWPoint.Zero ||
                destination.Distance(Entrance) > 25f)
            {
                return destination;
            }

            LocalPlayer me = StyxWoW.Me;
            if (me != null && me.MapId != 0U)
                return destination;

            bool isSwimming = me != null && me.IsSwimming;
            bool hasLiquid = me != null && HasLiquidUnderFeet(me);
            ResolveEntranceApproach(currentLocation, isSwimming, hasLiquid, destination, out WoWPoint waypoint);
            return waypoint;
        }

        public override MoveResult MoveTo(WoWPoint location)
        {
            LocalPlayer me = StyxWoW.Me;
            if (me == null || !HandlesEntranceApproach(location))
            {
                ReleaseEntranceMovement();
                return base.MoveTo(location);
            }

            bool hasLiquid = !me.IsSwimming && HasLiquidUnderFeet(me);
            EntranceApproachPhase phase = ResolveEntranceApproach(
                me.Location,
                me.IsSwimming,
                hasLiquid,
                location,
                out WoWPoint waypoint);

            switch (phase)
            {
                case EntranceApproachPhase.BreakWaterSurface:
                    if (!me.IsGhost && me.Mounted)
                    {
                        ReleaseEntranceMovement();
                        Mount.Dismount("Sunken Temple underwater entrance");
                        return MoveResult.Moved;
                    }
                    if (WoWMovement.ClickToMoveInfo.IsClickMoving)
                        WoWMovement.ClickToMoveStop();
                    if (!WoWMathHelper.IsFacing(me.Location, me.Rotation, DiveDoorPoint, 0.2f))
                        WoWMovement.Face(DiveDoorPoint);
                    _surfaceDiveActive = true;
                    WoWMovement.Move(WoWMovement.MovementDirection.PitchDown, true);
                    WoWMovement.Move(WoWMovement.MovementDirection.Forward, true);
                    WoWMovement.Move(WoWMovement.MovementDirection.Descend, true);
                    return MoveResult.Moved;

                case EntranceApproachPhase.SwimDiveToDoor:
                    if (_surfaceDiveActive)
                    {
                        StopSurfaceDiveControls(me);
                    }
                    if (me.Location.Distance2D(DiveDoorPoint) <= 8f && me.Location.Z > -28f)
                    {
                        _swimDescentActive = true;
                        WoWMovement.Move(WoWMovement.MovementDirection.Descend, true);
                    }
                    else if (_swimDescentActive || me.MovementInfo.IsDescending ||
                             (WoWMovement.ActiveInputControl.Flags & WoWMovement.MovementDirection.Descend) != WoWMovement.MovementDirection.None)
                    {
                        _swimDescentActive = false;
                        WoWMovement.MoveStop(WoWMovement.MovementDirection.Descend);
                    }
                    WoWMovement.ClickToMove(waypoint);
                    return MoveResult.Moved;

                case EntranceApproachPhase.SwimToVestibule:
                    StopSurfaceDiveControls(me);
                    WoWMovement.ClickToMove(waypoint);
                    return MoveResult.Moved;

                case EntranceApproachPhase.TunnelNavigate:
                case EntranceApproachPhase.DirectPortal:
                    StopSurfaceDiveControls(me);
                    MoveResult tunnelResult = Navigator.MoveTo(waypoint);
                    if (tunnelResult == MoveResult.PathGenerationFailed || tunnelResult == MoveResult.Failed)
                    {
                        WoWMovement.ClickToMove(waypoint);
                        return MoveResult.Moved;
                    }
                    return tunnelResult;

                default:
                    StopSurfaceDiveControls(me);
                    return Navigator.MoveTo(waypoint);
            }
        }

        public override void OnEnter()
        {
            StopSurfaceDiveControls(StyxWoW.Me);
            ClearAvoids();
            AddAvoid(new AvoidInfo(
                ctx => true,
                obj => obj != null && obj.IsValid && obj.Entry == AtalaiDeathwalkerSpiritEntry,
                () => 6f));
        }

        public override void OnExit()
        {
            StopSurfaceDiveControls(StyxWoW.Me);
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
                    new TreeSharp.Action(ctx => ScriptHelpers.MoveTankTo(targets[0].Location))));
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
