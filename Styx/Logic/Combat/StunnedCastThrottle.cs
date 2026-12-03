using System;
using System.Collections.Generic;

namespace Styx.Logic.Combat
{
    public sealed class StunnedCastThrottle
    {
        private const long RetryIntervalMs = 750;
        private readonly Dictionary<string, long> _lastAttempt = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        public bool ShouldAttempt(string spellName, bool stunned, bool usableWhileStunned, long nowMs)
        {
            if (!stunned)
            {
                _lastAttempt.Clear();
                return true;
            }

            if (usableWhileStunned)
                return true;

            if (_lastAttempt.TryGetValue(spellName, out long last) && nowMs >= last && nowMs - last < RetryIntervalMs)
                return false;

            _lastAttempt[spellName] = nowMs;
            return true;
        }
    }
}
