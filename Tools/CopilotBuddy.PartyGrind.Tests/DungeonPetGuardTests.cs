using CopilotBuddy.Bots.PartyGrind.Logic;
using CopilotBuddy.Bots.PartyGrind;
using Styx.WoWInternals;
using Styx.Logic.Combat;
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
        [InlineData("1", true)]
        [InlineData("0", false)]
        [InlineData("unknown", null)]
        [InlineData(null, null)]
        public void PassiveStatusRequiresNumericLuaResult(string? raw, bool? expected)
        {
            Assert.Equal(expected, SquadPetGuard.DecodePassiveState(raw));
        }

        [Fact]
        public void PetBarActionsUseTokensInsteadOfTreatingAutocastFlagAsSpellId()
        {
            var attack = WoWPetSpell.FromPetBar("PET_ACTION_ATTACK", 0, 2);
            Assert.Equal(WoWPetSpell.PetSpellType.Action, attack.SpellType);
            Assert.Equal(WoWPetSpell.PetAction.Attack, attack.Action);
            Assert.Equal(2, attack.ActionBarIndex);
            var passive = WoWPetSpell.FromPetBar("PET_MODE_PASSIVE", 0, 7);
            Assert.Equal(WoWPetSpell.PetSpellType.Stance, passive.SpellType);
            Assert.Equal(WoWPetSpell.PetStance.Passive, passive.Stance);
            Assert.Equal(WoWPetSpell.PetSpellType.Unknown, WoWPetSpell.FromPetBar("", 0, 0).SpellType);
            Assert.Equal(WoWPetSpell.PetSpellType.Unknown, WoWPetSpell.FromPetBar("unrecognized", 42, 0).SpellType);
        }

        [Theory]
        [InlineData(10UL, 10UL, 10UL, true)]
        [InlineData(0UL, 0UL, 0UL, false)]
        [InlineData(10UL, 11UL, 10UL, false)]
        [InlineData(10UL, 10UL, 11UL, false)]
        [InlineData(10UL, 10UL, 0UL, false)]
        public void PetAttackRequiresMatchingRequestedMemoryAndLuaTargets(ulong requested, ulong current, ulong lua, bool expected)
        {
            Assert.Equal(expected, WoWPetControl.IsVerifiedPetTarget(requested, current, lua));
        }

        [Theory]
        [InlineData(true, true, true, 12f, 30f, false, true)]
        [InlineData(false, true, true, 5f, 2f, false, false)]
        [InlineData(true, false, true, 5f, 2f, false, false)]
        [InlineData(true, true, false, 5f, 2f, false, false)]
        [InlineData(true, true, true, 12.1f, 2f, false, false)]
        [InlineData(true, true, true, 5f, 30.1f, false, false)]
        [InlineData(true, true, true, 5f, 2f, true, false)]
        public void TemporarySummonsRequireEngagedTargetNearTankAndNoIdleHostiles(
            bool valid, bool engaged, bool tankKnown, float tankDistance, float spawnDistance, bool idleNearby, bool expected)
        {
            Assert.Equal(expected, SquadPetGuard.IsSafeTemporarySummon(valid, engaged, tankKnown, tankDistance, spawnDistance, idleNearby));
        }

        [Theory]
        [InlineData(1000L, 0U, 1000L)]
        [InlineData(1000L, 2500U, 3500L)]
        [InlineData(1000L, 20000U, 9500L)]
        public void PullHoldStartsAtExpectedCastEnd(long start, uint castTime, long expected)
        {
            Assert.Equal(expected, SquadTankBridge.ExpectedPullCastEnd(start, castTime));
        }

        [Theory]
        [InlineData("Shadowfiend", 12f)]
        [InlineData("Army of the Dead", 25f)]
        public void TemporarySummonSafetyRadiusAccountsForSingleVsMultiSummons(string spell, float expected)
        {
            Assert.Equal(expected, SquadPetGuard.GetTemporarySummonSafetyRadius(spell));
        }

        [Fact]
        public void TemporarySummonSafetyRadius_UsesFifteenYardsForMirrorImageAndAlias()
        {
            Assert.Equal(15f, SquadPetGuard.GetTemporarySummonSafetyRadius("Mirror Image"));
            Assert.Equal(15f, SquadPetGuard.GetTemporarySummonSafetyRadius("Mirror"));
        }

        [Theory]
        [InlineData(5f, 12f, 10f, 0f, false)]
        [InlineData(50f, 0f, 10f, 0f, false)]
        [InlineData(5f, 2f, 10f, 0f, true)]
        public void TemporarySummonHostileCheckRespectsHeightSeparation(
            float idleX, float idleZ, float targetX, float targetZ, bool expectedBlocked)
        {
            var spawn = new Styx.Logic.Pathing.WoWPoint(0f, 0f, 0f);
            var target = new Styx.Logic.Pathing.WoWPoint(targetX, 0f, targetZ);
            var idle = new Styx.Logic.Pathing.WoWPoint(idleX, 0f, idleZ);
            Assert.Equal(expectedBlocked, SquadPetGuard.IsIdleHostileBlockingSummon(spawn, target, idle, 12f));
        }

        [Theory]
        [InlineData(10UL, 0UL, 0UL, 0UL, 0L, true)]
        [InlineData(10UL, 10UL, 0UL, 99UL, 100L, true)]
        [InlineData(10UL, 10UL, 0UL, 0UL, 500L, false)]
        [InlineData(10UL, 10UL, 55UL, 55UL, 300L, true)]
        [InlineData(10UL, 10UL, 0UL, 0UL, 2000L, true)]
        public void PetPulseBypassesTwoSecondThrottleOnTargetTransitionOrActiveChase(
            ulong petGuid, ulong lastPetGuid, ulong targetGuid, ulong lastTargetGuid, long elapsed, bool expected)
        {
            Assert.Equal(expected, SquadPetGuard.ShouldRunPetPulse(
                petGuid, lastPetGuid, targetGuid, lastTargetGuid, elapsed));
        }

        [Theory]
        [InlineData("Follow", true)]
        [InlineData("Passive", true)]
        [InlineData("Wait", true)]
        [InlineData("Dismiss Pet", true)]
        [InlineData("Attack", false)]
        [InlineData("Firebolt", false)]
        public void PetManagerPermitsWithdrawalActionsRegardlessOfTargetState(string action, bool expected)
        {
            Assert.Equal(expected, Styx.WoWInternals.WoWPetControl.IsControlOrWithdrawalAction(action));
        }

        [Theory]
        [InlineData(true, false, false, true, 4.0f, false)]
        [InlineData(true, true, false, true, 4.0f, true)]
        [InlineData(true, false, false, true, 9.5f, true)]
        [InlineData(true, false, true, true, 4.0f, true)]
        [InlineData(true, false, false, false, 4.0f, true)]
        [InlineData(true, false, false, null, 4.0f, true)]
        [InlineData(false, true, true, false, 15.0f, false)]
        public void PetFollowAvoidsIdleSpamWhenPassiveAndNearOwner(
            bool mustFollow, bool hasPetTarget, bool stateChanged, bool? passiveBefore, float distanceToOwner, bool expected)
        {
            Assert.Equal(expected, SquadPetGuard.ShouldIssuePetFollow(
                mustFollow, hasPetTarget, stateChanged, passiveBefore, distanceToOwner));
        }

        [Fact]
        public void PetObservedDiagnostic_SkipsSteadyCombatWhenStateAndModeUnchanged()
        {
            Assert.False(SquadPetGuard.ShouldLogObservedPetState(
                stateChanged: false, passiveBefore: true, cleaveSlot: 0, followIssued: false));
            Assert.True(SquadPetGuard.ShouldLogObservedPetState(
                stateChanged: true, passiveBefore: true, cleaveSlot: 0, followIssued: false));
            Assert.True(SquadPetGuard.ShouldLogObservedPetState(
                stateChanged: false, passiveBefore: false, cleaveSlot: 0, followIssued: false));
            Assert.True(SquadPetGuard.ShouldLogObservedPetState(
                stateChanged: false, passiveBefore: true, cleaveSlot: 3, followIssued: false));
            Assert.True(SquadPetGuard.ShouldLogObservedPetState(
                stateChanged: false, passiveBefore: true, cleaveSlot: 0, followIssued: true));
        }

        [Theory]
        [InlineData(Styx.Logic.Pathing.MoveResult.Failed, true, true)]
        [InlineData(Styx.Logic.Pathing.MoveResult.PathGenerationFailed, true, true)]
        [InlineData(Styx.Logic.Pathing.MoveResult.Moved, true, false)]
        [InlineData(Styx.Logic.Pathing.MoveResult.Failed, false, false)]
        public void ScopedMoveGuardMapsNavigationFailuresConsistently(
            Styx.Logic.Pathing.MoveResult moveResult, bool guardActive, bool expectedFailure)
        {
            Assert.Equal(expectedFailure, Styx.Logic.Pathing.Navigator.ShouldFailWithScopedMoveGuard(moveResult, guardActive));
        }

        [Fact]
        public void RangedPetRecallsToOwnerWhenTargetExceedsThirtyYards()
        {
            Assert.True(SquadPetGuard.ShouldRecallRangedPetToTarget(true, 10UL, 35.0f, 12.0f));
            Assert.False(SquadPetGuard.ShouldRecallRangedPetToTarget(true, 10UL, 30.0f, 12.0f));
            Assert.False(SquadPetGuard.ShouldRecallRangedPetToTarget(true, 10UL, 35.0f, 5.0f));
            Assert.False(SquadPetGuard.ShouldRecallRangedPetToTarget(true, 0UL, 45.0f, 15.0f));
            Assert.False(SquadPetGuard.ShouldRecallRangedPetToTarget(false, 10UL, 45.0f, 15.0f));
        }

        [Fact]
        public void TankLostFollowIsThrottledInCombatToAvoidSpam()
        {
            Assert.True(SquadPetGuard.ShouldThrottleTankLostFollow(false, true, true, 5000L, 4000L));
            Assert.False(SquadPetGuard.ShouldThrottleTankLostFollow(false, true, true, 6000L, 4000L));
            Assert.False(SquadPetGuard.ShouldThrottleTankLostFollow(false, true, true, 5000L, 0L));
            Assert.False(SquadPetGuard.ShouldThrottleTankLostFollow(true, true, true, 5000L, 4000L));
            Assert.False(SquadPetGuard.ShouldThrottleTankLostFollow(false, false, true, 5000L, 4000L));
            Assert.False(SquadPetGuard.ShouldThrottleTankLostFollow(false, true, false, 5000L, 4000L));
        }

        [Fact]
        public void AutonomousManaPet_RecognizesShadowfiendByEntryOrName()
        {
            Assert.True(SquadPetGuard.IsAutonomousManaPet(19668U, "Unknown"));
            Assert.True(SquadPetGuard.IsAutonomousManaPet(0U, "Shadowfiend"));
            Assert.False(SquadPetGuard.IsAutonomousManaPet(510U, "Water Elemental"));
            Assert.False(SquadPetGuard.IsAutonomousManaPet(17252U, "Haathun"));
        }

        [Fact]
        public void IdleBossClearance_RejectsMeleePetTargetsNearUnengagedBoss()
        {
            var stoutbeard = new[] { new Styx.Logic.Pathing.WoWPoint(422.45f, 185.43f, -35.02f) };
            Assert.True(SquadPetGuard.IsTargetNearIdleBoss(new Styx.Logic.Pathing.WoWPoint(409.74f, 179.31f, -35.02f), stoutbeard));
            Assert.False(SquadPetGuard.IsTargetNearIdleBoss(new Styx.Logic.Pathing.WoWPoint(404.34f, 181.39f, -35.02f), stoutbeard));
            Assert.False(SquadPetGuard.IsTargetNearIdleBoss(new Styx.Logic.Pathing.WoWPoint(422.45f, 185.43f, -20.0f), stoutbeard));
        }
    }
}
