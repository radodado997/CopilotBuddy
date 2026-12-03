using Bots.DungeonBuddy.Helpers;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx.Logic.Pathing;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public class AvoidanceSafetyTests
    {
        [Fact]
        public void CastInterruptionRetriesWithoutSpammingAndResetsWhenCastEnds()
        {
            var interruptor = new AvoidanceCastInterruptor();
            int stops = 0;
            Assert.False(interruptor.Prepare(true, 0, () => stops++, out bool first));
            Assert.True(first);
            Assert.False(interruptor.Prepare(true, 749, () => stops++, out bool waiting));
            Assert.False(waiting);
            Assert.False(interruptor.Prepare(true, 750, () => stops++, out bool retry));
            Assert.True(retry);
            Assert.True(interruptor.Prepare(false, 751, () => stops++, out bool finished));
            Assert.False(finished);
            Assert.False(interruptor.Prepare(true, 752, () => stops++, out bool nextCast));
            Assert.True(nextCast);
            Assert.Equal(3, stops);
        }

        [Fact]
        public void GroundAvoidanceDetectsNoProgressAndCanRetry()
        {
            var progress = new GroundAvoidanceProgress();
            var position = new WoWPoint(10, 10, 1);
            foreach (long now in new long[] { 0, 1000, 2000, 3000, 4000, 4999 })
                Assert.Equal(GroundAvoidanceProgressResult.Continue, progress.Update(position, now));
            Assert.Equal(GroundAvoidanceProgressResult.NoProgress, progress.Update(position, 5000));
            Assert.Equal(GroundAvoidanceProgressResult.RetryDelay, progress.Update(position, 5100));
            Assert.Equal(GroundAvoidanceProgressResult.Continue, progress.Update(position, 5250));
        }

        [Fact]
        public void MovementAndLongTickGapsResetGroundProgressWindow()
        {
            var progress = new GroundAvoidanceProgress();
            var position = new WoWPoint(10, 10, 1);
            Assert.Equal(GroundAvoidanceProgressResult.Continue, progress.Update(position, 0));
            Assert.Equal(GroundAvoidanceProgressResult.Continue, progress.Update(position, 1000));
            position.X += 0.6f;
            Assert.Equal(GroundAvoidanceProgressResult.Continue, progress.Update(position, 2000));
            Assert.Equal(GroundAvoidanceProgressResult.Continue, progress.Update(position, 4001));
            Assert.Equal(GroundAvoidanceProgressResult.Continue, progress.Update(position, 5000));
            progress.Reset();
            Assert.Equal(GroundAvoidanceProgressResult.Continue, progress.Update(position, 10000));
        }

        [Fact]
        public void BackwardsClockDoesNotLeaveAvoidanceInRetryDelay()
        {
            var interruptor = new AvoidanceCastInterruptor();
            int stops = 0;
            Assert.False(interruptor.Prepare(true, 1000, () => stops++, out _));
            Assert.False(interruptor.Prepare(true, 500, () => stops++, out bool requested));
            Assert.True(requested);
            Assert.Equal(2, stops);

            var progress = new GroundAvoidanceProgress();
            var position = new WoWPoint(10, 10, 1);
            progress.Fail(1000);
            Assert.Equal(GroundAvoidanceProgressResult.Continue, progress.Update(position, 500));
        }

        [Fact]
        public void FailedGroundMoveYieldsBeforeRetrying()
        {
            var progress = new GroundAvoidanceProgress();
            var position = new WoWPoint(10, 10, 1);
            Assert.Equal(GroundAvoidanceProgressResult.Continue, progress.Update(position, 0));
            progress.Fail(10);
            Assert.Equal(GroundAvoidanceProgressResult.RetryDelay, progress.Update(position, 259));
            Assert.Equal(GroundAvoidanceProgressResult.Continue, progress.Update(position, 260));
        }
    }
}
