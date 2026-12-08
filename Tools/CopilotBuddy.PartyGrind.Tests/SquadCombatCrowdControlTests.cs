using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx.PartyGrind;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class SquadCombatCrowdControlTests
    {
        [Theory]
        [InlineData(0, 2, 1)]
        [InlineData(1, 2, 1)]
        [InlineData(2, 2, 1)]
        [InlineData(3, 3, 2)]
        [InlineData(4, 4, 3)]
        public void ThresholdClampsAtTwoAndLeavesThresholdMinusOneTargetsActive(
            int configuredThreshold, int expectedThreshold, int expectedMaxActive)
        {
            Assert.Equal(expectedThreshold, SquadCombatCrowdControl.ResolveActiveMobThreshold(configuredThreshold));
            Assert.Equal(expectedMaxActive, SquadCombatCrowdControl.ResolveMaxActiveTargetsAllowed(configuredThreshold));
        }

        [Fact]
        public void DefaultSettingsEnableAggressiveTwoPlusCombatCc()
        {
            var settings = new SquadSettings();

            Assert.True(settings.EnableDungeonCombatCc);
            Assert.Equal(2, settings.DungeonCombatCcActiveMobThreshold);
            Assert.Equal(1, SquadCombatCrowdControl.ResolveMaxActiveTargetsAllowed(settings.DungeonCombatCcActiveMobThreshold));
        }

        [Theory]
        [InlineData(true, true, true, 2, true)]
        [InlineData(false, true, true, 2, false)]
        [InlineData(true, false, true, 2, false)]
        [InlineData(true, true, false, 2, false)]
        [InlineData(true, true, true, 3, true)]
        public void FeatureRequiresSquadDungeonModeAndEnabledSetting(
            bool squadActive, bool dungeonModeActive, bool enableCombatCc, int threshold, bool expected)
        {
            Assert.Equal(expected, SquadCombatCrowdControl.IsFeatureActive(
                squadActive, dungeonModeActive, enableCombatCc, threshold));
        }

        [Theory]
        [InlineData(0, 2, 0)]
        [InlineData(1, 2, 0)]
        [InlineData(2, 2, 1)]
        [InlineData(3, 2, 2)]
        [InlineData(4, 2, 3)]
        [InlineData(0, 3, 0)]
        [InlineData(1, 3, 0)]
        [InlineData(2, 3, 0)]
        [InlineData(3, 3, 1)]
        [InlineData(4, 3, 2)]
        public void ExcessCcCountScalesCleanlyForTwoPlusAndThreePlusThresholds(
            int activeEngagedCount, int configuredThreshold, int expectedExcessCc)
        {
            Assert.Equal(expectedExcessCc, SquadCombatCrowdControl.ComputeExcessCcCount(activeEngagedCount, configuredThreshold));
        }

        [Theory]
        [InlineData("Polymorph", true)]
        [InlineData("Hibernate", true)]
        [InlineData("Repentance", true)]
        [InlineData("Shackle Undead", true)]
        [InlineData("Banish", false)]
        public void DamageBreakableClassificationRecognizesBanishAsDotSafe(string spellName, bool expectedBreakable)
        {
            Assert.Equal(expectedBreakable, SquadCombatCrowdControl.DoesDamageBreakCrowdControl(spellName));
        }

        [Theory]
        [InlineData(200UL, 100UL, true, false, false, true, false, "Polymorph", true)]
        [InlineData(100UL, 100UL, true, false, false, true, false, "Polymorph", false)]
        [InlineData(200UL, 100UL, true, true, false, true, false, "Polymorph", false)]
        [InlineData(200UL, 100UL, true, false, true, true, false, "Polymorph", false)]
        [InlineData(200UL, 100UL, true, false, false, false, false, "Polymorph", false)]
        [InlineData(200UL, 100UL, false, false, false, true, false, "Polymorph", false)]
        [InlineData(200UL, 100UL, true, false, false, true, true, "Polymorph", false)]
        [InlineData(200UL, 100UL, true, false, false, true, true, "Hibernate", false)]
        [InlineData(200UL, 100UL, true, false, false, true, true, "Banish", true)]
        public void CandidateEligibilityProtectsFocusBossesExistingCcAndDottedBreakableTargets(
            ulong unitGuid,
            ulong focusGuid,
            bool isAliveAttackableHostile,
            bool isBoss,
            bool isCrowdControlled,
            bool isEngagedWithSquad,
            bool hasActiveDamagingDot,
            string spellName,
            bool expected)
        {
            Assert.Equal(expected, SquadCombatCrowdControl.IsCandidateEligibleForCombatCc(
                unitGuid,
                focusGuid,
                isAliveAttackableHostile,
                isBoss,
                isCrowdControlled,
                isEngagedWithSquad,
                hasActiveDamagingDot,
                spellName));
        }

        [Fact]
        public void CombatCcUsesDedicatedClearanceAndRevertsToMeleeApproachAfterFailedOpener()
        {
            Assert.Equal(SquadTankBridge.PrePullCcApproachClearance, SquadTankBridge.GetTankMoveClearance("combat-cc"));
            Assert.Equal(
                SquadTankBridge.DungeonPullAction.Approach,
                SquadTankBridge.EvaluateDungeonPullStep(
                    targetInRange: true,
                    inLineOfSpellSight: false,
                    hasRecentCast: false,
                    elapsedSinceCastMs: long.MaxValue,
                    losErrorAfterCast: false,
                    pullFailureCount: 1,
                    distanceToTarget: 20f));
        }

        [Fact]
        public void BossEncounterGateDisablesExcessCombatCcAndHealerCannotCastCombatCc()
        {
            Assert.False(SquadCombatCrowdControl.CanActAsCombatCcCaster(SquadRole.TankLeader));
            Assert.False(SquadCombatCrowdControl.CanActAsCombatCcCaster(SquadRole.Healer));
            Assert.True(SquadCombatCrowdControl.CanActAsCombatCcCaster(SquadRole.DpsRanged));
            Assert.True(SquadCombatCrowdControl.CanActAsCombatCcCaster(SquadRole.DpsMelee));
            Assert.True(SquadCombatCrowdControl.CanActAsCombatCcCaster(SquadRole.HybridOffHeal));
            Assert.True(SquadPrePullCrowdControl.CanActAsPrePullCcCaster(SquadRole.Healer));

            Assert.Equal(5, SquadCombatCrowdControl.ComputeEffectiveExcessCcCount(6, 2, bossEncounterActive: false));
            Assert.Equal(0, SquadCombatCrowdControl.ComputeEffectiveExcessCcCount(6, 2, bossEncounterActive: true));
        }

        [Fact]
        public void DungeonBossCatalogRecognizesSubSkullInstanceBosses()
        {
            Assert.True(SquadDungeonService.IsKnownBoss(unitIsBoss: false, entry: 23953U, knownInDungeonProfileOrManager: false));
            Assert.True(SquadDungeonService.IsKnownBoss(unitIsBoss: false, entry: 23954U, knownInDungeonProfileOrManager: false));
            Assert.True(SquadDungeonService.IsKnownBoss(unitIsBoss: false, entry: 24079U, knownInDungeonProfileOrManager: true));
            Assert.True(SquadDungeonService.IsKnownBoss(unitIsBoss: true, entry: 999999U, knownInDungeonProfileOrManager: false));
            Assert.False(SquadDungeonService.IsKnownBoss(unitIsBoss: false, entry: 31146U, knownInDungeonProfileOrManager: false));
        }
    }
}
