using System;
using System.Collections.Generic;
using System.IO;
using Bots.DungeonBuddy.Avoidance;
using CopilotBuddy.Bots.PartyGrind;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Logic.BehaviorTree;
using Styx.Logic.Pathing;
using Styx.Logic.Relogin;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using CopilotBuddy.UI;
using Tripper.Tools.Math;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    [Collection("DungeonBossManager")]
    public sealed class ReloginAndLootRegressionTests : IDisposable
    {
        private readonly string _tempDir;

        public ReloginAndLootRegressionTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "ReloginAndLootTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { SquadContext.Reset(); } catch { }
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
            }
        }

        [Fact]
        public void ShouldFailAsRefusedLogin_DoesNotAbortAtTwoSecondsOrWhenUiHidden()
        {
            Assert.False(ReloginManager.ShouldFailAsRefusedLogin(
                sinceSubmitSeconds: 2.0,
                loginRejectSeconds: 20,
                unknownSinceSubmit: false,
                sawLoadingSinceSubmit: false,
                loginUiVisible: true,
                consecutiveVisibleLoginPolls: 2,
                dialogText: ""));

            Assert.False(ReloginManager.ShouldFailAsRefusedLogin(
                sinceSubmitSeconds: 10.0,
                loginRejectSeconds: 20,
                unknownSinceSubmit: false,
                sawLoadingSinceSubmit: false,
                loginUiVisible: false,
                consecutiveVisibleLoginPolls: 3,
                dialogText: ""));

            Assert.False(ReloginManager.ShouldFailAsRefusedLogin(
                sinceSubmitSeconds: 10.0,
                loginRejectSeconds: 20,
                unknownSinceSubmit: false,
                sawLoadingSinceSubmit: false,
                loginUiVisible: true,
                consecutiveVisibleLoginPolls: 1,
                dialogText: ""));
        }

        [Fact]
        public void ShouldFailAsRefusedLogin_RequiresGraceAndVisibleConfirmationOrRejectionDialog()
        {
            Assert.True(ReloginManager.ShouldFailAsRefusedLogin(
                sinceSubmitSeconds: 8.5,
                loginRejectSeconds: 20,
                unknownSinceSubmit: false,
                sawLoadingSinceSubmit: false,
                loginUiVisible: true,
                consecutiveVisibleLoginPolls: 2,
                dialogText: ""));

            Assert.False(ReloginManager.ShouldFailAsRefusedLogin(
                sinceSubmitSeconds: 8.5,
                loginRejectSeconds: 20,
                unknownSinceSubmit: false,
                sawLoadingSinceSubmit: true,
                loginUiVisible: true,
                consecutiveVisibleLoginPolls: 3,
                dialogText: ""));

            Assert.True(ReloginManager.ShouldFailAsRefusedLogin(
                sinceSubmitSeconds: 2.0,
                loginRejectSeconds: 20,
                unknownSinceSubmit: false,
                sawLoadingSinceSubmit: false,
                loginUiVisible: false,
                consecutiveVisibleLoginPolls: 0,
                dialogText: "The information you have entered is not valid."));

            Assert.False(ReloginManager.ShouldFailAsRefusedLogin(
                sinceSubmitSeconds: 2.0,
                loginRejectSeconds: 20,
                unknownSinceSubmit: false,
                sawLoadingSinceSubmit: false,
                loginUiVisible: true,
                consecutiveVisibleLoginPolls: 2,
                dialogText: "Disconnected from server."));
        }

        [Fact]
        public void ShouldWaitForRefusalObservation_PreservesGraceWindowAndSecondVisiblePoll()
        {
            Assert.True(ReloginManager.ShouldWaitForRefusalObservation(2.0, 20, false, false, true, 1));
            Assert.True(ReloginManager.ShouldWaitForRefusalObservation(6.0, 20, false, false, true, 2));
            Assert.True(ReloginManager.ShouldWaitForRefusalObservation(8.5, 20, false, false, true, 1));
            Assert.False(ReloginManager.ShouldWaitForRefusalObservation(8.5, 20, false, false, true, 2));
            Assert.False(ReloginManager.ShouldWaitForRefusalObservation(8.5, 20, false, false, false, 0));
            Assert.False(ReloginManager.ShouldWaitForRefusalObservation(2.0, 20, false, true, true, 1));
            Assert.False(ReloginManager.ShouldWaitForRefusalObservation(2.0, 20, true, false, true, 1));
            Assert.False(ReloginManager.ShouldWaitForRefusalObservation(20.0, 20, false, false, true, 1));

            for (int setting = 5; setting <= 8; setting++)
            {
                double grace = ReloginManager.GetLoginRejectGraceSeconds(setting);
                Assert.True(grace < setting);
                Assert.True(ReloginManager.ShouldFailAsRefusedLogin(
                    sinceSubmitSeconds: grace + 0.5,
                    loginRejectSeconds: setting,
                    unknownSinceSubmit: false,
                    sawLoadingSinceSubmit: false,
                    loginUiVisible: true,
                    consecutiveVisibleLoginPolls: 2,
                    dialogText: ""));
            }
        }

        [Fact]
        public void ReloginBlockedUiAndDialogHelpers_ClassifyAndBoundRetries()
        {
            Assert.True(ReloginManager.IsCredentialRejectionDialogText("This account has been closed."));
            Assert.True(ReloginManager.IsTransientConnectionDialogText("Unable to connect"));
            Assert.False(ReloginManager.IsCredentialRejectionDialogText("Unable to connect"));
            Assert.False(ReloginManager.IsTransientConnectionDialogText("Retrieving character list"));
            Assert.False(ReloginManager.IsTransientConnectionDialogText("Position in queue: 12"));
            Assert.False(ReloginManager.IsTransientConnectionDialogText("Establishing connection..."));

            Assert.True(ReloginManager.IsDismissibleErrorDialog("DISCONNECTED", "Disconnected from server.", "Okay"));
            Assert.True(ReloginManager.IsDismissibleErrorDialog("OKAY", "Unable to connect", "Okay"));
            Assert.True(ReloginManager.IsDismissibleErrorDialog("CONNECTION_HELP_HTML", "", "Help"));
            Assert.False(ReloginManager.IsDismissibleErrorDialog("CANCEL", "Authenticating...", "Cancel"));
            Assert.False(ReloginManager.IsDismissibleErrorDialog("QUEUED_WITH_FCM", "Realm is full", "Change Realm"));
            Assert.False(ReloginManager.IsDismissibleErrorDialog("OKAY", "The information you have entered is not valid.", "Okay"));
            Assert.False(ReloginManager.IsDismissibleErrorDialog("OKAY", "Establishing connection...", "Okay"));
            Assert.False(ReloginManager.IsDismissibleErrorDialog("CUSTOM_STATUS", "Please wait", "Cancel"));

            Assert.False(ReloginManager.ShouldStopForHiddenOrBlockedLogin(4, out bool show4));
            Assert.False(show4);
            Assert.False(ReloginManager.ShouldStopForHiddenOrBlockedLogin(5, out bool show5));
            Assert.True(show5);
            Assert.True(ReloginManager.ShouldStopForHiddenOrBlockedLogin(8, out bool show8));
            Assert.False(show8);
        }

        [Fact]
        public void ShouldSkipResumeForLiveBot_SkipsOnlySamePidWhenRunningOrPaused()
        {
            Assert.True(MainWindow.ShouldSkipResumeForLiveBot(TreeRootState.Running, sameProcessId: true));
            Assert.True(MainWindow.ShouldSkipResumeForLiveBot(TreeRootState.Starting, sameProcessId: true));
            Assert.True(MainWindow.ShouldSkipResumeForLiveBot(TreeRootState.Paused, sameProcessId: true));
            Assert.False(MainWindow.ShouldSkipResumeForLiveBot(TreeRootState.Stopping, sameProcessId: true));
            Assert.False(MainWindow.ShouldSkipResumeForLiveBot(TreeRootState.Stopped, sameProcessId: true));
            Assert.False(MainWindow.ShouldSkipResumeForLiveBot(TreeRootState.Running, sameProcessId: false));
            Assert.False(MainWindow.ShouldSkipResumeForLiveBot(TreeRootState.Stopping, sameProcessId: false));
        }

        [Fact]
        public void UpdateLootWindowPause_FreezesDuringResurrectionAndRespectsCapAndCombat()
        {
            long pausedAt = 0;
            long endsAt = 10_000;
            long pausedTotal = 0;

            Assert.True(SquadCoordinatorService.UpdateLootWindowPause(true, true, false, 4_000, ref pausedAt, ref endsAt, ref pausedTotal, 15_000));
            Assert.True(SquadCoordinatorService.UpdateLootWindowPause(true, true, false, 14_000, ref pausedAt, ref endsAt, ref pausedTotal, 15_000));
            Assert.False(SquadCoordinatorService.UpdateLootWindowPause(true, false, false, 14_000, ref pausedAt, ref endsAt, ref pausedTotal, 15_000));
            Assert.Equal(20_000, endsAt);
            Assert.Equal(10_000, pausedTotal);

            Assert.True(SquadCoordinatorService.UpdateLootWindowPause(true, true, false, 20_000, ref pausedAt, ref endsAt, ref pausedTotal, 15_000));
            Assert.False(SquadCoordinatorService.UpdateLootWindowPause(true, true, false, 26_000, ref pausedAt, ref endsAt, ref pausedTotal, 15_000));
            Assert.Equal(25_000, endsAt);
            Assert.Equal(15_000, pausedTotal);
            Assert.Equal(0, pausedAt);
            Assert.False(SquadCoordinatorService.UpdateLootWindowPause(true, true, true, 27_000, ref pausedAt, ref endsAt, ref pausedTotal, 15_000));
            Assert.Equal(0, pausedAt);
            Assert.Equal(0, pausedTotal);
        }

        [Fact]
        public void EvaluateTick_PreservesLootWindowAcrossWaitingResurrectionAndEntersLooting()
        {
            string settingsPath = Path.Combine(_tempDir, "SquadSettings_Loot.xml");
            var settings = new SquadSettings(settingsPath)
            {
                BotMode = SquadBotMode.Dungeon,
                TeamId = "T1",
                IsCoordinator = true,
                Role = SquadRole.TankLeader,
                DungeonLootMode = SquadDungeonLootMode.AllTrashAndBosses,
                MaxLootWindowSeconds = 6,
                WaitForPartyRessSeconds = 45,
                DisconnectGraceSeconds = 120,
                TriggerRestHealthPct = 55,
                TriggerRestManaPct = 35,
                ResumeRestHealthPct = 85,
                ResumeRestManaPct = 80
            };
            var coord = new SquadCoordinatorService();
            var profile = new SquadProfileSnapshot { MapId = 576 };
            var dungeon = new SquadDungeonSnapshot { ActiveDungeonId = 226, ActiveDungeonMapId = 576, HasRandomPartyMembers = false };

            SquadMemberState Tank(bool combat, bool rest = false) => new()
            {
                CharacterName = "Bedogie", Guid = 1, Class = WoWClass.Paladin, Role = SquadRole.TankLeader,
                Level = 80, MapId = 576, IsInsideDungeon = true, IsInCombat = combat, NeedsRest = rest,
                HealthPercent = 100f, PowerPercent = 100f
            };
            SquadConnectedMemberSnapshot Member(string name, ulong guid, SquadRole role, WoWClass cls, bool dead, bool combat, long t) => new()
            {
                CharacterName = name,
                IsConnected = true,
                LastReceivedUtcMs = t,
                Handshake = new SquadHandshake { CharacterName = name, Role = role, Class = cls, Level = 80 },
                LatestState = new SquadMemberState
                {
                    CharacterName = name, Guid = guid, Role = role, Class = cls, Level = 80, MapId = 576,
                    IsInsideDungeon = true, IsDead = dead, IsInCombat = combat, CanResurrect = cls == WoWClass.Priest,
                    HealthPercent = dead ? 0f : 100f, PowerPercent = 100f
                }
            };

            long t0 = 100_000L;
            coord.EvaluateTick(settings, Tank(true), new[]
            {
                Member("Ksionc", 2, SquadRole.Healer, WoWClass.Priest, false, true, t0),
                Member("Belmondo", 3, SquadRole.DpsRanged, WoWClass.Druid, true, false, t0)
            }, profile, 0, 0, 0, 0f, t0, resolveDungeon: _ => dungeon);

            var duringRes = coord.EvaluateTick(settings, Tank(false), new[]
            {
                Member("Ksionc", 2, SquadRole.Healer, WoWClass.Priest, false, false, t0 + 1_000),
                Member("Belmondo", 3, SquadRole.DpsRanged, WoWClass.Druid, true, false, t0 + 1_000)
            }, profile, 0, 0, 0, 0f, t0 + 1_000, resolveDungeon: _ => dungeon);
            Assert.Equal(SquadPhase.WaitingResurrection, duringRes.Phase);
            Assert.True(duringRes.IsLootWindowActive);

            var afterRes = coord.EvaluateTick(settings, Tank(false, rest: true), new[]
            {
                Member("Ksionc", 2, SquadRole.Healer, WoWClass.Priest, false, false, t0 + 16_000),
                Member("Belmondo", 3, SquadRole.DpsRanged, WoWClass.Druid, false, false, t0 + 16_000)
            }, profile, 0, 0, 0, 0f, t0 + 16_000, resolveDungeon: _ => dungeon);
            Assert.Equal(SquadPhase.Looting, afterRes.Phase);
            Assert.True(afterRes.IsLootWindowActive);
        }

        [Fact]
        public void EvaluateTick_DoesNotEnterProvisioningWhilePullCommitActive()
        {
            string settingsPath = Path.Combine(_tempDir, "SquadSettings_Prov.xml");
            var settings = new SquadSettings(settingsPath)
            {
                BotMode = SquadBotMode.Dungeon,
                TeamId = "T2",
                IsCoordinator = true,
                Role = SquadRole.TankLeader,
                EnableWarlockHealthstones = true,
                MaxLootWindowSeconds = 6,
                DisconnectGraceSeconds = 120
            };
            var coord = new SquadCoordinatorService();
            var profile = new SquadProfileSnapshot { MapId = 608 };
            var dungeon = new SquadDungeonSnapshot { ActiveDungeonId = 221, ActiveDungeonMapId = 608, HasRandomPartyMembers = false };
            long t0 = 200_000L;
            SquadContext.ActivePullCommitGuid = 999UL;
            SquadContext.ActivePullCommitUntilMs = t0 + 5_000L;

            var tankState = new SquadMemberState
            {
                CharacterName = "Bedogie", Guid = 1, Class = WoWClass.Paladin, Role = SquadRole.TankLeader,
                Level = 80, MapId = 608, IsInsideDungeon = true, WantsHealthstone = true, FreeBagSlots = 10,
                HealthPercent = 100f, PowerPercent = 100f
            };
            var warlockSnapshots = new[]
            {
                new SquadConnectedMemberSnapshot
                {
                    CharacterName = "Bedoes",
                    IsConnected = true,
                    LastReceivedUtcMs = t0,
                    Handshake = new SquadHandshake { CharacterName = "Bedoes", Role = SquadRole.DpsRanged, Class = WoWClass.Warlock, Level = 80 },
                    LatestState = new SquadMemberState
                    {
                        CharacterName = "Bedoes", Guid = 2, Role = SquadRole.DpsRanged, Class = WoWClass.Warlock,
                        Level = 80, MapId = 608, IsInsideDungeon = true, CanProvideHealthstone = true, HealthstoneMinReceiverLevel = 80,
                        FreeBagSlots = 10, HealthPercent = 100f, PowerPercent = 100f
                    }
                }
            };

            var state = coord.EvaluateTick(
                settings, tankState, warlockSnapshots,
                profile, 0, 0, 0, 0f, t0, resolveDungeon: _ => dungeon);

            Assert.NotEqual(SquadPhase.Provisioning, state.Phase);
            Assert.True(string.IsNullOrEmpty(state.ActiveProvisionerName));

            SquadContext.ActivePullCommitUntilMs = t0 - 1L;
            var afterCommit = coord.EvaluateTick(
                settings, tankState, warlockSnapshots,
                profile, 0, 0, 0, 0f, t0 + 100L, resolveDungeon: _ => dungeon);

            Assert.Equal(SquadPhase.Provisioning, afterCommit.Phase);
            Assert.Equal("Bedoes", afterCommit.ActiveProvisionerName);

            SquadContext.ActivePullCommitUntilMs = t0 + 10_000L;
            var secondTarget = new SquadConnectedMemberSnapshot
            {
                CharacterName = "Sentino",
                IsConnected = true,
                LastReceivedUtcMs = t0 + 200L,
                Handshake = new SquadHandshake { CharacterName = "Sentino", Role = SquadRole.DpsRanged, Class = WoWClass.Mage, Level = 80 },
                LatestState = new SquadMemberState
                {
                    CharacterName = "Sentino", Guid = 3, Role = SquadRole.DpsRanged, Class = WoWClass.Mage,
                    Level = 80, MapId = 608, IsInsideDungeon = true, WantsHealthstone = true,
                    FreeBagSlots = 10, HealthPercent = 100f, PowerPercent = 100f
                }
            };
            tankState.WantsHealthstone = false;
            var resolvedDuringCommit = coord.EvaluateTick(
                settings, tankState, new[] { warlockSnapshots[0], secondTarget },
                profile, 0, 0, 0, 0f, t0 + 200L, resolveDungeon: _ => dungeon);

            Assert.NotEqual(SquadPhase.Provisioning, resolvedDuringCommit.Phase);
            Assert.True(string.IsNullOrEmpty(resolvedDuringCommit.ActiveProvisionerName));
            Assert.True(string.IsNullOrEmpty(resolvedDuringCommit.ActiveTradeTargetName));
        }

        [Fact]
        public void PeelHoldAndRetreatCooldown_StabilizesWithoutPermanentSuppression()
        {
            Assert.True(PartyGrindBot.ShouldHoldPeelNearTank(true, 14f, 1_000, 3_500));
            Assert.False(PartyGrindBot.ShouldHoldPeelNearTank(true, 14f, 1_000, 4_000));
            Assert.False(PartyGrindBot.ShouldHoldPeelNearTank(true, 17f, 1_000, 2_000));
            Assert.False(PartyGrindBot.ShouldHoldPeelNearTank(false, 10f, 1_000, 2_000));

            Assert.True(PartyGrindBot.ShouldSuppressNonUrgentCloseRetreat(false, 1_000, 2_000));
            Assert.False(PartyGrindBot.ShouldSuppressNonUrgentCloseRetreat(false, 1_000, 2_500));
            Assert.True(PartyGrindBot.ShouldSuppressNonUrgentCloseRetreat(true, 0, 5_000));
        }

        [Fact]
        public void GhostEntranceValidation_RejectsZeroZOnHighMapAndProtectsDistantScriptEntrance()
        {
            Assert.False(PartyGrindBot.IsUsableGhostEntrancePoint(
                new WoWPoint(5689.5f, 498.0f, 0.0f), new WoWPoint(5749.8f, 585.8f, 649.7f)));
            Assert.True(PartyGrindBot.IsUsableGhostEntrancePoint(
                new WoWPoint(5676.4f, 481.7f, 652.3f), new WoWPoint(5749.8f, 585.8f, 649.7f)));
            Assert.True(PartyGrindBot.IsUsableGhostEntrancePoint(
                new WoWPoint(100f, 100f, 0.0f), new WoWPoint(120f, 120f, 5.0f)));

            Assert.False(PartyGrindBot.ShouldRejectGhostSourceOnApproachFailure("death-script", true, false, 133.1f, 0, stallElapsedMs: 10_000L));
            Assert.True(PartyGrindBot.ShouldRejectGhostSourceOnApproachFailure("death-script", true, false, 133.1f, 0, stallElapsedMs: 30_000L));
            Assert.True(PartyGrindBot.ShouldRejectGhostSourceOnApproachFailure("death-script", true, false, 10.0f, 0));
            Assert.True(PartyGrindBot.ShouldRejectGhostSourceOnApproachFailure("death-script", false, true, 133.1f, 3, 3));
            Assert.True(PartyGrindBot.ShouldRejectGhostSourceOnApproachFailure("ghost-entrance", true, false, 133.1f, 0));
        }

        [Fact]
        public void FilterAndDeduplicateAvoidsForPath_DropsFarAndDuplicateCirclesKeepsLargerRadius()
        {
            Avoid Make(float x, float y, float z, float r)
            {
                var info = new AvoidInfo(_ => true, () => new WoWPoint(x, y, z), () => r);
                var avoid = new AvoidLocation(info);
                avoid.vmethod_0();
                return avoid;
            }

            var far = Make(242.25f, -226.15f, -8.25f, 1.5f);
            var dup1 = Make(337.05f, -294.75f, -14.26f, 1.5f);
            var dup2 = Make(337.06f, -294.74f, -14.26f, 1.5f);
            var larger = Make(337.06f, -294.75f, -14.26f, 2.5f);
            var other = Make(343.12f, -297.93f, -14.09f, 1.5f);

            var filtered = Helpers.FilterAndDeduplicateAvoidsForPath(
                new[] { far, dup1, dup2, larger, other },
                new[] { new Vector3(342.07f, -292.64f, -14.09f), new Vector3(344.69f, -298.30f, -13.95f) },
                new Vector3(342.07f, -292.64f, -14.09f),
                new Vector3(344.69f, -298.30f, -13.95f));

            Assert.Equal(2, filtered.Count);
            Assert.Contains(larger, filtered);
            Assert.Contains(other, filtered);
            Assert.DoesNotContain(far, filtered);

            var allDeduped = Helpers.FilterAndDeduplicateAvoidsForPath(
                new[] { far, dup1, dup2, larger, other },
                new[] { new Vector3(342.07f, -292.64f, -14.09f), new Vector3(344.69f, -298.30f, -13.95f) },
                new Vector3(342.07f, -292.64f, -14.09f),
                new Vector3(344.69f, -298.30f, -13.95f),
                applyBounds: false);

            Assert.Equal(3, allDeduped.Count);
            Assert.Contains(far, allDeduped);
            Assert.Contains(larger, allDeduped);
            Assert.Contains(other, allDeduped);

            var circleA = Make(100f, 100f, 10f, 1.0f);
            var circleB = Make(100f, 100.24f, 10f, 1.09f);
            var nonContained = Helpers.FilterAndDeduplicateAvoidsForPath(
                new[] { circleA, circleB },
                new[] { new Vector3(100f, 100f, 10f) },
                new Vector3(100f, 100f, 10f),
                new Vector3(100f, 102f, 10f));
            Assert.Equal(2, nonContained.Count);
            Assert.Contains(circleA, nonContained);
            Assert.Contains(circleB, nonContained);
        }
    }
}
