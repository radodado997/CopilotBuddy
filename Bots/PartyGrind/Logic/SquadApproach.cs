using System;
using System.Collections.Generic;
using System.Linq;
using Styx;
using Styx.Logic.Pathing;
using Styx.WoWInternals.WoWObjects;

namespace CopilotBuddy.Bots.PartyGrind.Logic
{
    internal sealed class SquadApproach
    {
        private const float MinSelfProgressDistance = 2.0f;
        private const long MaxMovingChaseWithoutClosingMs = 15000L;

        private readonly record struct ApproachProgress(
            float Distance,
            long Progress,
            long Retry,
            long Attempt,
            WoWPoint LastDestination,
            WoWPoint LastProgressPosition,
            long StartedMs);

        private readonly Dictionary<ulong, ApproachProgress> _progress = new();
        private readonly Dictionary<ulong, Dictionary<(int X, int Y, int Z), long>> _failedDestinations = new();
        public void ResetTarget(ulong guid)
        {
            _progress.Remove(guid);
            _failedDestinations.Remove(guid);
        }

        private static (int X, int Y, int Z) DestinationKey(WoWPoint destination) =>
            ((int)MathF.Round(destination.X * 2f), (int)MathF.Round(destination.Y * 2f), (int)MathF.Round(destination.Z * 2f));

        private static ApproachProgress UpdateProgressState(
            ApproachProgress state,
            float distance,
            WoWPoint myLocation,
            WoWPoint destination,
            long now,
            bool destinationChanged)
        {
            if (now - state.Attempt > 1000 || state.Retry != 0 || distance < state.Distance - 1f)
                return new ApproachProgress(distance, now, 0L, now, destination, myLocation, now);

            if (destinationChanged)
                return state with { Progress = now, LastDestination = destination, LastProgressPosition = myLocation };

            if (myLocation.Distance(state.LastProgressPosition) >= MinSelfProgressDistance &&
                now - state.StartedMs < MaxMovingChaseWithoutClosingMs)
            {
                return state with { Progress = now, LastDestination = destination, LastProgressPosition = myLocation };
            }

            return state with { LastDestination = destination };
        }

        private void PruneStaleEntries(ulong keepGuid, long now)
        {
            foreach (var stale in _progress.Where(p => p.Key != keepGuid && now >= p.Value.Retry && now - p.Value.Attempt > 15000).Select(p => p.Key).ToList())
                _progress.Remove(stale);
            foreach (var targetKey in _failedDestinations.Keys.Where(k => k != keepGuid).ToList())
            {
                var destMap = _failedDestinations[targetKey];
                foreach (var expired in destMap.Where(p => now >= p.Value).Select(p => p.Key).ToList())
                    destMap.Remove(expired);
                if (destMap.Count == 0)
                    _failedDestinations.Remove(targetKey);
            }
        }

        public bool TryMove(WoWUnit target, string reason)
        {
            return TryMove(target, reason, out _);
        }

        public bool TryMove(WoWUnit target, string reason, out bool retryDeferred)
        {
            return TryMove(target, reason, out retryDeferred, null);
        }

        public bool TryMove(WoWUnit target, string reason, out bool retryDeferred, WoWPoint? requestedDestination)
        {
            retryDeferred = false;
            long now = Environment.TickCount64;
            PruneStaleEntries(target.Guid, now);
            var meLocation = StyxWoW.Me.Location;
            float distance = meLocation.Distance(target.Location);
            if (!_progress.TryGetValue(target.Guid, out var state))
                state = new ApproachProgress(distance, now, 0L, now, WoWPoint.Zero, meLocation, now);
            if (now < state.Retry)
            {
                retryDeferred = true;
                return false;
            }

            // A target inside navigation tolerance can still be unreachable for spell
            // casting (e.g. behind geometry). Aim at a nearby navigable casting point
            // instead of the target itself, falling back to the original location.
            WoWPoint destination = requestedDestination ?? target.Location;
            if (!requestedDestination.HasValue && distance <= Navigator.PathPrecision)
            {
                float dx = meLocation.X - target.Location.X;
                float dy = meLocation.Y - target.Location.Y;
                float length = (float)Math.Sqrt(dx * dx + dy * dy);
                if (length <= 0.01f) { dx = 1f; dy = 0f; length = 1f; }
                float offset = Navigator.PathPrecision + 1.5f;
                foreach (float direction in new[] { 1f, -1f })
                {
                    var candidate = new WoWPoint(
                        target.Location.X + direction * dx / length * offset,
                        target.Location.Y + direction * dy / length * offset,
                        target.Location.Z);
                    var castingPoint = Navigator.FindNearestPoint(candidate);
                    if (castingPoint.Distance(target.Location) > Navigator.PathPrecision &&
                        castingPoint.Distance(meLocation) > Navigator.PathPrecision)
                    {
                        destination = castingPoint;
                        break;
                    }
                }
            }

            state = UpdateProgressState(state, distance, meLocation, destination, now, destinationChanged: false);

            var result = Navigator.MoveTo(destination, reason);
            if (result is MoveResult.Failed or MoveResult.PathGenerationFailed or MoveResult.ReachedDestination || now - state.Progress > 5000)
            {
                // Release any partial navigation order before abandoning this target;
                // the retry bookkeeping below is unchanged.
                Navigator.Clear();
                _progress[target.Guid] = new ApproachProgress(distance, now, now + 15000, now, destination, meLocation, now);
                return false;
            }
            SquadPartySyncService.LogAction(reason);
            _progress[target.Guid] = state with { Attempt = now, LastDestination = destination };
            return true;
        }

        internal bool TryMoveCandidates(
            ulong targetGuid,
            WoWPoint myLocation,
            WoWPoint targetLocation,
            IReadOnlyList<WoWPoint> candidates,
            string reason,
            out bool allDeferred,
            Func<WoWPoint, MoveResult>? moveFunc = null,
            Action? clearNavFunc = null,
            Action<string>? logFunc = null,
            Func<long>? nowProvider = null,
            Func<int, WoWPoint, bool>? isCandidateSafe = null)
        {
            allDeferred = false;
            if (candidates == null || candidates.Count == 0)
                return false;

            long now = nowProvider?.Invoke() ?? Environment.TickCount64;
            float distance = myLocation.Distance(targetLocation);
            PruneStaleEntries(targetGuid, now);

            if (!_progress.TryGetValue(targetGuid, out var state))
                state = new ApproachProgress(distance, now, 0L, now, WoWPoint.Zero, myLocation, now);
            if (now < state.Retry)
            {
                allDeferred = true;
                return false;
            }

            var move = moveFunc ?? (dest => Navigator.MoveTo(dest, reason));
            var clearNav = clearNavFunc ?? Navigator.Clear;
            var log = logFunc ?? SquadPartySyncService.LogAction;

            if (_failedDestinations.TryGetValue(targetGuid, out var failedForTarget))
            {
                foreach (var expired in failedForTarget.Where(p => now >= p.Value).Select(p => p.Key).ToList())
                    failedForTarget.Remove(expired);
                if (failedForTarget.Count == 0)
                {
                    _failedDestinations.Remove(targetGuid);
                    failedForTarget = null;
                }
            }

            bool attemptedAny = false;
            bool deferredAny = false;
            for (int i = 0; i < candidates.Count; i++)
            {
                WoWPoint destination = candidates[i];
                if (destination == WoWPoint.Zero)
                    continue;
                var destKey = DestinationKey(destination);
                if (failedForTarget != null && failedForTarget.TryGetValue(destKey, out long retryUntil) && now < retryUntil)
                {
                    deferredAny = true;
                    continue;
                }
                if (isCandidateSafe != null && !isCandidateSafe(i, destination))
                    continue;

                attemptedAny = true;
                bool destinationChanged = state.LastDestination == WoWPoint.Zero || state.LastDestination.Distance(destination) > 0.25f;
                var activeState = UpdateProgressState(state, distance, myLocation, destination, now, destinationChanged);

                MoveResult result = move(destination);
                if (result is MoveResult.Failed or MoveResult.PathGenerationFailed or MoveResult.ReachedDestination || now - activeState.Progress > 5000)
                {
                    clearNav();
                    if (failedForTarget == null)
                    {
                        failedForTarget = new Dictionary<(int X, int Y, int Z), long>();
                        _failedDestinations[targetGuid] = failedForTarget;
                    }
                    failedForTarget[destKey] = now + 15000;
                    state = activeState;
                    continue;
                }

                log(reason);
                _progress[targetGuid] = activeState with { Retry = 0L, Attempt = now, LastDestination = destination };
                return true;
            }

            allDeferred = !attemptedAny && deferredAny;
            return false;
        }
    }
}
