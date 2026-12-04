using Styx.Logic.Combat;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class GroundCastSafetyTests
    {
        [Theory]
        [InlineData("Blizzard", "Blizzard", true)]
        [InlineData("Blizzard", "blizzard", true)]
        [InlineData("Blizzard", "Rain of Fire", false)]
        [InlineData("Blizzard", null, false)]
        [InlineData("Blizzard", "", false)]
        [InlineData(null, null, false)]
        [InlineData("", "", false)]
        public void CursorIsOwnedOnlyWhenTheSpellIsIdentified(string? requested, string? pending, bool expected)
        {
            Assert.Equal(expected, GroundCastSafety.IsOwnCursor(requested, pending));
        }

        [Theory]
        [InlineData("off", true)]
        [InlineData("on", false)]
        [InlineData("unknown", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        [InlineData("OFF", false)]
        public void DispatchRequiresAnExplicitlyInactiveTargetingCursor(string? state, bool expected)
        {
            Assert.Equal(expected, GroundCastSafety.CanDispatchWithTargetingState(state));
        }

        [Fact]
        public void FailureThrottlesOnlyThatSpellAndExpiresAtTheDeadline()
        {
            var gate = new GroundCastSafety();
            Assert.True(gate.CanAttempt("Blizzard", 1000));
            gate.RecordFailure("Blizzard", 1000);
            Assert.False(gate.CanAttempt("blizzard", 3999));
            Assert.True(gate.CanAttempt("Rain of Fire", 1001));
            Assert.True(gate.CanAttempt("Blizzard", 4000));
            gate.RecordFailure("Blizzard", 5000);
            gate.ClearFailure("blizzard");
            Assert.True(gate.CanAttempt("Blizzard", 5001));
        }

        [Fact]
        public void EmptySpellNeverPassesTheAttemptGate()
        {
            var gate = new GroundCastSafety();
            gate.RecordFailure("", 1000);
            Assert.False(gate.CanAttempt("", 5000));
        }
    }
}
