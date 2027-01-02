using System;
using System.Collections.Generic;

namespace Styx.Logic.Combat
{
    public sealed class GroundCastSafety
    {
        public static GroundCastSafety Shared { get; } = new();
        private const long FailureRetryMs = 3000;
        private readonly Dictionary<string, long> _retryAfter = new(StringComparer.OrdinalIgnoreCase);
        private long _unknownRetryAfter;

        public static bool CanDispatchWithTargetingState(string? targetingState) =>
            string.Equals(targetingState, "off", StringComparison.Ordinal);

        public static bool ConfirmsOwnedTargetingTransition(string? stateBefore, string? stateAfter) =>
            CanDispatchWithTargetingState(stateBefore) &&
            string.Equals(stateAfter, "on", StringComparison.Ordinal);

        public static bool ShouldCancelOwnedCursor(
            bool requestDispatched, bool ownTargetingConfirmed, bool isInWorld, string? targetingState) =>
            requestDispatched && ownTargetingConfirmed && isInWorld &&
            string.Equals(targetingState, "on", StringComparison.Ordinal);

        public bool CanAttempt(string spell, long nowMs) =>
            !string.IsNullOrEmpty(spell) &&
            nowMs >= _unknownRetryAfter &&
            (!_retryAfter.TryGetValue(spell, out long retryAfter) || nowMs >= retryAfter);

        public void RecordUnknownState(long nowMs) =>
            _unknownRetryAfter = nowMs + FailureRetryMs;

        public void RecordFailure(string spell, long nowMs)
        {
            if (!string.IsNullOrEmpty(spell))
                _retryAfter[spell] = nowMs + FailureRetryMs;
        }

        public void ClearFailure(string spell)
        {
            if (!string.IsNullOrEmpty(spell))
                _retryAfter.Remove(spell);
        }

        public void Reset()
        {
            _retryAfter.Clear();
            _unknownRetryAfter = 0;
        }
    }
}
