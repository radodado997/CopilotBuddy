using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows.Media;
using Styx.CommonBot;
using Styx.Helpers;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;
using Styx.WoWInternals.World;

namespace Styx.Logic.Pathing
{
    /// <summary>
    /// Handles stuck detection and recovery for WoW 3.3.5a.
    /// Stuck detection: HB 6.2.3 Class469 — 500ms Stopwatch + Navigator.PathDistance + movement-stop reset.
    /// Unstick sequence: Dismount → Jump(1x, LOS-gated) → StrafeFwdL → StrafeFwdR → Dismount2 → StrafeL → StrafeR → Blackspot+Reverse
    /// </summary>
    internal class DefaultStuckHandler : StuckHandler
    {
        private const float UnstickResetDistanceSqr = 100f;
        private const float DismountRaycastDistance = 3f;
        private const float JumpRaycastDistance = 2f;
        private const long LowTpsGraceMs = 3000L;

        private readonly WaitTimer _mountUpBlockTimer = new WaitTimer(TimeSpan.FromSeconds(10.0));
        // HB 6.2.3 Class469: Stopwatch replaces the 2-second WaitTimer.
        private readonly Stopwatch _stopwatch = new Stopwatch();

        private WoWPoint _lastCheckLocation = WoWPoint.Empty;
        private WoWPoint _lastUnstickLocation = WoWPoint.Empty;
        private long _unstickAttemptCount = 1;
        private long _lowTpsSinceTickMs;

        private bool _triedDismount;
        private bool _triedJump;
        private bool _triedStrafeForwardLeft;
        private bool _triedStrafeForwardRight;
        private bool _triedStrafeLeft;
        private bool _triedStrafeRight;
        private bool _isCurrent;

        public DefaultStuckHandler()
        {
            _lastCheckLocation = WoWPoint.Empty;
            _stopwatch.Start();
        }

        public override void OnSetAsCurrent()
        {
            if (_isCurrent)
                return;

            Mount.OnMountUp += OnMountUp;
            WoWMovement.OnMovementFlagsChanged += OnMovementFlagsChanged;
            _isCurrent = true;
        }

        public override void OnRemoveAsCurrent()
        {
            if (!_isCurrent)
                return;

            WoWMovement.OnMovementFlagsChanged -= OnMovementFlagsChanged;
            Mount.OnMountUp -= OnMountUp;
            _isCurrent = false;
        }

        private void OnMountUp(object? sender, MountUpEventArgs e)
        {
            e.Cancel = !_mountUpBlockTimer.IsFinished;
        }

        private void OnMovementFlagsChanged(WoWMovement.MovementEventArgs e)
        {
            // HB 6.2.3 Class469.method_1: restart the stopwatch and clear the reference
            // location whenever the player stops moving. This prevents false stuck detections
            // between waypoints when the bot intentionally stops (e.g. targeting, looting).
            if (e.Stop)
            {
                _stopwatch.Restart();
                _lastCheckLocation = WoWPoint.Empty;
            }
        }

        public override bool IsStuck()
        {
            var me = ObjectManager.Me;
            if (me == null)
                return false;

            if (me.Stunned || me.Fleeing || me.Dazed || me.Rooted)
            {
                Reset();
                return false;
            }

            WoWUnit? activeMover = WoWMovement.ActiveMover;
            if (activeMover == null || !activeMover.IsMe)
                return false;

            // HB 6.2.3 Class469.IsStuck(): 500ms minimum interval.
            if (_stopwatch.ElapsedMilliseconds < 500L)
                return false;

            double tps = GameStats.TicksPerSecond;
            if (tps < 3.0)
            {
                long nowTickMs = Environment.TickCount64;
                if (_lowTpsSinceTickMs == 0)
                    _lowTpsSinceTickMs = nowTickMs;
                if (nowTickMs - _lowTpsSinceTickMs < LowTpsGraceMs)
                {
                    _stopwatch.Restart();
                    _lastCheckLocation = activeMover.Location;
                    return false;
                }
            }
            else
            {
                _lowTpsSinceTickMs = 0;
            }

            WoWPoint currentLocation = activeMover.Location;
            if (_lastCheckLocation != WoWPoint.Empty)
            {
                float expectedDist = GetExpectedDistance(activeMover, _stopwatch.Elapsed);
                float? pathDist = Navigator.PathDistance(_lastCheckLocation, currentLocation, expectedDist);
                // HB 6.2.3 Class469: only evaluate stuck when PathDistance is available.
                // Null typically means partial/off-mesh path; treating that as zero causes
                // false stuck detections during normal looting/micro-adjust movement.
                if (pathDist.HasValue && pathDist.Value < expectedDist)
                {
                    Logging.WriteVerbose(Colors.Red,
                        "We are stuck! (TPS: {0:F1}, Latency: {1}, loc: {2})!",
                        GameStats.TicksPerSecond,
                        StyxWoW.WoWClient.Latency,
                        currentLocation);
                    LogNearestGameObject();
                    _lastCheckLocation = currentLocation;
                    return true;
                }
            }

            _stopwatch.Restart();
            _lastCheckLocation = currentLocation;
            return false;
        }

        private static float GetExpectedDistance(WoWUnit unit, TimeSpan elapsed)
        {
            var mi = unit.MovementInfo;
            float speed = mi.IsSwimming ? mi.SwimSpeed : mi.RunSpeed;
            double cappedSeconds = Math.Min(elapsed.TotalSeconds, 1.0);
            return speed * (float)cappedSeconds * 0.6f;
        }

        public override void Unstick()
        {
            var me = ObjectManager.Me;
            if (me == null)
                return;

            _mountUpBlockTimer.Reset();

            WoWPoint location = me.Location;
            if (_lastUnstickLocation.DistanceSqr(location) >= UnstickResetDistanceSqr)
            {
                ResetUnstickAttempts();
            }
            _lastUnstickLocation = location;

            int duration = (_unstickAttemptCount % 2L == 0L) ? 1000 : 600;
            _unstickAttemptCount++;

            float rotation = me.Rotation;
            float speed = me.Mounted ? 11.2f : 7.0f;
            try
            {
                if (me.MovementInfo != null && me.MovementInfo.RunSpeed > 0f)
                    speed = me.MovementInfo.RunSpeed;
            }
            catch { }
            float strafeDistance = Math.Max(2.5f, speed * (duration / 1000f));

            // HB pattern: Dismount → Jump → Strafe sides → Blackspot
            if (!_triedDismount && me.Mounted)
            {
                WoWPoint forward = location.RayCast(rotation, DismountRaycastDistance).Add(0f, 0f, 1f);
                WoWPoint upper = location.Add(0f, 0f, me.BoundingHeight + 2f);
                WoWPoint middle = location.Add(0f, 0f, me.BoundingHeight / 2f);

                if (!GameWorld.IsInLineOfSight(upper, forward) || !GameWorld.IsInLineOfSight(middle, forward))
                {
                    Logging.WriteVerbose("Trying dismount");
                    Mount.Dismount("Stuck Handler");
                }
                _triedDismount = true;
            }
            else if (!_triedJump)
            {
                WoWPoint fwd = location.RayCast(rotation, JumpRaycastDistance).Add(0f, 0f, 2f);
                WoWPoint src = location.Add(0f, 0f, 2f);

                if (GameWorld.IsInLineOfSight(src, fwd) && IsSafeJump(location, rotation))
                {
                    Logging.WriteVerbose("Trying jump");
                    WoWMovement.Move(WoWMovement.MovementDirection.Forward | WoWMovement.MovementDirection.JumpAscend);
                    StyxWoW.Sleep(100);
                    WoWMovement.MoveStop(WoWMovement.MovementDirection.Forward | WoWMovement.MovementDirection.JumpAscend);
                    StyxWoW.Sleep(200);
                }
                else if (GameWorld.IsInLineOfSight(src, fwd))
                {
                    Logging.WriteVerbose("Skipping unsafe jump");
                }
                _triedJump = true;
            }
            else if (!_triedStrafeForwardLeft)
            {
                _triedStrafeForwardLeft = true;
                if (IsSafeStrafe(location, rotation, (float)(Math.PI / 4), strafeDistance))
                {
                    Logging.WriteVerbose("Trying strafe forward left for {0}ms", duration);
                    MoveInDirection(WoWMovement.MovementDirection.Forward | WoWMovement.MovementDirection.StrafeLeft, duration);
                }
                else
                {
                    Logging.WriteVerbose("Skipping unsafe strafe forward left");
                    if (IsSafeStrafe(location, rotation, (float)Math.PI, strafeDistance))
                        MoveInDirection(WoWMovement.MovementDirection.Backwards, duration);
                }
            }
            else if (!_triedStrafeForwardRight)
            {
                _triedStrafeForwardRight = true;
                if (IsSafeStrafe(location, rotation, -(float)(Math.PI / 4), strafeDistance))
                {
                    Logging.WriteVerbose("Trying strafe forward right for {0}ms", duration);
                    MoveInDirection(WoWMovement.MovementDirection.Forward | WoWMovement.MovementDirection.StrafeRight, duration);
                }
                else
                {
                    Logging.WriteVerbose("Skipping unsafe strafe forward right");
                    if (IsSafeStrafe(location, rotation, (float)Math.PI, strafeDistance))
                        MoveInDirection(WoWMovement.MovementDirection.Backwards, duration);
                }
            }
            else if (me.Mounted)
            {
                Logging.WriteVerbose("Trying dismount");
                Mount.Dismount("Stuck Handler");
            }
            else if (!_triedStrafeLeft)
            {
                _triedStrafeLeft = true;
                if (IsSafeStrafe(location, rotation, (float)(Math.PI / 2), strafeDistance))
                {
                    Logging.WriteVerbose("Trying strafe left for {0}ms", duration);
                    MoveInDirection(WoWMovement.MovementDirection.StrafeLeft, duration);
                }
                else
                {
                    Logging.WriteVerbose("Skipping unsafe strafe left");
                    if (IsSafeStrafe(location, rotation, (float)Math.PI, strafeDistance))
                        MoveInDirection(WoWMovement.MovementDirection.Backwards, duration);
                }
            }
            else if (!_triedStrafeRight)
            {
                _triedStrafeRight = true;
                if (IsSafeStrafe(location, rotation, -(float)(Math.PI / 2), strafeDistance))
                {
                    Logging.WriteVerbose("Trying strafe right for {0}ms", duration);
                    MoveInDirection(WoWMovement.MovementDirection.StrafeRight, duration);
                }
                else
                {
                    Logging.WriteVerbose("Skipping unsafe strafe right");
                    if (IsSafeStrafe(location, rotation, (float)Math.PI, strafeDistance))
                        MoveInDirection(WoWMovement.MovementDirection.Backwards, duration);
                }
            }
            else
            {
                AddBlackspotAndReverse(duration * 2);
                ResetUnstickAttempts();
            }

            _stopwatch.Restart();
        }

        public override void Reset()
        {
            _stopwatch.Restart();
            _lastCheckLocation = WoWPoint.Empty;
            _lowTpsSinceTickMs = 0;
            ResetUnstickAttempts();
        }

        private void ResetUnstickAttempts()
        {
            _triedDismount = false;
            _triedJump = false;
            _triedStrafeForwardLeft = false;
            _triedStrafeForwardRight = false;
            _triedStrafeLeft = false;
            _triedStrafeRight = false;
        }

        internal static bool IsDropStepGeometrySafe(
            WoWPoint origin,
            WoWPoint pathTarget,
            float maxDropDelta = 15f,
            float minDropDelta = 3.5f,
            float maxHorizontalDistance = 20f)
        {
            if (pathTarget == WoWPoint.Zero)
                return false;
            float drop = origin.Z - pathTarget.Z;
            if (drop <= minDropDelta || drop > maxDropDelta)
                return false;
            float dist2D = origin.Distance2D(pathTarget);
            return dist2D > 0.1f && dist2D <= maxHorizontalDistance;
        }

        internal static bool TryVerifyDropLanding(
            WoWPoint origin,
            WoWPoint pathTarget,
            float maxDropDelta = 15f,
            float minDropDelta = 3.5f,
            float maxHorizontalDistance = 20f,
            float maxHeightMismatch = 1.5f)
        {
            return TryVerifyDropLanding(origin, pathTarget, out _, maxDropDelta, minDropDelta, maxHorizontalDistance, maxHeightMismatch);
        }

        internal static bool TryVerifyDropLanding(
            WoWPoint origin,
            WoWPoint pathTarget,
            out string reason,
            float maxDropDelta = 15f,
            float minDropDelta = 3.5f,
            float maxHorizontalDistance = 20f,
            float maxHeightMismatch = 1.5f)
        {
            if (!IsDropStepGeometrySafe(origin, pathTarget, maxDropDelta, minDropDelta, maxHorizontalDistance))
            {
                reason = $"geometry-unsafe(drop={origin.Z - pathTarget.Z:F1},dist2D={origin.Distance2D(pathTarget):F1},targetZ={pathTarget.Z:F1})";
                return false;
            }
            if (!Navigator.IsNavigatorLoaded)
            {
                reason = "navigator-not-loaded";
                return false;
            }
            if (!TryResolvePointElevation(pathTarget, pathTarget.Z, maxNearestSnapDistance2D: 0.5f, out float wpZ, out string elevationDiag, maxHeightDelta: maxHeightMismatch))
            {
                reason = $"elevation-unresolved({elevationDiag})";
                return false;
            }
            if (wpZ < origin.Z - maxDropDelta ||
                wpZ > origin.Z - minDropDelta ||
                Math.Abs(wpZ - pathTarget.Z) > maxHeightMismatch)
            {
                reason = $"resolved-z-out-of-range(wpZ={wpZ:F1},targetZ={pathTarget.Z:F1},originZ={origin.Z:F1},drop={origin.Z - wpZ:F1})";
                return false;
            }
            reason = "ok";
            return true;
        }

        internal static bool IsPathDirectedDropSafe(
            WoWPoint origin,
            float rotation,
            WoWPoint pathTarget,
            float maxDropDelta = 15f,
            float minDropDelta = 3.5f,
            float maxHorizontalDistance = 20f,
            float maxAngleDegrees = 20f)
        {
            if (!IsDropStepGeometrySafe(origin, pathTarget, maxDropDelta, minDropDelta, maxHorizontalDistance))
                return false;
            float needed = WoWMathHelper.CalculateNeededFacing(origin, pathTarget);
            float delta = Math.Abs(WoWMathHelper.NormalizeRadian(needed - rotation));
            if (delta > Math.PI)
                delta = (float)(2.0 * Math.PI) - delta;
            return delta <= WoWMathHelper.DegreesToRadians(maxAngleDegrees);
        }

        internal static bool IsJumpLandingElevationSafe(
            float originZ,
            IReadOnlyList<float>? heights,
            float? fallbackHeight,
            float maxElevationDelta = 3.5f)
        {
            float maxJumpUpDelta = Math.Min(1.8f, maxElevationDelta);
            if (heights != null && heights.Count > 0)
            {
                foreach (float h in heights)
                {
                    if (h >= originZ - maxElevationDelta && h <= originZ + maxJumpUpDelta)
                        return true;
                }
                return false;
            }

            if (fallbackHeight.HasValue)
                return fallbackHeight.Value >= originZ - maxElevationDelta && fallbackHeight.Value <= originZ + maxJumpUpDelta;

            return false;
        }

        internal static bool TryPickMatchingHeight(
            IReadOnlyList<float>? heights,
            float referenceZ,
            float? maxVerticalDelta,
            out float matchedZ)
        {
            matchedZ = referenceZ;
            if (heights == null || heights.Count == 0)
                return false;

            float bestZ = heights[0];
            float bestDelta = Math.Abs(bestZ - referenceZ);
            for (int i = 1; i < heights.Count; i++)
            {
                float candidate = heights[i];
                float delta = Math.Abs(candidate - referenceZ);
                if (delta < bestDelta)
                {
                    bestZ = candidate;
                    bestDelta = delta;
                }
            }

            if (maxVerticalDelta.HasValue && bestDelta > maxVerticalDelta.Value)
                return false;

            matchedZ = bestZ;
            return true;
        }

        private static bool TryResolvePointElevation(
            WoWPoint target,
            float referenceZ,
            float? maxNearestSnapDistance2D,
            out float resolvedZ,
            out string diagnostic,
            float? maxHeightDelta = null)
        {
            resolvedZ = referenceZ;
            int heightsCount = 0;
            bool heightsError = false;
            float? heightsNearestZ = null;
            try
            {
                var heights = Navigator.FindHeights(target.X, target.Y);
                heightsCount = heights?.Count ?? 0;
                if (TryPickMatchingHeight(heights, referenceZ, maxVerticalDelta: null, out float anyHeightZ))
                    heightsNearestZ = anyHeightZ;
                if (TryPickMatchingHeight(heights, referenceZ, maxHeightDelta, out float matchedHeightZ))
                {
                    resolvedZ = matchedHeightZ;
                    diagnostic = $"heights(count={heightsCount},z={resolvedZ:F1})";
                    return true;
                }
            }
            catch
            {
                heightsError = true;
            }

            uint mapId = ObjectManager.Me?.MapId ?? 0;
            bool nearestFound = false;
            float nearestSnap2D = -1f;
            float nearestZ = 0f;
            try
            {
                var probeVec = new System.Numerics.Vector3(target.X, target.Y, referenceZ);
                if (Navigator.TripperNavigator.FindNearestPoint(mapId, probeVec, out System.Numerics.Vector3 nearestVec))
                {
                    var nearest = new WoWPoint(nearestVec.X, nearestVec.Y, nearestVec.Z);
                    nearestFound = true;
                    nearestSnap2D = target.Distance2D(nearest);
                    nearestZ = nearest.Z;
                    if (nearest != WoWPoint.Zero && nearest.IsValid &&
                        (!maxNearestSnapDistance2D.HasValue || nearestSnap2D <= maxNearestSnapDistance2D.Value))
                    {
                        resolvedZ = nearest.Z;
                        diagnostic = $"nearest(map={mapId},snap2D={nearestSnap2D:F2},z={nearest.Z:F1})";
                        return true;
                    }
                }
            }
            catch { }

            string heightDiag = heightsNearestZ.HasValue ? heightsNearestZ.Value.ToString("F1") : "none";
            diagnostic = nearestFound
                ? $"map={mapId},heights={heightsCount},heightsNearestZ={heightDiag},heightsErr={heightsError},nearest=True,snap2D={nearestSnap2D:F2},nearestZ={nearestZ:F1}"
                : $"map={mapId},heights={heightsCount},heightsNearestZ={heightDiag},heightsErr={heightsError},nearest=False";
            return false;
        }

        internal static bool IsDownhillSnapWithinBounds(
            WoWPoint target,
            WoWPoint snapped,
            float maxSnap2D = 0.5f,
            float maxDropBelowTarget = 3.5f,
            float maxRiseAboveTarget = 1.5f)
        {
            if (target == WoWPoint.Zero || snapped == WoWPoint.Zero || !snapped.IsValid)
                return false;
            if (target.Distance2D(snapped) > maxSnap2D)
                return false;
            return snapped.Z >= target.Z - maxDropBelowTarget &&
                   snapped.Z <= target.Z + maxRiseAboveTarget;
        }

        internal static bool TrySnapPointToMesh(
            WoWPoint target,
            float maxSnap2D,
            float maxDropBelowTarget,
            float maxRiseAboveTarget,
            out WoWPoint snapped,
            out string diagnostic)
        {
            snapped = WoWPoint.Zero;
            if (target == WoWPoint.Zero || !Navigator.IsNavigatorLoaded)
            {
                diagnostic = target == WoWPoint.Zero ? "target-zero" : "navigator-not-loaded";
                return false;
            }

            uint mapId = ObjectManager.Me?.MapId ?? 0;
            try
            {
                var probeVec = new System.Numerics.Vector3(target.X, target.Y, target.Z);
                if (!Navigator.TripperNavigator.FindNearestPoint(mapId, probeVec, out System.Numerics.Vector3 nearestVec))
                {
                    diagnostic = $"map={mapId},found=False";
                    return false;
                }

                var candidate = new WoWPoint(nearestVec.X, nearestVec.Y, nearestVec.Z);
                float snap2D = target.Distance2D(candidate);
                float dz = candidate.Z - target.Z;
                diagnostic = $"map={mapId},found=True,rawNearest={candidate},snap2D={snap2D:F2},dz={dz:F2}";
                if (!IsDownhillSnapWithinBounds(target, candidate, maxSnap2D, maxDropBelowTarget, maxRiseAboveTarget))
                    return false;

                snapped = candidate;
                return true;
            }
            catch (Exception ex)
            {
                diagnostic = $"map={mapId},error={ex.GetType().Name}";
                return false;
            }
        }

        private static bool IsSafeJump(WoWPoint location, float rotation, float distance = JumpRaycastDistance + 1f)
        {
            try
            {
                if (!Navigator.IsNavigatorLoaded)
                    return true;

                WoWPoint target = location.RayCast(rotation, distance);
                List<float>? heights = null;
                try
                {
                    heights = Navigator.FindHeights(target.X, target.Y);
                }
                catch { }

                float? fallback = null;
                if ((heights == null || heights.Count == 0) &&
                    TryResolvePointElevation(target, location.Z, maxNearestSnapDistance2D: 0.35f, out float resolvedZ, out _))
                {
                    fallback = resolvedZ;
                }

                if (IsJumpLandingElevationSafe(location.Z, heights, fallback))
                    return true;

                WoWPoint activeWaypoint = MeshNavigator.CurrentActiveWaypoint;
                if (IsPathDirectedDropSafe(location, rotation, activeWaypoint))
                {
                    bool hasProbeElevation = (heights != null && heights.Count > 0) || fallback.HasValue;
                    bool landingSafe = hasProbeElevation
                        ? IsJumpLandingElevationSafe(location.Z, heights, fallback, maxElevationDelta: 15f)
                        : (TryResolvePointElevation(activeWaypoint, activeWaypoint.Z, maxNearestSnapDistance2D: 0.5f, out float wpZ, out _, maxHeightDelta: 1.5f) &&
                           wpZ >= location.Z - 15f &&
                           wpZ <= location.Z - 3.5f &&
                           Math.Abs(wpZ - activeWaypoint.Z) <= 1.5f);
                    if (landingSafe)
                    {
                        Logging.WriteDiagnostic("[STUCK] Allowing path-directed drop jump (dz={0:F1}, hasProbe={1})", activeWaypoint.Z - location.Z, hasProbeElevation);
                        return true;
                    }
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSafeStrafe(WoWPoint location, float rotation, float angleOffset, float distance = 2.5f)
        {
            try
            {
                if (!Navigator.IsNavigatorLoaded)
                    return true;

                WoWPoint target = location.RayCast(rotation + angleOffset, distance);
                if (Navigator.Raycast(location, target, out _))
                    return false;
                if (!Navigator.CanNavigateFully(location, target))
                    return false;

                if (!TryResolvePointElevation(target, location.Z, maxNearestSnapDistance2D: null, out float targetZ, out _) ||
                    Math.Abs(targetZ - location.Z) > 3.0f)
                    return false;

                return true;
            }
            catch
            {
                return true;
            }
        }

        private void MoveInDirection(WoWMovement.MovementDirection direction, int milliseconds)
        {
            WoWMovement.Move(direction);
            StyxWoW.Sleep(milliseconds);
            WoWMovement.MoveStop(direction);
            StyxWoW.Sleep(200);
        }

        private void AddBlackspotAndReverse(int milliseconds)
        {
            var me = ObjectManager.Me;
            if (me == null)
                return;

            Logging.WriteVerbose("Adding blackspot at current location and backing off for {0}ms", milliseconds);
            BlackspotManager.AddBlackspot(me.Location, 5f, 3f, "StuckHandler");
            WoWMovement.MoveStop();
            StyxWoW.Sleep(100);
            WoWMovement.Move(WoWMovement.MovementDirection.Backwards);
            StyxWoW.Sleep(milliseconds);
            WoWMovement.MoveStop();
            StyxWoW.Sleep(200);

            Logging.WriteDebug("[STUCK] Clearing path to regenerate around blackspot.");
            Navigator.Clear();
        }

        private void LogNearestGameObject()
        {
            WoWGameObject? nearestGameObject = ObjectManager.GetObjectsOfType<WoWGameObject>()
                .Where(gameObject => gameObject.DistanceSqr < 2500.0)
                .OrderBy(gameObject => gameObject.DistanceSqr)
                .FirstOrDefault();

            if (nearestGameObject == null)
                return;

            Logging.WriteDiagnostic("Nearest game object, distance {0:F2} yards, entry {1}, type {2}, name {3}",
                nearestGameObject.Distance,
                nearestGameObject.Entry,
                nearestGameObject.SubType,
                nearestGameObject.Name);
        }



    }
}
