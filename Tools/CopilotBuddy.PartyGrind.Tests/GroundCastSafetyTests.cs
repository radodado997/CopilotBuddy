using Styx.Logic.Combat;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class GroundCastSafetyTests
    {
        [Theory]
        [InlineData("off", "on", true)]
        [InlineData("on", "on", false)]
        [InlineData("unknown", "on", false)]
        [InlineData("off", "off", false)]
        [InlineData("off", "unknown", false)]
        [InlineData(null, "on", false)]
        public void CursorOwnershipRequiresDispatchToCauseAnOffToOnTransition(
            string? stateBefore, string? stateAfter, bool expected)
        {
            Assert.Equal(expected, GroundCastSafety.ConfirmsOwnedTargetingTransition(stateBefore, stateAfter));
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

        [Theory]
        [InlineData(true, true, true, "on", true)]
        [InlineData(true, true, true, "off", false)]
        [InlineData(true, false, true, "on", false)]
        [InlineData(false, true, true, "on", false)]
        [InlineData(true, true, false, "on", false)]
        public void CancelOwnedCursorRequiresConfirmedOwnershipAndActiveCursor(
            bool requestDispatched, bool ownConfirmed, bool inWorld, string? state, bool expected)
        {
            Assert.Equal(expected, GroundCastSafety.ShouldCancelOwnedCursor(
                requestDispatched, ownConfirmed, inWorld, state));
        }

        [Fact]
        public void ResetClearsAllRecordedSpellBackoffs()
        {
            var gate = new GroundCastSafety();
            gate.RecordFailure("Blizzard", 1000);
            Assert.False(gate.CanAttempt("Blizzard", 1500));
            gate.Reset();
            Assert.True(gate.CanAttempt("Blizzard", 1500));
        }

        [Fact]
        public void UnknownTargetingStateThrottlesAllGroundCastSpellsUntilDeadlineAndResets()
        {
            var gate = new GroundCastSafety();
            gate.RecordUnknownState(1000);
            Assert.False(gate.CanAttempt("Flamestrike", 1000));
            Assert.False(gate.CanAttempt("Blizzard", 3999));
            Assert.True(gate.CanAttempt("Blizzard", 4000));
            gate.RecordUnknownState(5000);
            Assert.False(gate.CanAttempt("Rain of Fire", 5500));
            gate.Reset();
            Assert.True(gate.CanAttempt("Rain of Fire", 5500));
        }
    }
}
