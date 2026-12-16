using Bots.DungeonBuddy.Helpers;
using Styx.Logic.Pathing;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class NexusSphereAndInteractTests
    {
        [Fact]
        public void ComputeGameObjectApproachDestination_OffsetsKnownSpheresAndClampsAtPlayer()
        {
            var center = new WoWPoint(10f, 20f, 5f);
            var from = new WoWPoint(0f, 20f, 5f);
            var unknownEntry = 188529U;

            Assert.Equal(0f, ScriptHelpers.GetGameObjectCollisionRadius(unknownEntry));
            Assert.Equal(center, ScriptHelpers.ComputeGameObjectApproachDestination(unknownEntry, center, from));

            Assert.Equal(3f, ScriptHelpers.GetGameObjectCollisionRadius(188526U));
            Assert.Equal(3f, ScriptHelpers.GetGameObjectCollisionRadius(188527U));
            Assert.Equal(3f, ScriptHelpers.GetGameObjectCollisionRadius(188528U));
            Assert.Equal(new WoWPoint(7f, 20f, 5f),
                ScriptHelpers.ComputeGameObjectApproachDestination(188526U, center, from));

            var nearPlayer = new WoWPoint(8f, 20f, 5f);
            Assert.Equal(nearPlayer, ScriptHelpers.ComputeGameObjectApproachDestination(188526U, center, nearPlayer));
        }

        [Fact]
        public void ClearAreaStallFallback_RequiresMoreThanSixtySecondsWithoutCombat()
        {
            Assert.False(ScriptHelpers.ShouldForceClearAreaForStall(1000L, 61000L, isInCombat: false));
            Assert.True(ScriptHelpers.ShouldForceClearAreaForStall(1000L, 61001L, isInCombat: false));
            Assert.False(ScriptHelpers.ShouldForceClearAreaForStall(1000L, 61001L, isInCombat: true));
            Assert.False(ScriptHelpers.ShouldForceClearAreaForStall(0L, 61001L, isInCombat: false));
        }
    }
}
