using Styx.Logic.Combat;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class StunnedCastThrottleTests
    {
        [Fact]
        public void Stunned_UnflaggedSpellsRetryButNotEveryTick()
        {
            var throttle = new StunnedCastThrottle();
            Assert.True(throttle.ShouldAttempt("Hammer", true, false, 1000));
            Assert.False(throttle.ShouldAttempt("hammer", true, false, 1749));
            Assert.True(throttle.ShouldAttempt("Judgement", true, false, 1749));
            Assert.True(throttle.ShouldAttempt("Hammer", true, false, 1750));
        }

        [Fact]
        public void StunBreakersAndRecoveryAreNotBlocked()
        {
            var throttle = new StunnedCastThrottle();
            Assert.True(throttle.ShouldAttempt("Blink", true, true, 1000));
            Assert.True(throttle.ShouldAttempt("Blink", true, true, 1001));
            Assert.True(throttle.ShouldAttempt("Shield", true, false, 1000));
            Assert.False(throttle.ShouldAttempt("Shield", true, false, 1001));
            Assert.True(throttle.ShouldAttempt("Shield", false, false, 1002));
            Assert.True(throttle.ShouldAttempt("Shield", true, false, 1003));
        }
    }
}
