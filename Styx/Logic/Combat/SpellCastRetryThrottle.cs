using System;
using System.Collections.Generic;

namespace Styx.Logic.Combat
{
    public sealed class SpellCastRetryThrottle
    {
        public const long RapidRetryWindowMs = 450;
        public const long FailureBackoffMs = 1200;
        public const long GcdConfirmationWindowMs = 200;

        private readonly struct SpellTargetKey : IEquatable<SpellTargetKey>
        {
            public readonly string SpellName;
            public readonly ulong TargetGuid;

            public SpellTargetKey(string spellName, ulong targetGuid)
            {
                SpellName = spellName;
                TargetGuid = targetGuid;
            }

            public bool Equals(SpellTargetKey other) =>
                TargetGuid == other.TargetGuid &&
                string.Equals(SpellName, other.SpellName, StringComparison.OrdinalIgnoreCase);

            public override bool Equals(object? obj) => obj is SpellTargetKey other && Equals(other);

            public override int GetHashCode() =>
                HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(SpellName), TargetGuid);
        }

        private sealed class AttemptState
        {
            public long LastAttemptMs;
            public long BackoffUntilMs;
        }

        private static readonly HashSet<string> ExemptNextSwingSpells = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Heroic Strike",
            "Cleave",
            "Maul",
            "Raptor Strike",
            "Rune Strike"
        };

        private readonly Dictionary<SpellTargetKey, AttemptState> _states = new Dictionary<SpellTargetKey, AttemptState>();
        private bool _wasCastingOrChanneling;
        private bool _wasOnGcd;
        private SpellTargetKey? _lastDispatchedKey;
        private long _lastDispatchedMs;

        public static bool IsExemptSpell(string? spellName) =>
            !string.IsNullOrEmpty(spellName) && ExemptNextSwingSpells.Contains(spellName);

        public void ObserveCastOrGcdTransition(
            bool isCastingOrChanneling,
            bool onGlobalCooldown,
            long nowMs,
            string? activeSpellName = null)
        {
            bool startedCast = !_wasCastingOrChanneling && isCastingOrChanneling;
            bool startedGcd = !_wasOnGcd && onGlobalCooldown;
            _wasCastingOrChanneling = isCastingOrChanneling;
            _wasOnGcd = onGlobalCooldown;

            if (_lastDispatchedKey.HasValue && nowMs - _lastDispatchedMs > GcdConfirmationWindowMs)
                _lastDispatchedKey = null;

            if ((!startedCast && !startedGcd) || _states.Count == 0 || !_lastDispatchedKey.HasValue)
                return;

            SpellTargetKey dispatched = _lastDispatchedKey.Value;
            bool confirmedCast = startedCast &&
                (activeSpellName == null || string.Equals(dispatched.SpellName, activeSpellName, StringComparison.OrdinalIgnoreCase));
            bool confirmedGcd = startedGcd &&
                (activeSpellName == null || string.Equals(dispatched.SpellName, activeSpellName, StringComparison.OrdinalIgnoreCase)) &&
                nowMs >= _lastDispatchedMs &&
                nowMs - _lastDispatchedMs <= GcdConfirmationWindowMs;

            if (!confirmedCast && !confirmedGcd)
                return;

            if (_states.TryGetValue(dispatched, out AttemptState? state) && state != null &&
                nowMs >= state.LastAttemptMs &&
                (confirmedCast || nowMs >= state.BackoffUntilMs))
            {
                _states.Remove(dispatched);
            }

            _lastDispatchedKey = null;
        }

        public void MarkDispatched(string? spellName, ulong targetGuid, long nowMs)
        {
            if (string.IsNullOrEmpty(spellName) || IsExemptSpell(spellName))
                return;

            _lastDispatchedKey = new SpellTargetKey(spellName, targetGuid);
            _lastDispatchedMs = nowMs;
        }

        public bool CanAttempt(string? spellName, ulong targetGuid, long nowMs)
        {
            if (string.IsNullOrEmpty(spellName) || IsExemptSpell(spellName))
                return true;

            var key = new SpellTargetKey(spellName, targetGuid);
            if (_states.TryGetValue(key, out AttemptState? state) && state != null && nowMs < state.BackoffUntilMs)
                return false;

            return true;
        }

        public bool TryRecordAttempt(string? spellName, ulong targetGuid, long nowMs)
        {
            if (string.IsNullOrEmpty(spellName) || IsExemptSpell(spellName))
                return true;

            PruneStale(nowMs);

            var key = new SpellTargetKey(spellName, targetGuid);
            if (!_states.TryGetValue(key, out AttemptState? state) || state == null)
            {
                _states[key] = new AttemptState
                {
                    LastAttemptMs = nowMs,
                    BackoffUntilMs = 0
                };
                return true;
            }

            if (nowMs < state.BackoffUntilMs)
                return false;

            if (nowMs >= state.LastAttemptMs && nowMs - state.LastAttemptMs < RapidRetryWindowMs)
            {
                state.BackoffUntilMs = nowMs + FailureBackoffMs;
                return false;
            }

            state.LastAttemptMs = nowMs;
            state.BackoffUntilMs = 0;
            return true;
        }

        public void Reset()
        {
            _states.Clear();
            _wasCastingOrChanneling = false;
            _wasOnGcd = false;
            _lastDispatchedKey = null;
            _lastDispatchedMs = 0;
        }

        private void PruneStale(long nowMs)
        {
            if (_states.Count < 32)
                return;

            var staleKeys = new List<SpellTargetKey>();
            foreach (var kvp in _states)
            {
                if (nowMs - kvp.Value.LastAttemptMs > 10_000 && nowMs >= kvp.Value.BackoffUntilMs)
                    staleKeys.Add(kvp.Key);
            }

            for (int i = 0; i < staleKeys.Count; i++)
                _states.Remove(staleKeys[i]);
        }
    }
}
