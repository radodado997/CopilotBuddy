using System;

namespace Bots.DungeonBuddy.Helpers
{
    internal sealed class AvoidanceCastInterruptor
    {
        private const long RetryIntervalMs = 750L;
        private long? _lastRequestMs;

        internal bool Prepare(bool casting, long nowMs, Action stopCasting, out bool requested)
        {
            requested = false;
            if (!casting)
            {
                _lastRequestMs = null;
                return true;
            }

            if (!_lastRequestMs.HasValue || nowMs < _lastRequestMs.Value ||
                nowMs - _lastRequestMs.Value >= RetryIntervalMs)
            {
                _lastRequestMs = nowMs;
                stopCasting();
                requested = true;
            }
            return false;
        }

        internal void Reset() => _lastRequestMs = null;
    }
}
