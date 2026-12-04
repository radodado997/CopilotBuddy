using System;
using System.Collections.Generic;

namespace Styx.Logic.Combat
{
    /// <summary>Conservative cursor ownership and bounded retry policy for ground spells.</summary>
    public sealed class GroundCastSafety
    {
        private const long FailureRetryMs = 3000;
        private readonly Dictionary<string, long> _retryAfter = new(StringComparer.OrdinalIgnoreCase);

        public static bool IsOwnCursor(string? requestedSpell, string? pendingSpell) =>
            !string.IsNullOrEmpty(requestedSpell) && !string.IsNullOrEmpty(pendingSpell) &&
            string.Equals(requestedSpell, pendingSpell, StringComparison.OrdinalIgnoreCase);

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
