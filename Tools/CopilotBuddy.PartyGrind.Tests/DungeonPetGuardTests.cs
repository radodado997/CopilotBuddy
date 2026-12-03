using CopilotBuddy.Bots.PartyGrind.Logic;
using CopilotBuddy.Bots.PartyGrind;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class DungeonPetGuardTests
    {
        [Theory]
        [InlineData(true, true, true, 12f, true, true)]
        [InlineData(false, true, true, 10f, true, false)]
        [InlineData(true, false, true, 10f, true, false)]
        [InlineData(true, true, false, 10f, true, false)]
        [InlineData(true, true, true, 12.1f, true, false)]
        [InlineData(true, true, true, 10f, false, false)]
        public void PetRequiresEngagedTargetAtTankAndSafePath(bool valid, bool engaged, bool tankKnown, float distance, bool safePath, bool expected)
        {
            Assert.Equal(expected, SquadPetGuard.IsSafeTarget(valid, engaged, tankKnown, distance, safePath));
        }

        [Theory]
        [InlineData(true, 0L, 10000L, true)]
        [InlineData(false, 0L, 10000L, false)]
        [InlineData(false, 5000L, 10000L, true)]
        [InlineData(false, 4999L, 10000L, false)]
        [InlineData(false, 10001L, 10000L, false)]
        public void PetRequiresFreshLeaderState(bool coordinator, long lastSync, long now, bool expected)
        {
            Assert.Equal(expected, SquadPetGuard.IsLeaderStateFresh(coordinator, lastSync, now));
        }

        [Theory]
        [InlineData(true, false, true, true, true, true)]
        [InlineData(false, false, true, true, true, false)]
        [InlineData(true, true, true, true, true, false)]
        [InlineData(true, false, false, true, true, false)]
        [InlineData(true, false, true, false, true, false)]
        [InlineData(true, false, true, true, false, false)]
        public void MissingPetCanPrepareOnlyDuringIdleDungeonPull(bool dungeon, bool hasPet, bool petClass, bool ready, bool idle, bool expected)
        {
            Assert.Equal(expected, PartyGrindBot.CanPrepareMissingPetDuringPull(dungeon, hasPet, petClass, ready, idle));
        }

        [Theory]
        [InlineData(1000L, 0U, 1000L)]
        [InlineData(1000L, 2500U, 3500L)]
        [InlineData(1000L, 20000U, 9500L)]
        public void PullHoldStartsAtExpectedCastEnd(long start, uint castTime, long expected)
        {
            Assert.Equal(expected, SquadTankBridge.ExpectedPullCastEnd(start, castTime));
        }
    }
}
