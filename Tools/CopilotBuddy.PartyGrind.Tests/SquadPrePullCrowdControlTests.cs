using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class SquadPrePullCrowdControlTests
    {
        [Theory]
        [InlineData(WoWClass.Mage, "Polymorph", WoWCreatureType.Humanoid, true)]
        [InlineData(WoWClass.Mage, "Polymorph", WoWCreatureType.Beast, true)]
        [InlineData(WoWClass.Mage, "Polymorph", WoWCreatureType.Undead, false)]
        [InlineData(WoWClass.Druid, "Hibernate", WoWCreatureType.Beast, true)]
        [InlineData(WoWClass.Druid, "Hibernate", WoWCreatureType.Dragon, true)]
        [InlineData(WoWClass.Druid, "Hibernate", WoWCreatureType.Humanoid, false)]
        [InlineData(WoWClass.Warlock, "Banish", WoWCreatureType.Demon, true)]
        [InlineData(WoWClass.Warlock, "Banish", WoWCreatureType.Elemental, true)]
        [InlineData(WoWClass.Warlock, "Banish", WoWCreatureType.Beast, false)]
        [InlineData(WoWClass.Paladin, "Repentance", WoWCreatureType.Humanoid, true)]
        [InlineData(WoWClass.Paladin, "Repentance", WoWCreatureType.Demon, false)]
        [InlineData(WoWClass.Priest, "Shackle Undead", WoWCreatureType.Undead, true)]
        [InlineData(WoWClass.Priest, "Shackle Undead", WoWCreatureType.Humanoid, false)]
        [InlineData(WoWClass.Warrior, "Polymorph", WoWCreatureType.Humanoid, false)]
        public void OnlyUsesStableClassAndCreatureTypeCrowdControl(
            WoWClass actorClass, string spellName, WoWCreatureType creatureType, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.IsCompatibleTarget(actorClass, spellName, creatureType));
        }

        [Fact]
        public void CcCreatureTypeCheckIsDeferredUntilTheTargetIsWithinCastRange()
        {
            Assert.True(SquadPrePullCrowdControl.IsCompatibleTargetAtDistance(
                WoWClass.Mage, "Polymorph", WoWCreatureType.Unknown, 31f));
            Assert.False(SquadPrePullCrowdControl.IsCompatibleTargetAtDistance(
                WoWClass.Mage, "Polymorph", WoWCreatureType.Undead, 35f));
            Assert.False(SquadPrePullCrowdControl.IsCompatibleTargetAtDistance(
                WoWClass.Mage, "Polymorph", WoWCreatureType.Unknown, 30f));
            Assert.True(SquadPrePullCrowdControl.IsCompatibleTargetAtDistance(
                WoWClass.Mage, "Polymorph", WoWCreatureType.Humanoid, 30f));
            Assert.False(SquadPrePullCrowdControl.IsCompatibleTargetAtDistance(
                WoWClass.Warrior, "Polymorph", WoWCreatureType.Unknown, 31f));
        }

        [Theory]
        [InlineData(0f, 0f, 0f, 55f, 0f, 0f, true)]
        [InlineData(0f, 0f, 0f, 10f, 0f, 7f, false)]
        [InlineData(0f, 0f, 0f, 59f, 0f, 5f, true)]
        [InlineData(0f, 0f, 0f, 61f, 0f, 0f, false)]
        public void CcCandidatesMustBeApproachableAndOnTheSameLevel(
            float memberX, float memberY, float memberZ, float unitX, float unitY, float unitZ, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.IsCcTargetApproachable(
                new WoWPoint(memberX, memberY, memberZ), new WoWPoint(unitX, unitY, unitZ)));
        }

        [Fact]
        public void CcApproachSelectsOnlyTheCurrentPullPackAndStopsAtSpellStandoff()
        {
            Assert.True(SquadPrePullCrowdControl.IsCcTargetInPullPack(
                new WoWPoint(9f, 0f, 0f), new WoWPoint(0f, 0f, 0f)));
            Assert.True(SquadPrePullCrowdControl.IsCcTargetInPullPack(
                new WoWPoint(14f, 0f, 0f), new WoWPoint(0f, 0f, 0f)));
            Assert.False(SquadPrePullCrowdControl.IsCcTargetInPullPack(
                new WoWPoint(15f, 0f, 0f), new WoWPoint(0f, 0f, 0f)));
            Assert.True(SquadPrePullCrowdControl.IsCcTargetApproachable(
                new WoWPoint(0f, 0f, 0f), new WoWPoint(60f, 0f, 0f)));
            Assert.False(SquadPrePullCrowdControl.IsCcTargetApproachable(
                new WoWPoint(0f, 0f, 0f), new WoWPoint(61f, 0f, 0f)));

            WoWPoint step = SquadPrePullCrowdControl.GetCcApproachPoint(
                new WoWPoint(0f, 0f, 0f), new WoWPoint(40f, 0f, 0f), "Polymorph");
            Assert.Equal(28f, step.Distance(new WoWPoint(40f, 0f, 0f)), 2);
            Assert.True(step.X > 0f && step.X < 40f);
        }

        [Theory]
        [InlineData("Polymorph", 30f)]
        [InlineData("Hibernate", 30f)]
        [InlineData("Banish", 30f)]
        [InlineData("Shackle Undead", 30f)]
        [InlineData("Repentance", 20f)]
        [InlineData("Fear", 0f)]
        [InlineData("Entangling Roots", 0f)]
        public void CcAssignmentUsesStableSpellRange(string spellName, float expectedRange)
        {
            Assert.Equal(expectedRange, SquadPrePullCrowdControl.GetCcAssignmentRange(spellName));
        }

        [Theory]
        [InlineData(SquadRole.TankLeader, false)]
        [InlineData(SquadRole.DpsMelee, true)]
        [InlineData(SquadRole.DpsRanged, true)]
        [InlineData(SquadRole.Healer, true)]
        [InlineData(SquadRole.HybridOffHeal, true)]
        public void TankDoesNotTakeAnAssignmentAwayFromTheOtherCcCasters(SquadRole role, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.CanActAsPrePullCcCaster(role));
        }

        [Theory]
        [InlineData(false, 0UL, false)]
        [InlineData(true, 0UL, true)]
        [InlineData(true, 123UL, false)]
        public void ControlledPullSetupCombatDoesNotStartTheMainPull(bool isInCombat, ulong ccTargetGuid, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.CountsAsActiveCombat(isInCombat, ccTargetGuid));
        }

        [Theory]
        [InlineData(false, false, false, false, false, false)]
        [InlineData(true, false, false, false, false, true)]
        [InlineData(true, false, false, true, false, false)]
        [InlineData(true, true, false, true, false, true)]
        [InlineData(true, true, false, true, true, false)]
        [InlineData(true, true, true, true, false, false)]
        public void ActiveCcIsNotReleasedByBarrierTimeout(
            bool hasAssignments, bool anyControlled, bool allControlled,
            bool barrierExpired, bool hardBarrierExpired, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.ShouldHoldForPrePullAssignments(
                hasAssignments, anyControlled, allControlled, barrierExpired, hardBarrierExpired));
        }

        [Theory]
        [InlineData(1000L, 10999L, false)]
        [InlineData(1000L, 11000L, true)]
        [InlineData(1000L, 900L, false)]
        [InlineData(0L, 10000L, false)]
        public void PrePullMarkerBarrierHasBoundedFallback(long started, long now, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.HasPrePullBarrierExpired(started, now));
        }

        [Theory]
        [InlineData(1000L, 15999L, false)]
        [InlineData(1000L, 16000L, true)]
        public void PartialPrePullBarrierAlsoHasHardCeiling(long started, long now, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.HasPrePullHardBarrierExpired(started, now));
        }

        [Theory]
        [InlineData(true, true, SquadPhase.DungeonClearing, true, true)]
        [InlineData(true, true, SquadPhase.DungeonClearing, false, false)]
        [InlineData(true, false, SquadPhase.Grinding, true, false)]
        [InlineData(true, true, SquadPhase.Grinding, true, false)]
        [InlineData(false, true, SquadPhase.DungeonClearing, true, false)]
        [InlineData(true, true, null, true, false)]
        public void PrePullCcIsRestrictedToDungeonClearingMode(
            bool squadActive, bool dungeonModeActive, SquadPhase? phase, bool ccEnabled, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.IsFeatureActive(squadActive, dungeonModeActive, phase, ccEnabled));
        }

        [Theory]
        [InlineData(false, 1000L, 1000L, false, false, 1200L, "NotInProgress")]
        [InlineData(true, 1000L, 1000L, false, true, 1400L, "HoldDuringCastOrGrace")]
        [InlineData(true, 1000L, 1000L, false, false, 1400L, "HoldDuringCastOrGrace")]
        [InlineData(true, 1000L, 2500L, false, false, 3100L, "HoldDuringCastOrGrace")]
        [InlineData(true, 1000L, 2500L, true, false, 2600L, "Succeeded")]
        [InlineData(true, 1000L, 2500L, false, false, 3500L, "FailedOrTimedOut")]
        public void EvaluateLocalCastOutcomeHoldsDuringCastAndAuraGraceThenBacksOff(
            bool matchesTarget, long castStarted, long lastActive, bool crowdControlled,
            bool isCasting, long now, string expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.EvaluateLocalCastOutcome(
                matchesTarget, castStarted, lastActive, crowdControlled, isCasting, now).ToString());
        }

        [Theory]
        [InlineData(true, 1000L, 1000L, false, false, 1942L, 1500L, "HoldDuringCastOrGrace")]
        [InlineData(true, 1000L, 1000L, false, false, 3399L, 1500L, "HoldDuringCastOrGrace")]
        [InlineData(true, 1000L, 1000L, true, false, 2500L, 1500L, "Succeeded")]
        [InlineData(true, 1000L, 1000L, false, false, 3401L, 1500L, "FailedOrTimedOut")]
        public void EvaluateLocalCastOutcomeAccountsForLongSpellCastTime(
            bool matchesTarget, long castStarted, long lastActive, bool crowdControlled,
            bool isCasting, long now, long expectedCastMs, string expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.EvaluateLocalCastOutcome(
                matchesTarget, castStarted, lastActive, crowdControlled, isCasting, now, expectedCastMs).ToString());
        }

        [Fact]
        public void EvaluateLocalCastOutcomeFailsFastAndUsesShortRetryWhenCastNeverStarted()
        {
            Assert.Equal(
                SquadPrePullCrowdControl.LocalCcCastOutcome.HoldDuringCastOrGrace,
                SquadPrePullCrowdControl.EvaluateLocalCastOutcome(
                    true, 1000L, 1000L, false, false, 1500L, 1500L, castObservedActive: false));
            Assert.Equal(
                SquadPrePullCrowdControl.LocalCcCastOutcome.FailedOrTimedOut,
                SquadPrePullCrowdControl.EvaluateLocalCastOutcome(
                    true, 1000L, 1000L, false, false, 1700L, 1500L, castObservedActive: false));

            long unstartedStamp = SquadPrePullCrowdControl.ComputeRetryAttemptStamp(10_000L, castObservedActive: false);
            long observedStamp = SquadPrePullCrowdControl.ComputeRetryAttemptStamp(10_000L, castObservedActive: true);
            Assert.True(unstartedStamp < observedStamp);
            Assert.Equal(10_000L, observedStamp);
        }

        [Theory]
        [InlineData(0d, true)]
        [InlineData(1500d, true)]
        [InlineData(2000d, true)]
        [InlineData(2001d, false)]
        [InlineData(60000d, false)]
        public void CrowdControlCooldownReadinessRejectsLongCooldowns(double cooldownMs, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.IsCrowdControlCooldownReady(cooldownMs));
        }

        [Theory]
        [InlineData(false, true, false, 0UL, 0UL, true)]
        [InlineData(true, true, false, 100UL, 100UL, false)]
        [InlineData(true, true, true, 100UL, 100UL, true)]
        [InlineData(true, false, false, 200UL, 100UL, false)]
        [InlineData(true, false, false, 100UL, 100UL, true)]
        public void MarkerAuthorityRequiresLeaderRightsWhenInGroup(
            bool isInGroup, bool isCoordinator, bool localCanMark, ulong groupLeader, ulong coordinator, bool expected)
        {
            Assert.Equal(expected, SquadPrePullCrowdControl.ResolveMarkerAuthority(
                isInGroup, isCoordinator, localCanMark, groupLeader, coordinator));
        }

        [Fact]
        public void GetPrePullCcApproachDestination_ClosesInPastOuterStandoffOnlyWithoutSpellSight()
        {
            var fromOuter = new WoWPoint(118.89f, 83.35f, 104.87f);
            var targetOuter = new WoWPoint(103.61f, 59.15f, 108.97f);

            WoWPoint withLos = SquadPrePullCrowdControl.GetPrePullCcApproachDestination(
                fromOuter, targetOuter, "Polymorph", inLineOfSpellSight: true);
            Assert.Equal(28f, withLos.Distance(targetOuter), 2);

            WoWPoint withoutLos = SquadPrePullCrowdControl.GetPrePullCcApproachDestination(
                fromOuter, targetOuter, "Polymorph", inLineOfSpellSight: false);
            Assert.Equal(28f, withoutLos.Distance(targetOuter), 2);

            var fromInner = new WoWPoint(118.89f, 83.35f, 104.87f);
            var targetInner = new WoWPoint(111.59f, 61.40f, 109.01f);
            Assert.Equal(fromInner, SquadPrePullCrowdControl.GetPrePullCcApproachDestination(
                fromInner, targetInner, "Polymorph", inLineOfSpellSight: true));

            WoWPoint innerWithoutLos = SquadPrePullCrowdControl.GetPrePullCcApproachDestination(
                fromInner, targetInner, "Polymorph", inLineOfSpellSight: false);
            Assert.True(innerWithoutLos.Distance(targetInner) < fromInner.Distance(targetInner) - 5f);

            Assert.Equal(fromInner, SquadPrePullCrowdControl.GetPrePullCcApproachDestination(
                fromInner, targetInner, "Fear", inLineOfSpellSight: false));
        }

        [Fact]
        public void EvaluateMarkerSetLuaResult_DistinguishesMismatchConflictAndSuccess()
        {
            Assert.False(SquadPrePullCrowdControl.EvaluateMarkerSetLuaResult(-99, 7, out int mismatchObserved, out bool mismatchConflict));
            Assert.Equal(0, mismatchObserved);
            Assert.False(mismatchConflict);

            Assert.False(SquadPrePullCrowdControl.EvaluateMarkerSetLuaResult(-8, 7, out int conflictObserved, out bool conflictFlag));
            Assert.Equal(8, conflictObserved);
            Assert.True(conflictFlag);

            Assert.True(SquadPrePullCrowdControl.EvaluateMarkerSetLuaResult(100, 4, out int pendingObserved, out bool pendingConflict));
            Assert.Equal(4, pendingObserved);
            Assert.False(pendingConflict);

            Assert.True(SquadPrePullCrowdControl.EvaluateMarkerSetLuaResult(4, 4, out int confirmedObserved, out bool confirmedConflict));
            Assert.Equal(4, confirmedObserved);
            Assert.False(confirmedConflict);
        }

        [Fact]
        public void UpdatePendingMarkerWindow_DoesNotExtendAndClearsAfterTimeout()
        {
            ulong pendingGuid = 0UL;
            long pendingUntil = 0L;

            Assert.True(SquadPrePullCrowdControl.UpdatePendingMarkerWindow(100UL, 1000L, ref pendingGuid, ref pendingUntil, 600L));
            Assert.Equal(100UL, pendingGuid);
            Assert.Equal(1600L, pendingUntil);

            Assert.True(SquadPrePullCrowdControl.UpdatePendingMarkerWindow(100UL, 1400L, ref pendingGuid, ref pendingUntil, 600L));
            Assert.Equal(100UL, pendingGuid);
            Assert.Equal(1600L, pendingUntil);

            Assert.False(SquadPrePullCrowdControl.UpdatePendingMarkerWindow(100UL, 1600L, ref pendingGuid, ref pendingUntil, 600L));
            Assert.Equal(0UL, pendingGuid);
            Assert.Equal(0L, pendingUntil);
        }
    }
}
