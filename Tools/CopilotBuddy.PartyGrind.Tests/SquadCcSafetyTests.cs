using CopilotBuddy.Bots.PartyGrind.Logic;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class SquadCcSafetyTests
    {
        [Theory]
        [InlineData(true, true, true, 8f, 7f, 0.5f, true, true, true)]
        [InlineData(false, true, true, 8f, 7f, 0.5f, true, true, false)]
        [InlineData(true, false, true, 8f, 7f, 0.5f, true, true, false)]
        [InlineData(true, true, false, 8f, 7f, 0.5f, true, true, false)]
        [InlineData(true, true, true, 8f, 9f, 0.5f, true, true, false)]
        [InlineData(true, true, true, 8f, 8.5f, 0.5f, true, true, true)]
        [InlineData(true, true, true, 8f, 3f, 0.5f, false, true, false)]
        [InlineData(true, true, true, 8f, 3f, 0.5f, true, false, false)]
        [InlineData(true, true, true, 0f, 0f, 0.5f, true, true, false)]
        public void OnlyBlocksOffensiveAoeThatOverlapsActiveCcInCurrentPull(
            bool partyGrindActive, bool currentPullActive, bool offensiveAoe,
            float aoeRadius, float distanceToCc, float ccBoundingRadius,
            bool crowdControlled, bool ccIsInCurrentPull, bool expected)
        {
            Assert.Equal(expected, SquadCcSafety.IsProtectedAoeHit(partyGrindActive, currentPullActive,
                offensiveAoe, aoeRadius, distanceToCc, ccBoundingRadius, crowdControlled, ccIsInCurrentPull));
        }
    }
}
