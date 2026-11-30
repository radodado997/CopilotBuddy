using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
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
using Bots.DungeonBuddyDll.Profiles;
using Bots.DungeonBuddyDll.Attributes;
using Bots.DungeonBuddyDll.Helpers;
namespace Bots.DungeonBuddyDll.Dungeon_Scripts.Classic
#else
using Bots.DungeonBuddy;
using Bots.DungeonBuddy.Profiles;
using Bots.DungeonBuddy.Attributes;
using Bots.DungeonBuddy.Helpers;
namespace Bots.DungeonBuddy.Dungeon_Scripts.Classic
#endif
{
    public class ZulFarrak : Dungeon
    {
        private const uint GongEntry = 141832;
        private const uint EndDoorEntry = 146084;
        private const uint TrollCageEntry = 141071;
        private const uint SergeantBlyEntry = 7604;
        private const uint GahzrillaEntry = 7273;
        private const uint SacredMalletEntry = 9240;

        private const int MaxGongAttempts = 2;
        private const long GongNoMalletWaitMs = 5000L;
        private const long PostBlyDoorWaitMs = 12000L;

        private int _gongInteractAttempts;
        private long _gongNoMalletSinceMs;
        private long _postBlyDoorWaitSinceMs;

        #region Overrides of Dungeon
        public override uint DungeonId
        {
            get { return 24; }
        }

        public override void OnEnter()
        {
            _gongInteractAttempts = 0;
            _gongNoMalletSinceMs = 0L;
            _postBlyDoorWaitSinceMs = 0L;
        }

        public override void IncludeTargetsFilter(List<WoWObject> incomingunits, HashSet<WoWObject> outgoingunits)
        {
            foreach (var unit in incomingunits.Select(obj => obj.ToUnit()))
            {
                if (unit == null || !unit.IsValid || unit.Dead || !unit.CanSelect || !unit.Attackable)
                    continue;
                if (unit.DistanceSqr > 40 * 40 && !unit.Combat)
                    continue;

                switch (unit.Entry)
                {
                    case 6017: // Lava Spout Totem
                    case 6066: // Earthgrab Totem
                    case 8179: // Greater Healing Ward
                    case 7785: // Ward of Zum'rah
                        outgoingunits.Add(unit);
                        break;

                    case 8877: // Sandfury Zealot
                    case 7787: // Sandfury Slave
                    case 7788: // Sandfury Drudge
                    case 8876: // Sandfury Acolyte
                        if (unit.Combat)
                            outgoingunits.Add(unit);
                        break;
                }
            }
        }

        public override void WeighTargetsFilter(List<Targeting.TargetPriority> units)
        {
            foreach (var p in units)
            {
                WoWUnit unit = p.Object.ToUnit();
                if (unit == null || !unit.IsValid)
                    continue;

                switch (unit.Entry)
                {
                    case 6017: // Lava Spout Totem
                    case 6066: // Earthgrab Totem
                    case 8179: // Greater Healing Ward
                    case 7785: // Ward of Zum'rah
                    case 7797: // Ruuzlu
                        p.Score += 120;
                        break;
                }
            }
        }
        #endregion

        [ObjectHandler(141832, "Gong of Zul'Farrak", 100)]
        public Composite GongHandler()
        {
            WoWGameObject gong = null;
            return new PrioritySelector(
                new Decorator(
                    ctx => ScriptHelpers.IsBossAlive("Gahz'rilla") &&
                           Targeting.Instance.FirstUnit == null &&
                           Gahzrilla == null,
                    new PrioritySelector(
                        ctx => gong = ctx as WoWGameObject,
                        new Action(ctx =>
                        {
                            if (gong == null || !gong.IsValid)
                                return RunStatus.Failure;

                            long now = Environment.TickCount64;
                            bool meIsTank = StyxWoW.Me == ScriptHelpers.Tank;
                            bool hasMallet = HasBagItem(SacredMalletEntry);
                            bool canUseNow = hasMallet || gong.CanUseNow();

                            if (!meIsTank)
                                return RunStatus.Failure;

                            if (!canUseNow)
                            {
                                if (gong.DistanceSqr <= 35f * 35f)
                                {
                                    if (_gongNoMalletSinceMs == 0L)
                                        _gongNoMalletSinceMs = now;

                                    if (now - _gongNoMalletSinceMs >= GongNoMalletWaitMs)
                                    {
                                        MarkGahzrillaSkipped();
                                        return RunStatus.Failure;
                                    }

                                    if (StyxWoW.Me.IsMoving)
                                        WoWMovement.MoveStop();
                                    ScriptHelpers.NotifyContinuousDungeonEvent();
                                    return RunStatus.Success;
                                }

                                return RunStatus.Failure;
                            }

                            _gongNoMalletSinceMs = 0L;
                            if (_gongInteractAttempts >= MaxGongAttempts)
                            {
                                MarkGahzrillaSkipped();
                                return RunStatus.Failure;
                            }

                            if (gong.DistanceSqr > 20f * 20f)
                            {
                                DelegateHotspotMove(gong.Location);
                                return RunStatus.Failure;
                            }

                            return RunStatus.Failure;
                        }),
                        new Decorator(
                            ctx => gong != null && gong.IsValid &&
                                   (HasBagItem(SacredMalletEntry) || (StyxWoW.Me == ScriptHelpers.Tank && gong.CanUseNow())) &&
                                   (StyxWoW.Me == ScriptHelpers.Tank
                                       ? gong.DistanceSqr <= 20f * 20f
                                       : (gong.DistanceSqr <= 35f * 35f && ScriptHelpers.Tank != null && ScriptHelpers.Tank.IsValid && ScriptHelpers.Tank.DistanceSqr <= 35f * 35f)),
                            new PrioritySelector(
                                new ActionSetActivity(ctx => "Interacting with " + (gong != null && gong.IsValid ? gong.Name : "Gong of Zul'Farrak")),
                                new Decorator(
                                    ctx => gong != null && gong.DistanceSqr > 16.0,
                                    new Action(ctx =>
                                    {
                                        ClearMatchingHotspot(gong.Location);
                                        MoveResult moveResult = Navigator.MoveTo(
                                            gong.Location,
                                            Math.Min(Navigator.PathPrecision, 3.0f),
                                            "Approaching " + gong.Name);
                                        if (moveResult == MoveResult.Failed ||
                                            moveResult == MoveResult.PathGenerationFailed ||
                                            moveResult == MoveResult.ReachedDestination)
                                            return RunStatus.Failure;
                                        return RunStatus.Running;
                                    })),
                                new Decorator(
                                    ctx => gong != null && gong.DistanceSqr <= 16.0,
                                    new Sequence(
                                        new DecoratorContinue(
                                            ctx => StyxWoW.Me.IsMoving,
                                            new Sequence(
                                                new Action(ctx => WoWMovement.MoveStop()),
                                                new WaitContinue(2, ctx => !StyxWoW.Me.IsMoving, new ActionAlwaysSucceed()))),
                                        new Action(ctx =>
                                        {
                                            _gongInteractAttempts++;
                                            gong.Interact();
                                        }),
                                        new WaitContinue(
                                            3,
                                            ctx => Gahzrilla != null || StyxWoW.Me.IsCasting || StyxWoW.Me.IsActuallyInCombat,
                                            new ActionAlwaysSucceed()),
                                        new WaitContinue(
                                            5,
                                            ctx => Gahzrilla != null || StyxWoW.Me.IsActuallyInCombat,
                                            new ActionAlwaysSucceed()),
                                        new Action(ctx =>
                                        {
                                            if (Gahzrilla != null || !ScriptHelpers.IsBossAlive(GahzrillaEntry))
                                                return RunStatus.Success;
                                            if (StyxWoW.Me == ScriptHelpers.Tank && _gongInteractAttempts >= MaxGongAttempts)
                                                MarkGahzrillaSkipped();
                                            return RunStatus.Failure;
                                        }))))))));
        }

        static readonly WoWPoint FinalBlyLocation = new WoWPoint(1885.295, 1202.984, 8.877242);

        [ObjectHandler(146084, "End Door", 180)]
        public Composite PrisonerEvent()
        {
            WoWGameObject endDoor = null;
            WoWGameObject trollCage = null;
            WoWUnit sergeantBly = null;
            Composite talkToBly = ScriptHelpers.CreateTalkToNpc((int)SergeantBlyEntry);

            return new PrioritySelector(ctx => endDoor = ctx as WoWGameObject,
                new Decorator(
                    ctx => endDoor != null && endDoor.IsValid &&
                           endDoor.State != WoWGameObjectState.Active &&
                           StyxWoW.Me == ScriptHelpers.Tank,
                    new PrioritySelector(
                        new Decorator(
                            ctx => ScriptHelpers.IsBossAlive(SergeantBlyEntry) && !IsAnyCageOpened(),
                            new PrioritySelector(
                                ctx => trollCage = TrollCage,
                                new Decorator(
                                    ctx => trollCage != null && trollCage.State == WoWGameObjectState.Ready && trollCage.DistanceSqr > 16.0,
                                    new Action(ctx =>
                                    {
                                        DelegateHotspotMove(trollCage.Location);
                                        return RunStatus.Failure;
                                    })),
                                new Decorator(
                                    ctx => trollCage != null && trollCage.State == WoWGameObjectState.Ready && trollCage.DistanceSqr <= 16.0,
                                    new Sequence(
                                        new Action(ctx => ClearMatchingHotspot(trollCage.Location)),
                                        new DecoratorContinue(
                                            ctx => StyxWoW.Me.IsMoving,
                                            new Sequence(
                                                new Action(ctx => WoWMovement.MoveStop()),
                                                new WaitContinue(2, ctx => !StyxWoW.Me.IsMoving, new ActionAlwaysSucceed()))),
                                        new Action(ctx => trollCage.Interact()),
                                        new WaitContinue(
                                            2,
                                            ctx => IsAnyCageOpened() || StyxWoW.Me.IsActuallyInCombat,
                                            new ActionAlwaysSucceed()),
                                        new Action(ctx => RunStatus.Failure))))),

                        new Decorator(
                            ctx => ScriptHelpers.IsBossAlive(SergeantBlyEntry) && IsAnyCageOpened(),
                            new PrioritySelector(
                                ctx => sergeantBly = SergeantBly,
                                new Decorator(
                                    ctx => sergeantBly != null && sergeantBly.IsValid && sergeantBly.IsAlive &&
                                           !sergeantBly.IsHostile && !sergeantBly.Combat &&
                                           sergeantBly.CanGossip &&
                                           sergeantBly.Location.DistanceSqr(FinalBlyLocation) < 25.0,
                                    new Sequence(
                                        new Action(ctx => ClearHotspotPoi()),
                                        talkToBly,
                                        new Action(ctx => ScriptHelpers.NotifyContinuousDungeonEvent()))),

                                new Decorator(
                                    ctx => sergeantBly != null && sergeantBly.IsValid && sergeantBly.IsAlive &&
                                           !sergeantBly.IsHostile && sergeantBly.DistanceSqr >= 36.0,
                                    new Action(ctx =>
                                    {
                                        DelegateHotspotMove(sergeantBly.Location);
                                        return RunStatus.Failure;
                                    })),

                                new Decorator(
                                    ctx => sergeantBly != null && sergeantBly.IsValid && sergeantBly.IsAlive &&
                                           !sergeantBly.IsHostile && sergeantBly.DistanceSqr < 36.0 &&
                                           Targeting.Instance.FirstUnit == null,
                                    new Action(ctx =>
                                    {
                                        ClearHotspotPoi();
                                        if (StyxWoW.Me.IsMoving)
                                            WoWMovement.MoveStop();
                                        ScriptHelpers.NotifyContinuousDungeonEvent();
                                        return RunStatus.Success;
                                    })))),

                        new Decorator(
                            ctx => !ScriptHelpers.IsBossAlive(SergeantBlyEntry) &&
                                   endDoor.DistanceSqr <= 40f * 40f &&
                                   Targeting.Instance.FirstUnit == null,
                            new Action(ctx =>
                            {
                                long now = Environment.TickCount64;
                                if (_postBlyDoorWaitSinceMs == 0L)
                                    _postBlyDoorWaitSinceMs = now;
                                if (now - _postBlyDoorWaitSinceMs < PostBlyDoorWaitMs)
                                {
                                    ClearHotspotPoi();
                                    if (StyxWoW.Me.IsMoving)
                                        WoWMovement.MoveStop();
                                    ScriptHelpers.NotifyContinuousDungeonEvent();
                                    return RunStatus.Success;
                                }
                                return RunStatus.Failure;
                            })))));
        }

        private static bool HasBagItem(uint entry)
        {
            var me = StyxWoW.Me;
            if (me == null)
                return false;
            return me.BagItems.Any(i => i != null && i.IsValid && i.Entry == entry && i.StackCount > 0);
        }

        private void MarkGahzrillaSkipped()
        {
            _gongNoMalletSinceMs = 0L;
            BossManager.MarkBossDead(GahzrillaEntry);
        }

        private static void DelegateHotspotMove(WoWPoint location)
        {
            if (location == WoWPoint.Zero)
                return;
            if (BotPoi.Current.Type != PoiType.Hotspot || BotPoi.Current.Location != location)
                BotPoi.Current = new BotPoi(location, PoiType.Hotspot);
        }

        private static void ClearHotspotPoi()
        {
            if (BotPoi.Current.Type == PoiType.Hotspot)
                BotPoi.Clear("ZulFarrak event hold");
        }

        private static void ClearMatchingHotspot(WoWPoint location)
        {
            if (BotPoi.Current.Type == PoiType.Hotspot && BotPoi.Current.Location == location)
                BotPoi.Clear("Arrived at ZulFarrak event target");
        }

        private static bool IsAnyCageOpened()
        {
            return ObjectManager.GetObjectsOfType<WoWGameObject>()
                .Any(o => o != null && o.IsValid && o.Entry == TrollCageEntry && o.State == WoWGameObjectState.Active);
        }

        WoWGameObject TrollCage
        {
            get
            {
                return ObjectManager.GetObjectsOfType<WoWGameObject>()
                    .Where(o => o != null && o.IsValid && o.Entry == TrollCageEntry && o.State == WoWGameObjectState.Ready)
                    .OrderBy(o => o.DistanceSqr)
                    .FirstOrDefault()
                    ?? ObjectManager.GetObjectsOfType<WoWGameObject>()
                        .Where(o => o != null && o.IsValid && o.Entry == TrollCageEntry)
                        .OrderBy(o => o.DistanceSqr)
                        .FirstOrDefault();
            }
        }

        WoWUnit SergeantBly
        {
            get
            {
                return ObjectManager.GetObjectsOfType<WoWUnit>().FirstOrDefault(o => o != null && o.IsValid && o.Entry == SergeantBlyEntry);
            }
        }

        WoWUnit Gahzrilla
        {
            get
            {
                return ObjectManager.GetObjectsOfType<WoWUnit>().FirstOrDefault(o => o != null && o.IsValid && o.Entry == GahzrillaEntry);
            }
        }
    }
}
