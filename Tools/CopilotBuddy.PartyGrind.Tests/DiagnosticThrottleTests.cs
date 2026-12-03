using CopilotBuddy.Bots.PartyGrind.Logic;
using Xunit;
using Styx.Helpers;

namespace CopilotBuddy.PartyGrind.Tests
{
    public class DiagnosticThrottleTests
    {
        [Fact]
        public void EmitsImmediatelyAndAgainOnlyAtInterval()
        {
            var throttle = new DiagnosticThrottle(5000);
            Assert.True(throttle.TryAcquire(0));
            Assert.False(throttle.TryAcquire(0));
            Assert.False(throttle.TryAcquire(4999));
            Assert.True(throttle.TryAcquire(5000));
            Assert.False(throttle.TryAcquire(5001));
        }

        [Fact]
        public void ClockRollbackRearmsThrottle()
        {
            var throttle = new DiagnosticThrottle(5000);
            Assert.True(throttle.TryAcquire(9000));
            Assert.True(throttle.TryAcquire(1000));
            Assert.False(throttle.TryAcquire(5999));
            Assert.True(throttle.TryAcquire(6000));
        }

        [Fact]
        public void DiagnosticLoggingDoesNotPropagateExceptions()
        {
            DiagnosticLog.TryWrite(() => throw new System.InvalidOperationException());
            bool called = false;
            DiagnosticLog.TryWrite(() => called = true);
            Assert.True(called);
        }

        [Fact]
        public void ClampsNonPositiveIntervalsAndKeepsInstancesIndependent()
        {
            var first = new DiagnosticThrottle(0);
            var second = new DiagnosticThrottle(-100);
            Assert.True(first.TryAcquire(10));
            Assert.False(first.TryAcquire(10));
            Assert.True(second.TryAcquire(10));
            Assert.True(first.TryAcquire(11));
            Assert.True(second.TryAcquire(11));
        }
    }
}
