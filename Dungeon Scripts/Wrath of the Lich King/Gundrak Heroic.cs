using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Styx;
using Styx.Helpers;
using Styx.Logic;
using Styx.Logic.Pathing;
using Styx.Logic.POI;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;
using TreeSharp;
using Action = System.Action;

#if USE_DUNGEONBUDDY_DLL
using Bots.DungeonBuddyDll;
using Bots.DungeonBuddyDll.Profiles;
using Bots.DungeonBuddyDll.Attributes;
using Bots.DungeonBuddyDll.Helpers;
namespace Bots.DungeonBuddyDll.Dungeon_Scripts.Wrath_of_the_Lich_King
#else
    using Bots.DungeonBuddy.Profiles;
    using Bots.DungeonBuddy.Attributes;
    using Bots.DungeonBuddy.Helpers;
namespace Bots.DungeonBuddy.Dungeon_Scripts.Wrath_of_the_Lich_King
#endif
{
    public class GundrakHeroic : Dungeon
    {
        #region Overrides of Dungeon
        public override uint DungeonId
        {
            get { return 217; }
        }
        public override WoWPoint Entrance { get { return new WoWPoint(6971.443, -4399.999, 441.5751); } }

        public override void RemoveTargetsFilter(List<WoWObject> units)
        {
            units.RemoveAll(
                ret =>
                {
                    if (ret.Entry == 29834 && !ret.ToUnit().Combat)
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
                    if (unit.Entry == 29742)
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
                    if (unit.Entry == 29742 && StyxWoW.Me.IsDps())
                        priority.Score += 500; // kill the snake wrap...
                }
            }
        }

        #endregion

        WoWUnit _sladran;

        [EncounterHandler(29304, "Slad'ran")]
        public Composite SladranEncounter()
        {
            return new PrioritySelector(
                ctx => _sladran = ctx as WoWUnit,
                // run from frost nova.
                ScriptHelpers.CreateRunAwayFromBad(ctx => _sladran.CastingSpellId == 59842 || _sladran.CastingSpellId == 55081, () => _sladran.Location, 35, 20, 29304)
                );
        }

        [ObjectHandler(192518, "Altar of Slad'ran", ObjectRange = 2000)]
        public Composite AltarofSladranHandler()
        {
            WoWGameObject altar = null;
            return new PrioritySelector(
                ctx =>
                {
                    altar = ctx as WoWGameObject;
                    ObserveActiveAltar(altar, "Slad'ran");
                    return altar;
                },
                new Decorator(
                    ctx => altar.CanUse() && !ScriptHelpers.IsBossAlive("Slad'ran") && !StyxWoW.Me.Combat && (Targeting.Instance.FirstUnit == null || Targeting.Instance.FirstUnit.Location.DistanceSqr(altar.Location) > 25 * 25),
                    new PrioritySelector(
                        new Decorator(
                            ctx => altar.DistanceSqr > 5 * 5,
                            new TreeSharp.Action(ctx => ScriptHelpers.MoveTankTo(altar.Location))),
                        new Decorator(
                            ctx => altar.DistanceSqr <= 5 * 5,
                            ScriptHelpers.CreateInteractWithObject(() => altar)))));
        }

        [EncounterHandler(29307, "Drakkari Colossus")]
        public Composite DrakkariColossusEncounter()
        {
            return new PrioritySelector(
                ScriptHelpers.CreateRunAwayFromBad(ctx => true, 5, 55627) // run from mojo puddles.
                );
        }

        [ObjectHandler(192520, "Altar of the Drakkari Colossus", ObjectRange = 2000)]
        public Composite AltaroftheDrakkariColossusHandler()
        {
            WoWGameObject altar = null;
            return new PrioritySelector(
                ctx =>
                {
                    altar = ctx as WoWGameObject;
                    ObserveActiveAltar(altar, "Drakkari Colossus");
                    return altar;
                },
                new Decorator(
                    ctx => altar.CanUse() && !ScriptHelpers.IsBossAlive("Drakkari Colossus") && !StyxWoW.Me.Combat && (Targeting.Instance.FirstUnit == null || Targeting.Instance.FirstUnit.Location.DistanceSqr(altar.Location) > 25 * 25),
                    new PrioritySelector(
                        new Decorator(
                            ctx => altar.DistanceSqr > 5 * 5,
                            new TreeSharp.Action(ctx => ScriptHelpers.MoveTankTo(altar.Location))),
                        new Decorator(
                            ctx => altar.DistanceSqr <= 5 * 5,
                            ScriptHelpers.CreateInteractWithObject(() => altar)))));
        }

        private static readonly WoWPoint GundrakBridgeWest = new WoWPoint(1742.854, 743.9608, 118.7645);
        private static readonly WoWPoint GundrakBridgeEast = new WoWPoint(1800.74, 743.6006, 119.1867);
        private static readonly WoWPoint GaldarahLocation = new WoWPoint(1914.75, 743.65, 136.50);
        private const float BridgeWestX = 1742f;
        private const float BridgeEastX = 1796f;
        private const float BridgeCenterY = 743.7f;
        private const float BridgeMinZ = 115f;
        private const float BridgeMaxZ = 123f;
        private const float BridgeWestEntryMaxX = 1752f;
        private const float BridgeWestEntryHalfWidth = 4.2f;
        private const float BridgeSpanHalfWidth = 6.0f;
        private const float BridgeWestEntryMinZ = 118.3f;
        private const uint GundrakMapId = 604;
        private const uint SladranAltarEntry = 192518;
        private const uint ColossusAltarEntry = 192520;
        private const uint MoorabiAltarEntry = 192519;
        private const long TankApproachStallTimeoutMs = 12000L;
        private readonly HashSet<uint> _observedActiveAltars = new HashSet<uint>();
        private long _bridgeAllAltarsActiveSinceMs;
        private float _followerApproachBestDist = float.MaxValue;
        private long _followerApproachLastProgressMs;
        private float _tankWaterBestDist = float.MaxValue;
        private long _tankWaterLastProgressMs;
        private float _tankApproachBestDist = float.MaxValue;
        private long _tankApproachLastProgressMs;
        private long _crossSpanStallSinceMs;
        private WoWPoint _crossSpanStallOrigin = WoWPoint.Zero;
        private bool _realigningToWest;
        private long _realignStartedMs;
        private long _lastBridgeDiagMs;

        private void ResetFollowerBridgeApproach()
        {
            _followerApproachBestDist = float.MaxValue;
            _followerApproachLastProgressMs = 0L;
        }

        private void ResetTankWaterRecovery()
        {
            _tankWaterBestDist = float.MaxValue;
            _tankWaterLastProgressMs = 0L;
        }

        private void ResetTankApproach()
        {
            _tankApproachBestDist = float.MaxValue;
            _tankApproachLastProgressMs = 0L;
        }

        private static void SyncObservedActiveAltars(
            HashSet<uint> observedActiveAltars,
            uint mapId,
            bool sladranAlive,
            bool colossusAlive,
            bool moorabiAlive,
            bool galdarahAlive)
        {
            if (mapId != GundrakMapId || !galdarahAlive)
            {
                observedActiveAltars.Clear();
                return;
            }
            if (sladranAlive)
                observedActiveAltars.Remove(SladranAltarEntry);
            if (colossusAlive)
                observedActiveAltars.Remove(ColossusAltarEntry);
            if (moorabiAlive)
                observedActiveAltars.Remove(MoorabiAltarEntry);
        }

        private static void RecordObservedActiveAltar(HashSet<uint> observedActiveAltars, uint entry, bool isActive)
        {
            if (!isActive)
                return;
            if (entry == SladranAltarEntry || entry == ColossusAltarEntry || entry == MoorabiAltarEntry)
                observedActiveAltars.Add(entry);
        }

        private static bool AreAllGundrakAltarsObserved(HashSet<uint> observedActiveAltars)
        {
            return observedActiveAltars.Contains(SladranAltarEntry) &&
                   observedActiveAltars.Contains(ColossusAltarEntry) &&
                   observedActiveAltars.Contains(MoorabiAltarEntry);
        }

        private void ObserveActiveAltar(WoWGameObject altar, string bossName)
        {
            var me = StyxWoW.Me;
            if (me == null || !me.IsAlive || me.IsGhost || me.MapId != GundrakMapId)
                return;
            if (altar == null || !altar.IsValid || altar.State != WoWGameObjectState.Active)
                return;
            if (ScriptHelpers.IsBossAlive(bossName))
                return;
            RecordObservedActiveAltar(_observedActiveAltars, altar.Entry, true);
        }

        private void ResetCrossSpanStall()
        {
            _crossSpanStallSinceMs = 0L;
            _crossSpanStallOrigin = WoWPoint.Zero;
            _realigningToWest = false;
            _realignStartedMs = 0L;
        }

        private static bool IsAtWestBridgehead(WoWPoint loc)
        {
            return loc.Distance2D(GundrakBridgeWest) <= 4.5f &&
                   Math.Abs(loc.Y - BridgeCenterY) <= BridgeWestEntryHalfWidth &&
                   loc.Z >= BridgeWestEntryMinZ &&
                   loc.Z <= BridgeMaxZ;
        }

        private static bool IsOnGundrakBridgeSpan(WoWPoint loc)
        {
            if (IsAtWestBridgehead(loc))
                return false;
            if (loc.X < BridgeWestX || loc.X >= BridgeEastX || loc.Z < BridgeMinZ || loc.Z > BridgeMaxZ)
                return false;
            if (loc.X < BridgeWestEntryMaxX)
                return loc.Z >= BridgeWestEntryMinZ && Math.Abs(loc.Y - BridgeCenterY) <= BridgeWestEntryHalfWidth;
            return Math.Abs(loc.Y - BridgeCenterY) <= BridgeSpanHalfWidth;
        }

        private static bool IsTankAtOrPastBridge(WoWPoint tankLocation)
        {
            if (tankLocation.X >= BridgeEastX && tankLocation.Z >= BridgeMinZ)
                return true;
            return IsAtWestBridgehead(tankLocation) || IsOnGundrakBridgeSpan(tankLocation);
        }

        private void LogBridgeDiagnostic(LocalPlayer me, string phase, float distToWest)
        {
            long now = Environment.TickCount64;
            if (now - _lastBridgeDiagMs < 500L)
                return;
            _lastBridgeDiagMs = now;
            var transport = me.Transport;
            var ctmInfo = WoWMovement.ClickToMoveInfo;
            string tMatText = "-";
            if (transport != null)
            {
                var m = transport.GetWorldMatrix();
                tMatText = string.Format(
                    "({0:F3},{1:F3},{2:F3},{3:F3}|{4:F2},{5:F2},{6:F2},{7:F3})",
                    m.M11, m.M12, m.M21, m.M22, m.M41, m.M42, m.M43, m.M44);
            }
            Logging.WriteDebug(
                "[Gundrak Bridge] phase={0} pos={1} rel={2} rot={3:F3} onTransport={4} tGuid={5} tEntry={6} tType={7} tRot={8:F3} tMat={9} ctmActive={10} ctmPos={11} distToWest={12:F2}",
                phase,
                me.Location,
                me.RelativeLocation,
                me.Rotation,
                me.IsOnTransport,
                transport != null ? transport.Guid : 0UL,
                transport != null ? transport.Entry : 0U,
                transport != null ? transport.SubType.ToString() : "-",
                transport != null ? transport.Rotation : 0f,
                tMatText,
                ctmInfo.IsClickMoving,
                ctmInfo.ClickPos,
                distToWest);
        }

        private bool AreAllAltarsActive()
        {
            var me = StyxWoW.Me;
            uint mapId = me != null ? me.MapId : 0U;
            bool sladranAlive = ScriptHelpers.IsBossAlive("Slad'ran");
            bool colossusAlive = ScriptHelpers.IsBossAlive("Drakkari Colossus");
            bool moorabiAlive = ScriptHelpers.IsBossAlive("Moorabi");
            bool galdarahAlive = ScriptHelpers.IsBossAlive("Gal'darah");
            SyncObservedActiveAltars(_observedActiveAltars, mapId, sladranAlive, colossusAlive, moorabiAlive, galdarahAlive);
            foreach (var go in ObjectManager.GetObjectsOfType<WoWGameObject>())
            {
                if (go == null || !go.IsValid || go.State != WoWGameObjectState.Active)
                    continue;
                RecordObservedActiveAltar(_observedActiveAltars, go.Entry, true);
            }
            SyncObservedActiveAltars(_observedActiveAltars, mapId, sladranAlive, colossusAlive, moorabiAlive, galdarahAlive);
            return AreAllGundrakAltarsObserved(_observedActiveAltars);
        }

        private bool ShouldConsiderGundrakBridge()
        {
            var me = StyxWoW.Me;
            if (me == null || !me.IsAlive || me.IsGhost)
            {
                ResetFollowerBridgeApproach();
                ResetTankWaterRecovery();
                ResetTankApproach();
                ResetCrossSpanStall();
                return false;
            }
            if (ScriptHelpers.IsBossAlive("Slad'ran") ||
                ScriptHelpers.IsBossAlive("Drakkari Colossus") ||
                ScriptHelpers.IsBossAlive("Moorabi") ||
                !ScriptHelpers.IsBossAlive("Gal'darah") ||
                !AreAllAltarsActive())
            {
                _bridgeAllAltarsActiveSinceMs = 0L;
                ResetFollowerBridgeApproach();
                ResetTankWaterRecovery();
                ResetTankApproach();
                ResetCrossSpanStall();
                return false;
            }
            if (_bridgeAllAltarsActiveSinceMs == 0L)
                _bridgeAllAltarsActiveSinceMs = Environment.TickCount64;
            if (me.X >= BridgeEastX && me.Z >= BridgeMinZ)
            {
                ResetFollowerBridgeApproach();
                ResetTankWaterRecovery();
                ResetTankApproach();
                ResetCrossSpanStall();
                return false;
            }
            return !Navigator.CanNavigateFully(me.Location, GaldarahLocation);
        }

        [ObjectHandler(192519, "Altar of Moorabi", ObjectRange = 2000)]
        public Composite GundrakBridgeHandler()
        {
            return new Decorator(
                ctx => ShouldConsiderGundrakBridge(),
                new TreeSharp.Action(ctx =>
                {
                    var me = StyxWoW.Me;
                    if (me == null)
                    {
                        ResetFollowerBridgeApproach();
                        ResetTankWaterRecovery();
                        ResetTankApproach();
                        ResetCrossSpanStall();
                        return RunStatus.Failure;
                    }

                    if (me.X >= BridgeEastX && me.Z >= BridgeMinZ)
                    {
                        ResetFollowerBridgeApproach();
                        ResetTankWaterRecovery();
                        ResetTankApproach();
                        ResetCrossSpanStall();
                        if (BotPoi.Current.Type == PoiType.Hotspot && BotPoi.Current.Location.Distance2D(GundrakBridgeWest) <= 2f)
                            BotPoi.Clear("Crossed Gundrak bridge");
                        return RunStatus.Success;
                    }

                    if (!ShouldConsiderGundrakBridge())
                        return RunStatus.Failure;

                    float distToWest = me.Location.Distance2D(GundrakBridgeWest);
                    bool atWestBridgehead = IsAtWestBridgehead(me.Location);
                    bool isOnBridgeSpan = IsOnGundrakBridgeSpan(me.Location);

                    if (isOnBridgeSpan || atWestBridgehead)
                    {
                        ResetFollowerBridgeApproach();
                        ResetTankWaterRecovery();
                        ResetTankApproach();
                        ScriptHelpers.NotifyContinuousDungeonEvent();
                        if (me.X < 1749f && Environment.TickCount64 - _bridgeAllAltarsActiveSinceMs < 12000L)
                        {
                            ResetCrossSpanStall();
                            LogBridgeDiagnostic(me, "wait", distToWest);
                            if (me.IsMoving)
                                WoWMovement.MoveStop();
                            return RunStatus.Running;
                        }
                        if (!_realigningToWest && me.X < 1755f && distToWest > 1.5f)
                        {
                            long now = Environment.TickCount64;
                            if (_crossSpanStallSinceMs == 0L || me.Location.Distance(_crossSpanStallOrigin) >= 0.5f)
                            {
                                _crossSpanStallSinceMs = now;
                                _crossSpanStallOrigin = me.Location;
                            }
                            else if (now - _crossSpanStallSinceMs >= 3000L)
                            {
                                _crossSpanStallSinceMs = 0L;
                                _crossSpanStallOrigin = WoWPoint.Zero;
                                _realigningToWest = true;
                                _realignStartedMs = now;
                            }
                        }
                        else if (!_realigningToWest)
                        {
                            ResetCrossSpanStall();
                        }
                        if (_realigningToWest)
                        {
                            long now = Environment.TickCount64;
                            if (me.X >= 1755f || distToWest <= 1.5f)
                            {
                                ResetCrossSpanStall();
                            }
                            else if (now - _realignStartedMs >= 8000L)
                            {
                                ResetCrossSpanStall();
                                return RunStatus.Failure;
                            }
                            else
                            {
                                LogBridgeDiagnostic(me, "realign-west", distToWest);
                                MoveResult realignResult = Navigator.MoveTo(GundrakBridgeWest);
                                if (realignResult == MoveResult.ReachedDestination)
                                {
                                    ResetCrossSpanStall();
                                    return RunStatus.Running;
                                }
                                if (realignResult == MoveResult.Failed || realignResult == MoveResult.PathGenerationFailed)
                                {
                                    ResetCrossSpanStall();
                                    return RunStatus.Failure;
                                }
                                return RunStatus.Running;
                            }
                        }
                        if (BotPoi.Current.Type == PoiType.Hotspot && BotPoi.Current.Location.Distance2D(GundrakBridgeWest) <= 2f)
                            BotPoi.Clear("Crossing Gundrak bridge");
                        LogBridgeDiagnostic(me, isOnBridgeSpan ? "cross-span" : "cross-west", distToWest);
                        WoWMovement.ClickToMove(GundrakBridgeEast);
                        return RunStatus.Running;
                    }

                    ResetCrossSpanStall();

                    if (me.IsTank())
                    {
                        ResetFollowerBridgeApproach();
                        if (me.Z < BridgeMinZ)
                        {
                            ResetTankApproach();
                            long now = Environment.TickCount64;
                            if (_tankWaterLastProgressMs == 0L || distToWest + 0.5f < _tankWaterBestDist)
                            {
                                _tankWaterBestDist = distToWest;
                                _tankWaterLastProgressMs = now;
                            }
                            else if (now - _tankWaterLastProgressMs >= 8000L)
                            {
                                ResetTankWaterRecovery();
                                return RunStatus.Failure;
                            }

                            LogBridgeDiagnostic(me, "recover-water-tank", distToWest);
                            MoveResult moveResult = Navigator.MoveTo(GundrakBridgeWest);
                            if (moveResult == MoveResult.Failed || moveResult == MoveResult.PathGenerationFailed)
                            {
                                ResetTankWaterRecovery();
                                return RunStatus.Failure;
                            }
                            if (moveResult == MoveResult.ReachedDestination)
                                ResetTankWaterRecovery();

                            ScriptHelpers.NotifyContinuousDungeonEvent();
                            return RunStatus.Running;
                        }

                        ResetTankWaterRecovery();
                        if (me.Combat)
                        {
                            ResetTankApproach();
                            return RunStatus.Failure;
                        }
                        if (BotPoi.Current.Type == PoiType.Hotspot && BotPoi.Current.Location.Distance2D(GundrakBridgeWest) <= 2f)
                            BotPoi.Clear("Approaching Gundrak bridge");

                        long approachNow = Environment.TickCount64;
                        if (_tankApproachLastProgressMs == 0L || distToWest + 0.5f < _tankApproachBestDist)
                        {
                            _tankApproachBestDist = distToWest;
                            _tankApproachLastProgressMs = approachNow;
                        }
                        else if (approachNow - _tankApproachLastProgressMs >= TankApproachStallTimeoutMs)
                        {
                            ResetTankApproach();
                            return RunStatus.Failure;
                        }

                        LogBridgeDiagnostic(me, "approach-tank", distToWest);
                        MoveResult approachResult = Navigator.MoveTo(GundrakBridgeWest);
                        if (approachResult == MoveResult.Failed || approachResult == MoveResult.PathGenerationFailed)
                        {
                            ResetTankApproach();
                            return RunStatus.Failure;
                        }

                        ScriptHelpers.NotifyContinuousDungeonEvent();
                        return RunStatus.Running;
                    }

                    ResetTankWaterRecovery();
                    ResetTankApproach();

                    var tank = ScriptHelpers.Tank;
                    if (tank != null && tank.IsValid && IsTankAtOrPastBridge(tank.Location))
                    {
                        long now = Environment.TickCount64;
                        if (_followerApproachLastProgressMs == 0L || distToWest + 0.5f < _followerApproachBestDist)
                        {
                            _followerApproachBestDist = distToWest;
                            _followerApproachLastProgressMs = now;
                        }
                        else if (now - _followerApproachLastProgressMs >= 8000L)
                        {
                            ResetFollowerBridgeApproach();
                            return RunStatus.Failure;
                        }

                        LogBridgeDiagnostic(me, me.Z < BridgeMinZ ? "recover-water-follower" : "approach-follower", distToWest);
                        MoveResult moveResult = Navigator.MoveTo(GundrakBridgeWest);
                        if (moveResult == MoveResult.Failed || moveResult == MoveResult.PathGenerationFailed)
                        {
                            ResetFollowerBridgeApproach();
                            return RunStatus.Failure;
                        }
                        if (moveResult == MoveResult.ReachedDestination)
                            ResetFollowerBridgeApproach();

                        ScriptHelpers.NotifyContinuousDungeonEvent();
                        return RunStatus.Running;
                    }

                    ResetFollowerBridgeApproach();
                    return RunStatus.Failure;
                }));
        }

        [EncounterHandler(29305, "Moorabi")]
        public Composite MoorabiEncounter()
        {
            return new PrioritySelector(
                );
        }


        [ObjectHandler(192519, "Altar of Moorabi", ObjectRange = 2000)]
        public Composite AltarofMoorabiHandler()
        {
            WoWGameObject altar = null;
            return new PrioritySelector(
                ctx =>
                {
                    altar = ctx as WoWGameObject;
                    ObserveActiveAltar(altar, "Moorabi");
                    return altar;
                },
                new Decorator(
                    ctx => altar.CanUse() && !ScriptHelpers.IsBossAlive("Moorabi") && !StyxWoW.Me.Combat && (Targeting.Instance.FirstUnit == null || Targeting.Instance.FirstUnit.Location.DistanceSqr(altar.Location) > 25 * 25),
                    new PrioritySelector(
                        new Decorator(
                            ctx => altar.DistanceSqr > 5 * 5,
                            new TreeSharp.Action(ctx => ScriptHelpers.MoveTankTo(altar.Location))),
                        new Decorator(
                            ctx => altar.DistanceSqr <= 5 * 5,
                            ScriptHelpers.CreateInteractWithObject(() => altar)))));
        }

        WoWUnit _galdarah;

        [EncounterHandler(29306, "Gal'darah")]
        public Composite GaldarahEncounter()
        {
            return new PrioritySelector(
                ctx => _galdarah = ctx as WoWUnit, // gains Transform (AuraId: 55297) aura when in Rhino mode.
                ScriptHelpers.CreateRunAwayFromBad(ctx => _galdarah != null && (_galdarah.HasAura("Whirling Slash")) || StyxWoW.Me.IsRange(), 15, 29306)
                );
        }
    }
}