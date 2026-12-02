namespace CopilotBuddy.Bots.PartyGrind.Logic
{
    internal sealed class DiagnosticThrottle
    {
        private readonly long _intervalMs;
        private long? _lastEmissionMs;

        internal DiagnosticThrottle(long intervalMs)
        {
            _intervalMs = System.Math.Max(1L, intervalMs);
        }

        internal bool TryAcquire(long nowMs)
        {
            if (_lastEmissionMs.HasValue && nowMs >= _lastEmissionMs.Value &&
                nowMs - _lastEmissionMs.Value < _intervalMs)
                return false;
            _lastEmissionMs = nowMs;
            return true;
        }
    }
}
