using Styx.Logic.Pathing;

namespace CopilotBuddy.Bots.PartyGrind.Logic
{
    internal enum GroundAvoidanceProgressResult
    {
        Continue,
        NoProgress,
        RetryDelay
    }

    internal sealed class GroundAvoidanceProgress
    {
        private const long NoProgressTimeoutMs = 5000L;
        private const long RetryDelayMs = 250L;
        private const long MaxTickGapMs = 2000L;
        private const float ProgressDistanceSqr = 0.25f;
        private long? _progressSinceMs;
        private long? _lastTickMs;
        private long? _retryAtMs;
        private WoWPoint _progressPosition;

        internal GroundAvoidanceProgressResult Update(WoWPoint position, long nowMs)
        {
            if (_retryAtMs.HasValue && nowMs < _retryAtMs.Value &&
                (!_lastTickMs.HasValue || nowMs >= _lastTickMs.Value))
                return GroundAvoidanceProgressResult.RetryDelay;
            _retryAtMs = null;

            if (!_progressSinceMs.HasValue || !_lastTickMs.HasValue || nowMs < _lastTickMs.Value ||
                nowMs - _lastTickMs.Value > MaxTickGapMs ||
                position.Distance2DSqr(_progressPosition) >= ProgressDistanceSqr)
            {
                _progressPosition = position;
                _progressSinceMs = nowMs;
            }
            _lastTickMs = nowMs;
            if (nowMs - _progressSinceMs.Value < NoProgressTimeoutMs)
                return GroundAvoidanceProgressResult.Continue;

            Fail(nowMs);
            return GroundAvoidanceProgressResult.NoProgress;
        }

        internal void Fail(long nowMs)
        {
            _progressSinceMs = null;
            _lastTickMs = nowMs;
            _retryAtMs = nowMs + RetryDelayMs;
        }

        internal void Reset()
        {
            _progressSinceMs = null;
            _lastTickMs = null;
            _retryAtMs = null;
        }
    }
}
