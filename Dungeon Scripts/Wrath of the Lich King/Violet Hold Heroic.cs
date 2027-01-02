using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using CommonBehaviors.Actions;
using Styx;
using Styx.Helpers;
using Styx.Logic;
using Styx.Logic.Pathing;
using Styx.Logic.POI;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;
using TreeSharp;
using Action = TreeSharp.Action;
#if USE_DUNGEONBUDDY_DLL
    using Bots.DungeonBuddyDll;
    using Bots.DungeonBuddyDll.Enums;
    using Bots.DungeonBuddyDll.Profiles;
    using Bots.DungeonBuddyDll.Attributes;
    using Bots.DungeonBuddyDll.Helpers;

    namespace Bots.DungeonBuddyDll.Dungeon_Scripts.Wrath_of_the_Lich_King
#else
    using Bots.DungeonBuddy;
    using Bots.DungeonBuddy.Enums;
    using Bots.DungeonBuddy.Profiles;
    using Bots.DungeonBuddy.Attributes;
    using Bots.DungeonBuddy.Helpers;
    namespace Bots.DungeonBuddy.Dungeon_Scripts.Wrath_of_the_Lich_King
#endif
{
    public class VioletHoldHeroic : Dungeon
    {
        #region Overrides of Dungeon

        public override uint DungeonId { get { return 221; } }
        public override WoWPoint Entrance { get { return new WoWPoint(5676.366, 481.6799, 652.2564); } }
        public override WoWPoint ExitLocation { get { return new WoWPoint(1797.077f, 804.2758f, 44.36467f); } }

        public override void OnExit() { ScriptHelpers.EventInProcess = false; }

        private static bool IsLockedPrisonBoss(WoWUnit unit)
        {
            return CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.IsLockedVioletHoldBossUnit(unit);
        }

        public override void RemoveTargetsFilter(List<WoWObject> units)
        {
            units.RemoveAll(
                ret =>
                    {
                        if (ret.Entry == 29271) // Ethereal Sphere
                            return true;
                        if (ret is WoWUnit unit && IsLockedPrisonBoss(unit))
                            return true;
                        return false;
                    });
        }

        public override void IncludeTargetsFilter(List<WoWObject> incomingunits, HashSet<WoWObject> outgoingunits)
        {
            foreach (var obj in incomingunits)
            {
                var unit = obj as WoWUnit;
                if (unit != null)
                {
                    if (StyxWoW.Me.IsTank() && unit.IsHostile && !unit.IsCritter && !IsLockedPrisonBoss(unit))
                        outgoingunits.Add(unit);
                    if ((unit.Entry == 29364 || unit.Entry == 29321) && unit.CanSelect && unit.Attackable && !unit.Dead)
                        outgoingunits.Add(unit);
                }
            }
        }

        public override void WeighTargetsFilter(List<Targeting.TargetPriority> units)
        {
            foreach (var priority in units)
            {
                var unit = priority.Object as WoWUnit;
                if (unit != null)
                {
                    if (unit.Entry == 29321)
                        priority.Score += 700;

                    if (unit.Entry == 30893 || unit.Entry == 30695 || unit.Entry == 30660)
                        priority.Score += 600;

                    if (unit.Entry == 29364) // Void Sentry
                        priority.Score += 500;

                    if (StyxWoW.Me.IsTank() && !unit.TaggedByMe)
                        priority.Score += 100;
                }
            }
        }

        #endregion

        [ObjectHandler(191723, "Prison Seal", ObjectRange = 200)]
        public Composite PrisonSealHandler()
        {
            var roomCenterLoc = new WoWPoint(1883.929, 802.645, 38.41035);
            var sinclariStartingLoc = new WoWPoint(1830.95, 799.463, 44.33469);
            WoWGameObject seal = null;
            WoWUnit portal = null, sinclari = null;
            long lastSinclariTickMs = 0;
            long lastSinclariProgressMs = 0;
            double bestSinclariDistance = double.MaxValue;
            ;

            return new PrioritySelector(
                ctx =>
                    {
                        sinclari = ObjectManager.GetObjectsOfType<WoWUnit>().FirstOrDefault(u => u.Entry == 30658);
                        portal =
                            ObjectManager.GetObjectsOfType<WoWUnit>().Where(u => u.Entry == 30679 || u.Entry == 32174).
                                OrderBy(u => u.DistanceSqr).FirstOrDefault();
                        return seal = ctx as WoWGameObject;
                    },
                new Decorator(
                    ctx => sinclari != null && sinclari.Location.DistanceSqr(sinclariStartingLoc) <= 3*3,
                    //
                    new PrioritySelector(
                        new Decorator(
                            ctx => ScriptHelpers.EventInProcess,
                            new Action(ctx => ScriptHelpers.EventInProcess = false)),
                        new Decorator(
                            ctx => StyxWoW.Me.X < 1822,
                            new Action(
                                ctx =>
                                    {
                                        var loc = StyxWoW.Me.Location;
                                        loc.X = 1830;
                                        var moveResult = Navigator.MoveTo(loc);
                                        return moveResult == MoveResult.Failed ||
                                               moveResult == MoveResult.PathGenerationFailed ||
                                               moveResult == MoveResult.ReachedDestination
                                            ? RunStatus.Failure
                                            : RunStatus.Running;
                                    })),
                        new Decorator(
                            ctx => StyxWoW.Me.IsTank(),
                            new Sequence(
                                new Decorator(
                                    ctx => ScriptHelpers.PartyIncludingMe.Count() == 5 || DungeonBuddySettings.Instance.QueueType == QueueType.SoloFarm,
                                    new Sequence(
                                        new DecoratorContinue(
                                            ctx => sinclari != null && sinclari.IsValid && sinclari.DistanceSqr > 5 * 5,
                                            new Action(ctx =>
                                            {
                                                long nowMs = Environment.TickCount64;
                                                if (lastSinclariTickMs == 0 || nowMs - lastSinclariTickMs > 1500L)
                                                {
                                                    bestSinclariDistance = double.MaxValue;
                                                    lastSinclariProgressMs = nowMs;
                                                }
                                                lastSinclariTickMs = nowMs;
                                                if (sinclari == null || !sinclari.IsValid || sinclari.Location.DistanceSqr(sinclariStartingLoc) > 3 * 3)
                                                {
                                                    lastSinclariTickMs = 0;
                                                    return RunStatus.Failure;
                                                }
                                                double dist = sinclari.Distance;
                                                if (dist <= 5d)
                                                {
                                                    lastSinclariTickMs = 0;
                                                    return RunStatus.Success;
                                                }
                                                if (dist <= bestSinclariDistance - 1.5d)
                                                {
                                                    bestSinclariDistance = dist;
                                                    lastSinclariProgressMs = nowMs;
                                                }
                                                if (nowMs - lastSinclariProgressMs >= 10000L)
                                                {
                                                    lastSinclariTickMs = 0;
                                                    return RunStatus.Failure;
                                                }
                                                DungeonManager.MarkContinuousObjectEvent();
                                                var moveResult = Navigator.MoveTo(
                                                    sinclari.Location,
                                                    Math.Min(Navigator.PathPrecision, 3.0f),
                                                    "Moving to " + sinclari.Name);
                                                if (moveResult == MoveResult.Failed || moveResult == MoveResult.PathGenerationFailed)
                                                {
                                                    lastSinclariTickMs = 0;
                                                    return RunStatus.Failure;
                                                }
                                                if (moveResult == MoveResult.ReachedDestination)
                                                {
                                                    lastSinclariTickMs = 0;
                                                    return RunStatus.Success;
                                                }
                                                return RunStatus.Running;
                                            })),
                                        ScriptHelpers.CreateTalkToNpc(30658),
                                        new WaitContinue(2, ctx => false, new ActionAlwaysSucceed()),
                                        ScriptHelpers.CreateTalkToNpc(30658),
                                        new WaitContinue(15,
                                            ctx =>
                                                {
                                                    bool eventStarted = (seal != null && seal.IsValid && seal.State == WoWGameObjectState.Ready) ||
                                                                        (sinclari != null && (!sinclari.IsValid || sinclari.Location.DistanceSqr(sinclariStartingLoc) > 3 * 3));
                                                    DungeonManager.MarkContinuousObjectEvent();
                                                    return eventStarted;
                                                },
                                            new ActionAlwaysSucceed()))))))),
                new Decorator(
                    ctx =>
                    ScriptHelpers.IsBossAlive("Cyanigosa") &&
                    (seal.State == WoWGameObjectState.Ready ||
                     (sinclari != null && sinclari.Location.DistanceSqr(sinclariStartingLoc) > 3*3)),
                    new PrioritySelector(
                        new Action(ctx =>
                            {
                                DungeonManager.MarkContinuousObjectEvent();
                                return RunStatus.Failure;
                            }),
                        new Decorator(
                            ctx => !ScriptHelpers.EventInProcess,
                            new Action(ctx => ScriptHelpers.EventInProcess = true)),
                        new Decorator(
                            ctx => ScriptHelpers.GetUnfriendlyNpsAtLocation(() => roomCenterLoc, 200, u => !IsLockedPrisonBoss(u)).Any(),
                            new Action(ctx =>
                            {
                                var enemies = ScriptHelpers.GetUnfriendlyNpsAtLocation(() => roomCenterLoc, 200, u => !IsLockedPrisonBoss(u));
                                if (!enemies.Any())
                                    return RunStatus.Failure;
                                WoWPoint sealLoc = seal != null && seal.IsValid ? seal.Location : sinclariStartingLoc;
                                var nearSeal = enemies
                                    .Where(u => u.Location.DistanceSqr(sealLoc) <= 45 * 45)
                                    .OrderBy(u => u.Location.DistanceSqr(sealLoc))
                                    .FirstOrDefault();
                                var portalMob = enemies
                                    .Where(u => u.Entry == 30893 || u.Entry == 30695 || u.Entry == 30660)
                                    .OrderBy(u => u.DistanceSqr)
                                    .FirstOrDefault();
                                var chosen = nearSeal ?? portalMob ?? enemies.OrderBy(u => u.Location.DistanceSqr(sealLoc)).First();
                                var firstUnit = Targeting.Instance.FirstUnit;
                                bool shouldRedirect = firstUnit == null || !firstUnit.IsValid ||
                                                      firstUnit.DistanceSqr > 30 * 30 ||
                                                      (nearSeal != null && nearSeal.Guid != firstUnit.Guid &&
                                                       nearSeal.Location.DistanceSqr(sealLoc) < firstUnit.Location.DistanceSqr(sealLoc));
                                if (shouldRedirect &&
                                    (BotPoi.Current == null || BotPoi.Current.Type != PoiType.Hotspot ||
                                     BotPoi.Current.Location.DistanceSqr(chosen.Location) > 8 * 8))
                                {
                                    return ScriptHelpers.MoveTankTo(chosen.Location);
                                }
                                return RunStatus.Failure;
                            })),
                        new Decorator(
                            ctx =>
                            Targeting.Instance.FirstUnit == null &&
                            !ScriptHelpers.GetUnfriendlyNpsAtLocation(() => roomCenterLoc, 200, u => !IsLockedPrisonBoss(u)).Any(),
                            new PrioritySelector(
                                new Decorator(
                                    ctx => portal != null && StyxWoW.Me.Location.DistanceSqr(portal.Location) > 10*10,
                                    new Action(ctx => ScriptHelpers.MoveTankTo(portal.Location))),
                                new Decorator(
                                    ctx =>
                                    portal != null && StyxWoW.Me.IsTank() &&
                                    StyxWoW.Me.Location.DistanceSqr(portal.Location) <= 10*10,
                                    new ActionAlwaysSucceed()),
                                new Decorator(
                                    ctx => portal == null && StyxWoW.Me.Location.DistanceSqr(roomCenterLoc) > 15*15,
                                    new Action(ctx => ScriptHelpers.MoveTankTo(roomCenterLoc))),
                                new Decorator(
                                    ctx =>
                                    portal == null && StyxWoW.Me.IsTank() &&
                                    StyxWoW.Me.Location.DistanceSqr(roomCenterLoc) <= 15*15,
                                    new ActionAlwaysSucceed()))))
                    ));
        }

        [EncounterHandler(29315, "Erekem")]
        public Composite ErekemEncounter()
        {
            WoWUnit boss = null;
            return new PrioritySelector(
                ctx => boss = ctx as WoWUnit
                );
        }

        [EncounterHandler(29316, "Moragg")]
        public Composite MoraggEncounter()
        {
            WoWUnit boss = null;
            return new PrioritySelector(
                ctx => boss = ctx as WoWUnit
                );
        }

        [EncounterHandler(29313, "Ichoron")]
        public Composite IchoronEncounter()
        {
            WoWUnit boss = null;
            bool clickedThisDrainedPhase = false;
            ulong activeCrystalGuid = 0UL;
            long attemptStartedMs = 0L;
            long lastAttemptMs = 0L;
            long nextRetryMs = 0L;
            var failedCrystalGuidsThisPhase = new HashSet<ulong>();

            return new PrioritySelector(
                ctx => boss = ctx as WoWUnit,
                new Action(ctx =>
                {
                    if (boss == null || !boss.IsValid || boss.Dead ||
                        !CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.IsIchoronDrainedUnit(boss))
                    {
                        clickedThisDrainedPhase = false;
                        activeCrystalGuid = 0UL;
                        attemptStartedMs = 0L;
                        nextRetryMs = 0L;
                        failedCrystalGuidsThisPhase.Clear();
                        return RunStatus.Failure;
                    }

                    long nowMs = Environment.TickCount64;
                    bool isDesignated = CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.CanLocalPlayerUseVioletHoldCrystal();
                    if (!CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.ShouldTriggerVioletHoldCrystal(
                            isDesignated,
                            true,
                            clickedThisDrainedPhase,
                            lastAttemptMs,
                            nowMs))
                        return RunStatus.Failure;

                    if (activeCrystalGuid == 0UL && nowMs < nextRetryMs)
                        return RunStatus.Failure;

                    var crystals = ObjectManager.GetObjectsOfType<WoWGameObject>()
                        .Where(o => o != null && o.IsValid && o.Entry == 193611 &&
                                    !failedCrystalGuidsThisPhase.Contains(o.Guid) &&
                                    o.State == WoWGameObjectState.Ready &&
                                    o.DistanceSqr <= 40 * 40 &&
                                    o.CanUseNow())
                        .ToList();
                    WoWGameObject crystal = activeCrystalGuid != 0UL
                        ? crystals.FirstOrDefault(o => o.Guid == activeCrystalGuid)
                        : crystals.OrderBy(o => o.DistanceSqr).FirstOrDefault();
                    if (crystal == null)
                    {
                        activeCrystalGuid = 0UL;
                        attemptStartedMs = 0L;
                        return RunStatus.Failure;
                    }

                    if (activeCrystalGuid != crystal.Guid)
                    {
                        activeCrystalGuid = crystal.Guid;
                        attemptStartedMs = nowMs;
                    }
                    else if (attemptStartedMs != 0L && nowMs - attemptStartedMs >= 8000L)
                    {
                        failedCrystalGuidsThisPhase.Add(crystal.Guid);
                        activeCrystalGuid = 0UL;
                        attemptStartedMs = 0L;
                        nextRetryMs = nowMs + 3000L;
                        Navigator.Clear();
                        return RunStatus.Failure;
                    }

                    if (crystal.DistanceSqr > 16.0)
                    {
                        MoveResult moveResult = Navigator.MoveTo(
                            crystal.Location,
                            Math.Min(Navigator.PathPrecision, 3.0f),
                            "Moving to Activation Crystal");
                        if (moveResult == MoveResult.Failed || moveResult == MoveResult.PathGenerationFailed)
                        {
                            failedCrystalGuidsThisPhase.Add(crystal.Guid);
                            activeCrystalGuid = 0UL;
                            attemptStartedMs = 0L;
                            nextRetryMs = nowMs + 3000L;
                            return RunStatus.Failure;
                        }
                        return RunStatus.Running;
                    }

                    if (Navigator.HasActivePath)
                        Navigator.Clear();
                    if (StyxWoW.Me.IsMoving)
                        WoWMovement.MoveStop();
                    crystal.Interact();
                    clickedThisDrainedPhase = true;
                    activeCrystalGuid = 0UL;
                    attemptStartedMs = 0L;
                    nextRetryMs = 0L;
                    lastAttemptMs = nowMs;
                    return RunStatus.Success;
                })
                );
        }

        [EncounterHandler(29266, "Xevozz")]
        public Composite XevozzEncounter()
        {
            WoWUnit boss = null;
            var kiteTracker = new CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.XevozzKiteTracker();
            long lastCastStopMs = 0L;
            WoWPoint lastRangedDest = WoWPoint.Zero;
            bool allowFallbackAvoid = false;
            var fallbackAvoid = ScriptHelpers.CreateRunAwayFromBad(ctx => allowFallbackAvoid, 16, 29271);

            return new PrioritySelector(
                ctx => boss = ctx as WoWUnit,
                new Action(ctx =>
                {
                    allowFallbackAvoid = false;
                    if (boss == null || !boss.IsValid || boss.Dead || !boss.Combat)
                    {
                        CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.ClearXevozzTankMoveActive();
                        kiteTracker.Reset();
                        lastCastStopMs = 0L;
                        lastRangedDest = WoWPoint.Zero;
                        return RunStatus.Failure;
                    }

                    var me = StyxWoW.Me;
                    if (me == null || !me.IsValid || !me.IsAlive)
                    {
                        CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.ClearXevozzTankMoveActive();
                        lastRangedDest = WoWPoint.Zero;
                        return RunStatus.Failure;
                    }

                    var sphereUnits = ObjectManager.GetObjectsOfType<WoWUnit>()
                        .Where(u => u != null && u.IsValid && !u.Dead &&
                                    u.Entry == CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.VioletHoldEtherealSphereEntry)
                        .ToList();

                    if (me.IsTank())
                    {
                        long nowMs = Environment.TickCount64;
                        var sphereData = sphereUnits.Select(u => (u.Guid, u.Location)).ToArray();
                        bool shouldMove = kiteTracker.TryUpdateTankTarget(
                            me.Location,
                            sphereData,
                            nowMs,
                            out WoWPoint tankDest,
                            out bool isKiting,
                            out _);
                        if (!shouldMove)
                        {
                            CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.ClearXevozzTankMoveActive();
                            allowFallbackAvoid = false;
                            return RunStatus.Failure;
                        }

                        MoveResult moveResult = Navigator.MoveTo(tankDest, 2.5f);
                        if (moveResult == MoveResult.Failed || moveResult == MoveResult.PathGenerationFailed)
                        {
                            if (kiteTracker.TryHandleMoveFailure())
                            {
                                CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.MarkXevozzTankMoveActive(nowMs);
                                return Styx.PartyGrind.SquadContext.IsDungeonModeActive
                                    ? RunStatus.Failure
                                    : RunStatus.Running;
                            }
                            CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.ClearXevozzTankMoveActive();
                            allowFallbackAvoid = sphereUnits.Count > 0;
                            return RunStatus.Failure;
                        }
                        if (moveResult == MoveResult.ReachedDestination)
                        {
                            CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.ClearXevozzTankMoveActive();
                            return RunStatus.Failure;
                        }
                        CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.MarkXevozzTankMoveActive(nowMs);
                        return Styx.PartyGrind.SquadContext.IsDungeonModeActive
                            ? RunStatus.Failure
                            : (isKiting ? RunStatus.Running : RunStatus.Success);
                    }

                    WoWUnit tank = me.PartyMembers.FirstOrDefault(p => p != null && p.IsValid && p.IsAlive && p.IsTank())
                        ?? (boss.CurrentTarget != null && boss.CurrentTarget.IsValid && boss.CurrentTarget.IsPlayer
                            ? boss.CurrentTarget
                            : null);
                    if (tank == null || !tank.IsValid)
                    {
                        allowFallbackAvoid = sphereUnits.Count > 0;
                        return RunStatus.Failure;
                    }

                    bool isHealer = me.IsHealer();
                    bool isMeleeDps = !isHealer && me.IsMelee();
                    var sphereLocations = sphereUnits.Select(u => u.Location).ToArray();
                    bool shouldMoveRanged = CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.TrySelectXevozzRangedDestination(
                        isHealer,
                        isMeleeDps,
                        me.Location,
                        tank.Location,
                        tank.InLineOfSpellSight,
                        sphereLocations,
                        out WoWPoint rangedDest,
                        out bool urgentSphereEscape);
                    if (!shouldMoveRanged)
                    {
                        if (lastRangedDest != WoWPoint.Zero &&
                            Navigator.HasActivePath &&
                            Navigator.Destination.Distance(lastRangedDest) < 1f)
                        {
                            Navigator.Clear();
                            if (me.IsMoving)
                                WoWMovement.MoveStop();
                        }
                        lastRangedDest = WoWPoint.Zero;
                        allowFallbackAvoid = urgentSphereEscape;
                        return RunStatus.Failure;
                    }

                    WoWPoint[] rangedRawPath = Navigator.ComputeRawPath(me.Location, rangedDest, out bool rangedPartial);
                    if (rangedPartial || rangedRawPath.Length == 0 ||
                        !CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.IsXevozzPathSafeFromSpheres(
                            me.Location, rangedRawPath, sphereLocations))
                    {
                        if (lastRangedDest != WoWPoint.Zero &&
                            Navigator.HasActivePath &&
                            Navigator.Destination.Distance(lastRangedDest) < 1f)
                        {
                            Navigator.Clear();
                            if (me.IsMoving)
                                WoWMovement.MoveStop();
                        }
                        lastRangedDest = WoWPoint.Zero;
                        allowFallbackAvoid = urgentSphereEscape;
                        return RunStatus.Failure;
                    }

                    if (urgentSphereEscape)
                    {
                        bool casting = me.IsCasting || me.ChanneledCastingSpellId != 0;
                        if (!CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.PrepareXevozzCastStop(
                                casting,
                                Environment.TickCount64,
                                Styx.Logic.Combat.SpellManager.StopCasting,
                                ref lastCastStopMs))
                        {
                            return RunStatus.Running;
                        }
                    }

                    if (Navigator.HasActivePath && Navigator.Destination.Distance(rangedDest) < 1f)
                    {
                        WoWPoint[] remainingPath = Navigator.GetRemainingNavPath();
                        if (remainingPath.Length > 0 &&
                            !CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.IsXevozzPathSafeFromSpheres(
                                me.Location, remainingPath, sphereLocations))
                        {
                            Navigator.Clear();
                        }
                    }

                    MoveResult rangedMove = Navigator.MoveTo(rangedDest, 2.0f);
                    if (rangedMove == MoveResult.Failed || rangedMove == MoveResult.PathGenerationFailed)
                    {
                        lastRangedDest = WoWPoint.Zero;
                        allowFallbackAvoid = urgentSphereEscape;
                        return RunStatus.Failure;
                    }
                    if (rangedMove == MoveResult.ReachedDestination)
                    {
                        lastRangedDest = WoWPoint.Zero;
                        return RunStatus.Failure;
                    }
                    lastRangedDest = rangedDest;
                    return RunStatus.Running;
                }),
                fallbackAvoid
                );
        }

        [EncounterHandler(29312, "Lavanthor")]
        public Composite LavanthorEncounter()
        {
            return new PrioritySelector(
                ScriptHelpers.CreateRunAwayFromBad(ctx => true, 14, 191457),
                // Lava bomb
                ScriptHelpers.CreateTankFaceAwayGroupUnit(14)
                );
        }

        [EncounterHandler(29314, "Zuramat the Obliterator")]
        public Composite ZuramatTheObliteratorEncounter()
        {
            WoWUnit boss = null;
            return new PrioritySelector(
                ctx => boss = ctx as WoWUnit,
                ScriptHelpers.CreateDispellEnemy("Shroud of Darkness", ScriptHelpers.EnemyDispellType.Magic, () => boss)
                );
        }

        [EncounterHandler(31134, "Cyanigosa")]
        public Composite CyanigosaEncounter()
        {
            WoWUnit boss = null;
            var faceTimer = new Stopwatch();

            return new PrioritySelector(
                ctx => boss = ctx as WoWUnit,
                ScriptHelpers.CreateRunAwayFromBad(ctx => true, 14, 59369, 59369, 58693),
                new Decorator(
                    ctx => !StyxWoW.Me.IsTank(),
                    new Action(
                        ctx =>
                            {
                                var bossToMeFacing = WoWMathHelper.CalculateNeededFacing(
                                    boss.Location, StyxWoW.Me.Location);
                                var bossRotation = WoWMathHelper.NormalizeRadian(boss.Rotation);
                                var facingDifference = WoWMathHelper.NormalizeRadian(bossToMeFacing - bossRotation);

                                var moveTo = WoWMathHelper.CalculatePointAtSide(
                                    boss.Location,
                                    boss.Rotation,
                                    (float) boss.Distance,
                                    facingDifference > Math.PI);
                                if (!Navigator.CanNavigateFully(StyxWoW.Me.Location, moveTo))
                                {
                                    moveTo = WoWMathHelper.CalculatePointAtSide(
                                        boss.Location,
                                        boss.Rotation,
                                        4f,
                                        facingDifference > Math.PI);
                                }
                                if (StyxWoW.Me.Location.DistanceSqr(moveTo) >
                                    Navigator.PathPrecision*Navigator.PathPrecision)
                                {
                                    return Navigator.GetRunStatusFromMoveResult(Navigator.MoveTo(moveTo));
                                }
                                return RunStatus.Failure;
                            }))
                );
        }
    }
}