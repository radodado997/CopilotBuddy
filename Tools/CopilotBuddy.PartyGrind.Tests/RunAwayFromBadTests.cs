using System;
using System.Collections.Generic;
using Bots.DungeonBuddy.Helpers;
using Styx.Logic.Pathing;
using TreeSharp;
using Xunit;
using Action = TreeSharp.Action;

namespace CopilotBuddy.PartyGrind.Tests
{
    public class RunAwayFromBadTests
    {
        private sealed class Scenario
        {
            public bool Enabled = true;
            public float Radius = 8f;
            public WoWPoint Position = new WoWPoint(460.78f, 42.98f, 9.62f);
            public List<WoWPoint> Hazards = new() { new WoWPoint(459.52f, 44.47f, 9.62f) };
            public Func<WoWPoint, bool> IsSafe = _ => true;
            public Func<WoWPoint, WoWPoint, bool> CanNavigate = (_, _) => true;
            public Func<WoWPoint, WoWPoint> Snap = point => point;
            public MoveResult MoveOutcome = MoveResult.Moved;
            public WoWPoint? Destination;
            public int Moves;
            public int Stops;
            public int Reports;
            public long Now;
            public bool Casting;
            public int CastStopRequests;
            private readonly AvoidanceCastInterruptor _castInterruptor = new();

            public RunAwayFromBadBehavior Create() => new RunAwayFromBadBehavior(
                _ => Enabled,
                () => Radius,
                () => Position,
                () => Hazards,
                point => Snap(point),
                point => IsSafe(point),
                (from, to) => CanNavigate(from, to),
                point => { Destination = point; Moves++; return MoveOutcome; },
                () => Stops++,
                (_, _, _, _) => Reports++,
                () => Now,
                now => _castInterruptor.Prepare(Casting, now, () => CastStopRequests++, out _));
        }

        [Fact]
        public void BroggokCloudProducesReachableDestinationOutsideTheHazard()
        {
            var scenario = new Scenario();
            var behavior = scenario.Create();
            behavior.Start(null!);

            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            Assert.NotNull(scenario.Destination);
            Assert.True(scenario.Destination!.Value.Distance(scenario.Hazards[0]) > scenario.Radius);
            Assert.True(scenario.Destination.Value.Distance(scenario.Position) > 0.5f);
            Assert.Equal(1, scenario.Moves);
            behavior.Stop(null!);
            Assert.Equal(0, scenario.Stops);
        }

        [Fact]
        public void RunningEndsAndSelectorResumesWhenHazardDisappears()
        {
            var scenario = new Scenario();
            int fallbackTicks = 0;
            var root = new PrioritySelector(scenario.Create(), new Action(_ => { fallbackTicks++; return RunStatus.Success; }));
            root.Start(null!);
            Assert.Equal(RunStatus.Running, root.Tick(null!));

            scenario.Hazards.Clear();
            Assert.Equal(RunStatus.Success, root.Tick(null!));
            Assert.Equal(1, fallbackTicks);
            Assert.Equal(1, scenario.Moves);
            Assert.Equal(1, scenario.Stops);
        }

        [Fact]
        public void RunningEndsWhenConditionBecomesFalseOrPlayerLeavesRadius()
        {
            foreach (bool disableCondition in new[] { true, false })
            {
                var scenario = new Scenario();
                var behavior = scenario.Create();
                behavior.Start(null!);
                Assert.Equal(RunStatus.Running, behavior.Tick(null!));
                if (disableCondition)
                    scenario.Enabled = false;
                else
                    scenario.Position = new WoWPoint(500f, 42.98f, 9.62f);

                Assert.Equal(RunStatus.Failure, behavior.Tick(null!));
                Assert.Equal(1, scenario.Moves);
                Assert.Equal(1, scenario.Stops);
            }
        }

        [Fact]
        public void MovingHazardIsReevaluatedOnEveryRunningTick()
        {
            var scenario = new Scenario();
            var behavior = scenario.Create();
            behavior.Start(null!);
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            WoWPoint first = scenario.Destination!.Value;

            scenario.Hazards[0] = new WoWPoint(462f, 42.98f, 9.62f);
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            Assert.NotEqual(first, scenario.Destination!.Value);
            Assert.True(scenario.Destination.Value.Distance(scenario.Hazards[0]) > scenario.Radius);
            behavior.Stop(null!);
        }

        [Fact]
        public void TriesAnotherDirectionWhenDirectPathIsBlocked()
        {
            var scenario = new Scenario();
            WoWPoint hazard = scenario.Hazards[0];
            scenario.CanNavigate = (_, point) => point.Y > hazard.Y;
            var behavior = scenario.Create();
            behavior.Start(null!);

            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            Assert.True(scenario.Destination!.Value.Y > hazard.Y);
            Assert.True(scenario.Destination.Value.Distance(hazard) > scenario.Radius);
            behavior.Stop(null!);
        }

        [Fact]
        public void DestinationAvoidsOverlappingHazardsAndOtherRegisteredAvoids()
        {
            var scenario = new Scenario();
            scenario.Hazards.Add(new WoWPoint(461.5f, 42f, 9.62f));
            scenario.IsSafe = point => point.X > 460f;
            var behavior = scenario.Create();
            behavior.Start(null!);

            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            foreach (WoWPoint hazard in scenario.Hazards)
                Assert.True(scenario.Destination!.Value.Distance(hazard) > scenario.Radius);
            Assert.True(scenario.IsSafe(scenario.Destination!.Value));
            behavior.Stop(null!);
        }

        [Fact]
        public void NoSafeReachableDestinationFailsWithoutIssuingStationaryMove()
        {
            var scenario = new Scenario { CanNavigate = (_, _) => false };
            var behavior = scenario.Create();
            behavior.Start(null!);

            Assert.Equal(RunStatus.Failure, behavior.Tick(null!));
            Assert.Null(scenario.Destination);
            Assert.Equal(0, scenario.Moves);
            Assert.Equal(0, scenario.Stops);
            Assert.Equal(1, scenario.Reports);
        }

        [Fact]
        public void LostPathStopsOwnedMovementBeforeFallingBack()
        {
            var scenario = new Scenario();
            int stopsSeenByFallback = -1;
            var root = new PrioritySelector(scenario.Create(), new Action(_ =>
            {
                stopsSeenByFallback = scenario.Stops;
                return RunStatus.Success;
            }));
            root.Start(null!);
            Assert.Equal(RunStatus.Running, root.Tick(null!));
            scenario.CanNavigate = (_, _) => false;
            Assert.Equal(RunStatus.Success, root.Tick(null!));
            Assert.Equal(1, stopsSeenByFallback);
        }

        [Fact]
        public void ExternalStopDoesNotCancelMovementOwnedByAnotherBranch()
        {
            var scenario = new Scenario();
            var behavior = scenario.Create();
            behavior.Start(null!);
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            behavior.Stop(null!);
            Assert.Equal(0, scenario.Stops);
        }

        [Fact]
        public void UnreachableDestinationRetriesAfterDelayInsteadOfSearchingEveryTick()
        {
            var scenario = new Scenario();
            int checks = 0;
            scenario.CanNavigate = (_, _) => { checks++; return false; };
            var behavior = scenario.Create();
            behavior.Start(null!);
            Assert.Equal(RunStatus.Failure, behavior.Tick(null!));
            Assert.Equal(24, checks);

            scenario.Now = 100;
            behavior.Start(null!);
            Assert.Equal(RunStatus.Failure, behavior.Tick(null!));
            Assert.Equal(24, checks);

            scenario.Now = 250;
            scenario.CanNavigate = (_, _) => { checks++; return true; };
            behavior.Start(null!);
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            Assert.Equal(25, checks);
            behavior.Stop(null!);
        }

        [Fact]
        public void StationaryMovementStopsRunningAndCanRetry()
        {
            var scenario = new Scenario();
            var behavior = scenario.Create();
            behavior.Start(null!);
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            scenario.Now = 4999;
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            scenario.Now = 5000;
            Assert.Equal(RunStatus.Failure, behavior.Tick(null!));
            Assert.Equal(1, scenario.Stops);

            scenario.Now = 5250;
            behavior.Start(null!);
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            behavior.Stop(null!);
            Assert.Equal(1, scenario.Stops);
        }

        [Fact]
        public void ProgressResetsTheStationaryTimeout()
        {
            var scenario = new Scenario();
            var behavior = scenario.Create();
            behavior.Start(null!);
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            scenario.Now = 4900;
            scenario.Position.X += 0.6f;
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            scenario.Now = 5100;
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            behavior.Stop(null!);
        }

        [Theory]
        [InlineData(MoveResult.Failed)]
        [InlineData(MoveResult.PathGenerationFailed)]
        [InlineData(MoveResult.ReachedDestination)]
        public void FailedOrAlreadyReachedMoveDoesNotLeaveBehaviorRunning(MoveResult result)
        {
            var scenario = new Scenario { MoveOutcome = result };
            var behavior = scenario.Create();
            behavior.Start(null!);
            Assert.Equal(RunStatus.Failure, behavior.Tick(null!));
            Assert.Equal(1, scenario.Moves);
        }

        [Fact]
        public void CastingInHazardRequestsStopAndMovesOnlyAfterCastEnds()
        {
            var scenario = new Scenario { Casting = true };
            var behavior = scenario.Create();
            behavior.Start(null!);
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            Assert.Equal(1, scenario.CastStopRequests);
            Assert.Equal(0, scenario.Moves);

            scenario.Now = 100;
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            Assert.Equal(1, scenario.CastStopRequests);
            scenario.Casting = false;
            scenario.Now = 200;
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            Assert.Equal(1, scenario.Moves);
            behavior.Stop(null!);
        }

        [Fact]
        public void UnreachableEscapeDoesNotInterruptCast()
        {
            var scenario = new Scenario { Casting = true, CanNavigate = (_, _) => false };
            var behavior = scenario.Create();
            behavior.Start(null!);
            Assert.Equal(RunStatus.Failure, behavior.Tick(null!));
            Assert.Equal(0, scenario.CastStopRequests);
            Assert.Equal(0, scenario.Moves);
        }

        [Fact]
        public void CastThatDoesNotStopEventuallyYieldsAndRetries()
        {
            var scenario = new Scenario { Casting = true };
            var behavior = scenario.Create();
            behavior.Start(null!);
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            scenario.Now = 5000;
            Assert.Equal(RunStatus.Failure, behavior.Tick(null!));
            Assert.Equal(0, scenario.Moves);
            scenario.Now = 5250;
            behavior.Start(null!);
            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            Assert.Equal(2, scenario.CastStopRequests);
            behavior.Stop(null!);
        }

        [Fact]
        public void CenteredHazardProducesFiniteDestination()
        {
            var scenario = new Scenario();
            scenario.Hazards[0] = scenario.Position;
            var behavior = scenario.Create();
            behavior.Start(null!);

            Assert.Equal(RunStatus.Running, behavior.Tick(null!));
            WoWPoint destination = scenario.Destination!.Value;
            Assert.True(float.IsFinite(destination.X) && float.IsFinite(destination.Y) && float.IsFinite(destination.Z));
            Assert.True(destination.Distance(scenario.Position) > scenario.Radius);
            behavior.Stop(null!);
        }

        [Fact]
        public void InvalidRadiusAndInvalidSnappedPointsFailWithoutMoving()
        {
            var scenario = new Scenario { Radius = float.NaN };
            var behavior = scenario.Create();
            behavior.Start(null!);
            Assert.Equal(RunStatus.Failure, behavior.Tick(null!));
            Assert.Equal(0, scenario.Moves);

            scenario.Radius = 8f;
            scenario.Snap = _ => new WoWPoint(float.NaN, 0f, 0f);
            behavior.Start(null!);
            Assert.Equal(RunStatus.Failure, behavior.Tick(null!));
            Assert.Equal(0, scenario.Moves);
        }
    }
}
