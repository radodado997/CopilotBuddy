using System;
using System.Collections.Generic;

namespace Styx.Logic.Combat
{
    /// <summary>Conservative cursor ownership and bounded retry policy for ground spells.</summary>
    public sealed class GroundCastSafety
    {
        private const long FailureRetryMs = 3000;
        private readonly Dictionary<string, long> _retryAfter = new(StringComparer.OrdinalIgnoreCase);

        public static bool CanDispatchWithTargetingState(string? targetingState) =>
            string.Equals(targetingState, "off", StringComparison.Ordinal);

        public static bool ConfirmsOwnedTargetingTransition(string? stateBefore, string? stateAfter) =>
            CanDispatchWithTargetingState(stateBefore) &&
            string.Equals(stateAfter, "on", StringComparison.Ordinal);

        public bool CanAttempt(string spell, long nowMs) =>
            !string.IsNullOrEmpty(spell) &&
            (!_retryAfter.TryGetValue(spell, out long retryAfter) || nowMs >= retryAfter);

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
    }
}
