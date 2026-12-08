using System.Collections.Generic;
using Bots.DungeonBuddy;
using Bots.DungeonBuddy.Helpers;
using CopilotBuddy.Bots.PartyGrind;
using Styx.Logic.Pathing;
using TreeSharp;
using Xunit;
using Action = TreeSharp.Action;

namespace CopilotBuddy.PartyGrind.Tests
{
    public class DungeonObjectAvoidanceTests
    {
        private static RunAwayFromBadBehavior CreateAvoidance(System.Action onMove, System.Action onStop,
            System.Func<IReadOnlyList<WoWPoint>> hazards) => new RunAwayFromBadBehavior(
                _ => true,
                () => 5f,
                () => new WoWPoint(1f, 1f, 1f),
                hazards,
                point => point,
                _ => true,
                (_, _) => true,
                _ => { onMove(); return MoveResult.Moved; },
                onStop,
                (_, _, _, _) => { });

        [Fact]
        public void PureAvoidanceRecognizesSimpleSelectorsButNotMixedOrContextSensitiveMechanisms()
        {
            var avoid = CreateAvoidance(() => { }, () => { }, () => new List<WoWPoint>());
            Assert.True(DungeonManager.IsPureObjectAvoidance(avoid));
            Assert.True(DungeonManager.IsPureObjectAvoidance(
                new PrioritySelector(new PrioritySelector(avoid))));
            Assert.False(DungeonManager.IsPureObjectAvoidance(new Decorator(_ => true, avoid)));
            Assert.False(DungeonManager.IsPureObjectAvoidance(new PrioritySelector(ctx => ctx, avoid)));
            Assert.False(DungeonManager.IsPureObjectAvoidance(new PrioritySelector()));
            Assert.False(DungeonManager.IsPureObjectAvoidance(new Sequence(avoid)));
            Assert.False(DungeonManager.IsPureObjectAvoidance(
                new PrioritySelector(avoid, new Action(_ => RunStatus.Success))));
            Assert.False(DungeonManager.IsPureObjectAvoidance(null));
            var cyclic = new PrioritySelector();
            cyclic.AddChild(cyclic);
            Assert.False(DungeonManager.IsPureObjectAvoidance(cyclic));
            Assert.False(DungeonManager.IsPureObjectAvoidance(new PrioritySelector(avoid, avoid)));
        }

        [Theory]
        [InlineData(true, true, false, false, true)]
        [InlineData(true, true, true, false, false)]
        [InlineData(true, false, true, false, false)]
        [InlineData(true, false, false, false, false)]
        [InlineData(true, true, true, true, true)]
        [InlineData(true, false, true, true, true)]
        [InlineData(false, true, false, true, false)]
        public void ScriptLootClassificationKeepsChestsAndExcludesMechanismsAndHazards(
            bool inDungeon, bool handler, bool chest, bool avoidance, bool excluded)
        {
            Assert.Equal(excluded, PartyGrindBot.IsScriptMechanismExcludedFromLoot(inDungeon, handler, chest, avoidance));
        }

        [Fact]
        public void PriorityAvoidanceRunsBeforeLootAndReleasesControlAfterHazardDisappears()
        {
            var hazards = new List<WoWPoint> { new WoWPoint(2f, 1f, 1f) };
            int moves = 0, stops = 0, lootTicks = 0;
            var avoid = CreateAvoidance(() => moves++, () => stops++, () => hazards);
            var root = new PrioritySelector(avoid, new Action(_ => { lootTicks++; return RunStatus.Success; }));
            root.Start(null!);
            Assert.Equal(RunStatus.Running, root.Tick(null!));
            Assert.Equal(1, moves);
            Assert.Equal(0, lootTicks);
            hazards.Clear();
            Assert.Equal(RunStatus.Success, root.Tick(null!));
            Assert.Equal(1, stops);
            Assert.Equal(1, lootTicks);
        }

        [Fact]
        public void InterruptedAvoidanceDoesNotStopMovementOwnedByAnotherBranch()
        {
            int stops = 0;
            var avoid = CreateAvoidance(() => { }, () => stops++,
                () => new List<WoWPoint> { new WoWPoint(2f, 1f, 1f) });
            var root = new PrioritySelector(new Decorator(_ => true, avoid));
            root.Start(null!);
            Assert.Equal(RunStatus.Running, root.Tick(null!));
            root.Stop(null!);
            Assert.Equal(0, stops);
        }
    }
}
