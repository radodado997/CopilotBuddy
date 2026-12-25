using Bots.DungeonBuddy.Helpers;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx;
using Styx.Logic.Pathing;
using Styx.WoWInternals.WoWObjects;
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

            Assert.Equal(2.8f, ScriptHelpers.GetGameObjectCollisionRadius(192518U));
            Assert.Equal(2.8f, ScriptHelpers.GetGameObjectCollisionRadius(192519U));
            Assert.Equal(2.8f, ScriptHelpers.GetGameObjectCollisionRadius(192520U));
            Assert.Equal(new WoWPoint(7.2f, 20f, 5f),
                ScriptHelpers.ComputeGameObjectApproachDestination(192518U, center, from));
        }

        [Fact]
        public void ClearAreaStallFallback_RequiresMoreThanSixtySecondsWithoutCombat()
        {
            Assert.False(ScriptHelpers.ShouldForceClearAreaForStall(1000L, 61000L, isInCombat: false));
            Assert.True(ScriptHelpers.ShouldForceClearAreaForStall(1000L, 61001L, isInCombat: false));
            Assert.False(ScriptHelpers.ShouldForceClearAreaForStall(1000L, 61001L, isInCombat: true));
            Assert.False(ScriptHelpers.ShouldForceClearAreaForStall(0L, 61001L, isInCombat: false));
        }

        [Fact]
        public void NexusSphereInteractionTracker_UsesThreeUnconfirmedAttemptsPerGuid()
        {
            var tracker = new ScriptHelpers.NexusSphereInteractionTracker();
            var unchanged = new ScriptHelpers.NexusSphereProgressSnapshot(
                true, WoWGameObjectState.Ready, GameObjectFlags.None, 0U, 0U);
            const ulong firstGuid = 101UL;
            const ulong secondGuid = 202UL;

            Assert.True(tracker.TryBeginAttempt(firstGuid, unchanged, nowMs: 1000L));
            Assert.True(tracker.TryBeginAttempt(secondGuid, unchanged, nowMs: 1000L));
            Assert.Equal(1, tracker.GetState(firstGuid).AttemptCount);
            Assert.Equal(1, tracker.GetState(secondGuid).AttemptCount);

            long nowMs = 1000L;
            for (int attempt = 2; attempt <= ScriptHelpers.MaxNexusSphereInteractAttempts; attempt++)
            {
                tracker.Observe(firstGuid, unchanged, nowMs + ScriptHelpers.NexusSphereInteractRetryDelayMs - 1L);
                Assert.False(tracker.GetState(firstGuid).IsConfirmed);
                Assert.False(tracker.GetState(firstGuid).IsSkippedUnconfirmed);

                nowMs += ScriptHelpers.NexusSphereInteractRetryDelayMs;
                tracker.Observe(firstGuid, unchanged, nowMs);
                Assert.False(tracker.GetState(firstGuid).IsConfirmed);
                Assert.True(tracker.TryBeginAttempt(firstGuid, unchanged, nowMs));
                Assert.Equal(attempt, tracker.GetState(firstGuid).AttemptCount);
            }

            tracker.Observe(firstGuid, unchanged, nowMs + ScriptHelpers.NexusSphereInteractRetryDelayMs - 1L);
            Assert.False(tracker.GetState(firstGuid).IsSkippedUnconfirmed);
            tracker.Observe(firstGuid, unchanged, nowMs + ScriptHelpers.NexusSphereInteractRetryDelayMs);

            Assert.Equal(ScriptHelpers.MaxNexusSphereInteractAttempts, tracker.GetState(firstGuid).AttemptCount);
            Assert.True(tracker.GetState(firstGuid).IsSkippedUnconfirmed);
            Assert.False(tracker.GetState(firstGuid).IsConfirmed);
            Assert.False(tracker.TryBeginAttempt(firstGuid, unchanged, nowMs + 2L * ScriptHelpers.NexusSphereInteractRetryDelayMs));

            Assert.Equal(1, tracker.GetState(secondGuid).AttemptCount);
            Assert.False(tracker.GetState(secondGuid).IsSkippedUnconfirmed);
        }

        [Fact]
        public void NexusSphereInteractionTracker_ConfirmsOnlyObservableProgress()
        {
            var tracker = new ScriptHelpers.NexusSphereInteractionTracker();
            const ulong guid = 303UL;
            var before = new ScriptHelpers.NexusSphereProgressSnapshot(
                true, WoWGameObjectState.Ready, GameObjectFlags.None, 0U, 1U);
            var unchanged = before;
            var after = new ScriptHelpers.NexusSphereProgressSnapshot(
                true, WoWGameObjectState.Active, GameObjectFlags.Triggered, 0U, 2U);

            Assert.True(tracker.TryBeginAttempt(guid, before, nowMs: 5000L));
            tracker.Observe(guid, unchanged, nowMs: 5001L);
            Assert.False(tracker.GetState(guid).IsConfirmed);
            Assert.True(tracker.GetState(guid).IsAwaitingOutcome);

            tracker.Observe(guid, after, nowMs: 5100L);
            Assert.True(tracker.GetState(guid).IsConfirmed);
            Assert.False(tracker.GetState(guid).IsSkippedUnconfirmed);
            Assert.False(tracker.TryBeginAttempt(guid, after, nowMs: 8000L));

            const ulong despawnedGuid = 304UL;
            Assert.True(tracker.TryBeginAttempt(despawnedGuid, before, nowMs: 9000L));
            tracker.Observe(despawnedGuid, null, nowMs: 9001L);
            Assert.True(tracker.GetState(despawnedGuid).IsConfirmed);
        }

        [Fact]
        public void NexusSphereInteractionTracker_ResetStartsFreshAttemptBudget()
        {
            var tracker = new ScriptHelpers.NexusSphereInteractionTracker();
            const ulong guid = 404UL;
            var snapshot = new ScriptHelpers.NexusSphereProgressSnapshot(
                true, WoWGameObjectState.Ready, GameObjectFlags.None, 0U, 1U);

            Assert.True(tracker.TryBeginAttempt(guid, snapshot, nowMs: 1000L));
            tracker.Reset();

            Assert.Equal(0, tracker.GetState(guid).AttemptCount);
            Assert.True(tracker.TryBeginAttempt(guid, snapshot, nowMs: 2000L));
            Assert.Equal(1, tracker.GetState(guid).AttemptCount);
        }

        [Fact]
        public void NexusCrystallineFrayerExclusion_IsLimitedToNexusAndEntry26793()
        {
            Assert.True(SquadTankBridge.IsExcludedNexusFrayer(576U, 26793U));
            Assert.False(SquadTankBridge.IsExcludedNexusFrayer(576U, 26794U));
            Assert.False(SquadTankBridge.IsExcludedNexusFrayer(574U, 26793U));

            Assert.False(SquadTankBridge.IsIdleHostileUnit(
                isValid: true,
                isDead: false,
                inCombat: false,
                attackable: true,
                isFriendly: false,
                isPlayer: false,
                isPet: false,
                isCritter: false,
                isNonCombatPet: false,
                hasControllingPlayer: false,
                targetingSquad: false,
                guid: 1UL,
                excludedGuid: 0UL,
                secondaryExcludedGuid: 0UL,
                dungeonMode: true,
                mapId: 576U,
                entry: 26793U,
                isHorde: false,
                npcFlags: default,
                myReaction: WoWUnitReaction.Hostile));
        }

        [Fact]
        public void NexusSphereInteraction_SuppressesDungeonAdvanceOnlyInNexus()
        {
            Assert.True(ScriptHelpers.ShouldSuppressDungeonAdvanceForNexusSphere(576U, interactionActive: true));
            Assert.False(ScriptHelpers.ShouldSuppressDungeonAdvanceForNexusSphere(574U, interactionActive: true));
            Assert.False(ScriptHelpers.ShouldSuppressDungeonAdvanceForNexusSphere(576U, interactionActive: false));
        }
    }
}
