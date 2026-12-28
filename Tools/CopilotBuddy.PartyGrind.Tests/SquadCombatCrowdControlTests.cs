using System;
using System.IO;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    [Collection("DungeonBossManager")]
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
            string tempDir = Path.Combine(Path.GetTempPath(), "cb_cc_defaults_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var settings = new SquadSettings(Path.Combine(tempDir, "SquadSettings_Fresh.xml"));

                Assert.True(settings.EnableDungeonCc);
                Assert.True(settings.EnableDungeonCombatCc);
                Assert.Equal(2, settings.DungeonCombatCcActiveMobThreshold);
                Assert.Equal(1, SquadCombatCrowdControl.ResolveMaxActiveTargetsAllowed(settings.DungeonCombatCcActiveMobThreshold));
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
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

        [Fact]
        public void CrowdControlModeResolutionFollowsCoordinatorAuthorityAndLegacyNullFallback()
        {
            var followerSettings = new SquadSettings { IsCoordinator = false, EnableDungeonCc = true, EnableDungeonCombatCc = true, DungeonCombatCcActiveMobThreshold = 2 };
            var coordSettings = new SquadSettings { IsCoordinator = true, EnableDungeonCc = false, EnableDungeonCombatCc = true, DungeonCombatCcActiveMobThreshold = 4 };
            var disabledLeader = new SquadLeaderState { EnableDungeonCc = false, EnableDungeonCombatCc = true, DungeonCombatCcActiveMobThreshold = 5 };
            var combatOffLeader = new SquadLeaderState { EnableDungeonCc = true, EnableDungeonCombatCc = false, DungeonCombatCcActiveMobThreshold = 3 };
            var legacyLeader = new SquadLeaderState();

            Assert.False(SquadContext.ResolveDungeonCcEnabled(disabledLeader, followerSettings));
            Assert.False(SquadContext.ResolveDungeonCombatCcEnabled(disabledLeader, followerSettings));
            Assert.Equal(5, SquadContext.ResolveDungeonCombatCcThreshold(disabledLeader, followerSettings));

            Assert.True(SquadContext.ResolveDungeonCcEnabled(combatOffLeader, followerSettings));
            Assert.False(SquadContext.ResolveDungeonCombatCcEnabled(combatOffLeader, followerSettings));
            Assert.Equal(3, SquadContext.ResolveDungeonCombatCcThreshold(combatOffLeader, followerSettings));

            Assert.True(SquadContext.ResolveDungeonCcEnabled(legacyLeader, followerSettings));
            Assert.True(SquadContext.ResolveDungeonCombatCcEnabled(legacyLeader, followerSettings));
            Assert.Equal(2, SquadContext.ResolveDungeonCombatCcThreshold(legacyLeader, followerSettings));

            Assert.False(SquadContext.ResolveDungeonCcEnabled(combatOffLeader, coordSettings));
            Assert.False(SquadContext.ResolveDungeonCombatCcEnabled(combatOffLeader, coordSettings));
            Assert.Equal(4, SquadContext.ResolveDungeonCombatCcThreshold(combatOffLeader, coordSettings));
        }

        [Fact]
        public void ApplyLiveCcSettingsAndToggleUpdateActiveStateAndPersist()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "cb_cc_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            SquadSettings previousInstance = SquadSettings.Instance;
            try
            {
                string settingsPath = Path.Combine(tempDir, "SquadSettings_Test.xml");
                var settings = new SquadSettings(settingsPath)
                {
                    IsCoordinator = true,
                    EnableDungeonCc = true,
                    EnableDungeonCombatCc = true,
                    DungeonCombatCcActiveMobThreshold = 2
                };
                SquadSettings.Instance = settings;
                SquadContext.IsActive = true;
                SquadContext.ActiveSettings = settings;

                SquadContext.ApplyLiveCcSettings(enableDungeonCc: true, enableDungeonCombatCc: false, combatCcThreshold: 1);
                Assert.True(SquadContext.ActiveDungeonCcEnabled);
                Assert.False(SquadContext.ActiveDungeonCombatCcEnabled);
                Assert.Equal(2, SquadContext.ActiveDungeonCombatCcThreshold);

                SquadContext.ApplyLiveCcSettings(enableDungeonCc: true, enableDungeonCombatCc: true, combatCcThreshold: 25);
                Assert.Equal(10, SquadContext.ActiveDungeonCombatCcThreshold);

                bool toggledOff = SquadContext.ToggleDungeonCcMode();
                Assert.False(toggledOff);
                Assert.False(SquadContext.ActiveDungeonCcEnabled);
                Assert.False(SquadContext.ActiveDungeonCombatCcEnabled);
                Assert.False(SquadSettings.Instance.EnableDungeonCc);

                var reloaded = new SquadSettings(settingsPath);
                Assert.False(reloaded.EnableDungeonCc);

                bool toggledOn = SquadContext.ToggleDungeonCcMode();
                Assert.True(toggledOn);
                Assert.True(SquadContext.ActiveDungeonCcEnabled);
                Assert.True(SquadSettings.Instance.EnableDungeonCc);
            }
            finally
            {
                SquadSettings.Instance = previousInstance;
                SquadContext.Reset();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void LeaderStateJsonRoundTripsCcFieldsAndKeepsNullForLegacyPackets()
        {
            string envelopeJson = SquadJson.SerializeEnvelope(
                SquadMessageTypes.LeaderState,
                "Squad1",
                1L,
                new SquadLeaderState
                {
                    EnableDungeonCc = false,
                    EnableDungeonCombatCc = true,
                    DungeonCombatCcActiveMobThreshold = 4
                });
            SquadEnvelope? envelope = SquadJson.DeserializeEnvelope(envelopeJson);
            Assert.NotNull(envelope);
            SquadLeaderState? decoded = SquadJson.DeserializePayload<SquadLeaderState>(envelope!);
            Assert.NotNull(decoded);
            Assert.False(decoded!.EnableDungeonCc);
            Assert.True(decoded.EnableDungeonCombatCc);
            Assert.Equal(4, decoded.DungeonCombatCcActiveMobThreshold);

            string legacyJson = SquadJson.SerializeEnvelope(
                SquadMessageTypes.LeaderState,
                "Squad1",
                2L,
                new SquadLeaderState());
            SquadEnvelope? legacyEnvelope = SquadJson.DeserializeEnvelope(legacyJson);
            Assert.NotNull(legacyEnvelope);
            SquadLeaderState? legacyDecoded = SquadJson.DeserializePayload<SquadLeaderState>(legacyEnvelope!);
            Assert.NotNull(legacyDecoded);
            Assert.Null(legacyDecoded!.EnableDungeonCc);
            Assert.Null(legacyDecoded.EnableDungeonCombatCc);
            Assert.Null(legacyDecoded.DungeonCombatCcActiveMobThreshold);
        }
    }
}
