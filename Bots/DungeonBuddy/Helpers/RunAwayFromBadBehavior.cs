using System;
using System.Collections.Generic;
using System.Linq;
using Styx.Logic.Pathing;
using TreeSharp;

namespace Bots.DungeonBuddy.Helpers
{
    internal sealed class RunAwayFromBadBehavior : TreeSharp.Action
    {
        private const int DirectionCount = 24;
        private const float EscapeMargin = 1.5f;
        private const float HazardMargin = 0.5f;
        private const long RetryDelayMs = 250L;
        private const long NoProgressTimeoutMs = 5000L;
        private const float ProgressDistanceSqr = 0.25f;

        private readonly CanRunDecoratorDelegate _condition;
        private readonly Func<float> _radius;
        private readonly Func<WoWPoint> _position;
        private readonly Func<IReadOnlyList<WoWPoint>> _hazards;
        private readonly Func<WoWPoint, WoWPoint> _snapToGround;
        private readonly Func<WoWPoint, bool> _isSafe;
        private readonly Func<WoWPoint, WoWPoint, bool> _canNavigate;
        private readonly Func<WoWPoint, MoveResult> _move;
        private readonly System.Action _stop;
        private readonly System.Action<WoWPoint, WoWPoint?, MoveResult?, string> _report;
        private readonly Func<long> _clock;
        private readonly Func<long, bool> _prepareMovement;
        private bool _ownsMovement;
        private long? _lastFailedSearchMs;
        private long? _lastProgressMs;
        private WoWPoint _progressPosition;

        internal RunAwayFromBadBehavior(
            CanRunDecoratorDelegate condition,
            Func<float> radius,
            Func<WoWPoint> position,
            Func<IReadOnlyList<WoWPoint>> hazards,
            Func<WoWPoint, WoWPoint> snapToGround,
            Func<WoWPoint, bool> isSafe,
            Func<WoWPoint, WoWPoint, bool> canNavigate,
            Func<WoWPoint, MoveResult> move,
            System.Action stop,
            System.Action<WoWPoint, WoWPoint?, MoveResult?, string> report,
            Func<long>? clock = null,
            Func<long, bool>? prepareMovement = null)
        {
            _condition = condition;
            _radius = radius;
            _position = position;
            _hazards = hazards;
            _snapToGround = snapToGround;
            _isSafe = isSafe;
            _canNavigate = canNavigate;
            _move = move;
            _stop = stop;
            _report = report;
            _clock = clock ?? (() => Environment.TickCount64);
            _prepareMovement = prepareMovement ?? (_ => true);
        }

        protected override RunStatus Run(object context)
        {
            if (!_condition(context))
            {
                _lastFailedSearchMs = null;
                return Finish();
            }

            float radius = _radius();
            WoWPoint position = _position();
            if (!float.IsFinite(radius) || radius <= 0f || !float.IsFinite(radius * radius) || !IsFinite(position))
                return Finish();

            IReadOnlyList<WoWPoint> hazards = _hazards();
            var nearby = hazards.Where(h => IsFinite(h) && position.DistanceSqr(h) < radius * radius)
                .OrderBy(h => position.DistanceSqr(h))
                .ToArray();
            if (nearby.Length == 0)
            {
                _lastFailedSearchMs = null;
                return Finish();
            }

            long now = _clock();
            if (_lastFailedSearchMs.HasValue && now >= _lastFailedSearchMs.Value &&
                now - _lastFailedSearchMs.Value < RetryDelayMs)
                return Finish();

            if (_lastProgressMs.HasValue && now >= _lastProgressMs.Value &&
                position.Distance2DSqr(_progressPosition) < ProgressDistanceSqr &&
                now - _lastProgressMs.Value >= NoProgressTimeoutMs)
            {
                _lastFailedSearchMs = now;
                _report(position, null, null, "no-progress");
                return Finish();
            }

            if (!TryFindEscapePoint(position, radius, hazards, nearby, out WoWPoint destination))
            {
                _lastFailedSearchMs = now;
                _report(position, null, null, "no-safe-point");
                return Finish();
            }

            if (!_prepareMovement(now))
            {
                if (!_lastProgressMs.HasValue || now < _lastProgressMs.Value ||
                    position.Distance2DSqr(_progressPosition) >= ProgressDistanceSqr)
                {
                    _lastProgressMs = now;
                    _progressPosition = position;
                }
                _report(position, destination, null, "waiting-for-cast-stop");
                return RunStatus.Running;
            }

            MoveResult result = _move(destination);
            _report(position, destination, result, "move");
            if (result != MoveResult.Moved && result != MoveResult.PathGenerated && result != MoveResult.UnstuckAttempt)
            {
                _lastFailedSearchMs = now;
                return Finish();
            }

            _lastFailedSearchMs = null;
            if (!_lastProgressMs.HasValue || now < _lastProgressMs.Value ||
                position.Distance2DSqr(_progressPosition) >= ProgressDistanceSqr)
            {
                _lastProgressMs = now;
                _progressPosition = position;
            }
            _ownsMovement = true;
            return RunStatus.Running;
        }

        public override void Stop(object context)
        {
            _ownsMovement = false;
            _lastProgressMs = null;
            base.Stop(context);
        }

        private RunStatus Finish()
        {
            if (_ownsMovement)
            {
                _ownsMovement = false;
                _stop();
            }
            return RunStatus.Failure;
        }

        private bool TryFindEscapePoint(
            WoWPoint position,
            float radius,
            IReadOnlyList<WoWPoint> hazards,
            IReadOnlyList<WoWPoint> nearby,
            out WoWPoint destination)
        {
            WoWPoint closest = nearby[0];
            double baseAngle = Math.Atan2(position.Y - closest.Y, position.X - closest.X);
            float safeRadius = radius + HazardMargin;
            for (int i = 0; i < DirectionCount; i++)
            {
                int step = (i + 1) / 2 * (i % 2 == 0 ? -1 : 1);
                double angle = baseAngle + step * (2d * Math.PI / DirectionCount);
                float dx = (float)Math.Cos(angle);
                float dy = (float)Math.Sin(angle);
                float distance = 0f;

                foreach (WoWPoint hazard in nearby)
                {
                    float x = position.X - hazard.X;
                    float y = position.Y - hazard.Y;
                    float projection = x * dx + y * dy;
                    float discriminant = projection * projection + radius * radius - x * x - y * y;
                    if (discriminant >= 0f)
                        distance = Math.Max(distance, -projection + (float)Math.Sqrt(discriminant));
                }

                WoWPoint candidate = _snapToGround(new WoWPoint(
                    position.X + dx * (distance + EscapeMargin),
                    position.Y + dy * (distance + EscapeMargin), position.Z));
                if (!IsFinite(candidate) || candidate == WoWPoint.Zero ||
                    candidate.Distance2DSqr(position) < 0.25f ||
                    hazards.Any(h => IsFinite(h) && candidate.DistanceSqr(h) < safeRadius * safeRadius) ||
                    !_isSafe(candidate) || !_canNavigate(position, candidate))
                    continue;

                destination = candidate;
                return true;
            }

            destination = default;
            return false;
        }

        private static bool IsFinite(WoWPoint point) =>
            float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);
    }
}
