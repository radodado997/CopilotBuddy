using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CopilotBuddy.Bots.PartyGrind;
using CopilotBuddy.Bots.PartyGrind.Forms;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    [Collection("DungeonBossManager")]
    public sealed class SquadDungeonModeTests : IDisposable
    {
        public SquadDungeonModeTests()
        {
            SquadContext.Reset();
        }

        public void Dispose()
        {
            SquadContext.Reset();
            global::Bots.DungeonBuddy.BossManager.Reset();
            global::Bots.DungeonBuddy.Helpers.ScriptHelpers.RestoreMovement();
            SquadTankBridge.ClearXevozzTankMoveActive();
        }

        private sealed class ObjectBehaviorTestDungeon : global::Bots.DungeonBuddy.Dungeon
        {
            public override uint DungeonId => 999991U;
            public override string Name => "Object behavior test";
            public int AvoidanceFactories;
            public int MechanismFactories;

            [global::Bots.DungeonBuddy.Attributes.ObjectHandler(700001)]
            [global::Bots.DungeonBuddy.Attributes.ObjectHandler(700002)]
            public TreeSharp.Composite Avoidance()
            {
                AvoidanceFactories++;
                return new TreeSharp.PrioritySelector(new global::Bots.DungeonBuddy.Helpers.RunAwayFromBadBehavior(
                    _ => true, () => 5f, () => WoWPoint.Zero, () => Array.Empty<WoWPoint>(), point => point,
                    _ => true, (_, _) => true, _ => MoveResult.Moved, () => { }, (_, _, _, _) => { }));
            }

            [global::Bots.DungeonBuddy.Attributes.ObjectHandler(700003)]
            public TreeSharp.Composite Mechanism()
            {
                MechanismFactories++;
                return new TreeSharp.Action(_ => TreeSharp.RunStatus.Success);
            }
        }

        [Fact]
        public void PartyGrindObjectBehaviorSplitsPureAvoidanceOnceAndResetsItsEntries()
        {
            var previous = global::Bots.DungeonBuddy.DungeonManager.CurrentDungeon;
            var dungeon = new ObjectBehaviorTestDungeon();
            try
            {
                global::Bots.DungeonBuddy.DungeonManager.CurrentDungeon = dungeon;
                var avoidance = Assert.IsType<TreeSharp.PrioritySelector>(
                    global::Bots.DungeonBuddy.DungeonManager.CurrentObjectAvoidanceHandlersBehavior);
                var mechanisms = Assert.IsType<TreeSharp.PrioritySelector>(
                    global::Bots.DungeonBuddy.DungeonManager.CurrentPartyGrindObjectHandlersBehavior);
                Assert.Single(avoidance.Children);
                Assert.Single(mechanisms.Children);
                Assert.Equal(1, dungeon.AvoidanceFactories);
                Assert.Equal(1, dungeon.MechanismFactories);
                Assert.True(global::Bots.DungeonBuddy.DungeonManager.IsObjectAvoidanceEntry(700001));
                Assert.True(global::Bots.DungeonBuddy.DungeonManager.IsObjectAvoidanceEntry(700002));
                Assert.False(global::Bots.DungeonBuddy.DungeonManager.IsObjectAvoidanceEntry(700003));

                var all = Assert.IsType<TreeSharp.PrioritySelector>(
                    global::Bots.DungeonBuddy.DungeonManager.CurrentObjectHandlersBehavior);
                Assert.Equal(2, all.Children.Count);
                Assert.Equal(2, dungeon.AvoidanceFactories);
                Assert.Equal(2, dungeon.MechanismFactories);

                global::Bots.DungeonBuddy.DungeonManager.CurrentDungeon = null;
                Assert.False(global::Bots.DungeonBuddy.DungeonManager.IsObjectAvoidanceEntry(700001));
            }
            finally
            {
                global::Bots.DungeonBuddy.DungeonManager.CurrentDungeon = previous;
            }
        }

        private static SquadSettings CreateDungeonSettings(
            SquadDungeonEntryMode entryMode = SquadDungeonEntryMode.LfgRandomNormal)
        {
            return new SquadSettings
            {
                BotMode = SquadBotMode.Dungeon,
                DungeonEntryMode = entryMode,
                DungeonLootMode = SquadDungeonLootMode.BossesOnly,
                KillOptionalBosses = false,
                AllowPartialSquadLfg = true,
                MaxInstancesPerHour = 5,
                Role = SquadRole.TankLeader,
                IsCoordinator = true,
                CoordinatorName = "TankA",
                ExpectedMemberNamesCsv = "TankA,HealB,DpsC,DpsD,DpsE",
                SyncTownRuns = true
            };
        }

        private static SquadMemberState MakeMemberState(
            string name,
            ulong guid,
            SquadRole role,
            WoWClass wowClass,
            int level,
            bool insideDungeon = false,
            bool isDead = false,
            bool canRes = false,
            bool proposalPending = false)
        {
            return new SquadMemberState
            {
                CharacterName = name,
                Guid = guid,
                Role = role,
                Class = wowClass,
                Level = level,
                HealthPercent = isDead ? 0f : 100f,
                PowerPercent = 100f,
                PowerType = WoWPowerType.Mana,
                FreeBagSlots = 20,
                LowestDurabilityPct = 100f,
                MapId = insideDungeon ? 36U : 0U,
                IsInsideDungeon = insideDungeon,
                HasDungeonTelemetry = true,
                IsDead = isDead,
                CanResurrect = canRes,
                LfgProposalPending = proposalPending
            };
        }

        private static SquadConnectedMemberSnapshot WrapClient(SquadMemberState state, long receivedUtcMs = 10_000L, bool isConnected = true)
        {
            return new SquadConnectedMemberSnapshot
            {
                CharacterName = state.CharacterName,
                IsConnected = isConnected,
                LastReceivedUtcMs = receivedUtcMs,
                Handshake = new SquadHandshake
                {
                    CharacterName = state.CharacterName,
                    Guid = state.Guid,
                    Role = state.Role,
                    Class = state.Class,
                    Level = state.Level
                },
                LatestState = state
            };
        }

        [Fact]
        public void DungeonCoordinator_TransitionsFromQueueing_ToClearing_ToCompleteExit()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings(SquadDungeonEntryMode.LfgRandomNormal);
            var leader = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Warrior, 20, insideDungeon: false);
            var heal = WrapClient(MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, 19, insideDungeon: false, proposalPending: true));
            var dps = WrapClient(MakeMemberState("DpsC", 3UL, SquadRole.DpsMelee, WoWClass.Rogue, 20, insideDungeon: false));

            var snapOutside = new SquadDungeonSnapshot
            {
                IsInsideDungeon = false,
                ActiveDungeonId = 258U,
                LfgMode = "queued"
            };

            var queueingState = coord.EvaluateTick(
                settings, leader, new[] { heal, dps }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 10_000L,
                dungeon: snapOutside);

            Assert.Equal(SquadBotMode.Dungeon, queueingState.BotMode);
            Assert.Equal(SquadPhase.DungeonQueueing, queueingState.Phase);
            Assert.True(queueingState.AcceptLfgProposalOrder);
            Assert.False(queueingState.LevelCapReached);

            leader.IsInsideDungeon = true;
            leader.MapId = 36U;
            heal.LatestState!.IsInsideDungeon = true;
            heal.LatestState.MapId = 36U;
            heal.LatestState.LfgProposalPending = false;
            dps.LatestState!.IsInsideDungeon = true;
            dps.LatestState.MapId = 36U;

            var snapInside = new SquadDungeonSnapshot
            {
                IsInsideDungeon = true,
                ActiveDungeonId = 6U,
                ActiveDungeonMapId = 36U,
                ActiveDungeonName = "The Deadmines",
                CurrentBossEntry = 644U,
                CurrentBossName = "Rhahk'Zor",
                KilledBossCount = 0,
                TotalBossCount = 5,
                IsDungeonComplete = false,
                EffectiveTankGuid = 1UL
            };

            var clearingState = coord.EvaluateTick(
                settings, leader, new[] { heal, dps }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 12_000L,
                dungeon: snapInside);

            Assert.Equal(SquadPhase.DungeonClearing, clearingState.Phase);
            Assert.Equal("The Deadmines", clearingState.ActiveDungeonName);
            Assert.Equal("Rhahk'Zor", clearingState.CurrentBossName);
            Assert.Equal(5, clearingState.TotalBossCount);
            Assert.True(SquadTankBridge.CanInitiatePull(clearingState, settings.MaxPullGatherDistance));

            snapInside.KilledBossCount = 5;
            snapInside.IsDungeonComplete = true;

            var exitState = coord.EvaluateTick(
                settings, leader, new[] { heal, dps }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 30_000L,
                dungeon: snapInside);

            Assert.Equal(SquadPhase.DungeonCompleteExit, exitState.Phase);
            Assert.True(exitState.TeleportOutOrder);
            Assert.Equal(SquadDungeonResetPhase.Exiting, exitState.DungeonResetPhase);
            Assert.True(exitState.SuspendAutoInvite);

            leader.IsInsideDungeon = false;
            leader.MapId = 0U;
            var leaderOutside = coord.EvaluateTick(
                settings, leader, new[] { heal, dps }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 31_000L,
                dungeon: snapOutside);
            Assert.Equal(SquadPhase.DungeonCompleteExit, leaderOutside.Phase);
            Assert.True(leaderOutside.TeleportOutOrder);
            Assert.Equal(SquadDungeonResetPhase.Exiting, leaderOutside.DungeonResetPhase);

            heal.LatestState!.IsInsideDungeon = false;
            dps.LatestState!.IsInsideDungeon = false;
            var staleOutside = coord.EvaluateTick(
                settings, leader, new[] { heal, dps }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 31_500L,
                dungeon: snapOutside);
            Assert.Equal(SquadDungeonResetPhase.Exiting, staleOutside.DungeonResetPhase);

            heal = WrapClient(heal.LatestState, 32_000L);
            dps = WrapClient(dps.LatestState, 32_000L);
            snapOutside.IsInPartyOrRaid = true;
            var disbandingState = coord.EvaluateTick(
                settings, leader, new[] { heal, dps }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 32_000L,
                dungeon: snapOutside);
            Assert.Equal(SquadPhase.DungeonQueueing, disbandingState.Phase);
            Assert.False(disbandingState.TeleportOutOrder);
            Assert.Equal(SquadDungeonResetPhase.Disbanding, disbandingState.DungeonResetPhase);
            Assert.True(disbandingState.SuspendAutoInvite);

            snapOutside.IsInPartyOrRaid = false;
            snapOutside.AllExpectedMembersInParty = false;
            var resettingState = coord.EvaluateTick(
                settings, leader, new[] { heal, dps }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 33_000L,
                dungeon: snapOutside,
                instanceResetGeneration: 0);
            Assert.Equal(SquadDungeonResetPhase.Resetting, resettingState.DungeonResetPhase);
            Assert.True(resettingState.SuspendAutoInvite);

            var reinvitingState = coord.EvaluateTick(
                settings, leader, new[] { heal, dps }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 34_000L,
                dungeon: snapOutside,
                instanceResetGeneration: 1);
            Assert.Equal(SquadDungeonResetPhase.Reinviting, reinvitingState.DungeonResetPhase);
            Assert.False(reinvitingState.SuspendAutoInvite);

            snapOutside.AllExpectedMembersInParty = true;
            var idleAgain = coord.EvaluateTick(
                settings, leader, new[] { heal, dps }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 35_000L,
                dungeon: snapOutside,
                instanceResetGeneration: 1);
            Assert.Equal(SquadDungeonResetPhase.Idle, idleAgain.DungeonResetPhase);
            Assert.Equal(SquadPhase.DungeonQueueing, idleAgain.Phase);
            Assert.False(idleAgain.SuspendAutoInvite);
        }

        [Fact]
        public void WalkInPortalFarm_TracksHourlyResetLimit_AndEntersLockoutWait()
        {
            var dungeonService = new SquadDungeonService();
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings(SquadDungeonEntryMode.WalkInPortalFarm);
            settings.MaxInstancesPerHour = 5;

            long baseTime = 100_000L;
            for (int i = 0; i < 5; i++)
            {
                long t = baseTime + i * 60_000L;
                Assert.Equal(0, dungeonService.GetLockoutRemainingSeconds(t, settings.MaxInstancesPerHour));
                dungeonService.RecordInstanceReset(t);
            }

            long checkTime = baseTime + 300_000L;
            Assert.Equal(5, dungeonService.GetHourlyResetCount(checkTime));
            int remainingSec = dungeonService.GetLockoutRemainingSeconds(checkTime, settings.MaxInstancesPerHour);
            Assert.True(remainingSec > 3200 && remainingSec <= 3600);

            var leader = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Warrior, 30, insideDungeon: false);
            var walkInSnap = new SquadDungeonSnapshot
            {
                IsInsideDungeon = false,
                ActiveDungeonId = 163U,
                ActiveDungeonName = "Scarlet Monastery - Graveyard",
                PortalX = 2915f,
                PortalY = -802f,
                PortalZ = 160f
            };

            var lockoutState = coord.EvaluateTick(
                settings, leader, Array.Empty<SquadConnectedMemberSnapshot>(), new SquadProfileSnapshot(),
                0, 0, 0, 0f, checkTime,
                dungeon: walkInSnap,
                instanceResetGeneration: dungeonService.InstanceResetGeneration,
                hourlyInstancesRunCount: dungeonService.GetHourlyResetCount(checkTime),
                lockoutRemainingSeconds: remainingSec);

            Assert.Equal(SquadPhase.DungeonLockoutWait, lockoutState.Phase);
            Assert.Equal(5, lockoutState.HourlyInstancesRunCount);
            Assert.Equal(remainingSec, lockoutState.LockoutRemainingSeconds);

            long expiredTime = baseTime + 3_600_001L;
            Assert.Equal(0, dungeonService.GetLockoutRemainingSeconds(expiredTime, settings.MaxInstancesPerHour));

            var travelState = coord.EvaluateTick(
                settings, leader, Array.Empty<SquadConnectedMemberSnapshot>(), new SquadProfileSnapshot(),
                0, 0, 0, 0f, expiredTime,
                dungeon: walkInSnap,
                instanceResetGeneration: dungeonService.InstanceResetGeneration,
                hourlyInstancesRunCount: dungeonService.GetHourlyResetCount(expiredTime),
                lockoutRemainingSeconds: 0);

            Assert.Equal(SquadPhase.DungeonTravelToPortal, travelState.Phase);
            Assert.False(travelState.TeleportOutOrder);
        }

        [Fact]
        public void BracketResolver_PicksMatchingDungeonBySquadMinLevel_AndHonorsExplicitIds()
        {
            var candidates = new[]
            {
                new DungeonBracketEntry(4U, 13, 18, allianceFriendly: false, hordeFriendly: true),
                new DungeonBracketEntry(6U, 16, 22, allianceFriendly: true, hordeFriendly: false),
                new DungeonBracketEntry(163U, 31, 36, allianceFriendly: true, hordeFriendly: true),
                new DungeonBracketEntry(202U, 68, 72, allianceFriendly: true, hordeFriendly: true),
                new DungeonBracketEntry(207U, 77, 80, allianceFriendly: true, hordeFriendly: true)
            };

            var settings = CreateDungeonSettings(SquadDungeonEntryMode.WalkInPortalFarm);
            settings.SelectedDungeonIdsCsv = string.Empty;

            uint autoClassic = SquadDungeonService.ResolveTargetDungeonId(
                settings,
                effectiveSquadMinLevel: 32,
                isAlliance: true,
                playlistOverride: candidates);
            Assert.Equal(163U, autoClassic);

            uint factionFiltered = SquadDungeonService.ResolveTargetDungeonId(
                settings,
                effectiveSquadMinLevel: 17,
                isAlliance: true,
                playlistOverride: candidates);
            Assert.Equal(6U, factionFiltered);

            settings.SelectedDungeonIdsCsv = "6,163";
            uint explicitDeadmines = SquadDungeonService.ResolveTargetDungeonId(
                settings,
                effectiveSquadMinLevel: 18,
                isAlliance: true,
                playlistOverride: candidates);
            Assert.Equal(6U, explicitDeadmines);

            settings.SelectedDungeonIdsCsv = "207";
            uint wotlkPick = SquadDungeonService.ResolveTargetDungeonId(
                settings,
                effectiveSquadMinLevel: 80,
                isAlliance: false,
                playlistOverride: candidates);
            Assert.Equal(207U, wotlkPick);
        }

        [Fact]
        public void PartialSquadWithPugs_DetectsRandomMembers_DelegatesPugTank_AndDisablesProvisioning()
        {
            var squadGuids = new HashSet<ulong> { 10UL, 11UL, 12UL };
            var partyMembers = new (ulong Guid, bool IsTankRoleAssigned, bool IsAlive)[]
            {
                (10UL, false, true),
                (11UL, false, true),
                (12UL, false, true),
                (99UL, true, true),
                (100UL, false, true)
            };

            var (hasRandoms, effectiveTank) = SquadDungeonService.EvaluatePartyComposition(
                coordinatorGuid: 10UL,
                coordinatorRole: SquadRole.DpsMelee,
                squadBotGuids: squadGuids,
                inGamePartyMembers: partyMembers);

            Assert.True(hasRandoms);
            Assert.Equal(99UL, effectiveTank);

            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings(SquadDungeonEntryMode.LfgRandomNormal);

            var leader = MakeMemberState("TankA", 10UL, SquadRole.TankLeader, WoWClass.Mage, 30, insideDungeon: true);
            leader.CanProvideMageDrink = true;
            var healer = WrapClient(MakeMemberState("HealB", 11UL, SquadRole.Healer, WoWClass.Priest, 30, insideDungeon: true));
            healer.LatestState!.DrinkCount = 0;
            healer.LatestState.WantsDrink = true;

            var snapWithPug = new SquadDungeonSnapshot
            {
                IsInsideDungeon = true,
                ActiveDungeonId = 163U,
                ActiveDungeonMapId = 189U,
                EffectiveTankGuid = 99UL
            };

            var squadOnly = coord.EvaluateTick(
                settings, leader, new[] { healer }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 10_000L,
                dungeon: snapWithPug);
            Assert.Equal("TankA", squadOnly.ActiveProvisionerName);

            snapWithPug.HasRandomPartyMembers = true;
            var state = coord.EvaluateTick(
                settings, leader, new[] { healer }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 20_000L,
                dungeon: snapWithPug);

            Assert.True(state.HasRandomPartyMembers);
            Assert.Equal(99UL, state.EffectiveTankGuid);
            Assert.Equal(SquadPhase.DungeonClearing, state.Phase);
            Assert.Empty(state.ActiveProvisionerName);
            Assert.Empty(state.ActiveTradeTargetName);

            snapWithPug.HasRandomPartyMembers = false;
            var resumed = coord.EvaluateTick(
                settings, leader, new[] { healer }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 21_000L,
                dungeon: snapWithPug);
            Assert.Equal("TankA", resumed.ActiveProvisionerName);
        }

        [Fact]
        public void Coordinator_ResolvesDungeonAndPortalForTheEvaluatedMinimumLevel()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings(SquadDungeonEntryMode.WalkInPortalFarm);
            var leader = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Warrior, 20);
            var healer = WrapClient(MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, 18));
            var decision = coord.EvaluateTick(
                settings, leader, new[] { healer }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 10_000L,
                resolveDungeon: level => new SquadDungeonSnapshot
                {
                    ActiveDungeonId = level == 18 ? 8U : 6U,
                    PortalX = level == 18 ? 180f : 200f
                });

            Assert.Equal(18, decision.EffectiveSquadMinLevel);
            Assert.Equal(8U, decision.ActiveDungeonId);
            Assert.Equal(180f, decision.DungeonPortalX);
        }

        [Fact]
        public void CompletedRun_RequiresFreshOutsideTelemetryFromTheSameParticipant()
        {
            var member = MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, 20);
            member.MapId = 1U;
            Assert.False(SquadDungeonService.HasFreshExitEvidence(2UL, Array.Empty<SquadConnectedMemberSnapshot>(), 10_000L, 12_000L));
            Assert.False(SquadDungeonService.HasFreshExitEvidence(2UL, new[] { WrapClient(member, 9_999L) }, 10_000L, 12_000L));
            Assert.True(SquadDungeonService.HasFreshExitEvidence(2UL, new[] { WrapClient(member, 11_000L) }, 10_000L, 12_000L));
            Assert.False(SquadDungeonService.HasFreshExitEvidence(2UL, new[] { WrapClient(member, 11_000L) }, 10_000L, 18_000L));
            member.HasDungeonTelemetry = false;
            Assert.False(SquadDungeonService.HasFreshExitEvidence(2UL, new[] { WrapClient(member, 11_000L) }, 10_000L, 12_000L));
            member.HasDungeonTelemetry = true;
            member.IsInsideDungeon = true;
            Assert.False(SquadDungeonService.HasFreshExitEvidence(2UL, new[] { WrapClient(member, 11_500L) }, 10_000L, 12_000L));

            member.IsInsideDungeon = false;
            var pingRefreshedPreCompletionSample = new SquadConnectedMemberSnapshot
            {
                CharacterName = member.CharacterName,
                SlotIndex = 0,
                Handshake = new SquadHandshake { CharacterName = member.CharacterName, Guid = member.Guid, Class = member.Class, Role = member.Role, Level = member.Level },
                LatestState = member,
                LastReceivedUtcMs = 11_500L,
                LastStateReceivedUtcMs = 9_500L,
                IsConnected = true
            };
            Assert.False(SquadDungeonService.HasFreshExitEvidence(2UL, new[] { pingRefreshedPreCompletionSample }, 10_000L, 12_000L));
        }

        [Fact]
        public void PartyComposition_FallsBackToLivingConfiguredTankInsteadOfCoordinator()
        {
            var party = new[] { (1UL, false, true), (2UL, true, false), (3UL, false, true) };
            var bots = new[] { 1UL, 3UL };

            Assert.Equal((true, 3UL), SquadDungeonService.EvaluatePartyComposition(bots, party, new[] { 3UL }));
            Assert.Equal((true, 0UL), SquadDungeonService.EvaluatePartyComposition(bots, party, new[] { 2UL }));
        }

        [Fact]
        public void DungeonPosition_RejectsBreadcrumbWhoseFinalOffsetIsTooCloseToFocus()
        {
            var focus = new WoWPoint(50f, 50f, 5f);
            var tank = new WoWPoint(50f, 55f, 5f);
            var crumbs = new[] { new SquadBreadcrumb { X = 56f, Y = 55f, Z = 5f, MapId = 36U } };

            var position = SquadFormationService.ComputeDungeonStandoffPosition(tank, 0f, focus, crumbs, 36U, 16f, 0, 1);

            Assert.True(position.Distance(focus) >= 16f);
            Assert.True(position.Y > tank.Y);
        }

        [Fact]
        public void DungeonDeathRecovery_WaitsForLivingHealerOnSingleDeath_AndCorpseRunsOnFullWipe()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings();

            var leaderAlive = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Warrior, 25, insideDungeon: true, isDead: false);
            var healerAlive = WrapClient(MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, 25, insideDungeon: true, isDead: false, canRes: true));
            var dpsDead = WrapClient(MakeMemberState("DpsC", 3UL, SquadRole.DpsMelee, WoWClass.Rogue, 25, insideDungeon: true, isDead: true));

            var snap = new SquadDungeonSnapshot { IsInsideDungeon = true, ActiveDungeonId = 6U, ActiveDungeonMapId = 36U };

            var singleDeath = coord.EvaluateTick(
                settings, leaderAlive, new[] { healerAlive, dpsDead }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 10_000L,
                dungeon: snap);
            Assert.Equal(SquadPhase.WaitingResurrection, singleDeath.Phase);

            var leaderDead = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Warrior, 25, insideDungeon: false, isDead: true);
            healerAlive.LatestState!.IsDead = true;
            healerAlive.LatestState.HealthPercent = 0f;

            var fullWipe = coord.EvaluateTick(
                settings, leaderDead, new[] { healerAlive, dpsDead }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 12_000L,
                dungeon: snap);
            Assert.Equal(SquadPhase.CorpseRun, fullWipe.Phase);
        }

        [Fact]
        public void IndoorDungeonFormation_StaysCompactAndProjectsAlongBreadcrumbs()
        {
            var breadcrumbs = new List<SquadBreadcrumb>
            {
                new() { X = 100f, Y = 0f, Z = 5f, MapId = 36U, Sequence = 1, RouteGeneration = 1 },
                new() { X = 110f, Y = 0f, Z = 5f, MapId = 36U, Sequence = 2, RouteGeneration = 1 },
                new() { X = 120f, Y = 0f, Z = 5f, MapId = 36U, Sequence = 3, RouteGeneration = 1 }
            };

            var tankPos = new WoWPoint(125f, 0f, 5f);
            var bossPos = new WoWPoint(132f, 0f, 5f);

            WoWPoint back0 = SquadFormationService.ComputeDungeonStandoffPosition(
                tankPos, 0f, bossPos, breadcrumbs, 36U, 16f, 0, 2);
            WoWPoint back1 = SquadFormationService.ComputeDungeonStandoffPosition(
                tankPos, 0f, bossPos, breadcrumbs, 36U, 16f, 1, 2);

            Assert.True(back0.X < tankPos.X);
            Assert.True(MathF.Abs(back0.Y) <= 2.0f);
            Assert.True(back0.Distance(back1) >= 2.5f);

            var leader = new SquadLeaderState
            {
                X = 125f,
                Y = 0f,
                Z = 5f,
                Facing = 0f,
                MapId = 36U,
                LeaderGuid = 1UL,
                Breadcrumbs = breadcrumbs
            };

            WoWPoint follow0 = SquadFormationService.ComputeDungeonFollowPosition(new WoWPoint(118f, 0f, 5f), leader, 0);
            WoWPoint follow2 = SquadFormationService.ComputeDungeonFollowPosition(new WoWPoint(118f, 0f, 5f), leader, 2);
            Assert.True(follow0.Distance(new WoWPoint(125f, 0f, 5f)) < 5.0f);
            Assert.True(follow2.Distance(new WoWPoint(125f, 0f, 5f)) < 10.0f);
            Assert.True(MathF.Abs(follow2.Y) <= 1.2f);
        }

        [Fact]
        public void LauncherScript_DungeonMode_EmitsDungeonFlagsWithoutRequiringProfilePath()
        {
            string script = PartyGrindConfigWindow.BuildLauncherScript(
                clientCount: 5,
                teamId: "DungeonSquad",
                port: 45880,
                profilePath: string.Empty,
                characterNames: new[] { "WarTank", "PriestHeal", "RogueA", "MageB", "LockC" },
                roleNames: new[] { "TankLeader", "Healer", "DpsMelee", "DpsRanged", "DpsRanged" },
                botMode: SquadBotMode.Dungeon,
                dungeonEntryMode: SquadDungeonEntryMode.WalkInPortalFarm,
                dungeonIdsCsv: "6,163");

            Assert.Contains("-squadmode=Dungeon", script);
            Assert.Contains("-dungeonentry=WalkInPortalFarm", script);
            Assert.Contains("-dungeonids=\"6,163\"", script);
            Assert.DoesNotContain("-loadprofile=", script);
        }

        [Fact]
        public void BossReadinessManaPercent_ClampsBetween45And100()
        {
            var lowTrigger = CreateDungeonSettings();
            lowTrigger.TriggerRestManaPct = 15;
            Assert.Equal(45, SquadDungeonService.GetBossReadinessManaPercent(lowTrigger));

            var midTrigger = CreateDungeonSettings();
            midTrigger.TriggerRestManaPct = 60;
            Assert.Equal(75, SquadDungeonService.GetBossReadinessManaPercent(midTrigger));

            var highTrigger = CreateDungeonSettings();
            highTrigger.TriggerRestManaPct = 95;
            Assert.Equal(100, SquadDungeonService.GetBossReadinessManaPercent(highTrigger));
        }

        [Fact]
        public void HealthstoneProvisioning_ProceedsInDungeonEvenWithRandomPartyMembers()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings(SquadDungeonEntryMode.LfgRandomNormal);
            settings.EnableWarlockHealthstones = true;

            var warlockLeader = MakeMemberState("TankA", 10UL, SquadRole.TankLeader, WoWClass.Warlock, 30, insideDungeon: true);
            warlockLeader.CanProvideHealthstone = true;
            warlockLeader.HealthstoneMinReceiverLevel = 15;

            var healer = WrapClient(MakeMemberState("HealB", 11UL, SquadRole.Healer, WoWClass.Priest, 30, insideDungeon: true));
            healer.LatestState!.WantsHealthstone = true;
            healer.LatestState.FreeBagSlots = 5;

            var snapWithPug = new SquadDungeonSnapshot
            {
                IsInsideDungeon = true,
                ActiveDungeonId = 163U,
                ActiveDungeonMapId = 189U,
                HasRandomPartyMembers = true,
                EffectiveTankGuid = 99UL
            };

            var state = coord.EvaluateTick(
                settings, warlockLeader, new[] { healer }, new SquadProfileSnapshot(), 0, 0, 0, 0f, 10_000L,
                dungeon: snapWithPug);

            Assert.Equal("TankA", state.ActiveProvisionerName);
            Assert.Equal("HealB", state.ActiveTradeTargetName);
            Assert.Equal(SquadPhase.Provisioning, state.Phase);
        }

        [Fact]
        public void ShutdownRuntime_ReleasesScriptMovementBlocks_WhilePreservingUserDisable()
        {
            global::Bots.DungeonBuddy.Helpers.ScriptHelpers.RestoreMovement();
            var initialMover = Navigator.PlayerMover;

            global::Bots.DungeonBuddy.Helpers.ScriptHelpers.DisableMovement(() => true);
            Assert.False(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.MovementEnabled);

            var dungeonService = new SquadDungeonService();
            dungeonService.ShutdownRuntime();
            Assert.True(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.MovementEnabled);
            Assert.Same(initialMover, Navigator.PlayerMover);

            global::Bots.DungeonBuddy.Helpers.ScriptHelpers.DisableUserMovement();
            Assert.False(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.MovementEnabled);

            dungeonService.ShutdownRuntime();
            Assert.False(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.MovementEnabled);

            global::Bots.DungeonBuddy.Helpers.ScriptHelpers.RestoreMovement();
            Assert.True(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.MovementEnabled);
        }

        [Fact]
        public void RunParticipantsOutside_RequiresFreshConnectedExitEvidenceForEveryParticipant()
        {
            ulong[] participants = [1UL, 2UL, 3UL];
            var heal = MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, 30);
            heal.MapId = 1U;
            var dps = MakeMemberState("DpsC", 3UL, SquadRole.DpsMelee, WoWClass.Rogue, 30, insideDungeon: true);
            var staleOutside = WrapClient(heal, 59_000L, isConnected: false);
            var connectedOutside = WrapClient(heal, 59_000L, isConnected: true);

            Assert.False(SquadDungeonService.AreAllRunParticipantsOutside(
                participants, 1UL, [staleOutside, WrapClient(dps, 59_000L)], 10_000L, 60_000L));
            Assert.False(SquadDungeonService.AreAllRunParticipantsOutside(
                participants, 1UL, [connectedOutside, WrapClient(dps, 59_000L)], 10_000L, 60_000L));

            dps.IsInsideDungeon = false;
            Assert.False(SquadDungeonService.AreAllRunParticipantsOutside(
                participants, 1UL, [connectedOutside, WrapClient(dps, 10_000L)], 10_000L, 60_000L));
            Assert.False(SquadDungeonService.AreAllRunParticipantsOutside(
                participants, 1UL, [connectedOutside], 10_000L, 60_000L));

            dps.HasValidMap = false;
            Assert.False(SquadDungeonService.AreAllRunParticipantsOutside(
                participants, 1UL, [connectedOutside, WrapClient(dps, 59_000L)], 10_000L, 60_000L));

            dps.HasValidMap = true;
            Assert.False(SquadDungeonService.AreAllRunParticipantsOutside(
                participants, 1UL, [staleOutside, WrapClient(dps, 59_000L)], 10_000L, 60_000L));
            Assert.True(SquadDungeonService.AreAllRunParticipantsOutside(
                participants, 1UL, [connectedOutside, WrapClient(dps, 59_000L)], 10_000L, 60_000L));
        }

        [Fact]
        public void WalkInCompletion_UsesPendingResetToOrderExitAfterCoordinatorLeaves()
        {
            var coordinator = new SquadCoordinatorService();
            var settings = CreateDungeonSettings(SquadDungeonEntryMode.WalkInPortalFarm);
            var tank = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Warrior, 30);
            var healer = MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, 30, insideDungeon: true);
            var snapshot = new SquadDungeonSnapshot { ResetPendingOutside = true };

            var state = coordinator.EvaluateTick(settings, tank, [WrapClient(healer)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 10_000L, dungeon: snapshot);

            Assert.Equal(SquadPhase.DungeonCompleteExit, state.Phase);
            Assert.False(state.TeleportOutOrder);
        }

        [Fact]
        public void DungeonBuddyRaidRoster_PreservesSelfAndEmptySlotsWithIndexedUnitIds()
        {
            var roster = global::Bots.DungeonBuddy.DungeonBuddy.CreateRaidRoster([11UL, 0UL, 22UL]);
            Assert.Equal(new ulong[] { 11UL, 0UL, 22UL }, roster.Select(member => member.Guid));
            Assert.Equal(new[] { "raid1", "raid2", "raid3" }, roster.Select(member => member.UnitId));
        }

        [Fact]
        public void WalkInEntryCounting_CountsFirstRunWithoutDoubleCountingReset()
        {
            var dungeonService = new SquadDungeonService();
            long baseTime = 100_000L;

            for (int run = 0; run < 4; run++)
            {
                long t = baseTime + run * 60_000L;
                dungeonService.RecordWalkInEntry(t);
                dungeonService.RecordInstanceReset(t + 30_000L);
            }

            long fifthEntryTime = baseTime + 240_000L;
            Assert.Equal(0, dungeonService.GetLockoutRemainingSeconds(fifthEntryTime, maxInstancesPerHour: 5));
            dungeonService.RecordWalkInEntry(fifthEntryTime);
            Assert.Equal(5, dungeonService.GetHourlyResetCount(fifthEntryTime + 1_000L));
            Assert.True(dungeonService.GetLockoutRemainingSeconds(fifthEntryTime + 1_000L, maxInstancesPerHour: 5) > 0);
            Assert.Equal(0, dungeonService.GetWalkInEntryLockoutRemainingSeconds(fifthEntryTime + 1_000L, maxInstancesPerHour: 5));

            dungeonService.MarkResetPendingOutside();
            Assert.True(dungeonService.GetWalkInEntryLockoutRemainingSeconds(fifthEntryTime + 2_000L, maxInstancesPerHour: 5) > 0);
            dungeonService.RecordInstanceReset(fifthEntryTime + 30_000L);
            Assert.Equal(5, dungeonService.GetHourlyResetCount(fifthEntryTime + 31_000L));
            Assert.True(dungeonService.GetWalkInEntryLockoutRemainingSeconds(fifthEntryTime + 31_000L, maxInstancesPerHour: 5) > 0);
        }

        [Fact]
        public void AdvanceBossBreadcrumb_FollowsCorridorBreadcrumbsBeforeLockingOntoDistantLiveBoss()
        {
            var crumbs = new List<WoWPoint>
            {
                new(10f, 0f, 0f),
                new(30f, 0f, 0f),
                new(60f, 0f, 0f)
            };
            var bossLoc = new WoWPoint(85f, 0f, 0f);
            int idx = 0;

            WoWPoint step1 = SquadDungeonService.AdvanceBossBreadcrumb(
                new WoWPoint(0f, 0f, 0f), crumbs, bossLoc, bossLoc, 85f, ref idx);
            Assert.Equal(crumbs[0], step1);
            Assert.Equal(0, idx);

            WoWPoint step2 = SquadDungeonService.AdvanceBossBreadcrumb(
                new WoWPoint(9f, 0f, 0f), crumbs, bossLoc, bossLoc, 76f, ref idx);
            Assert.Equal(crumbs[1], step2);
            Assert.Equal(1, idx);

            WoWPoint step3 = SquadDungeonService.AdvanceBossBreadcrumb(
                new WoWPoint(29f, 0f, 0f), crumbs, bossLoc, bossLoc, 56f, ref idx);
            Assert.Equal(crumbs[2], step3);
            Assert.Equal(2, idx);

            WoWPoint step4 = SquadDungeonService.AdvanceBossBreadcrumb(
                new WoWPoint(59f, 0f, 0f), crumbs, bossLoc, bossLoc, 26f, ref idx);
            Assert.Equal(bossLoc, step4);
            Assert.Equal(3, idx);

            int closeIdx = 0;
            WoWPoint closeStep = SquadDungeonService.AdvanceBossBreadcrumb(
                new WoWPoint(65f, 0f, 0f), crumbs, bossLoc, bossLoc, 20f, ref closeIdx);
            Assert.Equal(bossLoc, closeStep);

            int exhaustedIdx = crumbs.Count;
            var fallbackProfileLoc = new WoWPoint(70f, 0f, 0f);
            WoWPoint unreachableStep = SquadDungeonService.AdvanceBossBreadcrumb(
                new WoWPoint(60f, 0f, 0f), crumbs, fallbackProfileLoc, bossLoc, liveBossPathDistance: null, ref exhaustedIdx);
            Assert.Equal(fallbackProfileLoc, unreachableStep);
        }

        [Fact]
        public void LfgPartyOutsideEntry_SkipsTeleportInAfterCompletedRunSoSquadCanRequeue()
        {
            // Normal fresh LFG entry outside dungeon: teleport in
            Assert.True(SquadDungeonService.ShouldTeleportIntoLfgPartyOutsideDungeon(
                lfgMode: "lfgparty",
                isInDungeonMap: false,
                lfgRunCompletedAwaitingRequeue: false,
                completedReason: global::Bots.DungeonBuddy.Enums.CompleteReason.None,
                leaderDungeonComplete: false));

            // Completed run after teleporting out while party stays in 'lfgparty': must NOT re-enter completed instance
            Assert.False(SquadDungeonService.ShouldTeleportIntoLfgPartyOutsideDungeon(
                lfgMode: "lfgparty",
                isInDungeonMap: false,
                lfgRunCompletedAwaitingRequeue: true,
                completedReason: global::Bots.DungeonBuddy.Enums.CompleteReason.None,
                leaderDungeonComplete: false));

            Assert.False(SquadDungeonService.ShouldTeleportIntoLfgPartyOutsideDungeon(
                lfgMode: "lfgparty",
                isInDungeonMap: false,
                lfgRunCompletedAwaitingRequeue: false,
                completedReason: global::Bots.DungeonBuddy.Enums.CompleteReason.Completed,
                leaderDungeonComplete: false));

            Assert.False(SquadDungeonService.ShouldTeleportIntoLfgPartyOutsideDungeon(
                lfgMode: "lfgparty",
                isInDungeonMap: false,
                lfgRunCompletedAwaitingRequeue: false,
                completedReason: global::Bots.DungeonBuddy.Enums.CompleteReason.None,
                leaderDungeonComplete: true));
        }

        [Fact]
        public void BossManager_RestoreKilledBosses_RestoresKillsAndMarksDead()
        {
            global::Bots.DungeonBuddy.BossManager.Reset();
            global::Bots.DungeonBuddy.BossManager.RegisterBoss(1234, "TestBoss1");
            global::Bots.DungeonBuddy.BossManager.RegisterBoss(5678, "TestBoss2");

            Assert.Equal(2, global::Bots.DungeonBuddy.BossManager.Bosses.Count);
            Assert.True(global::Bots.DungeonBuddy.BossManager.Bosses.All(b => !b.IsDead));
            Assert.Empty(global::Bots.DungeonBuddy.BossManager.KilledBossIds);

            global::Bots.DungeonBuddy.BossManager.RestoreKilledBosses(new uint[] { 1234 });

            Assert.Contains(1234U, global::Bots.DungeonBuddy.BossManager.KilledBossIds);
            Assert.DoesNotContain(5678U, global::Bots.DungeonBuddy.BossManager.KilledBossIds);

            var boss1 = global::Bots.DungeonBuddy.BossManager.Bosses.First(b => b.EntryId == 1234);
            var boss2 = global::Bots.DungeonBuddy.BossManager.Bosses.First(b => b.EntryId == 5678);
            Assert.True(boss1.IsDead);
            Assert.False(boss2.IsDead);
            Assert.Equal(5678U, global::Bots.DungeonBuddy.BossManager.CurrentBoss?.EntryId);
        }

        [Fact]
        public void DungeonNavBlacklist_ActivatesAtThreeSpacedFailuresAndExpiresAfterCooldown()
        {
            var blacklist = new Dictionary<(int X, int Y, int Z, uint MapId), long>();
            var target = new WoWPoint(2517.19f, 859.79f, 47.68f);
            WoWPoint tracked = WoWPoint.Zero;
            int failures = 0;
            long lastFailMs = 0L;
            long t = 1_000_000L;

            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.RecordDungeonStepFailure(
                target, ref tracked, ref failures, ref lastFailMs, t));
            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.RecordDungeonStepFailure(
                target, ref tracked, ref failures, ref lastFailMs, t + 100L));
            Assert.Equal(1, failures);

            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.RecordDungeonStepFailure(
                target, ref tracked, ref failures, ref lastFailMs, t + 600L));
            Assert.Equal(2, failures);

            Assert.True(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.RecordDungeonStepFailure(
                target, ref tracked, ref failures, ref lastFailMs, t + 1_200L));
            Assert.Equal(0, failures);

            SquadDungeonService.BlacklistNavPoint(blacklist, 129U, target, t + 1_200L);
            Assert.True(SquadDungeonService.IsNavPointBlacklisted(blacklist, 129U, target, t + 1_200L));
            Assert.False(SquadDungeonService.IsNavPointBlacklisted(blacklist, 1U, target, t + 1_200L));
            Assert.True(SquadDungeonService.IsNavPointBlacklisted(
                blacklist, 129U, target, t + 1_200L + SquadDungeonService.DungeonStepBlacklistCooldownMs - 1L));
            Assert.False(SquadDungeonService.IsNavPointBlacklisted(
                blacklist, 129U, target, t + 1_200L + SquadDungeonService.DungeonStepBlacklistCooldownMs));

            SquadDungeonService.PruneExpiredNavBlacklist(
                blacklist, t + 1_200L + SquadDungeonService.DungeonStepBlacklistCooldownMs);
            Assert.Empty(blacklist);
        }

        [Fact]
        public void DungeonStepProgress_FlagsStallOnMicroOscillationWithoutAdvancing()
        {
            float bestStep = float.MaxValue;
            float bestObj = float.MaxValue;
            long lastProgress = 0L;
            long t0 = 5_000_000L;

            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.EvaluateDungeonStepProgress(
                18.0f, 92.6f, ref bestStep, ref bestObj, ref lastProgress, t0));
            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.EvaluateDungeonStepProgress(
                17.2f, 92.0f, ref bestStep, ref bestObj, ref lastProgress, t0 + 3_000L));
            Assert.Equal(t0, lastProgress);

            Assert.True(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.EvaluateDungeonStepProgress(
                17.4f, 92.3f, ref bestStep, ref bestObj, ref lastProgress,
                t0 + SquadDungeonService.DungeonStepStallTimeoutMs));

            Assert.False(CopilotBuddy.Bots.PartyGrind.PartyGrindBot.EvaluateDungeonStepProgress(
                15.0f, 90.0f, ref bestStep, ref bestObj, ref lastProgress,
                t0 + SquadDungeonService.DungeonStepStallTimeoutMs + 100L));
            Assert.Equal(t0 + SquadDungeonService.DungeonStepStallTimeoutMs + 100L, lastProgress);
        }

        private sealed class FakeScriptOnlyEncounterDungeon : global::Bots.DungeonBuddy.Dungeon
        {
            public override uint DungeonId => 20U;
            public override string Name => "Fake RFD";

            [global::Bots.DungeonBuddy.Attributes.EncounterHandler(7356, "Plaguemaw the Rotting")]
            public TreeSharp.Composite PlaguemawHandler() => new TreeSharp.PrioritySelector();
        }

        [Fact]
        public void BossManager_ScriptOnlyEncountersBecomeOptional_AndFinalBossCompletesDungeonUnconditionally()
        {
            global::Bots.DungeonBuddy.BossManager.Reset();
            var xml = System.Xml.Linq.XElement.Parse(@"
                <DungeonBuddyProfile>
                    <Name>Razorfen Downs</Name>
                    <DungeonId>20</DungeonId>
                    <BossEncounters>
                        <Boss isFinal=""false"" entry=""7355"" killOrder=""1"" optional=""true"" name=""Tuten'kash"" />
                        <Boss isFinal=""false"" entry=""7357"" killOrder=""2"" optional=""false"" name=""Mordresh Fire Eye"" />
                        <Boss isFinal=""true"" entry=""7358"" killOrder=""3"" optional=""false"" name=""Amnennar the Coldbringer"" />
                    </BossEncounters>
                </DungeonBuddyProfile>");
            var profile = global::Bots.DungeonBuddy.Profiles.Profile.Load(xml, out var errors);
            Assert.Empty(errors);

            global::Bots.DungeonBuddy.BossManager.PopulateFromProfileAndType(
                profile,
                typeof(FakeScriptOnlyEncounterDungeon));

            var plaguemaw = global::Bots.DungeonBuddy.BossManager.Bosses.First(b => b.Entry == 7356);
            var amnennar = global::Bots.DungeonBuddy.BossManager.Bosses.First(b => b.Entry == 7358);
            Assert.True(plaguemaw.IsOptional);
            Assert.False(plaguemaw.IsFinal);
            Assert.True(amnennar.IsFinal);

            global::Bots.DungeonBuddy.BossManager.MarkBossDead(7358);
            Assert.Null(global::Bots.DungeonBuddy.BossManager.CurrentBoss);

            var (killed, total, finalDead, complete) = SquadDungeonService.EvaluateBossProgress(
                global::Bots.DungeonBuddy.BossManager.Bosses,
                global::Bots.DungeonBuddy.BossManager.CurrentBoss,
                killOptionalBosses: true,
                isHorde: true,
                inDungeon: true,
                global::Bots.DungeonBuddy.Enums.CompleteReason.None);

            Assert.True(finalDead);
            Assert.True(complete);
            Assert.Equal(1, killed);
            Assert.Equal(4, total);
        }

        [Fact]
        public void DungeonResetStateMachine_SuspendsTeleportOnCombat_AndDoesNotAdvanceOnNullSnapshot()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings(SquadDungeonEntryMode.LfgSpecificByBracket);
            var leader = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Paladin, 39, insideDungeon: true);
            var healer = MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, 39, insideDungeon: true);
            var snapInside = new SquadDungeonSnapshot
            {
                IsInsideDungeon = true,
                ActiveDungeonId = 20U,
                ActiveDungeonMapId = 129U,
                IsDungeonComplete = true,
                IsInPartyOrRaid = true
            };

            var exiting = coord.EvaluateTick(settings, leader, [WrapClient(healer, 10_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 10_000L, dungeon: snapInside);
            Assert.Equal(SquadDungeonResetPhase.Exiting, exiting.DungeonResetPhase);
            Assert.True(exiting.TeleportOutOrder);

            healer.IsInCombat = true;
            var resumedCombat = coord.EvaluateTick(settings, leader, [WrapClient(healer, 11_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 11_000L, dungeon: snapInside);
            Assert.Equal(SquadPhase.DungeonClearing, resumedCombat.Phase);
            Assert.False(resumedCombat.TeleportOutOrder);

            healer.IsInCombat = false;
            leader.IsInsideDungeon = false;
            leader.MapId = 1U;
            healer.IsInsideDungeon = false;
            healer.MapId = 1U;
            var snapOutside = new SquadDungeonSnapshot { IsInsideDungeon = false, IsInPartyOrRaid = true };
            var disbanding = coord.EvaluateTick(settings, leader, [WrapClient(healer, 12_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 12_000L, dungeon: snapOutside, instanceResetGeneration: 3);
            Assert.Equal(SquadDungeonResetPhase.Disbanding, disbanding.DungeonResetPhase);

            coord.IsPausedManually = true;
            var paused = coord.EvaluateTick(settings, leader, [WrapClient(healer, 13_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 13_000L, dungeon: null, instanceResetGeneration: 3);
            Assert.Equal(SquadDungeonResetPhase.Disbanding, paused.DungeonResetPhase);
            Assert.Equal(SquadPhase.Paused, paused.Phase);

            coord.IsPausedManually = false;
            var resumedDisband = coord.EvaluateTick(settings, leader, [WrapClient(healer, 14_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 14_000L, dungeon: snapOutside, instanceResetGeneration: 3);
            Assert.Equal(SquadDungeonResetPhase.Disbanding, resumedDisband.DungeonResetPhase);
        }

        [Fact]
        public void DungeonResetStateMachine_DisbandingIgnoresTransientInvalidMap_StillRevertsIfMemberInside()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings(SquadDungeonEntryMode.LfgSpecificByBracket);
            var leader = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Paladin, 39, insideDungeon: true);
            var healer = MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, 39, insideDungeon: true);
            var snapInside = new SquadDungeonSnapshot
            {
                IsInsideDungeon = true,
                ActiveDungeonId = 214U,
                ActiveDungeonMapId = 600U,
                IsDungeonComplete = true,
                IsInPartyOrRaid = true
            };

            var exiting = coord.EvaluateTick(settings, leader, [WrapClient(healer, 10_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 10_000L, dungeon: snapInside);
            Assert.Equal(SquadDungeonResetPhase.Exiting, exiting.DungeonResetPhase);

            leader.IsInsideDungeon = false;
            leader.MapId = 571U;
            leader.HasValidMap = true;
            healer.IsInsideDungeon = false;
            healer.MapId = 571U;
            healer.HasValidMap = true;
            var snapOutside = new SquadDungeonSnapshot { IsInsideDungeon = false, IsInPartyOrRaid = true };

            var disbanding = coord.EvaluateTick(settings, leader, [WrapClient(healer, 11_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 11_000L, dungeon: snapOutside, instanceResetGeneration: 1);
            Assert.Equal(SquadDungeonResetPhase.Disbanding, disbanding.DungeonResetPhase);

            leader.HasValidMap = false;
            var transient = coord.EvaluateTick(settings, leader, [WrapClient(healer, 11_100L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 11_100L, dungeon: snapOutside, instanceResetGeneration: 1);
            Assert.Equal(SquadDungeonResetPhase.Disbanding, transient.DungeonResetPhase);

            leader.HasValidMap = true;
            healer.IsInsideDungeon = true;
            var reverted = coord.EvaluateTick(settings, leader, [WrapClient(healer, 11_200L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 11_200L, dungeon: snapOutside, instanceResetGeneration: 1);
            Assert.Equal(SquadDungeonResetPhase.Exiting, reverted.DungeonResetPhase);
        }

        [Fact]
        public void BossManager_FiltersFactionRestrictedBosses()
        {
            global::Bots.DungeonBuddy.BossManager.Reset();
            global::Bots.DungeonBuddy.BossManager.RegisterBoss(
                6907, "Olaf", isOptional: true, isFinal: false,
                faction: global::Bots.DungeonBuddy.Enums.BossAvailableToFaction.Horde);
            global::Bots.DungeonBuddy.BossManager.RegisterBoss(
                2748, "Archaedas", isOptional: false, isFinal: true);

            var (_, allianceTotal, _, _) = SquadDungeonService.EvaluateBossProgress(
                global::Bots.DungeonBuddy.BossManager.Bosses,
                global::Bots.DungeonBuddy.BossManager.CurrentBoss,
                killOptionalBosses: true,
                isHorde: false,
                inDungeon: true,
                global::Bots.DungeonBuddy.Enums.CompleteReason.None);
            var (_, hordeTotal, _, _) = SquadDungeonService.EvaluateBossProgress(
                global::Bots.DungeonBuddy.BossManager.Bosses,
                global::Bots.DungeonBuddy.BossManager.CurrentBoss,
                killOptionalBosses: true,
                isHorde: true,
                inDungeon: true,
                global::Bots.DungeonBuddy.Enums.CompleteReason.None);

            Assert.Equal(1, allianceTotal);
            Assert.Equal(2, hordeTotal);

            var sharedProfileXml = System.Xml.Linq.XElement.Parse(@"
                <DungeonBuddyProfile>
                    <Name>Faction Test</Name>
                    <DungeonId>70</DungeonId>
                    <BossEncounters>
                        <Boss entry=""6907"" killOrder=""1"" optional=""false"" faction=""Horde"" name=""HordeLast"" />
                        <Boss entry=""6910"" killOrder=""2"" optional=""false"" faction=""Alliance"" name=""AllianceLast"" />
                    </BossEncounters>
                </DungeonBuddyProfile>");
            var factionProfile = global::Bots.DungeonBuddy.Profiles.Profile.Load(sharedProfileXml, out var errors);
            Assert.Empty(errors);
            global::Bots.DungeonBuddy.BossManager.PopulateFromProfileAndType(factionProfile, null);
            Assert.True(global::Bots.DungeonBuddy.BossManager.Bosses.First(b => b.Entry == 6907).IsFinal);
            Assert.True(global::Bots.DungeonBuddy.BossManager.Bosses.First(b => b.Entry == 6910).IsFinal);

            var sharedBeforeHordeXml = System.Xml.Linq.XElement.Parse(@"
                <DungeonBuddyProfile>
                    <Name>Shared Then Horde</Name>
                    <DungeonId>71</DungeonId>
                    <BossEncounters>
                        <Boss entry=""1001"" killOrder=""1"" optional=""false"" name=""SharedBoss"" />
                        <Boss entry=""1002"" killOrder=""2"" optional=""false"" faction=""Horde"" name=""HordeFinalBoss"" />
                    </BossEncounters>
                </DungeonBuddyProfile>");
            var sharedBeforeHordeProfile = global::Bots.DungeonBuddy.Profiles.Profile.Load(sharedBeforeHordeXml, out errors);
            Assert.Empty(errors);
            global::Bots.DungeonBuddy.BossManager.PopulateFromProfileAndType(sharedBeforeHordeProfile, null);
            global::Bots.DungeonBuddy.BossManager.MarkBossDead(1001);
            Assert.NotNull(global::Bots.DungeonBuddy.BossManager.SelectCurrentBoss(false, isHorde: true));
            Assert.Null(global::Bots.DungeonBuddy.BossManager.SelectCurrentBoss(false, isHorde: false));

            var dungeonService = new SquadDungeonService();
            dungeonService.MarkResetPendingOutside();
            Assert.True(dungeonService.IsResetPendingOutside);
            dungeonService.ShutdownRuntime();
            Assert.False(dungeonService.IsResetPendingOutside);
        }

        [Fact]
        public void DungeonResetStateMachine_TransitionsLootWindowToExitDisbandResetReinviteAndIdle()
        {
            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings(SquadDungeonEntryMode.LfgSpecificByBracket);
            settings.MaxLootWindowSeconds = 8;

            var leader = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Paladin, 39, insideDungeon: true);
            var healer = MakeMemberState("HealB", 2UL, SquadRole.Healer, WoWClass.Priest, 39, insideDungeon: true);
            leader.IsInCombat = true;
            healer.IsInCombat = true;

            var snapInside = new SquadDungeonSnapshot
            {
                IsInsideDungeon = true,
                ActiveDungeonId = 20U,
                ActiveDungeonMapId = 129U,
                IsDungeonComplete = false,
                IsInPartyOrRaid = true,
                AllExpectedMembersInParty = true
            };

            coord.EvaluateTick(settings, leader, [WrapClient(healer, 10_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 10_000L, dungeon: snapInside, instanceResetGeneration: 0);

            leader.IsInCombat = false;
            healer.IsInCombat = false;
            snapInside.IsDungeonComplete = true;

            var completed = coord.EvaluateTick(settings, leader, [WrapClient(healer, 12_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 12_000L, dungeon: snapInside, instanceResetGeneration: 0);
            Assert.Equal(SquadDungeonResetPhase.Completed, completed.DungeonResetPhase);
            Assert.Equal(SquadPhase.Looting, completed.Phase);
            Assert.True(completed.SuspendAutoInvite);
            Assert.False(completed.AcceptLfgProposalOrder);

            var exiting = coord.EvaluateTick(settings, leader, [WrapClient(healer, 25_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 25_000L, dungeon: snapInside, instanceResetGeneration: 0);
            Assert.Equal(SquadDungeonResetPhase.Exiting, exiting.DungeonResetPhase);
            Assert.Equal(SquadPhase.DungeonCompleteExit, exiting.Phase);
            Assert.True(exiting.TeleportOutOrder);
            Assert.True(exiting.SuspendAutoInvite);

            leader.IsInsideDungeon = false;
            leader.MapId = 1U;
            healer.IsInsideDungeon = false;
            healer.MapId = 1U;
            var snapOutside = new SquadDungeonSnapshot
            {
                IsInsideDungeon = false,
                IsInPartyOrRaid = true,
                AllExpectedMembersInParty = true,
                LfgProposalPending = true
            };

            var disbanding = coord.EvaluateTick(settings, leader, [WrapClient(healer, 27_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 27_000L, dungeon: snapOutside, instanceResetGeneration: 0);
            Assert.Equal(SquadDungeonResetPhase.Disbanding, disbanding.DungeonResetPhase);
            Assert.True(disbanding.SuspendAutoInvite);
            Assert.False(disbanding.TeleportOutOrder);
            Assert.False(disbanding.AcceptLfgProposalOrder);

            snapOutside.IsInPartyOrRaid = false;
            snapOutside.AllExpectedMembersInParty = false;
            var resetting = coord.EvaluateTick(settings, leader, [WrapClient(healer, 28_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 28_000L, dungeon: snapOutside, instanceResetGeneration: 0);
            Assert.Equal(SquadDungeonResetPhase.Resetting, resetting.DungeonResetPhase);
            Assert.True(resetting.SuspendAutoInvite);

            var reinviting = coord.EvaluateTick(settings, leader, [WrapClient(healer, 29_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 29_000L, dungeon: snapOutside, instanceResetGeneration: 1);
            Assert.Equal(SquadDungeonResetPhase.Reinviting, reinviting.DungeonResetPhase);
            Assert.False(reinviting.SuspendAutoInvite);

            var stillWaitingFullParty = coord.EvaluateTick(settings, leader, [WrapClient(healer, 30_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 30_000L, dungeon: snapOutside, instanceResetGeneration: 1);
            Assert.Equal(SquadDungeonResetPhase.Reinviting, stillWaitingFullParty.DungeonResetPhase);
            Assert.False(stillWaitingFullParty.AcceptLfgProposalOrder);

            snapOutside.IsInPartyOrRaid = true;
            snapOutside.AllExpectedMembersInParty = true;
            var readyToQueue = coord.EvaluateTick(settings, leader, [WrapClient(healer, 31_000L)], new SquadProfileSnapshot(),
                0, 0, 0, 0f, 31_000L, dungeon: snapOutside, instanceResetGeneration: 1);
            Assert.Equal(SquadDungeonResetPhase.Idle, readyToQueue.DungeonResetPhase);
            Assert.Equal(SquadPhase.DungeonQueueing, readyToQueue.Phase);
            Assert.True(readyToQueue.AcceptLfgProposalOrder);
        }

        [Fact]
        public void SquadPartySync_UninviteScriptAndInviteTrackerReset_WorkForResetCycle()
        {
            string script = SquadPartySyncService.BuildUninviteAllScript();
            Assert.Contains("UninviteUnit", script);
            Assert.Contains("IsPartyLeader", script);
            Assert.Contains("IsRaidLeader", script);

            string inGroupScript = SquadDungeonService.BuildIsInPartyOrRaidScript();
            string emptyResetScript = SquadDungeonService.BuildEmptyGroupResetScript();
            Assert.DoesNotContain("true", inGroupScript);
            Assert.DoesNotContain("false", inGroupScript);
            Assert.Contains("and 1 or 0", inGroupScript);
            Assert.DoesNotContain("true", emptyResetScript);
            Assert.DoesNotContain("false", emptyResetScript);
            Assert.Contains("return 1", emptyResetScript);
            Assert.Contains("return 0", emptyResetScript);

            var tracker = new SquadInviteTracker();
            int invites = 0;
            tracker.Check("HealB", 1_000L, mayInvite =>
            {
                if (mayInvite) invites++;
                return "invited";
            });
            tracker.Check("HealB", 2_000L, mayInvite =>
            {
                if (mayInvite) invites++;
                return "waiting";
            });
            Assert.Equal(1, invites);

            tracker.Reset();
            tracker.Check("HealB", 2_100L, mayInvite =>
            {
                if (mayInvite) invites++;
                return "invited";
            });
            Assert.Equal(2, invites);
        }

        private static string FindRepoRelativeFile(string relativePath)
        {
            string normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
            string direct = Path.Combine(AppContext.BaseDirectory, normalized);
            if (File.Exists(direct))
                return direct;

            foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            {
                var dir = new DirectoryInfo(start);
                while (dir != null)
                {
                    string candidate = Path.Combine(dir.FullName, normalized);
                    if (File.Exists(candidate))
                        return candidate;
                    dir = dir.Parent;
                }
            }

            throw new FileNotFoundException("Could not find repository file.", relativePath);
        }

        [Fact]
        public void BlacklistedHotspotPoi_ClearsOnlyMatchingHotspotPoi()
        {
            var failedObjective = new WoWPoint(-491.81f, -61.12f, -90.83f);
            var nearbyHotspot = new WoWPoint(-490.50f, -60.50f, -90.80f);
            var distantHotspot = new WoWPoint(-486.84f, -112.27f, -90.83f);

            Assert.True(SquadDungeonService.ShouldClearBlacklistedHotspotPoi(
                Styx.Logic.POI.PoiType.Hotspot,
                nearbyHotspot,
                failedObjective));
            Assert.False(SquadDungeonService.ShouldClearBlacklistedHotspotPoi(
                Styx.Logic.POI.PoiType.Hotspot,
                distantHotspot,
                failedObjective));
            Assert.False(SquadDungeonService.ShouldClearBlacklistedHotspotPoi(
                Styx.Logic.POI.PoiType.Kill,
                nearbyHotspot,
                failedObjective));
            Assert.False(SquadDungeonService.ShouldClearBlacklistedHotspotPoi(
                Styx.Logic.POI.PoiType.Hotspot,
                WoWPoint.Zero,
                failedObjective));
        }

        [Fact]
        public void ClosedDoorObstacle_DetectsForcefieldBlockingStep_AndFiltersAlternativeBossPaths()
        {
            var forcefield = new SquadDungeonService.ClosedDoorObstacleCandidate(
                149431U,
                "forcefield",
                new WoWPoint(-518.0f, -85.5f, -90.8f));
            var unrelatedDoor = new SquadDungeonService.ClosedDoorObstacleCandidate(
                149432U,
                "otherdoor",
                new WoWPoint(-400.0f, 120.0f, -66.8f));

            var playerPos = new WoWPoint(-520.82f, -84.96f, -90.83f);
            var ogomLoc = new WoWPoint(-425.69f, -93.52f, -88.22f);
            var step = new WoWPoint(-505.0f, -85.0f, -90.8f);
            var blockedPath = new[]
            {
                playerPos,
                new WoWPoint(-510.0f, -85.2f, -90.8f),
                ogomLoc
            };
            var detourPath = new[]
            {
                playerPos,
                new WoWPoint(-556.0f, -65.0f, -90.8f),
                new WoWPoint(-467.0f, 95.0f, -90.8f),
                new WoWPoint(-406.19f, 131.07f, -66.91f)
            };

            var found = SquadDungeonService.FindBlockingClosedDoor(
                playerPos,
                step,
                ogomLoc,
                blockedPath,
                new[] { unrelatedDoor, forcefield });

            Assert.True(found.HasValue);
            Assert.Equal(149431U, found.Value.Entry);

            var behindDoorWithinTolerance = new SquadDungeonService.ClosedDoorObstacleCandidate(
                999999U,
                "behind_door",
                new WoWPoint(-522.2f, -84.96f, -90.83f));

            var preferredAhead = SquadDungeonService.FindBlockingClosedDoor(
                playerPos,
                step,
                ogomLoc,
                blockedPath,
                new[] { behindDoorWithinTolerance, forcefield });
            Assert.True(preferredAhead.HasValue);
            Assert.Equal(149431U, preferredAhead.Value.Entry);

            Assert.Null(SquadDungeonService.FindBlockingClosedDoor(
                playerPos,
                step,
                ogomLoc,
                blockedPath,
                new[] { behindDoorWithinTolerance }));

            var distantPlayer = new WoWPoint(-560.0f, -60.0f, -90.8f);
            Assert.Null(SquadDungeonService.FindBlockingClosedDoor(
                distantPlayer,
                new WoWPoint(-545.0f, -60.0f, -90.8f),
                new WoWPoint(-530.0f, -55.0f, -90.8f),
                null,
                new[] { forcefield }));

            Assert.True(SquadDungeonService.DoesPathCrossAnyClosedDoor(
                playerPos, blockedPath, ogomLoc, new[] { forcefield }));
            Assert.False(SquadDungeonService.DoesPathCrossAnyClosedDoor(
                playerPos, detourPath, detourPath[^1], new[] { forcefield }));

            var observed = new Dictionary<(uint Entry, int X, int Y, int Z, uint MapId), SquadDungeonService.ObservedClosedDoor>();
            SquadDungeonService.RecordObservedClosedDoor(observed, 109U, forcefield, 1_000_000L);
            Assert.Single(observed);
            Assert.Equal(
                1_000_000L + SquadDungeonService.DoorBlockedStepBlacklistCooldownMs,
                observed.Values.First().UntilUtcMs);
        }

        [Fact]
        public void ClosedDoorObstacle_UsesLegEndpointsAndIgnoresObjectiveChordWhenPathExists()
        {
            var from = new WoWPoint(10f, 10f, 0f);
            var step = new WoWPoint(10f, 20f, 0f);
            var objective = new WoWPoint(30f, 10f, 0f);
            var door = new SquadDungeonService.ClosedDoorObstacleCandidate(1U, "Door", new WoWPoint(18f, 10f, 0f));
            var detour = new[] { from, step, new WoWPoint(30f, 20f, 0f), objective };

            Assert.True(SquadDungeonService.IsPointNearCorridorSegment(new WoWPoint(10f, 19f, 0f), from, step));
            Assert.True(SquadDungeonService.IsPointNearCorridorSegment(step, from, step));
            Assert.False(SquadDungeonService.IsPointNearCorridorSegment(new WoWPoint(10f, 21f, 0f), from, step));
            Assert.Null(SquadDungeonService.FindBlockingClosedDoor(from, step, objective, detour, new[] { door }));
            Assert.Equal(door, SquadDungeonService.FindBlockingClosedDoor(from, step, objective, null, new[] { door }));
        }

        [Fact]
        public void ClosedDoorObstacle_IgnoresDirectStepChordWhenRouteToStepAvoidsTheDoor()
        {
            var from = new WoWPoint(100f, 100f, 0f);
            var step = new WoWPoint(100f, 110f, 0f);
            var objective = new WoWPoint(100f, 120f, 0f);
            var door = new SquadDungeonService.ClosedDoorObstacleCandidate(1U, "Door", new WoWPoint(100f, 105f, 0f));
            var detourAroundDoor = new[]
            {
                from,
                new WoWPoint(109f, 100f, 0f),
                new WoWPoint(109f, 110f, 0f),
                objective
            };
            var routeThroughDoor = new[]
            {
                from,
                new WoWPoint(100f, 106f, 0f),
                objective
            };

            Assert.Equal(door, SquadDungeonService.FindBlockingClosedDoor(from, step, objective, null, new[] { door }));
            Assert.Null(SquadDungeonService.FindBlockingClosedDoor(from, step, objective, detourAroundDoor, new[] { door }));
            Assert.Equal(door, SquadDungeonService.FindBlockingClosedDoor(from, step, objective, routeThroughDoor, new[] { door }));
        }

        [Fact]
        public void ClosedDoorObstacle_DetectsElevatedDoorBeyondTwelveYardsAndBeyondShortStep()
        {
            var from = new WoWPoint(0.17f, -111.72f, -41.34f);
            var shortStep = new WoWPoint(0f, -114f, -41.34f);
            var objective = new WoWPoint(461.3f, 57.7f, 9.6f);
            var elevatedDoor = new SquadDungeonService.ClosedDoorObstacleCandidate(
                181766U,
                "Doodad_Hellfire_DW_PrisonEntry01",
                new WoWPoint(-2.78f, -115.47f, -29.74f));
            var farFloorDoor = new SquadDungeonService.ClosedDoorObstacleCandidate(
                999998U,
                "UpperFloorDoor",
                new WoWPoint(0f, -116f, -10f));
            var shortRemainingPath = new[] { from, shortStep };
            var objectivePathThroughDoor = new[] { from, new WoWPoint(-2f, -125f, -41.34f), objective };

            Assert.True(from.Distance(elevatedDoor.Location) > 12f);
            Assert.Null(SquadDungeonService.FindBlockingClosedDoor(
                from, shortStep, objective, shortRemainingPath, new[] { farFloorDoor }, objectivePathPoints: objectivePathThroughDoor));
            var detected = SquadDungeonService.FindBlockingClosedDoor(
                from, shortStep, objective, shortRemainingPath, new[] { farFloorDoor, elevatedDoor }, objectivePathPoints: objectivePathThroughDoor);
            Assert.Equal(elevatedDoor, detected);
        }

        [Fact]
        public void ComputeDoorBlackspotPoint_CentersVerticalSpanBetweenPlayerAndDoorWhenWithinTolerance()
        {
            var player = new WoWPoint(0.17f, -111.72f, -41.34f);
            var elevatedDoor = new WoWPoint(-2.78f, -115.47f, -29.74f);
            var projected = SquadDungeonService.ComputeDoorBlackspotPoint(player, elevatedDoor);

            Assert.Equal(elevatedDoor.X, projected.X, 3);
            Assert.Equal(elevatedDoor.Y, projected.Y, 3);
            Assert.Equal((player.Z + elevatedDoor.Z) * 0.5f, projected.Z, 3);
            Assert.True(MathF.Abs(player.Z - projected.Z) <= SquadDungeonService.DoorBlackspotHeight);
            Assert.True(MathF.Abs(elevatedDoor.Z - projected.Z) <= SquadDungeonService.DoorBlackspotHeight);

            var upperFloorDoor = new WoWPoint(-2.78f, -115.47f, -10f);
            Assert.Equal(upperFloorDoor, SquadDungeonService.ComputeDoorBlackspotPoint(player, upperFloorDoor));
        }

        [Fact]
        public void ClosedDoorObstacle_WhenDetourExists_DoesNotBlacklistObjectiveSoPrimaryBossReroutes()
        {
            var from = new WoWPoint(0.17f, -111.72f, -41.34f);
            var deadEndStep = new WoWPoint(0f, -115f, -41.34f);
            var broggok = new WoWPoint(461.3f, 57.7f, 9.6f);
            var door = new SquadDungeonService.ClosedDoorObstacleCandidate(
                181766U,
                "Doodad_Hellfire_DW_PrisonEntry01",
                new WoWPoint(-2.78f, -115.47f, -29.74f));
            var observed = new Dictionary<(uint Entry, int X, int Y, int Z, uint MapId), SquadDungeonService.ObservedClosedDoor>();
            long t = 1_000_000L;

            SquadDungeonService.RecordObservedClosedDoor(
                observed, 542U, door, t, SquadDungeonService.DoorBlockedStepBlacklistCooldownMs, broggok, deadEndStep, blacklistObjective: false);

            var blockedPoints = observed.Values.Single().BlockedPoints;
            Assert.False(SquadDungeonService.IsNavPointBlacklisted(blockedPoints, 542U, broggok, t));
            Assert.True(SquadDungeonService.IsNavPointBlacklisted(blockedPoints, 542U, deadEndStep, t));

            var detourSharedStep = new WoWPoint(41.8f, -72.9f, -40.3f);
            var detourRoute = new[] { detourSharedStep, new WoWPoint(330f, 128.7f, 9.6f), broggok };
            Assert.False(SquadDungeonService.ShouldBlacklistStepForClosedDoor(
                from,
                detourSharedStep,
                detourAvailable: true,
                detourRoute));
            Assert.True(SquadDungeonService.ShouldBlacklistStepForClosedDoor(
                from,
                deadEndStep,
                detourAvailable: true,
                detourRoute));

            int idx = 0;
            WoWPoint target = SquadDungeonService.SelectPrimaryBossNavigationTarget(
                from,
                Array.Empty<WoWPoint>(),
                broggok,
                eligibleLiveBossLocation: null,
                livePathDist: null,
                rawLiveBossLocation: null,
                new[] { door },
                ref idx,
                pt => SquadDungeonService.IsNavPointBlacklisted(blockedPoints, 542U, pt, t),
                _ => true,
                out bool blocked,
                out _,
                (start, end) => new[] { start, detourSharedStep, new WoWPoint(330f, 128.7f, 9.6f), end });

            Assert.Equal(broggok, target);
            Assert.False(blocked);
        }

        [Fact]
        public void ClosedDoorDetour_RejectsPartialRouteEndingBeforeDoorAndAcceptsCompleteDetour()
        {
            var from = new WoWPoint(0.17f, -111.72f, -41.34f);
            var broggok = new WoWPoint(461.3f, 57.7f, 9.6f);
            var door = new SquadDungeonService.ClosedDoorObstacleCandidate(
                181766U,
                "Doodad_Hellfire_DW_PrisonEntry01",
                new WoWPoint(-2.78f, -115.47f, -29.74f));
            var partialPathStoppingBeforeDoor = new[]
            {
                from,
                new WoWPoint(0f, -113f, -41.34f)
            };
            var completeDetour = new[]
            {
                from,
                new WoWPoint(41.8f, -72.9f, -40.3f),
                new WoWPoint(330f, 128.7f, 9.6f),
                broggok
            };

            Assert.False(SquadDungeonService.IsValidClosedDoorDetour(
                from, broggok, partialPathStoppingBeforeDoor, new[] { door }));
            Assert.True(SquadDungeonService.IsValidClosedDoorDetour(
                from, broggok, completeDetour, new[] { door }));
        }

        [Fact]
        public void DefaultQueryFilterBlockedCost_ExceedsLongDungeonDetour()
        {
            var filter = Tripper.Navigation.Navigator.GetNewDefaultQueryFilter();
            Assert.True(filter.AreaCosts[Tripper.Navigation.AreaType.Blocked] >= 10000.0f);
        }

        [Fact]
        public void FailedStepPathFallback_SkipsPassedLegsAndEndsAtTheFailedStep()
        {
            var from = new WoWPoint(20f, 16f, 0f);
            var step = new WoWPoint(30f, 20f, 0f);
            var turn = new WoWPoint(20f, 20f, 0f);
            var path = new[]
            {
                new WoWPoint(10f, 10f, 0f),
                new WoWPoint(20f, 10f, 0f),
                turn,
                new WoWPoint(40f, 20f, 0f),
                new WoWPoint(40f, 30f, 0f),
            };

            Assert.Equal(new[] { turn, step }, SquadDungeonService.GetRemainingCachedPathToStep(from, step, path));
        }

        [Fact]
        public void CachedObjectivePathFallback_PreservesDetourWhenEndpointSnapsNearObjectiveAndRejectsPartialPaths()
        {
            var from = new WoWPoint(100f, 100f, 0f);
            var detourCorner1 = new WoWPoint(109f, 100f, 0f);
            var detourCorner2 = new WoWPoint(109f, 110f, 0f);
            var snappedEnd = new WoWPoint(140f, 101f, 0f);
            var objective = new WoWPoint(140f, 100f, 0f);
            var doorOnDirectChord = new SquadDungeonService.ClosedDoorObstacleCandidate(
                1U, "Door", new WoWPoint(115.5f, 100f, 0f));

            var cachedDetour = new[] { from, detourCorner1, detourCorner2, snappedEnd };
            WoWPoint[] remainingDetour = SquadDungeonService.GetRemainingCachedPathToObjective(from, objective, cachedDetour);

            Assert.Equal(new[] { detourCorner1, detourCorner2, snappedEnd }, remainingDetour);
            Assert.Null(SquadDungeonService.FindBlockingClosedDoor(
                from,
                detourCorner1,
                objective,
                new[] { from, detourCorner1 },
                new[] { doorOnDirectChord },
                objectivePathPoints: remainingDetour));
            Assert.Equal(doorOnDirectChord, SquadDungeonService.FindBlockingClosedDoor(
                from,
                detourCorner1,
                objective,
                new[] { from, detourCorner1 },
                new[] { doorOnDirectChord },
                objectivePathPoints: new[] { from, new WoWPoint(125f, 100f, 0f), objective }));

            var partialCachedPath = new[] { from, new WoWPoint(105f, 100f, 0f) };
            Assert.Empty(SquadDungeonService.GetRemainingCachedPathToObjective(from, objective, partialCachedPath));

            var nearEndpoint = new WoWPoint(108f, 100f, 0f);
            var endDoorObjective = new WoWPoint(112f, 100f, 0f);
            var endThresholdDoor = new SquadDungeonService.ClosedDoorObstacleCandidate(
                99U,
                "ThresholdDoor",
                new WoWPoint(110f, 100f, 0f));
            Assert.False(SquadDungeonService.IsValidClosedDoorDetour(
                new WoWPoint(100f, 100f, 0f),
                endDoorObjective,
                new[] { new WoWPoint(100f, 110f, 0f), nearEndpoint },
                new[] { endThresholdDoor }));
            Assert.True(SquadDungeonService.DoesPathCrossAnyClosedDoor(
                new WoWPoint(100f, 100f, 0f),
                new[] { new WoWPoint(100f, 110f, 0f), nearEndpoint },
                endDoorObjective,
                new[] { endThresholdDoor }));

            var bypassedObjectivePath = new[] { new WoWPoint(100f, 110f, 0f), new WoWPoint(120f, 110f, 0f), new WoWPoint(120f, 100f, 0f) };
            Assert.Null(SquadDungeonService.FindBlockingClosedDoor(
                new WoWPoint(100f, 100f, 0f),
                new WoWPoint(100f, 100f, 0f),
                new WoWPoint(120f, 100f, 0f),
                Array.Empty<WoWPoint>(),
                new[] { endThresholdDoor },
                objectivePathPoints: bypassedObjectivePath));

            var nearEndpointPath = new[] { new WoWPoint(100f, 110f, 0f), nearEndpoint };
            var blockedFinalApproachDoor = SquadDungeonService.FindBlockingClosedDoor(
                new WoWPoint(100f, 100f, 0f),
                nearEndpoint,
                endDoorObjective,
                nearEndpointPath,
                new[] { endThresholdDoor },
                objectivePathPoints: nearEndpointPath);
            Assert.NotNull(blockedFinalApproachDoor);
            Assert.Equal(endThresholdDoor.Entry, blockedFinalApproachDoor!.Value.Entry);

            var shortStep = new WoWPoint(105f, 100f, 0f);
            var blockerBeyondShortStep = SquadDungeonService.FindBlockingClosedDoor(
                new WoWPoint(100f, 100f, 0f),
                shortStep,
                new WoWPoint(130f, 100f, 0f),
                new[] { shortStep },
                new[] { endThresholdDoor },
                objectivePathPoints: null);
            Assert.NotNull(blockerBeyondShortStep);
            Assert.Equal(endThresholdDoor.Entry, blockerBeyondShortStep!.Value.Entry);

            var partialObjectivePath = new[] { new WoWPoint(100f, 100f, 0f), new WoWPoint(109f, 100f, 0f) };
            var blockerBeyondPartialObjective = SquadDungeonService.FindBlockingClosedDoor(
                new WoWPoint(100f, 100f, 0f),
                shortStep,
                new WoWPoint(130f, 100f, 0f),
                new[] { shortStep },
                new[] { endThresholdDoor },
                objectivePathPoints: partialObjectivePath);
            Assert.NotNull(blockerBeyondPartialObjective);
            Assert.Equal(endThresholdDoor.Entry, blockerBeyondPartialObjective!.Value.Entry);

            var stepOnlyReachingPath = new[] { new WoWPoint(100f, 110f, 0f), nearEndpoint };
            var blockerBeyondStepEndpoint = SquadDungeonService.FindBlockingClosedDoor(
                new WoWPoint(100f, 100f, 0f),
                nearEndpoint,
                endDoorObjective,
                stepOnlyReachingPath,
                new[] { endThresholdDoor },
                objectivePathPoints: null);
            Assert.NotNull(blockerBeyondStepEndpoint);
            Assert.Equal(endThresholdDoor.Entry, blockerBeyondStepEndpoint!.Value.Entry);

            var northTurningStep = new WoWPoint(100f, 110f, 0f);
            var northTurningPartial = new[] { new WoWPoint(100f, 100f, 0f), new WoWPoint(100f, 115f, 0f) };
            Assert.Null(SquadDungeonService.FindBlockingClosedDoor(
                new WoWPoint(100f, 100f, 0f),
                northTurningStep,
                new WoWPoint(130f, 100f, 0f),
                new[] { northTurningStep },
                new[] { endThresholdDoor },
                objectivePathPoints: northTurningPartial));

            var doorBeyondObjective = new SquadDungeonService.ClosedDoorObstacleCandidate(
                100U,
                "BeyondObjectiveDoor",
                new WoWPoint(114f, 100f, 0f));
            Assert.Null(SquadDungeonService.FindBlockingClosedDoor(
                new WoWPoint(100f, 100f, 0f),
                shortStep,
                new WoWPoint(110f, 100f, 0f),
                new[] { shortStep },
                new[] { doorBeyondObjective },
                objectivePathPoints: new[] { new WoWPoint(100f, 100f, 0f), shortStep }));
            Assert.Equal(doorBeyondObjective, SquadDungeonService.FindBlockingClosedDoor(
                new WoWPoint(100f, 100f, 0f),
                shortStep,
                new WoWPoint(130f, 100f, 0f),
                new[] { shortStep },
                new[] { doorBeyondObjective },
                objectivePathPoints: new[] { new WoWPoint(100f, 100f, 0f), shortStep }));

            var loopStart = new WoWPoint(100f, 100f, 0f);
            var loopTurn1 = new WoWPoint(120f, 100f, 0f);
            var loopTurn2 = new WoWPoint(120f, 110f, 0f);
            var loopTurn3 = new WoWPoint(110f, 110f, 0f);
            var loopObjective = new WoWPoint(110f, 100f, 0f);
            var loopPlayer = new WoWPoint(120f, 105f, 0f);
            var loopedRemaining = SquadDungeonService.GetRemainingCachedPathToObjective(
                loopPlayer,
                loopObjective,
                new[] { loopStart, loopTurn1, loopTurn2, loopTurn3, loopObjective });
            Assert.Equal(new[] { loopTurn2, loopTurn3, loopObjective }, loopedRemaining);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void PrimaryBossRoute_PrefersLiveBossButFallsBackToBreadcrumbWhenItsRouteIsBlocked(bool doorBlocksBoss)
        {
            var from = new WoWPoint(10f, 10f, 0f);
            var crumb = new WoWPoint(10f, 25f, 0f);
            var liveBoss = new WoWPoint(30f, 10f, 0f);
            var door = new SquadDungeonService.ClosedDoorObstacleCandidate(1U, "Door", new WoWPoint(18f, 10f, 0f));
            int index = 0;
            int selectedIndex = -1;

            WoWPoint target = SquadDungeonService.SelectPrimaryBossNavigationTarget(
                from, new[] { crumb }, liveBoss, liveBoss, 20f, liveBoss,
                doorBlocksBoss ? new[] { door } : null,
                ref index, ref selectedIndex, _ => false, _ => true,
                out bool blocked, out bool complete, (start, end) => new[] { start, end });

            Assert.Equal(doorBlocksBoss ? crumb : liveBoss, target);
            Assert.Equal(0, index);
            Assert.Equal(doorBlocksBoss ? 0 : -1, selectedIndex);
            Assert.False(blocked);
            Assert.False(complete);
        }

        [Fact]
        public void PrimaryBossRoute_WhenLiveBossRouteIsBlocked_EvaluatesProfileLocationOnItsOwn()
        {
            var from = new WoWPoint(100f, 100f, 0f);
            var crumb = new WoWPoint(100f, 115f, 0f);
            var liveBoss = new WoWPoint(120f, 100f, 0f);
            var profileLocation = new WoWPoint(130f, 130f, 0f);
            var door = new SquadDungeonService.ClosedDoorObstacleCandidate(1U, "Door", new WoWPoint(110f, 100f, 0f));

            int index = 0;
            int selectedIndex = -1;
            WoWPoint reachableTarget = SquadDungeonService.SelectPrimaryBossNavigationTarget(
                from,
                new[] { crumb },
                profileLocation,
                eligibleLiveBossLocation: liveBoss,
                livePathDist: 20f,
                rawLiveBossLocation: liveBoss,
                activeClosedDoors: new[] { door },
                ref index,
                ref selectedIndex,
                pt => pt == crumb,
                _ => true,
                out bool reachableBlocked,
                out bool reachableComplete,
                (start, end) => new[] { start, end });

            Assert.Equal(profileLocation, reachableTarget);
            Assert.Equal(0, index);
            Assert.False(reachableBlocked);
            Assert.False(reachableComplete);

            int unreachableIndex = 0;
            int unreachableSelectedIndex = -1;
            WoWPoint unreachableTarget = SquadDungeonService.SelectPrimaryBossNavigationTarget(
                from,
                new[] { crumb },
                profileLocation,
                eligibleLiveBossLocation: liveBoss,
                livePathDist: 20f,
                rawLiveBossLocation: liveBoss,
                activeClosedDoors: new[] { door },
                ref unreachableIndex,
                ref unreachableSelectedIndex,
                pt => pt == crumb,
                _ => false,
                out bool unreachableBlocked,
                out _,
                (start, end) => new[] { start, end });

            Assert.Equal(WoWPoint.Zero, unreachableTarget);
            Assert.True(unreachableBlocked);
        }

        [Fact]
        public void SelectPrimaryBossNavigationTarget_WhenLiveRouteIsBlocked_UsesClearProfileRouteForCoordinateOnlyBoss()
        {
            var from = new WoWPoint(100f, 100f, 0f);
            var liveBoss = new WoWPoint(120f, 100f, 0f);
            var profileLocation = new WoWPoint(100f, 130f, 0f);
            var door = new SquadDungeonService.ClosedDoorObstacleCandidate(1U, "Door", new WoWPoint(110f, 100f, 0f));

            int index = 0;
            int selectedIndex = -1;
            WoWPoint target = SquadDungeonService.SelectPrimaryBossNavigationTarget(
                from,
                Array.Empty<WoWPoint>(),
                profileLocation,
                eligibleLiveBossLocation: liveBoss,
                livePathDist: 20f,
                rawLiveBossLocation: liveBoss,
                activeClosedDoors: new[] { door },
                ref index,
                ref selectedIndex,
                _ => false,
                _ => true,
                out bool currentBossBlocked,
                out bool routeComplete,
                (start, end) => new[] { start, end });

            Assert.Equal(profileLocation, target);
            Assert.Equal(0, index);
            Assert.Equal(-1, selectedIndex);
            Assert.False(currentBossBlocked);
            Assert.True(routeComplete);
        }

        [Fact]
        public void PrimaryBossRoute_SkipsRoutesCrossingObservedDoorsAndAllowsLaterAlternatives()
        {
            var playerPos = new WoWPoint(-520.82f, -84.96f, -90.83f);
            var door = new SquadDungeonService.ClosedDoorObstacleCandidate(
                149431U,
                "forcefield",
                new WoWPoint(-518.0f, -85.5f, -90.8f));
            var crumbInsideLair = new WoWPoint(-460.0f, -88.0f, -90.8f);
            var bossInsideLair = new WoWPoint(-425.69f, -93.52f, -88.22f);
            var safeCrumbOutside = new WoWPoint(-467.0f, 95.0f, -90.8f);

            int idx = 0;
            WoWPoint blockedPrimary = SquadDungeonService.SelectPrimaryBossNavigationTarget(
                playerPos,
                new[] { crumbInsideLair },
                bossInsideLair,
                eligibleLiveBossLocation: null,
                livePathDist: null,
                rawLiveBossLocation: null,
                new[] { door },
                ref idx,
                _ => false,
                _ => true,
                out bool currentBossBlocked,
                out bool routeComplete,
                (from, to) => new[] { from, new WoWPoint(-510.0f, -85.2f, -90.8f), to });

            Assert.Equal(WoWPoint.Zero, blockedPrimary);
            Assert.True(currentBossBlocked);
            Assert.False(routeComplete);

            int bossOnlyIdx = 0;
            WoWPoint blockedBossTarget = SquadDungeonService.SelectPrimaryBossNavigationTarget(
                playerPos,
                Array.Empty<WoWPoint>(),
                bossInsideLair,
                eligibleLiveBossLocation: bossInsideLair,
                livePathDist: 95f,
                rawLiveBossLocation: bossInsideLair,
                new[] { door },
                ref bossOnlyIdx,
                _ => false,
                _ => true,
                out bool bossTargetBlocked,
                out _,
                (from, to) => new[] { from, new WoWPoint(-510.0f, -85.2f, -90.8f), to });

            Assert.Equal(WoWPoint.Zero, blockedBossTarget);
            Assert.True(bossTargetBlocked);

            int safeIdx = 0;
            WoWPoint unchangedPrimary = SquadDungeonService.SelectPrimaryBossNavigationTarget(
                playerPos,
                new[] { safeCrumbOutside },
                bossInsideLair,
                eligibleLiveBossLocation: null,
                livePathDist: null,
                rawLiveBossLocation: null,
                new[] { door },
                ref safeIdx,
                _ => false,
                _ => true,
                out bool safeBlocked,
                out _,
                (from, to) => new[] { from, new WoWPoint(-556.0f, -65.0f, -90.8f), to });

            Assert.Equal(safeCrumbOutside, unchangedPrimary);
            Assert.False(safeBlocked);
        }

        [Fact]
        public void AlternativeBossEligibility_RespectsFactionAndAllowsBlockedFallbackOrder()
        {
            var bothBoss = new global::Bots.DungeonBuddy.Profiles.Handlers.Boss
            {
                Entry = 5720U,
                KillOrder = 9,
                Faction = global::Bots.DungeonBuddy.Enums.BossAvailableToFaction.Both
            };
            var hordeOnlyBoss = new global::Bots.DungeonBuddy.Profiles.Handlers.Boss
            {
                Entry = 9001U,
                KillOrder = 10,
                Faction = global::Bots.DungeonBuddy.Enums.BossAvailableToFaction.Horde
            };
            var allianceOnlyBoss = new global::Bots.DungeonBuddy.Profiles.Handlers.Boss
            {
                Entry = 9002U,
                KillOrder = 11,
                Faction = global::Bots.DungeonBuddy.Enums.BossAvailableToFaction.Alliance
            };

            Assert.False(SquadDungeonService.IsAlternativeBossEligible(bothBoss, 7, currentBossBlocked: false, killOptionalBosses: false, isHorde: true));
            Assert.True(SquadDungeonService.IsAlternativeBossEligible(bothBoss, 7, currentBossBlocked: true, killOptionalBosses: false, isHorde: true));
            Assert.True(SquadDungeonService.IsAlternativeBossEligible(bothBoss, 7, currentBossBlocked: true, killOptionalBosses: false, isHorde: false));

            Assert.True(SquadDungeonService.IsAlternativeBossEligible(hordeOnlyBoss, 7, currentBossBlocked: true, killOptionalBosses: false, isHorde: true));
            Assert.False(SquadDungeonService.IsAlternativeBossEligible(hordeOnlyBoss, 7, currentBossBlocked: true, killOptionalBosses: false, isHorde: false));
            Assert.True(SquadDungeonService.IsAlternativeBossEligible(hordeOnlyBoss, 7, currentBossBlocked: true, killOptionalBosses: false, isHorde: null));

            Assert.False(SquadDungeonService.IsAlternativeBossEligible(allianceOnlyBoss, 7, currentBossBlocked: true, killOptionalBosses: false, isHorde: true));
            Assert.True(SquadDungeonService.IsAlternativeBossEligible(allianceOnlyBoss, 7, currentBossBlocked: true, killOptionalBosses: false, isHorde: false));
        }

        [Fact]
        public void CreateTankFaceAwayGroupUnit_ResolvesSelectorPerTickWithoutThrowingAtBuildTime()
        {
            var intOverloadComposite = global::Bots.DungeonBuddy.Helpers.ScriptHelpers.CreateTankFaceAwayGroupUnit(10);
            intOverloadComposite.Start(null!);
            Assert.Equal(TreeSharp.RunStatus.Failure, intOverloadComposite.Tick(null!));

            int evaluations = 0;
            var dynamicComposite = new TreeSharp.PrioritySelector(
                global::Bots.DungeonBuddy.Helpers.ScriptHelpers.CreateTankFaceAwayGroupUnit(
                    () =>
                    {
                        evaluations++;
                        return null;
                    },
                    10));
            dynamicComposite.Start(null!);
            Assert.Equal(TreeSharp.RunStatus.Failure, dynamicComposite.Tick(null!));
            dynamicComposite.Stop(null!);
            dynamicComposite.Start(null!);
            Assert.Equal(TreeSharp.RunStatus.Failure, dynamicComposite.Tick(null!));
            dynamicComposite.Stop(null!);
            Assert.Equal(2, evaluations);
        }

        [Fact]
        public void DungeonManager_IsolatesBrokenSiblingScript_AndCompilesRealSunkenTempleAndContinuousEvent()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "CopilotBuddyDungeonManagerTest_" + Guid.NewGuid().ToString("N"));
            string classicDir = Path.Combine(tempRoot, "Classic");
            Directory.CreateDirectory(classicDir);

            try
            {
                string sunkenTempleSource = FindRepoRelativeFile("Dungeon Scripts/Classic/Sunken Temple.cs");
                File.Copy(sunkenTempleSource, Path.Combine(classicDir, "Sunken Temple.cs"));

                File.WriteAllText(
                    Path.Combine(classicDir, "BrokenScript.cs"),
                    "using Bots.DungeonBuddy;\nnamespace BrokenTest { public class BrokenDungeon : Dungeon { public override uint DungeonId => 99998; void Bad() { Bots.DungeonBuddy.Helpers.ScriptHelpers.MissingHelperMethod(); } } }");

                File.WriteAllText(
                    Path.Combine(classicDir, "ContinuousEventScript.cs"),
                    "using Bots.DungeonBuddy;\nusing Bots.DungeonBuddy.Helpers;\nnamespace EventTest { public class ContinuousEventDungeon : Dungeon { public override uint DungeonId => 99999; public void Ping() { ScriptHelpers.NotifyContinuousDungeonEvent(); } } }");

                global::Bots.DungeonBuddy.DungeonManager.ClearRegisteredScriptsForTests();
                int errors = global::Bots.DungeonBuddy.DungeonManager.LoadDungeonScriptsFromRoot(tempRoot, includeBuiltInTypes: false);

                Assert.Equal(1, errors);
                Assert.True(global::Bots.DungeonBuddy.DungeonManager.RegisteredDungeonTypes.ContainsKey(28U));
                Assert.True(global::Bots.DungeonBuddy.DungeonManager.RegisteredDungeonTypes.ContainsKey(99999U));
                Assert.False(global::Bots.DungeonBuddy.DungeonManager.RegisteredDungeonTypes.ContainsKey(99998U));

                using var dungeon = Activator.CreateInstance(global::Bots.DungeonBuddy.DungeonManager.RegisteredDungeonTypes[28U]) as global::Bots.DungeonBuddy.Dungeon;
                Assert.NotNull(dungeon);
                Assert.Equal(28U, dungeon!.DungeonId);

                global::Bots.DungeonBuddy.Profiles.ProfileManager.LoadFromPath(
                    FindRepoRelativeFile("Default Profiles/DungeonBuddy/Classic/Sunken Temple.xml"));
                global::Bots.DungeonBuddy.DungeonManager.SetDungeonById(28U);
                Assert.NotNull(global::Bots.DungeonBuddy.DungeonManager.CurrentDungeon);
                Assert.Equal(28U, global::Bots.DungeonBuddy.DungeonManager.CurrentDungeon!.DungeonId);
                Assert.Equal("SunkenTemple", global::Bots.DungeonBuddy.DungeonManager.CurrentDungeon.GetType().Name);
                Assert.Equal(14, global::Bots.DungeonBuddy.BossManager.Bosses.Count);
            }
            finally
            {
                global::Bots.DungeonBuddy.DungeonManager.ClearRegisteredScriptsForTests();
                global::Bots.DungeonBuddy.BossManager.Reset();
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        [Fact]
        public void AlternativeBossSelection_OnlyAdvancesPastCurrentKillOrderWhenCurrentBossIsBlocked()
        {
            Assert.True(SquadDungeonService.ShouldConsiderAlternativeBoss(1, 3, currentBossBlocked: false));
            Assert.True(SquadDungeonService.ShouldConsiderAlternativeBoss(3, 3, currentBossBlocked: false));
            Assert.False(SquadDungeonService.ShouldConsiderAlternativeBoss(4, 3, currentBossBlocked: false));
            Assert.True(SquadDungeonService.ShouldConsiderAlternativeBoss(4, 3, currentBossBlocked: true));
            Assert.True(SquadDungeonService.ShouldConsiderAlternativeBoss(4, null, currentBossBlocked: false));
        }

        [Fact]
        public void AvoidanceDestinationCheck_RejectsZeroOrUnchangedFallbackPoint()
        {
            var here = new WoWPoint(-460f, -90f, -90.8f);
            Assert.False(SquadDungeonService.HasUsableAvoidanceDestination(here, WoWPoint.Zero));
            Assert.False(SquadDungeonService.HasUsableAvoidanceDestination(here, here));
            Assert.False(SquadDungeonService.HasUsableAvoidanceDestination(here, new WoWPoint(-460.2f, -90.2f, -90.8f)));
            Assert.False(SquadDungeonService.HasUsableAvoidanceDestination(here, new WoWPoint(float.PositiveInfinity, -90f, -90.8f)));
            Assert.False(SquadDungeonService.HasUsableAvoidanceDestination(new WoWPoint(float.NaN, -90f, -90.8f), here));
            Assert.True(SquadDungeonService.HasUsableAvoidanceDestination(here, new WoWPoint(-468f, -90f, -90.8f)));
        }

        [Fact]
        public void SunkenTempleWotlkProfileAndScript_RequireSixDefendersBeforeLairAndParseCleanly()
        {
            global::Bots.DungeonBuddy.BossManager.Reset();
            string xmlPath = FindRepoRelativeFile("Default Profiles/DungeonBuddy/Classic/Sunken Temple.xml");
            var profile = global::Bots.DungeonBuddy.Profiles.Profile.Load(xmlPath, out var errors);

            Assert.Empty(errors);
            Assert.Equal(28U, profile.DungeonId);

            global::Bots.DungeonBuddy.BossManager.PopulateFromProfileAndType(profile, null);
            var requiredBeforeLair = profile.BossEncounters
                .OrderBy(b => b.KillOrder)
                .Take(6)
                .ToList();

            Assert.Equal(
                new uint[] { 5717U, 5716U, 5712U, 5713U, 5714U, 5715U },
                requiredBeforeLair.Select(b => b.Entry).ToArray());
            Assert.All(requiredBeforeLair, b => Assert.False(b.Optional));
            Assert.NotEmpty(requiredBeforeLair[0].Path);

            var ogom = profile.BossEncounters.First(b => b.Entry == 5711U);
            var jammalan = profile.BossEncounters.First(b => b.Entry == 5710U);
            var avatar = profile.BossEncounters.First(b => b.Entry == 8443U);
            var eranikus = profile.BossEncounters.First(b => b.Entry == 5709U);

            Assert.True(ogom.KillOrder > requiredBeforeLair[^1].KillOrder);
            Assert.True(jammalan.KillOrder > ogom.KillOrder);
            Assert.NotEmpty(ogom.Path);
            Assert.True(avatar.Optional);
            Assert.True(eranikus.IsFinal);
            var firstBoss = global::Bots.DungeonBuddy.BossManager.SelectCurrentBoss(false, true);
            Assert.NotNull(firstBoss);
            Assert.Equal(5717U, firstBoss!.Entry);

            string scriptPath = FindRepoRelativeFile("Dungeon Scripts/Classic/Sunken Temple.cs");
            string scriptSource = File.ReadAllText(scriptPath);
            var syntaxTree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(scriptSource);
            Assert.DoesNotContain(
                syntaxTree.GetDiagnostics(),
                d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);

            Assert.Contains("149431", scriptSource);
            Assert.Contains("CallBehaviorMode.CurrentBoss", scriptSource);
            Assert.DoesNotContain("CallBehaviorMode.Proximity", scriptSource);
            Assert.DoesNotContain("[EncounterHandler(8317", scriptSource);
        }

        [Fact]
        public void SelectPrimaryBossNavigationTarget_CommitsSkippedBreadcrumbRouteOnceSelectedLaterBreadcrumbIsReached()
        {
            var c0 = new WoWPoint(10f, 0f, 0f);
            var c1 = new WoWPoint(20f, 0f, 0f);
            var bossLoc = new WoWPoint(40f, 0f, 0f);
            var crumbs = new[] { c0, c1 };
            int breadcrumbIndex = 0;
            int selectedBreadcrumbIndex = -1;

            WoWPoint firstPick = SquadDungeonService.SelectPrimaryBossNavigationTarget(
                new WoWPoint(0f, 0f, 0f),
                crumbs,
                bossLoc,
                eligibleLiveBossLocation: null,
                livePathDist: null,
                rawLiveBossLocation: null,
                activeClosedDoors: null,
                ref breadcrumbIndex,
                ref selectedBreadcrumbIndex,
                pt => pt == c0,
                _ => true,
                out bool blocked1,
                out bool complete1);

            Assert.Equal(c1, firstPick);
            Assert.False(blocked1);
            Assert.False(complete1);
            Assert.Equal(0, breadcrumbIndex);
            Assert.Equal(1, selectedBreadcrumbIndex);

            WoWPoint recoveredPick = SquadDungeonService.SelectPrimaryBossNavigationTarget(
                new WoWPoint(5f, 0f, 0f),
                crumbs,
                bossLoc,
                eligibleLiveBossLocation: null,
                livePathDist: null,
                rawLiveBossLocation: null,
                activeClosedDoors: null,
                ref breadcrumbIndex,
                ref selectedBreadcrumbIndex,
                _ => false,
                _ => true,
                out _,
                out bool recoveredComplete);

            Assert.Equal(c0, recoveredPick);
            Assert.False(recoveredComplete);
            Assert.Equal(0, breadcrumbIndex);
            Assert.Equal(0, selectedBreadcrumbIndex);

            breadcrumbIndex = 0;
            selectedBreadcrumbIndex = 1;
            WoWPoint afterReachingSkipped = SquadDungeonService.SelectPrimaryBossNavigationTarget(
                c1,
                crumbs,
                bossLoc,
                eligibleLiveBossLocation: null,
                livePathDist: null,
                rawLiveBossLocation: null,
                activeClosedDoors: null,
                ref breadcrumbIndex,
                ref selectedBreadcrumbIndex,
                pt => pt == c0,
                _ => true,
                out bool blocked2,
                out bool complete2);

            Assert.Equal(bossLoc, afterReachingSkipped);
            Assert.False(blocked2);
            Assert.True(complete2);
            Assert.Equal(2, breadcrumbIndex);
            Assert.Equal(-1, selectedBreadcrumbIndex);
        }

        [Fact]
        public void ComputeTankFaceAwayPoint_RotatesOppositePartyMidAngleByPi()
        {
            var boss = new WoWPoint(100f, 200f, 0f);
            float distance = 8f;

            WoWPoint oppositeEast = global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ComputeTankFaceAwayPoint(boss, distance, 0f);
            Assert.Equal(92f, oppositeEast.X, 3);
            Assert.Equal(200f, oppositeEast.Y, 3);

            WoWPoint oppositeNortheast = global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ComputeTankFaceAwayPoint(boss, distance, (float)(Math.PI / 4.0));
            Assert.True(oppositeNortheast.X < boss.X);
            Assert.True(oppositeNortheast.Y < boss.Y);
            Assert.Equal(distance, boss.Distance2D(oppositeNortheast), 3);
        }

        [Fact]
        public void ComputePartyMidAngle_FacesTankAwayFromPartyAcrossPiBoundary()
        {
            var boss = new WoWPoint(100f, 200f, 0f);
            float midAngle = global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ComputePartyMidAngle(
                [MathF.PI - 0.1f, -MathF.PI + 0.1f]);

            Assert.Equal(MathF.PI, MathF.Abs(midAngle), 3);
            WoWPoint destination = global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ComputeTankFaceAwayPoint(boss, 8f, midAngle);
            Assert.Equal(108f, destination.X, 3);
            Assert.Equal(200f, destination.Y, 3);
            Assert.Equal(-1.25f, global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ComputePartyMidAngle([-1.25f]));
        }

        [Fact]
        public void ComputePartyMidAngle_UsesSpanMidpointSoThreeToOneSplitIsNotPulledToTheMajority()
        {
            float majorityNearEast = global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ComputePartyMidAngle(
                [-0.2f, 0f, 0.2f, 2.6f]);
            Assert.Equal(1.2f, majorityNearEast, 3);

            float majorityNearWest = global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ComputePartyMidAngle(
                [-0.2f, 2.6f, 2.6f, 2.6f]);
            Assert.Equal(majorityNearEast, majorityNearWest, 3);

            float splitAcrossBoundary = global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ComputePartyMidAngle(
                [3.0f, -3.0f, -2.9f, 0.5f]);
            Assert.Equal(1.9416f, splitAcrossBoundary, 3);
        }

        [Fact]
        public void SelectFallbackHotspot_SkipsHotspotsCrossedByObservedClosedDoors()
        {
            var player = new WoWPoint(-560f, -65f, -90.8f);
            var door = new SquadDungeonService.ClosedDoorObstacleCandidate(
                149431U,
                "Forcefield",
                new WoWPoint(-518f, -85.5f, -90.8f));
            var behindDoorHotspot = new WoWPoint(-500f, -85.5f, -90.8f);
            var reachableHotspot = new WoWPoint(-540f, -50f, -90.8f);
            int hotspotIndex = 0;
            var visited = new HashSet<int>();

            WoWPoint selected = SquadDungeonService.SelectFallbackHotspot(
                player,
                new[] { behindDoorHotspot, reachableHotspot },
                ref hotspotIndex,
                visited,
                _ => false,
                new[] { door },
                (from, to) => to == behindDoorHotspot
                    ? new[] { from, door.Location, to }
                    : new[] { from, new WoWPoint(-550f, -55f, -90.8f), to });

            Assert.Equal(reachableHotspot, selected);
            Assert.Equal(0, hotspotIndex);

            WoWPoint noneReachable = SquadDungeonService.SelectFallbackHotspot(
                player,
                new[] { behindDoorHotspot },
                ref hotspotIndex,
                new HashSet<int>(),
                _ => false,
                new[] { door },
                (from, to) => new[] { from, door.Location, to });

            Assert.Equal(WoWPoint.Zero, noneReachable);
        }

        [Fact]
        public void SunkenTempleUnderwaterEntrance_RoutesSurfaceRoofDiveAndTunnelStagesCleanly()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "CopilotBuddySunkenEntranceTest_" + Guid.NewGuid().ToString("N"));
            string classicDir = Path.Combine(tempRoot, "Classic");
            Directory.CreateDirectory(classicDir);

            try
            {
                File.Copy(
                    FindRepoRelativeFile("Dungeon Scripts/Classic/Sunken Temple.cs"),
                    Path.Combine(classicDir, "Sunken Temple.cs"));

                global::Bots.DungeonBuddy.DungeonManager.ClearRegisteredScriptsForTests();
                int errors = global::Bots.DungeonBuddy.DungeonManager.LoadDungeonScriptsFromRoot(tempRoot, includeBuiltInTypes: false);
                Assert.Equal(0, errors);
                Assert.True(global::Bots.DungeonBuddy.DungeonManager.RegisteredDungeonTypes.TryGetValue(28U, out var stType));

                using var dungeon = Activator.CreateInstance(stType!) as global::Bots.DungeonBuddy.Dungeon;
                Assert.NotNull(dungeon);

                WoWPoint entrance = dungeon!.Entrance;
                Assert.True(dungeon.HandlesEntranceApproach(entrance));

                var resolveMethod = stType!.GetMethod("ResolveEntranceApproach");
                Assert.NotNull(resolveMethod);

                static (string Phase, WoWPoint Waypoint) Resolve(
                    System.Reflection.MethodInfo method,
                    WoWPoint pos,
                    bool isSwimming,
                    bool hasLiquid,
                    WoWPoint dest)
                {
                    object?[] args = { pos, isSwimming, hasLiquid, dest, WoWPoint.Zero };
                    object? result = method.Invoke(null, args);
                    return (result!.ToString()!, (WoWPoint)args[4]!);
                }

                var graveyard = Resolve(resolveMethod!, new WoWPoint(-10567.8f, -3377.2f, 22.3f), false, false, entrance);
                Assert.Equal("SurfaceApproach", graveyard.Phase);
                Assert.True(graveyard.Waypoint.Y > -3850f);

                var stuckAbovePortal = Resolve(resolveMethod!, new WoWPoint(-10292.5f, -3990.7f, 18.33f), false, true, entrance);
                Assert.Equal("SurfaceApproach", stuckAbovePortal.Phase);
                Assert.Equal(graveyard.Waypoint, stuckAbovePortal.Waypoint);
                Assert.Equal(
                    stuckAbovePortal.Waypoint,
                    global::Bots.DungeonBuddy.DungeonManager.ResolveEntranceApproachWaypoint(28U, new WoWPoint(-10292.5f, -3990.7f, 18.33f), entrance));

                var breakSurface = Resolve(resolveMethod!, new WoWPoint(-10272.6f, -3844.0f, 18.33f), false, true, entrance);
                Assert.Equal("BreakWaterSurface", breakSurface.Phase);
                Assert.True(breakSurface.Waypoint.Z < -30f);

                Assert.True(PartyGrindBot.ShouldResetGhostApproachProgress(stuckAbovePortal.Waypoint, breakSurface.Waypoint));

                var divingDown = Resolve(resolveMethod!, new WoWPoint(-10272.6f, -3846.0f, 5.0f), true, false, entrance);
                Assert.Equal("SwimDiveToDoor", divingDown.Phase);
                Assert.Equal(breakSurface.Waypoint, divingDown.Waypoint);

                var swimThroughArch = Resolve(resolveMethod!, new WoWPoint(-10272.6f, -3856.0f, -35.0f), true, false, entrance);
                Assert.Equal("SwimToVestibule", swimThroughArch.Phase);
                Assert.True(swimThroughArch.Waypoint.Y < -3868f && swimThroughArch.Waypoint.Z <= -38f);

                var stillWetPastArch = Resolve(resolveMethod!, new WoWPoint(-10272.6f, -3871.0f, -39.0f), true, false, entrance);
                Assert.Equal("SwimToVestibule", stillWetPastArch.Phase);
                Assert.True(stillWetPastArch.Waypoint.Y < -3900f);

                var dryVestibule = Resolve(resolveMethod!, new WoWPoint(-10272.6f, -3871.0f, -39.0f), false, false, entrance);
                Assert.Equal("TunnelNavigate", dryVestibule.Phase);
                Assert.Equal(stillWetPastArch.Waypoint, dryVestibule.Waypoint);

                var stairs = Resolve(resolveMethod!, new WoWPoint(-10272.6f, -3915.2f, -55.8f), false, false, entrance);
                Assert.Equal("TunnelNavigate", stairs.Phase);
                Assert.True(stairs.Waypoint.Y < -3930f && stairs.Waypoint.Z < -65f);

                var lowerHall = Resolve(resolveMethod!, new WoWPoint(-10282.0f, -3940.4f, -70.9f), false, false, entrance);
                Assert.Equal("TunnelNavigate", lowerHall.Phase);
                Assert.True(lowerHall.Waypoint.Y < -3980f);

                var nearPortal = Resolve(resolveMethod!, new WoWPoint(-10290.0f, -3990.5f, -70.8f), false, false, entrance);
                Assert.Equal("DirectPortal", nearPortal.Phase);
                Assert.Equal(entrance, nearPortal.Waypoint);
            }
            finally
            {
                global::Bots.DungeonBuddy.DungeonManager.ClearRegisteredScriptsForTests();
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        [Fact]
        public void BossManager_SkipsAbsentLocationlessBossesBehindNavigableOnes_UntilLiveOrFinal()
        {
            global::Bots.DungeonBuddy.BossManager.Reset();
            var xml = System.Xml.Linq.XElement.Parse(@"
                <DungeonBuddyProfile>
                    <Name>Zul'Farrak</Name>
                    <DungeonId>24</DungeonId>
                    <BossEncounters>
                        <Boss isFinal=""false"" entry=""10080"" name=""Sandarr Dunereaver"" killOrder=""1"" optional=""true"" />
                        <Boss isFinal=""false"" entry=""10082"" name=""Zerillis"" killOrder=""2"" optional=""false"" />
                        <Boss isFinal=""false"" entry=""7272"" name=""Theka the Martyr"" killOrder=""3"" optional=""false"">
                            <Path>
                                <Hotspot X=""1770.063"" Y=""855.9508"" Z=""8.880851"" />
                            </Path>
                        </Boss>
                        <Boss isFinal=""false"" entry=""7273"" name=""Gahz'rilla"" killOrder=""7"" optional=""true"" X=""1677.47"" Y=""1223.534"" Z=""8.87708"" />
                        <Boss isFinal=""true"" entry=""7267"" name=""Chief Ukorz Sandscalp"" killOrder=""9"" optional=""false"" X=""1726.733"" Y=""1018.31"" Z=""54.88902"" />
                    </BossEncounters>
                </DungeonBuddyProfile>");
            var profile = global::Bots.DungeonBuddy.Profiles.Profile.Load(xml, out var errors);
            Assert.Empty(errors);

            global::Bots.DungeonBuddy.BossManager.PopulateFromProfileAndType(profile, null);

            var absentPick = global::Bots.DungeonBuddy.BossManager.SelectCurrentBoss(
                killOptionalBosses: true,
                isHorde: true,
                isLiveUnitPresent: _ => false);
            Assert.NotNull(absentPick);
            Assert.Equal(7272U, absentPick!.Entry);

            var liveRarePick = global::Bots.DungeonBuddy.BossManager.SelectCurrentBoss(
                killOptionalBosses: true,
                isHorde: true,
                isLiveUnitPresent: entry => entry == 10080U);
            Assert.NotNull(liveRarePick);
            Assert.Equal(10080U, liveRarePick!.Entry);

            global::Bots.DungeonBuddy.BossManager.MarkBossDead(7267U);
            Assert.Null(global::Bots.DungeonBuddy.BossManager.SelectCurrentBoss(
                killOptionalBosses: true,
                isHorde: true,
                isLiveUnitPresent: _ => false));
        }

        [Fact]
        public void BossManager_EncounterHandlerOnLocationlessBoss_DoesNotOverrideProfileNavData()
        {
            global::Bots.DungeonBuddy.BossManager.Reset();
            var xml = System.Xml.Linq.XElement.Parse(@"
                <DungeonBuddyProfile>
                    <Name>Zul'Farrak With Handler</Name>
                    <DungeonId>24</DungeonId>
                    <BossEncounters>
                        <Boss isFinal=""false"" entry=""10080"" name=""Sandarr Dunereaver"" killOrder=""1"" optional=""true"" />
                        <Boss isFinal=""false"" entry=""7272"" name=""Theka the Martyr"" killOrder=""3"" optional=""false"">
                            <Path>
                                <Hotspot X=""1770.063"" Y=""855.9508"" Z=""8.880851"" />
                            </Path>
                        </Boss>
                        <Boss isFinal=""true"" entry=""7267"" name=""Chief Ukorz Sandscalp"" killOrder=""9"" optional=""false"" X=""1726.733"" Y=""1018.31"" Z=""54.88902"" />
                    </BossEncounters>
                </DungeonBuddyProfile>");
            var profile = global::Bots.DungeonBuddy.Profiles.Profile.Load(xml, out var errors);
            Assert.Empty(errors);

            global::Bots.DungeonBuddy.BossManager.PopulateFromProfileAndType(
                profile,
                typeof(FakeSandarrEncounterDungeon));

            var sandarr = global::Bots.DungeonBuddy.BossManager.Bosses.First(b => b.Entry == 10080U);
            Assert.False(sandarr.HasNavigationData, "Profile-derived HasNavigationData=false must not be overridden by EncounterHandler");

            var withoutLive = global::Bots.DungeonBuddy.BossManager.SelectCurrentBoss(
                killOptionalBosses: true, isHorde: true, isLiveUnitPresent: _ => false);
            Assert.Equal(7272U, withoutLive?.Entry);

            var withLive = global::Bots.DungeonBuddy.BossManager.SelectCurrentBoss(
                killOptionalBosses: true, isHorde: true, isLiveUnitPresent: entry => entry == 10080U);
            Assert.Equal(10080U, withLive?.Entry);
        }

        private sealed class FakeSandarrEncounterDungeon : global::Bots.DungeonBuddy.Dungeon
        {
            public override uint DungeonId => 24U;
            [global::Bots.DungeonBuddy.Attributes.EncounterHandler(10080, "Sandarr Dunereaver")]
            public TreeSharp.Composite SandarrHandler() => new TreeSharp.PrioritySelector();
        }

        [Fact]
        public void ZulFarrakProfileAndScript_HaveValidRareBossFlagsAndCompileCleanly()
        {
            var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !System.IO.File.Exists(System.IO.Path.Combine(dir.FullName, "CopilotBuddy.csproj")))
                dir = dir.Parent;
            Assert.NotNull(dir);
            string repoRoot = dir!.FullName;
            string profilePath = System.IO.Path.Combine(repoRoot, "Default Profiles", "DungeonBuddy", "Classic", "Zul'Farrak.xml");
            string scriptPath = System.IO.Path.Combine(repoRoot, "Dungeon Scripts", "Classic", "Zul'Farrak.cs");

            var profile = global::Bots.DungeonBuddy.Profiles.Profile.Load(profilePath, out var errors);
            Assert.Empty(errors);
            Assert.Equal(24U, profile.DungeonId);

            var sandarr = profile.BossEncounters.First(b => b.Entry == 10080U);
            var zerillis = profile.BossEncounters.First(b => b.Entry == 10082U);
            var gahzrilla = profile.BossEncounters.First(b => b.Entry == 7273U);
            Assert.True(sandarr.Optional);
            Assert.True(zerillis.Optional);
            Assert.Equal(7, gahzrilla.KillOrder);
            Assert.Single(profile.BossEncounters, b => b.KillOrder == 1);

            var loader = new global::Styx.Loaders.DynamicLoader<global::Bots.DungeonBuddy.Dungeon>(scriptPath, compileSource: true);
            Assert.NotNull(loader.CompilerResults);
            Assert.DoesNotContain(loader.CompilerResults.Errors.Cast<System.CodeDom.Compiler.CompilerError>(), e => !e.IsWarning);
            Assert.Single(loader);
            Assert.Equal(24U, loader[0].DungeonId);
        }

        [Fact]
        public void ClosedDoorObstacle_DetectsDoorAtConvexBendVertexWithoutBreakingSingleSegmentBounds()
        {
            var from = new WoWPoint(0.15f, -111.72f, -41.34f);
            var step = new WoWPoint(11.70f, -122.19f, -42.0f);
            var objective = new WoWPoint(461.32f, 57.71f, 9.62f);
            var door = new SquadDungeonService.ClosedDoorObstacleCandidate(
                181766U,
                "Doodad_Hellfire_DW_PrisonEntry01",
                new WoWPoint(-3.25f, -115.50f, -52.84f));
            var bendCornerPath = new[]
            {
                new WoWPoint(-0.00f, -111.72f, -41.28f),
                new WoWPoint(-0.00f, -115.45f, -41.41f),
                new WoWPoint(2.42f, -118.79f, -41.58f),
                step
            };

            var found = SquadDungeonService.FindBlockingClosedDoor(
                from,
                step,
                objective,
                bendCornerPath,
                new[] { door });

            Assert.True(found.HasValue);
            Assert.Equal(181766U, found.Value.Entry);

            var backtrackDetour = new[]
            {
                new WoWPoint(-0.00f, -111.72f, -41.28f),
                new WoWPoint(-0.00f, -110.31f, -41.23f),
                new WoWPoint(0.30f, -109.09f, -41.18f),
                new WoWPoint(5.15f, -99.70f, -41.18f),
                objective
            };
            Assert.False(SquadDungeonService.DoesPathCrossAnyClosedDoor(
                from,
                backtrackDetour,
                objective,
                new[] { door }));

            Assert.False(SquadDungeonService.IsPointNearCorridorSegment(
                new WoWPoint(10f, 21f, 0f),
                new WoWPoint(10f, 10f, 0f),
                new WoWPoint(10f, 20f, 0f)));

            Assert.False(SquadDungeonService.IsPointNearCorridorSegment(
                new WoWPoint(24f, 10f, 0f),
                new WoWPoint(10f, 10f, 0f),
                new WoWPoint(20f, 10f, 0f),
                allowBeyondEndpoint: true));
        }

        [Fact]
        public void ClosedDoorOpenability_RequiresUsableInteractRangeFlagsAndUnlockedState()
        {
            Assert.False(SquadDungeonService.IsDoorOpenableForNavigation(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.NoDespawn,
                hasDoorSubObject: true,
                withinInteractRange: false,
                canUse: true,
                canUseNow: true));

            Assert.False(SquadDungeonService.IsDoorOpenableForNavigation(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.None,
                hasDoorSubObject: true,
                withinInteractRange: true,
                canUse: false,
                canUseNow: true));

            Assert.False(SquadDungeonService.IsDoorOpenableForNavigation(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.NotSelectable,
                hasDoorSubObject: true,
                withinInteractRange: true,
                canUse: true,
                canUseNow: true));

            Assert.False(SquadDungeonService.IsDoorOpenableForNavigation(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.ConditionInteract,
                hasDoorSubObject: true,
                withinInteractRange: true,
                canUse: true,
                canUseNow: true));

            Assert.False(SquadDungeonService.IsDoorOpenableForNavigation(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.Locked,
                hasDoorSubObject: true,
                withinInteractRange: true,
                canUse: true,
                canUseNow: true));

            Assert.True(SquadDungeonService.IsDoorOpenableForNavigation(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.Locked,
                hasDoorSubObject: true,
                withinInteractRange: true,
                canUse: true,
                canUseNow: true,
                requiredItem: 7146U,
                carriedItemCount: 1));

            Assert.False(SquadDungeonService.IsDoorOpenableForNavigation(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.None,
                hasDoorSubObject: false,
                withinInteractRange: true,
                canUse: true,
                canUseNow: true));

            Assert.True(SquadDungeonService.IsDoorOpenableForNavigation(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.None,
                hasDoorSubObject: true,
                withinInteractRange: true,
                canUse: true,
                canUseNow: true));

            Assert.True(SquadDungeonService.IsDoorOpenableForNavigation(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                Styx.WoWInternals.WoWObjects.GameObjectFlags.None,
                hasDoorSubObject: true,
                withinInteractRange: true,
                canUse: true,
                canUseNow: true,
                requiredItem: 7146U,
                carriedItemCount: 0));

            Assert.True(SquadDungeonService.IsCanUseNowSatisfiedForApproach(
                canUseNow: false,
                reason: Styx.GameError.OutOfRange,
                allowApproach: true,
                withinInteractRange: false));
            Assert.True(SquadDungeonService.IsCanUseNowSatisfiedForApproach(
                canUseNow: false,
                reason: Styx.GameError.UseTooFar,
                allowApproach: true,
                withinInteractRange: false));
            Assert.True(SquadDungeonService.IsCanUseNowSatisfiedForApproach(
                canUseNow: false,
                reason: Styx.GameError.TooFarToInteract,
                allowApproach: true,
                withinInteractRange: false));
            Assert.False(SquadDungeonService.IsCanUseNowSatisfiedForApproach(
                canUseNow: false,
                reason: Styx.GameError.DoorLocked,
                allowApproach: true,
                withinInteractRange: false));
            Assert.False(SquadDungeonService.IsCanUseNowSatisfiedForApproach(
                canUseNow: false,
                reason: Styx.GameError.OutOfRange,
                allowApproach: false,
                withinInteractRange: false));
            Assert.False(SquadDungeonService.IsCanUseNowSatisfiedForApproach(
                canUseNow: false,
                reason: Styx.GameError.OutOfRange,
                allowApproach: true,
                withinInteractRange: true));

            Assert.False(SquadDungeonService.ShouldRemoveObservedClosedDoor(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                canPlayerOpenDoor: false));
            Assert.True(SquadDungeonService.ShouldRemoveObservedClosedDoor(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Active,
                canPlayerOpenDoor: false));
            Assert.True(SquadDungeonService.ShouldRemoveObservedClosedDoor(
                Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready,
                canPlayerOpenDoor: true));

            var player = new WoWPoint(0.15f, -111.72f, -41.34f);
            var sixYardsAhead = new WoWPoint(0.15f, -117.72f, -41.34f);
            var levelDoorAhead = new WoWPoint(0.15f, -119.72f, -41.34f);
            var elevatedDoor = new WoWPoint(-3.25f, -115.50f, -52.84f);
            Assert.True(SquadDungeonService.IsDoorReachableOrApproachable(
                withinInteractRange: false,
                allowApproach: true,
                around: player,
                doorLocation: sixYardsAhead,
                interactRange: 5f));
            Assert.True(SquadDungeonService.IsDoorReachableOrApproachable(
                withinInteractRange: false,
                allowApproach: true,
                around: player,
                doorLocation: levelDoorAhead,
                interactRange: 5f));
            Assert.False(SquadDungeonService.IsDoorReachableOrApproachable(
                withinInteractRange: false,
                allowApproach: true,
                around: player,
                doorLocation: elevatedDoor,
                interactRange: 5f));
            Assert.False(SquadDungeonService.IsDoorReachableOrApproachable(
                withinInteractRange: false,
                allowApproach: false,
                around: player,
                doorLocation: levelDoorAhead,
                interactRange: 5f));
        }

        [Fact]
        public void ClosedDoorObstacle_GatesPathProbingByReach()
        {
            var player = new WoWPoint(0.15f, -111.72f, -41.34f);
            var door = new SquadDungeonService.ClosedDoorObstacleCandidate(
                181766U,
                "Doodad_Hellfire_DW_PrisonEntry01",
                new WoWPoint(-3.25f, -115.50f, -52.84f));
            var distantDoor = new SquadDungeonService.ClosedDoorObstacleCandidate(
                181819U,
                "FarDoor",
                new WoWPoint(0.15f, -135.0f, -41.34f));

            Assert.False(SquadDungeonService.HasCandidateClosedDoorWithinReach(player, new[] { distantDoor }));
            Assert.True(SquadDungeonService.HasCandidateClosedDoorWithinReach(player, new[] { distantDoor, door }));
        }

        [Fact]
        public void ClosedDoorObstacle_EscalatesRepeatedDetourFailuresToObjectiveBlacklist()
        {
            var door = new SquadDungeonService.ClosedDoorObstacleCandidate(
                181766U,
                "Doodad_Hellfire_DW_PrisonEntry01",
                new WoWPoint(-3.25f, -115.50f, -52.84f));
            var otherDoor = new SquadDungeonService.ClosedDoorObstacleCandidate(
                181819U,
                "OtherDoor",
                new WoWPoint(50.0f, -20.0f, -40.0f));
            var step = new WoWPoint(11.70f, -122.19f, -42.0f);
            var nearObjectiveStep = new WoWPoint(459.0f, 57.71f, 9.62f);
            var objective = new WoWPoint(461.32f, 57.71f, 9.62f);

            uint trackedMapId = 0;
            SquadDungeonService.ClosedDoorObstacleCandidate? trackedDoor = null;
            var trackedObjective = WoWPoint.Zero;
            int failures = 0;
            long lastFailureUtcMs = 0L;
            bool noDetour = false;
            Assert.False(PartyGrindBot.ShouldEscalateDoorDetourFailure(
                542U,
                door,
                objective,
                ref trackedMapId,
                ref trackedDoor,
                ref trackedObjective,
                ref failures,
                ref lastFailureUtcMs,
                1_000_000L,
                ref noDetour));
            Assert.Equal(0, failures);

            bool discoveryDetour = true;
            Assert.False(PartyGrindBot.ShouldEscalateDoorDetourFailure(
                542U,
                door,
                objective,
                ref trackedMapId,
                ref trackedDoor,
                ref trackedObjective,
                ref failures,
                ref lastFailureUtcMs,
                1_000_600L,
                ref discoveryDetour));
            Assert.True(discoveryDetour);
            Assert.Equal(0, failures);
            Assert.Equal(542U, trackedMapId);

            for (int i = 1; i < SquadDungeonService.DungeonStepMaxConsecutiveFailures; i++)
            {
                bool detourAvailable = true;
                Assert.False(PartyGrindBot.ShouldEscalateDoorDetourFailure(
                    542U,
                    door,
                    objective,
                    ref trackedMapId,
                    ref trackedDoor,
                    ref trackedObjective,
                    ref failures,
                    ref lastFailureUtcMs,
                    1_000_600L + (i * 600L),
                    ref detourAvailable));
                Assert.True(detourAvailable);
            }

            bool switchedDoorDetour = true;
            long switchUtcMs = 1_000_600L + (SquadDungeonService.DungeonStepMaxConsecutiveFailures * 600L);
            Assert.False(PartyGrindBot.ShouldEscalateDoorDetourFailure(
                542U,
                otherDoor,
                objective,
                ref trackedMapId,
                ref trackedDoor,
                ref trackedObjective,
                ref failures,
                ref lastFailureUtcMs,
                switchUtcMs,
                ref switchedDoorDetour));
            Assert.Equal(0, failures);

            for (int i = 1; i < SquadDungeonService.DungeonStepMaxConsecutiveFailures; i++)
            {
                bool detourAvailable = true;
                var jitteredObjective = i == 1
                    ? new WoWPoint(objective.X + 0.10f, objective.Y - 0.10f, objective.Z)
                    : objective;
                Assert.False(PartyGrindBot.ShouldEscalateDoorDetourFailure(
                    542U,
                    otherDoor,
                    jitteredObjective,
                    ref trackedMapId,
                    ref trackedDoor,
                    ref trackedObjective,
                    ref failures,
                    ref lastFailureUtcMs,
                    switchUtcMs + (i * 600L),
                    ref detourAvailable));
                Assert.True(detourAvailable);
            }

            bool finalDetourAvailable = true;
            long escalateUtcMs = switchUtcMs + (SquadDungeonService.DungeonStepMaxConsecutiveFailures * 600L);
            Assert.True(PartyGrindBot.ShouldEscalateDoorDetourFailure(
                542U,
                otherDoor,
                objective,
                ref trackedMapId,
                ref trackedDoor,
                ref trackedObjective,
                ref failures,
                ref lastFailureUtcMs,
                escalateUtcMs,
                ref finalDetourAvailable));
            Assert.False(finalDetourAvailable);

            var nearbyNewObjective = new WoWPoint(463.32f, 57.71f, 9.62f);
            bool resetOnObjectiveChange = true;
            trackedObjective = objective;
            failures = 2;
            lastFailureUtcMs = escalateUtcMs;
            Assert.False(PartyGrindBot.ShouldEscalateDoorDetourFailure(
                542U,
                otherDoor,
                nearbyNewObjective,
                ref trackedMapId,
                ref trackedDoor,
                ref trackedObjective,
                ref failures,
                ref lastFailureUtcMs,
                escalateUtcMs + 600L,
                ref resetOnObjectiveChange));
            Assert.True(resetOnObjectiveChange);
            Assert.Equal(0, failures);

            var observed = new Dictionary<(uint Entry, int X, int Y, int Z, uint MapId), SquadDungeonService.ObservedClosedDoor>();
            var firstLegStart = new WoWPoint(100f, 100f, 1f);
            var firstLegMidStep = new WoWPoint(110f, 100f, 1f);
            var firstLegEnd = new WoWPoint(120f, 100f, 1f);
            SquadDungeonService.RecordObservedClosedDoor(
                observed,
                542U,
                door,
                escalateUtcMs,
                SquadDungeonService.DoorBlockedStepBlacklistCooldownMs,
                objective,
                nearObjectiveStep,
                blacklistObjective: false);
            var blockedPoints = observed.Values.Single().BlockedPoints;
            Assert.True(SquadDungeonService.IsNavPointBlacklisted(blockedPoints, 542U, nearObjectiveStep, escalateUtcMs));
            SquadDungeonService.ClearDoorBlacklistEntriesOnDetour(
                observed,
                542U,
                from: WoWPoint.Zero,
                nearObjectiveStep,
                new[] { nearObjectiveStep, objective });
            Assert.False(SquadDungeonService.IsNavPointBlacklisted(blockedPoints, 542U, nearObjectiveStep, escalateUtcMs));

            SquadDungeonService.RecordObservedClosedDoor(
                observed,
                542U,
                door,
                escalateUtcMs,
                SquadDungeonService.DoorBlockedStepBlacklistCooldownMs,
                objective,
                firstLegMidStep,
                blacklistObjective: true);
            Assert.True(SquadDungeonService.IsNavPointBlacklisted(blockedPoints, 542U, objective, escalateUtcMs));
            SquadDungeonService.ClearDoorBlacklistEntriesOnDetour(
                observed,
                542U,
                firstLegStart,
                firstLegMidStep,
                new[] { firstLegEnd, new WoWPoint(460.0f, 57.71f, 9.62f) },
                objective);
            Assert.False(SquadDungeonService.IsNavPointBlacklisted(blockedPoints, 542U, firstLegMidStep, escalateUtcMs));
            Assert.False(SquadDungeonService.IsNavPointBlacklisted(blockedPoints, 542U, objective, escalateUtcMs));

            var sharedStep = new WoWPoint(15f, -100f, -41.34f);
            SquadDungeonService.RecordObservedClosedDoor(
                observed,
                542U,
                otherDoor,
                escalateUtcMs,
                SquadDungeonService.DoorBlockedStepBlacklistCooldownMs,
                objective,
                sharedStep,
                blacklistObjective: false);
            var otherBlockedPoints = observed.Single(kv => kv.Key.Entry == otherDoor.Entry).Value.BlockedPoints;
            Assert.True(SquadDungeonService.IsNavPointBlacklisted(otherBlockedPoints, 542U, sharedStep, escalateUtcMs));
            SquadDungeonService.ClearDoorBlacklistEntriesOnDetour(
                observed,
                542U,
                firstLegStart,
                sharedStep,
                new[] { sharedStep, objective },
                objective);
            Assert.False(SquadDungeonService.IsNavPointBlacklisted(otherBlockedPoints, 542U, sharedStep, escalateUtcMs));

            var sameKeyObjective = new WoWPoint(461.32f, 57.71f, 9.62f);
            var sameKeyStep = new WoWPoint(461.10f, 57.60f, 9.62f);
            SquadDungeonService.RecordObservedClosedDoor(
                observed,
                542U,
                door,
                escalateUtcMs,
                SquadDungeonService.DoorBlockedStepBlacklistCooldownMs,
                sameKeyObjective,
                sameKeyStep,
                blacklistObjective: false);
            Assert.False(SquadDungeonService.IsNavPointBlacklisted(blockedPoints, 542U, sameKeyObjective, escalateUtcMs));

            var service = new SquadDungeonService();
            service.RecordClosedDoorObjectiveBlacklist(542U, door, objective, step, escalateUtcMs);
            Assert.True(service.IsDungeonNavigationPointBlacklisted(542U, objective, escalateUtcMs));
            Assert.True(service.IsDungeonNavigationPointBlacklisted(542U, step, escalateUtcMs));
        }

        [Fact]
        public void FindBlockingClosedDoor_StartOnlyObjectiveRoute_DoesNotMaskStepRouteExtension()
        {
            var me = new WoWPoint(0f, 0f, -41.34f);
            var step = new WoWPoint(5f, 0f, -41.34f);
            var objective = new WoWPoint(15f, 16f, -41.34f);
            var closedDoor = new SquadDungeonService.ClosedDoorObstacleCandidate(
                181766,
                "Gate",
                new WoWPoint(10f, 0f, -41.34f));

            Assert.False(SquadDungeonService.HasUsablePathDirection(me, new[] { me }));
            Assert.False(SquadDungeonService.HasUsablePathDirection(me, new[] { me, new WoWPoint(0f, 0f, -41.30f) }));
            Assert.True(SquadDungeonService.HasUsablePathDirection(me, new[] { me, step }));

            var foundWithStartOnlyObjective = SquadDungeonService.FindBlockingClosedDoor(
                me,
                step,
                objective,
                new[] { me, step },
                new[] { closedDoor },
                objectivePathPoints: new[] { me });
            Assert.Equal(closedDoor, foundWithStartOnlyObjective);

            var foundWithoutStepRoute = SquadDungeonService.FindBlockingClosedDoor(
                me,
                WoWPoint.Zero,
                objective,
                null,
                new[] { closedDoor },
                objectivePathPoints: new[] { me });
            Assert.Null(foundWithoutStepRoute);

            var foundTurningAway = SquadDungeonService.FindBlockingClosedDoor(
                me,
                step,
                objective,
                new[] { me, step },
                new[] { closedDoor },
                objectivePathPoints: new[] { me, new WoWPoint(-8f, 0f, -41.34f) });
            Assert.Null(foundTurningAway);

            var ledgeDoor = new SquadDungeonService.ClosedDoorObstacleCandidate(
                181766,
                "Gate",
                new WoWPoint(110f, 100f, 2f));
            var foundAfterVerticalLeg = SquadDungeonService.FindBlockingClosedDoor(
                new WoWPoint(100f, 100f, 0f),
                WoWPoint.Zero,
                new WoWPoint(130f, 100f, 0f),
                null,
                new[] { ledgeDoor },
                objectivePathPoints: new[]
                {
                    new WoWPoint(109f, 100f, 0f),
                    new WoWPoint(109f, 100f, 2f)
                });
            Assert.Equal(ledgeDoor, foundAfterVerticalLeg);
        }

        [Fact]
        public void UpdateExitMovementStalled_DetectsStallAndOscillationAndResetsAfterPauseOrProgress()
        {
            var service = new SquadDungeonService();
            var exit = new WoWPoint(60f, 100f, 0f);
            var posA = new WoWPoint(10f, 100f, 0f);
            var posB = new WoWPoint(10f, 107f, 0f);

            Assert.False(service.UpdateExitMovementStalled(542U, posA, exit, 1000L, MoveResult.Moved));
            Assert.False(service.UpdateExitMovementStalled(542U, posB, exit, 2500L, MoveResult.Moved));
            Assert.False(service.UpdateExitMovementStalled(542U, posA, exit, 4000L, MoveResult.Moved));
            Assert.False(service.UpdateExitMovementStalled(542U, posB, exit, 5500L, MoveResult.Moved));
            Assert.False(service.UpdateExitMovementStalled(542U, posA, exit, 6900L, MoveResult.Moved));
            Assert.True(service.UpdateExitMovementStalled(542U, posB, exit, 7000L, MoveResult.Moved));

            Assert.False(service.UpdateExitMovementStalled(542U, posA, exit, 10000L, MoveResult.Moved));
            Assert.False(service.UpdateExitMovementStalled(542U, new WoWPoint(11f, 100f, 0f), exit, 11500L, MoveResult.Moved));
            Assert.False(service.UpdateExitMovementStalled(542U, new WoWPoint(12f, 100f, 0f), exit, 13000L, MoveResult.Moved));
            Assert.False(service.UpdateExitMovementStalled(542U, new WoWPoint(12f, 100f, 0f), exit, 14500L, MoveResult.Moved));

            Assert.False(service.UpdateExitMovementStalled(542U, new WoWPoint(12f, 100f, 0f), exit, 15500L, MoveResult.PathGenerationFailed));
            Assert.False(service.UpdateExitMovementStalled(542U, new WoWPoint(12f, 100f, 0f), exit, 16000L, MoveResult.Moved));
            Assert.False(service.UpdateExitMovementStalled(542U, new WoWPoint(12f, 100f, 0f), exit, 17500L, MoveResult.Moved));
            Assert.False(service.UpdateExitMovementStalled(542U, new WoWPoint(12f, 100f, 0f), exit, 19000L, MoveResult.Moved));
            Assert.False(service.UpdateExitMovementStalled(542U, new WoWPoint(12f, 100f, 0f), exit, 20400L, MoveResult.Moved));
            Assert.True(service.UpdateExitMovementStalled(542U, new WoWPoint(12f, 100f, 0f), exit, 20500L, MoveResult.Moved));

            long t = 25000L;
            bool hitDetourCap = false;
            for (int stepIdx = 0; stepIdx < 16; stepIdx++)
            {
                double angle = (stepIdx % 8) * (Math.PI / 4.0);
                var ringPoint = new WoWPoint(
                    exit.X + (float)(10.0 * Math.Cos(angle)),
                    exit.Y + (float)(10.0 * Math.Sin(angle)),
                    0f);
                if (service.UpdateExitMovementStalled(542U, ringPoint, exit, t, MoveResult.Moved))
                {
                    hitDetourCap = true;
                    break;
                }
                t += 1500L;
            }
            Assert.True(hitDetourCap);
        }

        [Fact]
        public void IsIgnoredTechnicalIdleHostile_IgnoresIdleDarkwebVictimOnlyInDrakTharonKeep()
        {
            Assert.True(SquadTankBridge.IsIgnoredTechnicalIdleHostile(true, 600U, 27909U, false, false));
            Assert.False(SquadTankBridge.IsIgnoredTechnicalIdleHostile(true, 600U, 27909U, true, false));
            Assert.False(SquadTankBridge.IsIgnoredTechnicalIdleHostile(true, 600U, 27909U, false, true));
            Assert.False(SquadTankBridge.IsIgnoredTechnicalIdleHostile(false, 600U, 27909U, false, false));
            Assert.False(SquadTankBridge.IsIgnoredTechnicalIdleHostile(true, 574U, 27909U, false, false));
            Assert.False(SquadTankBridge.IsIgnoredTechnicalIdleHostile(true, 600U, 26624U, false, false));
            Assert.True(SquadTankBridge.IsIgnoredTechnicalIdleHostile(true, 574U, 23997U, false, false));
            Assert.True(SquadTankBridge.IsIgnoredTechnicalIdleHostile(true, 574U, 24849U, false, false));
        }

        [Fact]
        public void IsTrivialDungeonSwarm_FiltersGundrakVipersAndNormalLevelOneMobsOnly()
        {
            Assert.True(SquadTankBridge.IsTrivialDungeonSwarm(true, 604U, 29630U, 1, 78, WoWUnitClassificationType.Normal, false, false));
            Assert.True(SquadTankBridge.IsTrivialDungeonSwarm(true, 604U, 29630U, 77, 78, WoWUnitClassificationType.Normal, false, false));
            Assert.True(SquadTankBridge.IsTrivialDungeonSwarm(true, 600U, 12345U, 1, 78, WoWUnitClassificationType.Normal, false, false));
            Assert.False(SquadTankBridge.IsTrivialDungeonSwarm(true, 600U, 12345U, 0, 78, WoWUnitClassificationType.Normal, false, false));
            Assert.False(SquadTankBridge.IsTrivialDungeonSwarm(true, 600U, 12345U, 77, 78, WoWUnitClassificationType.Normal, false, false));
            Assert.False(SquadTankBridge.IsTrivialDungeonSwarm(true, 600U, 12345U, 1, 10, WoWUnitClassificationType.Normal, false, false));
            Assert.False(SquadTankBridge.IsTrivialDungeonSwarm(true, 600U, 12345U, 1, 78, WoWUnitClassificationType.Elite, false, false));
            Assert.False(SquadTankBridge.IsTrivialDungeonSwarm(true, 604U, 29630U, 1, 78, WoWUnitClassificationType.Normal, true, false));
            Assert.False(SquadTankBridge.IsTrivialDungeonSwarm(true, 604U, 29630U, 1, 78, WoWUnitClassificationType.Normal, false, true));
            Assert.False(SquadTankBridge.IsTrivialDungeonSwarm(false, 604U, 29630U, 1, 78, WoWUnitClassificationType.Normal, false, false));
            Assert.True(SquadTankBridge.IsTrivialDungeonSwarm(true, 601U, 28735U, 72, 80, WoWUnitClassificationType.Normal, false, false));
            Assert.True(SquadTankBridge.IsTrivialDungeonSwarm(true, 601U, 32593U, 72, 80, WoWUnitClassificationType.Normal, false, false));
            Assert.False(SquadTankBridge.IsTrivialDungeonSwarm(true, 601U, 28735U, 72, 80, WoWUnitClassificationType.Normal, true, false));
            Assert.False(SquadTankBridge.IsTrivialDungeonSwarm(true, 601U, 32593U, 72, 80, WoWUnitClassificationType.Normal, false, true));
            Assert.False(SquadTankBridge.IsTrivialDungeonSwarm(true, 604U, 32593U, 72, 80, WoWUnitClassificationType.Normal, false, false));
            Assert.False(SquadTankBridge.IsTrivialDungeonSwarm(false, 601U, 32593U, 72, 80, WoWUnitClassificationType.Normal, false, false));
        }

        [Fact]
        public void ShouldConsiderLooseMobForTaunt_ExcludesBlacklistedSwarmAndHighVerticalDelta()
        {
            Assert.False(SquadTankBridge.ShouldConsiderLooseMobForTaunt(true, false, 2f, 15f, false));
            Assert.False(SquadTankBridge.ShouldConsiderLooseMobForTaunt(false, true, 2f, 10f, false));
            Assert.False(SquadTankBridge.ShouldConsiderLooseMobForTaunt(false, false, 61f, 62f, true));
            Assert.False(SquadTankBridge.ShouldConsiderLooseMobForTaunt(false, false, 4f, 65f, true));
            Assert.True(SquadTankBridge.ShouldConsiderLooseMobForTaunt(false, false, 3f, 45f, true));
            Assert.True(SquadTankBridge.ShouldConsiderLooseMobForTaunt(false, false, 3f, 18f, true));
            Assert.True(SquadTankBridge.ShouldConsiderLooseMobForTaunt(false, false, 20f, 45f, false));
        }

        [Fact]
        public void ShouldIncludePartyThreatUnit_FiltersBlacklistedAndElevatedSwarmButKeepsNearbySwarm()
        {
            Assert.False(SquadTankBridge.ShouldIncludePartyThreatUnit(true, false, 2f, 10f));
            Assert.False(SquadTankBridge.ShouldIncludePartyThreatUnit(false, true, 61f, 59f));
            Assert.False(SquadTankBridge.ShouldIncludePartyThreatUnit(false, true, 5f, 45f));
            Assert.True(SquadTankBridge.ShouldIncludePartyThreatUnit(false, true, 2f, 10f));
            Assert.True(SquadTankBridge.ShouldIncludePartyThreatUnit(false, false, 25f, 55f));
            Assert.False(SquadTankBridge.ShouldIncludePartyThreatUnit(false, false, 10f, 65f));
        }

        [Fact]
        public void ReconcileLeaderKilledBosses_ImportsMissingAndRevivesOnlyLeaderRetractedEntries()
        {
            var local = new HashSet<uint> { 28921U, 28684U };
            var imported = new HashSet<uint> { 28684U };
            var leader = new uint[] { 0U, 29120U };

            var (toMarkDead, toRevive) = SquadDungeonService.ReconcileLeaderKilledBosses(leader, local, imported);

            Assert.Equal(new uint[] { 29120U }, toMarkDead);
            Assert.Equal(new uint[] { 28684U }, toRevive);

            var (nullAdd, nullRevive) = SquadDungeonService.ReconcileLeaderKilledBosses(null, local, imported);
            Assert.Empty(nullAdd);
            Assert.Equal(new uint[] { 28684U }, nullRevive);
        }

        [Fact]
        public void ShouldAllowEmptyBossArrivalMarkDead_ReturnsFalseForHadronox()
        {
            Assert.False(SquadDungeonService.ShouldAllowEmptyBossArrivalMarkDead(28921U));
            Assert.False(SquadDungeonService.ShouldAllowEmptyBossArrivalMarkDead(28234U));
            Assert.False(SquadDungeonService.ShouldAllowEmptyBossArrivalMarkDead(31134U));
            Assert.True(SquadDungeonService.ShouldAllowEmptyBossArrivalMarkDead(28684U));
        }

        [Fact]
        public void IsHealthstoneItem_MatchesAllWotlkRanksAndImprovedVariants()
        {
            Assert.True(SquadHealBridge.IsHealthstoneItem(36894U, string.Empty));
            Assert.True(SquadHealBridge.IsHealthstoneItem(22105U, string.Empty));
            Assert.True(SquadHealBridge.IsHealthstoneItem(36889U, string.Empty));
            Assert.True(SquadHealBridge.IsHealthstoneItem(99999U, "Master Healthstone"));
            Assert.False(SquadHealBridge.IsHealthstoneItem(43569U, "Endless Healing Potion"));
        }

        [Fact]
        public void SquadJson_SanitizesNonFiniteFloatsAndDoubles()
        {
            var state = new Styx.PartyGrind.IPC.SquadMemberState
            {
                CharacterName = "Bedoes",
                HealthPercent = float.PositiveInfinity,
                ManaPercent = float.NaN,
                PowerPercent = float.NegativeInfinity,
                XpPerHour = float.PositiveInfinity,
                X = 123.5f
            };

            string json = Styx.PartyGrind.IPC.SquadJson.SerializeEnvelope("member", "team", 1, state);
            var envelope = Styx.PartyGrind.IPC.SquadJson.DeserializeEnvelope(json);
            var decoded = Styx.PartyGrind.IPC.SquadJson.DeserializePayload<Styx.PartyGrind.IPC.SquadMemberState>(envelope!);

            Assert.NotNull(decoded);
            Assert.Equal(0f, decoded!.HealthPercent);
            Assert.Equal(0f, decoded.ManaPercent);
            Assert.Equal(0f, decoded.PowerPercent);
            Assert.Equal(0f, decoded.XpPerHour);
            Assert.Equal(123.5f, decoded.X);
        }

        [Fact]
        public void TrySelectUnreachableRecoveryPoint_PicksFarthestOutsidePocketAndRespectsCooldown()
        {
            var origins = new List<WoWPoint>();
            PartyGrindBot.RecordRecentAdvanceOrigin(origins, new WoWPoint(0f, 0f, 0f));
            PartyGrindBot.RecordRecentAdvanceOrigin(origins, new WoWPoint(10f, 0f, 0f));
            PartyGrindBot.RecordRecentAdvanceOrigin(origins, new WoWPoint(15f, 0f, 0f));
            PartyGrindBot.RecordRecentAdvanceOrigin(origins, new WoWPoint(25f, 0f, 0f));
            PartyGrindBot.RecordRecentAdvanceOrigin(origins, new WoWPoint(40f, 0f, 0f));
            PartyGrindBot.RecordRecentAdvanceOrigin(origins, new WoWPoint(55f, 0f, 0f));
            PartyGrindBot.RecordRecentAdvanceOrigin(origins, new WoWPoint(70f, 0f, 0f));
            PartyGrindBot.RecordRecentAdvanceOrigin(origins, new WoWPoint(85f, 0f, 0f));
            PartyGrindBot.RecordRecentAdvanceOrigin(origins, new WoWPoint(100f, 0f, 0f));
            PartyGrindBot.RecordRecentAdvanceOrigin(origins, new WoWPoint(115f, 0f, 0f));
            PartyGrindBot.RecordRecentAdvanceOrigin(origins, new WoWPoint(130f, 0f, 0f));

            Assert.Equal(8, origins.Count);
            Assert.Equal(new WoWPoint(25f, 0f, 0f), origins[0]);

            var me = new WoWPoint(132f, 0f, 0f);
            Assert.Equal(WoWPoint.Zero,
                PartyGrindBot.TrySelectUnreachableRecoveryPoint(me, origins, 5000L, 10000L, _ => true, 8000L, failedLocation: me));
            Assert.Equal(new WoWPoint(25f, 0f, 0f),
                PartyGrindBot.TrySelectUnreachableRecoveryPoint(me, origins, 5000L, 14000L, _ => true, 8000L, failedLocation: me));
            Assert.Equal(WoWPoint.Zero,
                PartyGrindBot.TrySelectUnreachableRecoveryPoint(me, origins, 0L, 14000L, pt => pt.X >= 125f, 8000L, minDistanceYards: 10f, failedLocation: me));
            Assert.Equal(WoWPoint.Zero,
                PartyGrindBot.TrySelectUnreachableRecoveryPoint(me, origins, 0L, 14000L, _ => false, 8000L, failedLocation: me));
            Assert.Equal(new WoWPoint(115f, 0f, 0f),
                PartyGrindBot.TrySelectUnreachableRecoveryPoint(me, origins, 0L, 14000L, _ => true, 8000L, failedLocation: me, preferClosest: true));
            Assert.Equal(new WoWPoint(100f, 0f, 0f),
                PartyGrindBot.TrySelectUnreachableRecoveryPoint(me, origins, 0L, 14000L, pt => pt.X <= 105f, 8000L, failedLocation: me, preferClosest: true));
        }

        [Fact]
        public void ShouldAllowForcedStepPathUnavailableMidDrop_AllowsValidSteepDropAndRejectsFlatOrTooFar()
        {
            var midDrop = new WoWPoint(500.21f, 551.99f, 664.37f);
            var step = new WoWPoint(507.48f, 551.03f, 656.27f);
            Assert.True(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                midDrop, step, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: true, remainingPathSafeFromIdleHostiles: true));
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                midDrop, step, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: true, remainingPathSafeFromIdleHostiles: false));
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                midDrop, step, SquadTankBridge.TankMoveBlockReason.IdleHostileOnPath, hasActivePath: true, remainingPathSafeFromIdleHostiles: true));
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                midDrop, step, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: false, remainingPathSafeFromIdleHostiles: true));
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                new WoWPoint(500.21f, 551.99f, 658.0f), step, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: true, remainingPathSafeFromIdleHostiles: true));
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                new WoWPoint(500.21f, 551.99f, 675.0f), step, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: true, remainingPathSafeFromIdleHostiles: true));
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                new WoWPoint(480.0f, 551.99f, 664.37f), step, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: true, remainingPathSafeFromIdleHostiles: true));
        }

        [Fact]
        public void CanAttemptStrandedDownhillStepRecovery_EnforcesSlopeWindowAgeObjectiveAndCooldown()
        {
            var stranded = new WoWPoint(503.27f, 551.70f, 659.34f);
            var step = new WoWPoint(507.48f, 551.03f, 656.27f);
            var objective = new WoWPoint(551.86f, 251.20f, 223.89f);

            Assert.True(PartyGrindBot.CanAttemptStrandedDownhillStepRecovery(
                601U, stranded, 601U, step, objective, objective, 10000L, 40000L, 0L));
            Assert.True(PartyGrindBot.CanFallBackToClickToMoveDownhill(stranded.Z - step.Z));
            Assert.False(PartyGrindBot.CanFallBackToClickToMoveDownhill(1.4f));
            Assert.False(PartyGrindBot.CanFallBackToClickToMoveDownhill(3.5f));
            Assert.False(PartyGrindBot.CanAttemptStrandedDownhillStepRecovery(
                601U, new WoWPoint(503.27f, 551.70f, 655.0f), 601U, step, objective, objective, 10000L, 40000L, 0L));
            Assert.False(PartyGrindBot.CanAttemptStrandedDownhillStepRecovery(
                601U, stranded, 601U, step, objective, objective, 10000L, 71000L, 0L));
            Assert.False(PartyGrindBot.CanAttemptStrandedDownhillStepRecovery(
                601U, stranded, 604U, step, objective, objective, 10000L, 40000L, 0L));
            Assert.False(PartyGrindBot.CanAttemptStrandedDownhillStepRecovery(
                601U, stranded, 601U, step, objective, new WoWPoint(560f, 251.20f, 223.89f), 10000L, 40000L, 0L));
            Assert.False(PartyGrindBot.CanAttemptStrandedDownhillStepRecovery(
                601U, stranded, 601U, step, objective, objective, 10000L, 40000L, 35000L));
            Assert.False(PartyGrindBot.CanAttemptStrandedDownhillStepRecovery(
                601U, new WoWPoint(507.0f, 551.0f, 657.8f), 601U, step, objective, objective, 10000L, 40000L, 0L));
        }

        [Fact]
        public void ShouldAllowForcedStepPathUnavailableMidDrop_AllowsLowerSlopeWhenFalling()
        {
            var fallingNearBottom = new WoWPoint(504.22f, 551.51f, 658.62f);
            var step = new WoWPoint(507.83f, 551.03f, 655.91f);
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                fallingNearBottom, step, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: true, remainingPathSafeFromIdleHostiles: true, isFalling: false));
            Assert.True(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                fallingNearBottom, step, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: true, remainingPathSafeFromIdleHostiles: true, isFalling: true));
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                new WoWPoint(504.22f, 551.51f, 657.3f), step, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: true, remainingPathSafeFromIdleHostiles: true, isFalling: true));
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                new WoWPoint(504.22f, 551.51f, 672.0f), step, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: true, remainingPathSafeFromIdleHostiles: true, isFalling: false));
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                new WoWPoint(504.22f, 551.51f, 1150.0f), step, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: true, remainingPathSafeFromIdleHostiles: true, isFalling: true));
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                new WoWPoint(480.0f, 551.51f, 658.62f), step, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: true, remainingPathSafeFromIdleHostiles: true, isFalling: true));
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                fallingNearBottom, step, SquadTankBridge.TankMoveBlockReason.IdleHostileOnPath, hasActivePath: true, remainingPathSafeFromIdleHostiles: true, isFalling: true));
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                fallingNearBottom, step, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: false, remainingPathSafeFromIdleHostiles: true, isFalling: true));
        }

        [Fact]
        public void ShouldPreserveForcedStepObjectiveDuringUnreachableDrop_PreservesOnlyMatchingDownhillOrFallingStep()
        {
            var obj = new WoWPoint(551.86f, 251.20f, 223.89f);
            var step = new WoWPoint(507.83f, 551.03f, 655.91f);
            var midDrop = new WoWPoint(501.08f, 551.76f, 663.97f);
            var flat = new WoWPoint(501.08f, 551.76f, 656.5f);

            Assert.True(PartyGrindBot.ShouldPreserveForcedStepObjectiveDuringUnreachableDrop(
                WoWPoint.Zero, step, obj, obj, midDrop, isFalling: true, hasRecentBlacklist: false));
            Assert.True(PartyGrindBot.ShouldPreserveForcedStepObjectiveDuringUnreachableDrop(
                WoWPoint.Zero, step, obj, obj, midDrop, isFalling: false, hasRecentBlacklist: false));
            Assert.False(PartyGrindBot.ShouldPreserveForcedStepObjectiveDuringUnreachableDrop(
                WoWPoint.Zero, step, obj, obj, flat, isFalling: false, hasRecentBlacklist: false));
            Assert.True(PartyGrindBot.ShouldPreserveForcedStepObjectiveDuringUnreachableDrop(
                WoWPoint.Zero, step, obj, obj, flat, isFalling: true, hasRecentBlacklist: false));
            Assert.False(PartyGrindBot.ShouldPreserveForcedStepObjectiveDuringUnreachableDrop(
                obj, step, obj, obj, midDrop, isFalling: true, hasRecentBlacklist: false));
            Assert.False(PartyGrindBot.ShouldPreserveForcedStepObjectiveDuringUnreachableDrop(
                WoWPoint.Zero, step, obj, obj, midDrop, isFalling: true, hasRecentBlacklist: true));
            Assert.False(PartyGrindBot.ShouldPreserveForcedStepObjectiveDuringUnreachableDrop(
                WoWPoint.Zero, step, obj, new WoWPoint(560f, 251.20f, 223.89f), midDrop, isFalling: true, hasRecentBlacklist: false));
        }

        [Fact]
        public void IsDownhillSnapWithinBounds_EnforcesStrictHorizontalAndAsymmetricVerticalBounds()
        {
            var chordTarget = new WoWPoint(507.83f, 551.03f, 655.91f);
            Assert.True(Styx.Logic.Pathing.DefaultStuckHandler.IsDownhillSnapWithinBounds(
                chordTarget, new WoWPoint(507.83f, 551.03f, 654.05f)));
            Assert.True(Styx.Logic.Pathing.DefaultStuckHandler.IsDownhillSnapWithinBounds(
                chordTarget, new WoWPoint(508.23f, 551.03f, 657.40f)));
            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.IsDownhillSnapWithinBounds(
                chordTarget, new WoWPoint(508.40f, 551.03f, 654.05f)));
            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.IsDownhillSnapWithinBounds(
                chordTarget, new WoWPoint(507.83f, 551.03f, 610.30f)));
            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.IsDownhillSnapWithinBounds(
                chordTarget, new WoWPoint(507.83f, 551.03f, 652.00f)));
            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.IsDownhillSnapWithinBounds(
                chordTarget, new WoWPoint(507.83f, 551.03f, 657.50f)));
            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.IsDownhillSnapWithinBounds(
                chordTarget, WoWPoint.Zero));
        }

        [Fact]
        public void EvaluateStrandedDownhillEligibility_ReportsExactRejectionReason()
        {
            var stranded = new WoWPoint(504.22f, 551.51f, 658.62f);
            var step = new WoWPoint(507.83f, 551.03f, 655.91f);
            var obj = new WoWPoint(551.86f, 251.20f, 223.89f);

            Assert.True(PartyGrindBot.EvaluateStrandedDownhillEligibility(
                601U, stranded, 601U, step, obj, obj, 10000L, 40000L, 0L, out string okReason));
            Assert.Equal("ok", okReason);

            Assert.False(PartyGrindBot.EvaluateStrandedDownhillEligibility(
                601U, stranded, 601U, WoWPoint.Zero, obj, obj, 10000L, 40000L, 0L, out string noStep));
            Assert.Equal("no-last-step", noStep);

            Assert.False(PartyGrindBot.EvaluateStrandedDownhillEligibility(
                601U, stranded, 604U, step, obj, obj, 10000L, 40000L, 0L, out string wrongMap));
            Assert.Equal("wrong-map", wrongMap);

            Assert.False(PartyGrindBot.EvaluateStrandedDownhillEligibility(
                601U, stranded, 601U, step, obj, new WoWPoint(560f, 251.20f, 223.89f), 10000L, 40000L, 0L, out string mismatch));
            Assert.Equal("objective-mismatch", mismatch);

            Assert.False(PartyGrindBot.EvaluateStrandedDownhillEligibility(
                601U, stranded, 601U, step, obj, obj, 10000L, 71000L, 0L, out string expired));
            Assert.Equal("expired", expired);

            Assert.False(PartyGrindBot.EvaluateStrandedDownhillEligibility(
                601U, stranded, 601U, step, obj, obj, 10000L, 40000L, 35000L, out string cooldown));
            Assert.Equal("cooldown", cooldown);

            Assert.False(PartyGrindBot.EvaluateStrandedDownhillEligibility(
                601U, new WoWPoint(504.22f, 551.51f, 656.5f), 601U, step, obj, obj, 10000L, 40000L, 0L, out string dzRange));
            Assert.Equal("dz-out-of-range", dzRange);

            Assert.False(PartyGrindBot.EvaluateStrandedDownhillEligibility(
                601U, new WoWPoint(480.0f, 551.51f, 658.62f), 601U, step, obj, obj, 10000L, 40000L, 0L, out string tooFar));
            Assert.Equal("dist2d-too-far", tooFar);

            Assert.False(PartyGrindBot.EvaluateStrandedDownhillEligibility(
                601U, new WoWPoint(507.0f, 551.0f, 657.5f), 601U, step, obj, obj, 10000L, 40000L, 0L, out string tooClose));
            Assert.Equal("too-close", tooClose);
        }

        [Fact]
        public void TrySelectVerticalDropVertex_SelectsDeepShaftLandingAndRejectsFlatOrTooFar()
        {
            var rim = new WoWPoint(529.34f, 546.57f, 645.27f);
            var bottom = new WoWPoint(530.72f, 553.19f, 286.60f);
            var tooDeep = new WoWPoint(530.72f, 553.19f, 150.00f);
            var tooFar2D = new WoWPoint(555.00f, 553.19f, 286.60f);
            var flat = new WoWPoint(530.72f, 553.19f, 643.00f);

            var path = new[] { rim, bottom };
            Assert.Equal(bottom, PartyGrindBot.TrySelectVerticalDropVertex(rim, path, 1, _ => true));
            Assert.Equal(WoWPoint.Zero, PartyGrindBot.TrySelectVerticalDropVertex(rim, path, 1, _ => false));
            Assert.Equal(WoWPoint.Zero, PartyGrindBot.TrySelectVerticalDropVertex(rim, new[] { rim, tooDeep }, 1, _ => true));
            Assert.Equal(WoWPoint.Zero, PartyGrindBot.TrySelectVerticalDropVertex(rim, new[] { rim, tooFar2D }, 1, _ => true));
            Assert.Equal(WoWPoint.Zero, PartyGrindBot.TrySelectVerticalDropVertex(rim, new[] { rim, flat }, 1, _ => true));
            Assert.Equal(WoWPoint.Zero, PartyGrindBot.TrySelectVerticalDropVertex(rim, path, -1, _ => true));
        }

        [Fact]
        public void ShouldAllowAndPreserveDeepVerticalFall_OnlyWhenFalling()
        {
            var rim = new WoWPoint(529.34f, 546.57f, 645.27f);
            var bottom = new WoWPoint(530.72f, 553.19f, 286.60f);
            var obj = new WoWPoint(551.86f, 251.20f, 223.89f);

            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                rim, bottom, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: true, remainingPathSafeFromIdleHostiles: true, isFalling: false));
            Assert.True(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                rim, bottom, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: true, remainingPathSafeFromIdleHostiles: true, isFalling: true));
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                new WoWPoint(529.34f, 546.57f, 800.0f), bottom, SquadTankBridge.TankMoveBlockReason.PathUnavailable, hasActivePath: true, remainingPathSafeFromIdleHostiles: true, isFalling: true));
            Assert.False(PartyGrindBot.ShouldAllowForcedStepPathUnavailableMidDrop(
                rim, bottom, SquadTankBridge.TankMoveBlockReason.IdleHostileOnPath, hasActivePath: true, remainingPathSafeFromIdleHostiles: true, isFalling: true));

            Assert.False(PartyGrindBot.ShouldPreserveForcedStepObjectiveDuringUnreachableDrop(
                WoWPoint.Zero, bottom, obj, obj, rim, isFalling: false, hasRecentBlacklist: false));
            Assert.True(PartyGrindBot.ShouldPreserveForcedStepObjectiveDuringUnreachableDrop(
                WoWPoint.Zero, bottom, obj, obj, rim, isFalling: true, hasRecentBlacklist: false));
            Assert.False(PartyGrindBot.ShouldPreserveForcedStepObjectiveDuringUnreachableDrop(
                WoWPoint.Zero, bottom, obj, obj, new WoWPoint(529.34f, 546.57f, 800.0f), isFalling: true, hasRecentBlacklist: false));
        }

        [Fact]
        public void SelectFollowerDownhillBreadcrumb_SelectsClosestFreshSameGenerationBreadcrumbTowardTank()
        {
            var belmondo = new WoWPoint(504.67f, 551.49f, 658.34f);
            var tank = new WoWPoint(529.34f, 546.57f, 645.27f);
            long now = 100000L;
            var bcNear = new SquadBreadcrumb { MapId = 601U, RouteGeneration = 2, TimestampUtcMs = now - 5000L, X = 508.62f, Y = 550.60f, Z = 653.86f };
            var bcFar = new SquadBreadcrumb { MapId = 601U, RouteGeneration = 2, TimestampUtcMs = now - 2000L, X = 511.64f, Y = 548.04f, Z = 651.77f };
            var bcStale = new SquadBreadcrumb { MapId = 601U, RouteGeneration = 2, TimestampUtcMs = now - 70000L, X = 507.50f, Y = 550.90f, Z = 654.20f };
            var bcOldGen = new SquadBreadcrumb { MapId = 601U, RouteGeneration = 1, TimestampUtcMs = now - 1000L, X = 507.20f, Y = 551.00f, Z = 654.50f };
            var bcOtherMap = new SquadBreadcrumb { MapId = 604U, RouteGeneration = 2, TimestampUtcMs = now - 1000L, X = 507.10f, Y = 551.00f, Z = 654.60f };
            var bcUphill = new SquadBreadcrumb { MapId = 601U, RouteGeneration = 2, TimestampUtcMs = now - 1000L, X = 508.00f, Y = 551.00f, Z = 660.00f };
            var bcAway = new SquadBreadcrumb { MapId = 601U, RouteGeneration = 2, TimestampUtcMs = now - 1000L, X = 501.00f, Y = 551.00f, Z = 655.00f };

            var list = new[] { bcFar, bcStale, bcOldGen, bcOtherMap, bcUphill, bcAway, bcNear };
            WoWPoint chosen = PartyGrindBot.SelectFollowerDownhillBreadcrumb(belmondo, tank, list, 601U, now, _ => true);
            Assert.Equal(new WoWPoint(bcNear.X, bcNear.Y, bcNear.Z), chosen);

            WoWPoint fallback = PartyGrindBot.SelectFollowerDownhillBreadcrumb(
                belmondo, tank, list, 601U, now, pt => Math.Abs(pt.X - bcFar.X) < 0.1f);
            Assert.Equal(new WoWPoint(bcFar.X, bcFar.Y, bcFar.Z), fallback);
        }

        [Fact]
        public void SelectSafePartialFollowDestination_MovesTowardTankWithinSafeClearanceOnly()
        {
            var ksionc = new WoWPoint(537.38f, 535.07f, 286.71f);
            var bedogie = new WoWPoint(536.25f, 503.19f, 290.15f);
            var broodKeeper = new WoWPoint(540.04f, 511.04f, 289.59f);
            var path = new[]
            {
                ksionc,
                new WoWPoint(534.8f, 525.0f, 289.8f),
                new WoWPoint(534.0f, 521.5f, 290.3f),
                bedogie
            };
            float clearance = SquadTankBridge.ResolveLevelAdjustedClearance(
                SquadTankBridge.DungeonFollowPointClearance, playerLevel: 80, hostileLevel: 73);
            bool IsSafe(WoWPoint candidate) =>
                SquadTankBridge.IsPointSafeFromSingleHostile(candidate, broodKeeper, clearance, ksionc);

            WoWPoint step = PartyGrindBot.SelectSafePartialFollowDestination(
                ksionc, path, bedogie, distanceToTank: 32.1f, gatherLimit: 24.0f, IsSafe);
            Assert.NotEqual(WoWPoint.Zero, step);
            Assert.True(step.Distance(bedogie) < 32.1f);
            Assert.True(step.Distance2D(broodKeeper) >= clearance);

            Assert.Equal(
                WoWPoint.Zero,
                PartyGrindBot.SelectSafePartialFollowDestination(
                    ksionc, path, bedogie, distanceToTank: 20.0f, gatherLimit: 24.0f, IsSafe));
            Assert.Equal(
                WoWPoint.Zero,
                PartyGrindBot.SelectSafePartialFollowDestination(
                    ksionc, path, bedogie, distanceToTank: 32.1f, gatherLimit: 24.0f, _ => false));
        }

        [Fact]
        public void ShouldSkipHardBacktrackWhileFalling_SkipsOnlyInDungeonWhileFalling()
        {
            Assert.True(PartyGrindBot.ShouldSkipHardBacktrackWhileFalling(isDungeon: true, isFalling: true));
            Assert.False(PartyGrindBot.ShouldSkipHardBacktrackWhileFalling(isDungeon: true, isFalling: false));
            Assert.False(PartyGrindBot.ShouldSkipHardBacktrackWhileFalling(isDungeon: false, isFalling: true));
            Assert.False(PartyGrindBot.ShouldSkipHardBacktrackWhileFalling(isDungeon: false, isFalling: false));
        }

        [Fact]
        public void ComputeItemCooldownSeconds_HandlesReadyActiveExpiredAndPausedCombatCooldown()
        {
            Assert.Equal(0f, Styx.WoWInternals.WoWObjects.WoWItem.ComputeItemCooldownSeconds(0, 0, 1, 100));
            Assert.Equal(0f, Styx.WoWInternals.WoWObjects.WoWItem.ComputeItemCooldownSeconds(0, 0, 0, 100));
            Assert.Equal(1f, Styx.WoWInternals.WoWObjects.WoWItem.ComputeItemCooldownSeconds(95, 0, 0, 100));
            Assert.Equal(1f, Styx.WoWInternals.WoWObjects.WoWItem.ComputeItemCooldownSeconds(95, 120, 0, 100));
            Assert.Equal(45f, Styx.WoWInternals.WoWObjects.WoWItem.ComputeItemCooldownSeconds(80, 65, 1, 100));
            Assert.Equal(0f, Styx.WoWInternals.WoWObjects.WoWItem.ComputeItemCooldownSeconds(10, 20, 1, 100));
        }

        [Fact]
        public void IsPathDirectedDropSafe_AllowsSafeAlignedWaypointDropOnly()
        {
            var origin = new WoWPoint(1628.5f, 793.7f, 142.9f);
            var gundrakDrop = new WoWPoint(1640.4f, 795.2f, 132.2f);
            float facingDrop = Styx.Helpers.WoWMathHelper.CalculateNeededFacing(origin, gundrakDrop);

            Assert.True(Styx.Logic.Pathing.DefaultStuckHandler.IsPathDirectedDropSafe(origin, facingDrop, gundrakDrop));
            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.IsPathDirectedDropSafe(origin, facingDrop + Styx.Helpers.WoWMathHelper.DegreesToRadians(30f), gundrakDrop));
            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.IsPathDirectedDropSafe(origin, facingDrop + (float)Math.PI, gundrakDrop));
            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.IsPathDirectedDropSafe(origin, facingDrop, new WoWPoint(1640.4f, 795.2f, 120.0f)));
            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.IsPathDirectedDropSafe(origin, facingDrop, new WoWPoint(1640.4f, 795.2f, 141.0f)));
            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.IsPathDirectedDropSafe(origin, facingDrop, WoWPoint.Zero));
            Assert.True(Styx.Logic.Pathing.DefaultStuckHandler.IsDropStepGeometrySafe(origin, gundrakDrop));
            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.IsDropStepGeometrySafe(origin, new WoWPoint(1640.4f, 795.2f, 120.0f)));
            Assert.True(PartyGrindBot.ShouldRetryDropJump(gundrakDrop, WoWPoint.Zero, 0L, 1000L));
            Assert.False(PartyGrindBot.ShouldRetryDropJump(gundrakDrop, gundrakDrop, 1000L, 4000L));
            Assert.True(PartyGrindBot.ShouldRetryDropJump(gundrakDrop, gundrakDrop, 1000L, 7000L));
            Assert.True(PartyGrindBot.ShouldRetryDropJump(new WoWPoint(1650f, 795f, 132f), gundrakDrop, 1000L, 4000L));
            Assert.True(PartyGrindBot.IsDropJumpLandingNearTarget(origin, new WoWPoint(1640f, 795f, 132.5f), gundrakDrop));
            Assert.False(PartyGrindBot.IsDropJumpLandingNearTarget(origin, new WoWPoint(1640f, 795f, 127.0f), gundrakDrop));
            Assert.False(PartyGrindBot.IsDropJumpLandingNearTarget(origin, new WoWPoint(1655f, 795f, 132.5f), gundrakDrop));
        }

        [Fact]
        public void IsPointWithinColumn2D_IgnoresZAndEnforcesHorizontalRadius()
        {
            var queryCenter = new System.Numerics.Vector3(1640.5f, 795.3f, 0f);
            var gundrakPolyPoint = new System.Numerics.Vector3(1640.5f, 795.3f, 132.1f);
            var highNorthrendPolyPoint = new System.Numerics.Vector3(1640.5f, 795.3f, 650.0f);
            var outsidePoint = new System.Numerics.Vector3(1640.6f, 795.3f, 132.1f);

            Assert.True(Styx.Logic.Pathing.NavigatorTerrainHeightProvider.IsPointWithinColumn2D(gundrakPolyPoint, queryCenter));
            Assert.True(Styx.Logic.Pathing.NavigatorTerrainHeightProvider.IsPointWithinColumn2D(highNorthrendPolyPoint, queryCenter));
            Assert.False(Styx.Logic.Pathing.NavigatorTerrainHeightProvider.IsPointWithinColumn2D(outsidePoint, queryCenter));
        }

        [Fact]
        public void TryVerifyDropLanding_ReportsReasonForGeometryAndUnloadedNavigator()
        {
            var origin = new WoWPoint(1627.8f, 792.5f, 143.1f);
            var unsafeTarget = new WoWPoint(1640.5f, 795.3f, 120.0f);
            var safeTarget = new WoWPoint(1640.5f, 795.3f, 132.1f);

            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.TryVerifyDropLanding(origin, unsafeTarget, out string unsafeReason));
            Assert.StartsWith("geometry-unsafe(", unsafeReason);

            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.TryVerifyDropLanding(origin, safeTarget, out string unloadedReason));
            Assert.Equal("navigator-not-loaded", unloadedReason);
        }

        [Fact]
        public void TryPickMatchingHeight_RejectsDistantLowerFloorAndPicksMatchingLayer()
        {
            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.TryPickMatchingHeight(
                new[] { 610.3f }, 655.26f, 1.5f, out _));
            Assert.True(Styx.Logic.Pathing.DefaultStuckHandler.TryPickMatchingHeight(
                new[] { 610.3f, 654.8f }, 655.26f, 1.5f, out float matchedZ));
            Assert.Equal(654.8f, matchedZ);
            Assert.True(Styx.Logic.Pathing.DefaultStuckHandler.TryPickMatchingHeight(
                new[] { 610.3f }, 655.26f, null, out float legacyZ));
            Assert.Equal(610.3f, legacyZ);
            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.TryPickMatchingHeight(
                null, 655.26f, 1.5f, out _));
            Assert.False(Styx.Logic.Pathing.DefaultStuckHandler.TryPickMatchingHeight(
                Array.Empty<float>(), 655.26f, 1.5f, out _));
        }

        [Fact]
        public void GundrakScripts_CompileDynamicallyWithoutErrors()
        {
            string scriptDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Dungeon Scripts", "Wrath of the Lich King");
            var bindingFlags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            foreach (string fileName in new[] { "Gundrak.cs", "Gundrak Heroic.cs" })
            {
                string path = System.IO.Path.Combine(scriptDir, fileName);
                Assert.True(System.IO.File.Exists(path), $"Missing script file: {path}");
                var loader = new global::Styx.Loaders.DynamicLoader<global::Bots.DungeonBuddy.Dungeon>(path, true);
                var errors = loader.CompilerResults?.Errors
                    .Cast<System.CodeDom.Compiler.CompilerError>()
                    .Where(e => !e.IsWarning)
                    .Select(e => $"{fileName}({e.Line},{e.Column}): {e.ErrorNumber} {e.ErrorText}")
                    .ToList() ?? new List<string>();
                Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
                Assert.NotEmpty(loader);

                Type scriptType = loader.First().GetType();
                var isAtWestBridgehead = scriptType.GetMethod("IsAtWestBridgehead", bindingFlags);
                var isOnBridgeSpan = scriptType.GetMethod("IsOnGundrakBridgeSpan", bindingFlags);
                var isTankAtOrPastBridge = scriptType.GetMethod("IsTankAtOrPastBridge", bindingFlags);
                Assert.NotNull(isAtWestBridgehead);
                Assert.NotNull(isOnBridgeSpan);
                Assert.NotNull(isTankAtOrPastBridge);

                Assert.False((bool)isTankAtOrPastBridge!.Invoke(null, new object[] { new WoWPoint(1768.72f, 821.81f, 129.13f) })!);
                Assert.False((bool)isTankAtOrPastBridge.Invoke(null, new object[] { new WoWPoint(1768.46f, 771.87f, 108.48f) })!);
                Assert.True((bool)isTankAtOrPastBridge.Invoke(null, new object[] { new WoWPoint(1742.85f, 743.96f, 118.76f) })!);
                Assert.True((bool)isTankAtOrPastBridge.Invoke(null, new object[] { new WoWPoint(1745.38f, 743.98f, 118.78f) })!);
                Assert.True((bool)isTankAtOrPastBridge.Invoke(null, new object[] { new WoWPoint(1758.42f, 747.17f, 119.05f) })!);
                Assert.True((bool)isTankAtOrPastBridge.Invoke(null, new object[] { new WoWPoint(1784.83f, 744.94f, 119.07f) })!);
                Assert.True((bool)isTankAtOrPastBridge.Invoke(null, new object[] { new WoWPoint(1800.74f, 743.60f, 119.19f) })!);

                Assert.False((bool)isOnBridgeSpan!.Invoke(null, new object[] { new WoWPoint(1747.77f, 749.51f, 117.69f) })!);
                Assert.False((bool)isOnBridgeSpan.Invoke(null, new object[] { new WoWPoint(1747.65f, 749.63f, 117.70f) })!);
                Assert.False((bool)isOnBridgeSpan.Invoke(null, new object[] { new WoWPoint(1749.87f, 748.90f, 119.22f) })!);
                Assert.True((bool)isAtWestBridgehead!.Invoke(null, new object[] { new WoWPoint(1742.85f, 743.96f, 118.76f) })!);
                Assert.True((bool)isAtWestBridgehead.Invoke(null, new object[] { new WoWPoint(1745.38f, 743.98f, 118.78f) })!);
                Assert.True((bool)isOnBridgeSpan.Invoke(null, new object[] { new WoWPoint(1758.42f, 747.17f, 119.05f) })!);
                Assert.True((bool)isOnBridgeSpan.Invoke(null, new object[] { new WoWPoint(1784.83f, 744.94f, 119.07f) })!);

                var syncObserved = scriptType.GetMethod("SyncObservedActiveAltars", bindingFlags);
                var recordObserved = scriptType.GetMethod("RecordObservedActiveAltar", bindingFlags);
                var allObserved = scriptType.GetMethod("AreAllGundrakAltarsObserved", bindingFlags);
                Assert.NotNull(syncObserved);
                Assert.NotNull(recordObserved);
                Assert.NotNull(allObserved);

                var observedAltars = new HashSet<uint>();
                recordObserved!.Invoke(null, new object[] { observedAltars, 192518U, false });
                recordObserved.Invoke(null, new object[] { observedAltars, 999999U, true });
                Assert.Empty(observedAltars);

                recordObserved.Invoke(null, new object[] { observedAltars, 192518U, true });
                syncObserved!.Invoke(null, new object[] { observedAltars, 604U, false, true, true, true });
                Assert.Contains(192518U, observedAltars);
                Assert.False((bool)allObserved!.Invoke(null, new object[] { observedAltars })!);

                recordObserved.Invoke(null, new object[] { observedAltars, 192520U, true });
                recordObserved.Invoke(null, new object[] { observedAltars, 192519U, true });
                syncObserved.Invoke(null, new object[] { observedAltars, 604U, false, false, false, true });
                Assert.True((bool)allObserved.Invoke(null, new object[] { observedAltars })!);

                syncObserved.Invoke(null, new object[] { observedAltars, 604U, true, false, false, true });
                Assert.False((bool)allObserved.Invoke(null, new object[] { observedAltars })!);
                Assert.DoesNotContain(192518U, observedAltars);
                Assert.Contains(192520U, observedAltars);
                Assert.Contains(192519U, observedAltars);

                syncObserved.Invoke(null, new object[] { observedAltars, 571U, false, false, false, true });
                Assert.Empty(observedAltars);

                recordObserved.Invoke(null, new object[] { observedAltars, 192518U, true });
                recordObserved.Invoke(null, new object[] { observedAltars, 192520U, true });
                recordObserved.Invoke(null, new object[] { observedAltars, 192519U, true });
                syncObserved.Invoke(null, new object[] { observedAltars, 604U, false, false, false, false });
                Assert.Empty(observedAltars);
            }
        }

        [Fact]
        public void TierBDungeonScripts_CompileDynamicallyWithoutErrors()
        {
            string scriptDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Dungeon Scripts", "Wrath of the Lich King");
            var cases = new[]
            {
                ("Halls of Lightning.cs", 207U, true),
                ("Halls of Lightning Heroic.cs", 212U, true),
                ("Halls of Stone.cs", 208U, true),
                ("Halls of Stone Heroic.cs", 213U, true),
                ("Utgarde Pinnacle.cs", 203U, false),
                ("Utgarde Pinnacle Heroic.cs", 205U, false),
                ("The Culling of Stratholme.cs", 209U, false),
                ("The Culling of Stratholme Heroic.cs", 210U, false)
            };

            foreach (var (fileName, expectedDungeonId, expectedFlyingCorpseRun) in cases)
            {
                string path = System.IO.Path.Combine(scriptDir, fileName);
                Assert.True(System.IO.File.Exists(path), $"Missing script file: {path}");
                var loader = new global::Styx.Loaders.DynamicLoader<global::Bots.DungeonBuddy.Dungeon>(path, true);
                var errors = loader.CompilerResults?.Errors
                    .Cast<System.CodeDom.Compiler.CompilerError>()
                    .Where(e => !e.IsWarning)
                    .Select(e => $"{fileName}({e.Line},{e.Column}): {e.ErrorNumber} {e.ErrorText}")
                    .ToList() ?? new List<string>();
                Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
                Assert.NotEmpty(loader);
                var dungeon = loader.First();
                Assert.Equal(expectedDungeonId, dungeon.DungeonId);
                Assert.Equal(expectedFlyingCorpseRun, dungeon.IsFlyingCorpseRun);
            }
        }

        [Fact]
        public void HallsOfLightning_GeneralBjarngrimEncounter_UsesCombatModeWithoutRetreatLoop()
        {
            string scriptDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Dungeon Scripts", "Wrath of the Lich King");
            foreach (var fileName in new[] { "Halls of Lightning.cs", "Halls of Lightning Heroic.cs" })
            {
                string path = System.IO.Path.Combine(scriptDir, fileName);
                string source = System.IO.File.ReadAllText(path);
                Assert.DoesNotContain("runToPoint", source);
                Assert.DoesNotContain("CreateMoveToContinue", source);
                Assert.Contains("StyxWoW.Me.IsTank() && !StyxWoW.Me.Combat && (_volkhan == null || !_volkhan.Combat)", source);
                Assert.Contains("Math.Abs(StyxWoW.Me.Z - roomCenterLoc.Z) <= 8f", source);

                var loader = new global::Styx.Loaders.DynamicLoader<global::Bots.DungeonBuddy.Dungeon>(path, true);
                var dungeon = loader.First();
                var method = dungeon.GetType().GetMethod("GeneralBjarngrimEncounter");
                Assert.NotNull(method);
                var attr = method!.GetCustomAttributes(typeof(global::Bots.DungeonBuddy.Attributes.EncounterHandlerAttribute), false)
                    .Cast<global::Bots.DungeonBuddy.Attributes.EncounterHandlerAttribute>()
                    .Single();
                Assert.Equal(28586, attr.BossEntry);
                Assert.Equal(global::Bots.DungeonBuddy.Attributes.CallBehaviorMode.Combat, attr.Mode);
            }
        }

        [Fact]
        public void AzjolNerub_HadronoxEncounter_UsesCurrentBossModeAndGuardsNullAndKrikthir()
        {
            string scriptDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Dungeon Scripts", "Wrath of the Lich King");
            foreach (var fileName in new[] { "Azjol-Nerub.cs", "Azjol-Nerub Heroic.cs" })
            {
                string path = System.IO.Path.Combine(scriptDir, fileName);
                string source = System.IO.File.ReadAllText(path);
                Assert.Contains("_hadronox != null && _hadronox.IsAlive && !_krikthirAlive", source);
                Assert.Contains("u.Entry == 28684 && u.IsAlive", source);

                var loader = new global::Styx.Loaders.DynamicLoader<global::Bots.DungeonBuddy.Dungeon>(path, true);
                var dungeon = loader.First();
                var method = dungeon.GetType().GetMethod("HadronoxEncounter");
                Assert.NotNull(method);
                var attr = method!.GetCustomAttributes(typeof(global::Bots.DungeonBuddy.Attributes.EncounterHandlerAttribute), false)
                    .Cast<global::Bots.DungeonBuddy.Attributes.EncounterHandlerAttribute>()
                    .Single();
                Assert.Equal(28921, attr.BossEntry);
                Assert.Equal(150, attr.BossRange);
                Assert.Equal(global::Bots.DungeonBuddy.Attributes.CallBehaviorMode.CurrentBoss, attr.Mode);
            }
        }

        [Fact]
        public void CreateTankUnitAtLocation_MovesOnlyOutsidePrecisionAndReleasesTickOnArrivalOrFailure()
        {
            var tankSpot = new WoWPoint(1081.995f, -261.8092f, 61.20797f);
            Assert.False(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ShouldMoveTankToLocation(false, new WoWPoint(1109f, -268f, 56f), tankSpot, 7f));
            Assert.False(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ShouldMoveTankToLocation(true, new WoWPoint(1109f, -268f, 56f), WoWPoint.Zero, 7f));
            Assert.False(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ShouldMoveTankToLocation(true, new WoWPoint(1109f, -268f, 56f), WoWPoint.Empty, 7f));
            Assert.False(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ShouldMoveTankToLocation(true, new WoWPoint(1082.31f, -261.89f, 61.21f), tankSpot, 7f));
            Assert.True(global::Bots.DungeonBuddy.Helpers.ScriptHelpers.ShouldMoveTankToLocation(true, new WoWPoint(1109.05f, -268.53f, 56.87f), tankSpot, 7f));

            Assert.Equal(global::TreeSharp.RunStatus.Failure, global::Bots.DungeonBuddy.Helpers.ScriptHelpers.GetTankUnitAtLocationRunStatus(MoveResult.Failed));
            Assert.Equal(global::TreeSharp.RunStatus.Failure, global::Bots.DungeonBuddy.Helpers.ScriptHelpers.GetTankUnitAtLocationRunStatus(MoveResult.PathGenerationFailed));
            Assert.Equal(global::TreeSharp.RunStatus.Failure, global::Bots.DungeonBuddy.Helpers.ScriptHelpers.GetTankUnitAtLocationRunStatus(MoveResult.ReachedDestination));
            Assert.Equal(global::TreeSharp.RunStatus.Success, global::Bots.DungeonBuddy.Helpers.ScriptHelpers.GetTankUnitAtLocationRunStatus(MoveResult.Moved));
            Assert.Equal(global::TreeSharp.RunStatus.Success, global::Bots.DungeonBuddy.Helpers.ScriptHelpers.GetTankUnitAtLocationRunStatus(MoveResult.PathGenerated));
            Assert.Equal(global::TreeSharp.RunStatus.Success, global::Bots.DungeonBuddy.Helpers.ScriptHelpers.GetTankUnitAtLocationRunStatus(MoveResult.UnstuckAttempt));
        }

        [Fact]
        public void ShouldKeepUnreachableRecovery_KeepsActiveProgressAndStopsOnStallOrArrival()
        {
            float bestDist = 128f;
            long lastProgress = 1000L;

            Assert.True(PartyGrindBot.ShouldKeepUnreachableRecovery(100f, ref bestDist, ref lastProgress, 1000L, 12000L));
            Assert.Equal(100f, bestDist);
            Assert.Equal(12000L, lastProgress);

            Assert.True(PartyGrindBot.ShouldKeepUnreachableRecovery(99.5f, ref bestDist, ref lastProgress, 1000L, 18000L));
            Assert.False(PartyGrindBot.ShouldKeepUnreachableRecovery(99.5f, ref bestDist, ref lastProgress, 1000L, 20000L));
            Assert.False(PartyGrindBot.ShouldKeepUnreachableRecovery(2.5f, ref bestDist, ref lastProgress, 1000L, 13000L));
            Assert.False(PartyGrindBot.ShouldKeepUnreachableRecovery(50f, ref bestDist, ref lastProgress, 1000L, 31000L));
        }

        [Fact]
        public void ShouldIgnoreUnitForRestGate_IgnoresIdleTrivialSwarmButKeepsActive()
        {
            Assert.True(PartyGrindBot.ShouldIgnoreUnitForRestGate(true, false, true, true));
            Assert.True(PartyGrindBot.ShouldIgnoreUnitForRestGate(false, true, false, false));
            Assert.False(PartyGrindBot.ShouldIgnoreUnitForRestGate(false, true, true, false));
            Assert.False(PartyGrindBot.ShouldIgnoreUnitForRestGate(false, true, false, true));
            Assert.False(PartyGrindBot.ShouldIgnoreUnitForRestGate(false, false, false, false));
        }

        [Fact]
        public void SupportsLiveWorldMatrix_IncludesTrapdoorAndTransportsOnly()
        {
            Assert.True(Styx.WoWInternals.WoWObjects.WoWGameObject.SupportsLiveWorldMatrix(WoWGameObjectType.Transport));
            Assert.True(Styx.WoWInternals.WoWObjects.WoWGameObject.SupportsLiveWorldMatrix(WoWGameObjectType.MapObjectTransport));
            Assert.True(Styx.WoWInternals.WoWObjects.WoWGameObject.SupportsLiveWorldMatrix(WoWGameObjectType.Trapdoor));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWGameObject.SupportsLiveWorldMatrix(WoWGameObjectType.Door));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWGameObject.SupportsLiveWorldMatrix(WoWGameObjectType.Goober));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWGameObject.SupportsLiveWorldMatrix(WoWGameObjectType.Chest));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWGameObject.SupportsLiveWorldMatrix(WoWGameObjectType.Trap));
        }

        [Fact]
        public void SelectWorldMatrix_UsesValidLiveMatrixForTrapdoor_AndFallsBackWhenInvalid()
        {
            var bridgeCenter = new WoWPoint(1775.16f, 743.45f, 119.08f);
            var rotatedLive = System.Numerics.Matrix4x4.CreateRotationZ(-MathF.PI / 2f);
            rotatedLive.Translation = new System.Numerics.Vector3(bridgeCenter.X, bridgeCenter.Y, bridgeCenter.Z);

            System.Numerics.Matrix4x4 selected = Styx.WoWInternals.WoWObjects.WoWGameObject.SelectWorldMatrix(
                WoWGameObjectType.Trapdoor,
                true,
                rotatedLive,
                bridgeCenter,
                0f);
            Assert.Equal(rotatedLive, selected);

            System.Numerics.Matrix4x4 fallbackDoor = Styx.WoWInternals.WoWObjects.WoWGameObject.SelectWorldMatrix(
                WoWGameObjectType.Door,
                true,
                rotatedLive,
                bridgeCenter,
                0f);
            Assert.Equal(1f, fallbackDoor.M11, 4);
            Assert.Equal(0f, fallbackDoor.M12, 4);

            var zeroMatrix = new System.Numerics.Matrix4x4();
            var nanMatrix = rotatedLive;
            nanMatrix.M22 = float.NaN;
            var badWMatrix = rotatedLive;
            badWMatrix.M44 = 0f;
            var badProjMatrix = rotatedLive;
            badProjMatrix.M14 = 1f;
            var singularMatrix = System.Numerics.Matrix4x4.Identity;
            singularMatrix.M11 = 0f;

            foreach (var invalid in new[] { zeroMatrix, nanMatrix, badWMatrix, badProjMatrix, singularMatrix })
            {
                System.Numerics.Matrix4x4 fallback = Styx.WoWInternals.WoWObjects.WoWGameObject.SelectWorldMatrix(
                    WoWGameObjectType.Trapdoor,
                    true,
                    invalid,
                    bridgeCenter,
                    0f);
                Assert.Equal(1f, fallback.M11, 4);
                Assert.Equal(0f, fallback.M12, 4);
                Assert.Equal(bridgeCenter.X, fallback.M41, 2);
                Assert.Equal(bridgeCenter.Y, fallback.M42, 2);
                Assert.Equal(bridgeCenter.Z, fallback.M43, 2);
            }
        }

        [Fact]
        public void TryTransformWorldToLocal_MatchesGundrakBridge193188ClientCoords()
        {
            var bridgeCenter = new System.Numerics.Vector3(1775.16f, 743.45f, 119.08f);
            var bridgeEast = new WoWPoint(1800.74f, 743.60f, 119.19f);

            var liveBridgeMatrix = System.Numerics.Matrix4x4.CreateRotationZ(-MathF.PI / 2f);
            liveBridgeMatrix.Translation = bridgeCenter;

            Assert.True(Styx.WoWInternals.WoWMovement.TryTransformWorldToLocal(bridgeEast, liveBridgeMatrix, out WoWPoint clientLocalEast));
            Assert.Equal(-0.15f, clientLocalEast.X, 2);
            Assert.Equal(25.58f, clientLocalEast.Y, 2);
            Assert.Equal(0.11f, clientLocalEast.Z, 2);

            var brokenZeroRotMatrix = System.Numerics.Matrix4x4.CreateTranslation(bridgeCenter);
            Assert.True(Styx.WoWInternals.WoWMovement.TryTransformWorldToLocal(bridgeEast, brokenZeroRotMatrix, out WoWPoint brokenLocalEast));
            Assert.Equal(25.58f, brokenLocalEast.X, 2);
            Assert.Equal(0.15f, brokenLocalEast.Y, 2);
            Assert.Equal(0.11f, brokenLocalEast.Z, 2);

            var bedogieWorld = System.Numerics.Vector3.Transform(new System.Numerics.Vector3(-3.76f, -19.79f, -0.03f), liveBridgeMatrix);
            Assert.Equal(1755.37f, bedogieWorld.X, 2);
            Assert.Equal(747.21f, bedogieWorld.Y, 2);
            Assert.Equal(119.05f, bedogieWorld.Z, 2);

            var singular = System.Numerics.Matrix4x4.Identity;
            singular.M33 = 0f;
            Assert.False(Styx.WoWInternals.WoWMovement.TryTransformWorldToLocal(bridgeEast, singular, out WoWPoint untouched));
            Assert.Equal(bridgeEast, untouched);
        }

        [Fact]
        public void HasMinimumDropDelta_FiltersFlatGroundAndAllowsRealDrops()
        {
            var origin = new WoWPoint(1889.28f, 628.49f, 176.70f);
            Assert.False(PartyGrindBot.HasMinimumDropDelta(origin, new WoWPoint(1872.00f, 633.51f, 176.79f)));
            Assert.False(PartyGrindBot.HasMinimumDropDelta(origin, new WoWPoint(1872.00f, 633.51f, 176.50f)));
            Assert.False(PartyGrindBot.HasMinimumDropDelta(origin, new WoWPoint(1872.00f, 633.51f, 176.20f)));
            Assert.False(PartyGrindBot.HasMinimumDropDelta(origin, new WoWPoint(1872.00f, 633.51f, 173.21f)));
            Assert.True(PartyGrindBot.HasMinimumDropDelta(origin, new WoWPoint(1872.00f, 633.51f, 173.20f)));
            Assert.True(PartyGrindBot.HasMinimumDropDelta(origin, new WoWPoint(1872.00f, 633.51f, 165.70f)));
        }

        [Fact]
        public void IsWithinBossReadinessDistance_IgnoresBossOnDifferentFloor()
        {
            var volkhanLoc = new WoWPoint(1332.382f, -102.078f, 56.71774f);
            var lowerCorridor = new WoWPoint(1332.77f, -110.65f, 23.23f);
            var upperRoom = new WoWPoint(1320.74f, -132.84f, 54.88f);
            var tooFarSameFloor = new WoWPoint(1332.382f, -145.0f, 56.71774f);

            Assert.True(lowerCorridor.Distance(volkhanLoc) <= 40f);
            Assert.False(PartyGrindBot.IsWithinBossReadinessDistance(lowerCorridor, volkhanLoc));
            Assert.True(PartyGrindBot.IsWithinBossReadinessDistance(upperRoom, volkhanLoc));
            Assert.False(PartyGrindBot.IsWithinBossReadinessDistance(tooFarSameFloor, volkhanLoc));
        }

        [Fact]
        public void IsRespawningGauntletMob_MatchesHallsOfLightningSlagBelowVolkhanOnly()
        {
            Assert.True(SquadTankBridge.IsRespawningGauntletMob(true, 602U, 28585U, 23.23f, 28587U));
            Assert.True(SquadTankBridge.IsRespawningGauntletMob(true, 602U, 28585U, 44.99f, 28587U));
            Assert.False(SquadTankBridge.IsRespawningGauntletMob(true, 602U, 28585U, 45.00f, 28587U));
            Assert.False(SquadTankBridge.IsRespawningGauntletMob(false, 602U, 28585U, 23.23f, 28587U));
            Assert.False(SquadTankBridge.IsRespawningGauntletMob(true, 604U, 28585U, 23.23f, 28587U));
            Assert.False(SquadTankBridge.IsRespawningGauntletMob(true, 602U, 28584U, 23.23f, 28587U));
            Assert.False(SquadTankBridge.IsRespawningGauntletMob(true, 602U, 28585U, 23.23f, 28586U));
            Assert.False(SquadTankBridge.IsRespawningGauntletMob(true, 602U, 28585U, 23.23f, null));
        }

        [Fact]
        public void ShouldPushThroughRespawningGauntlet_RequiresSlagOnlyHealthyGatheredParty()
        {
            var tankPos = new WoWPoint(1332.77f, -110.65f, 23.23f);
            var healthyGathered = new List<SquadMemberSummary>
            {
                new() { IsConnected = true, HasTelemetry = true, MapId = 602U, HealthPercent = 85f, X = 1332.77f, Y = -110.65f, Z = 23.23f },
                new() { IsConnected = true, HasTelemetry = true, MapId = 602U, HealthPercent = 50f, X = 1332.77f, Y = -125.00f, Z = 23.23f }
            };
            var lowHpMember = new List<SquadMemberSummary>
            {
                new() { IsConnected = true, HasTelemetry = true, MapId = 602U, HealthPercent = 49.9f, X = 1332.77f, Y = -115.00f, Z = 23.23f }
            };
            var farMember = new List<SquadMemberSummary>
            {
                new() { IsConnected = true, HasTelemetry = true, MapId = 602U, HealthPercent = 100f, X = 1332.77f, Y = -150.00f, Z = 23.23f }
            };
            var deadMemberFarLow = new List<SquadMemberSummary>
            {
                new() { IsConnected = true, HasTelemetry = true, MapId = 602U, HealthPercent = 100f, X = 1332.77f, Y = -112.00f, Z = 23.23f },
                new() { IsConnected = true, HasTelemetry = true, IsDead = true, MapId = 602U, HealthPercent = 0f, X = 1332.77f, Y = -180.00f, Z = 23.23f }
            };

            Assert.True(PartyGrindBot.AreLivingMembersHealthyAndGathered(90f, tankPos, 602U, healthyGathered, 28f));
            Assert.True(PartyGrindBot.AreLivingMembersHealthyAndGathered(50f, tankPos, 602U, deadMemberFarLow, 28f));
            Assert.False(PartyGrindBot.AreLivingMembersHealthyAndGathered(49.9f, tankPos, 602U, healthyGathered, 28f));
            Assert.False(PartyGrindBot.AreLivingMembersHealthyAndGathered(100f, tankPos, 602U, lowHpMember, 28f));
            Assert.False(PartyGrindBot.AreLivingMembersHealthyAndGathered(100f, tankPos, 602U, farMember, 28f));
            Assert.False(PartyGrindBot.AreLivingMembersHealthyAndGathered(100f, tankPos, 602U, new List<SquadMemberSummary>(), 28f));

            Assert.True(PartyGrindBot.ShouldPushThroughRespawningGauntlet(true, true, 602U, 28587U, 23.23f, 1, true, true));
            Assert.True(PartyGrindBot.ShouldPushThroughRespawningGauntlet(true, true, 602U, 28587U, 23.23f, 5, true, true));
            Assert.False(PartyGrindBot.ShouldPushThroughRespawningGauntlet(true, true, 602U, 28587U, 23.23f, 6, true, true));
            Assert.False(PartyGrindBot.ShouldPushThroughRespawningGauntlet(true, true, 602U, 28587U, 23.23f, 0, true, true));
            Assert.False(PartyGrindBot.ShouldPushThroughRespawningGauntlet(true, true, 602U, 28587U, 23.23f, 2, false, true));
            Assert.False(PartyGrindBot.ShouldPushThroughRespawningGauntlet(true, true, 602U, 28587U, 23.23f, 2, true, false));
            Assert.False(PartyGrindBot.ShouldPushThroughRespawningGauntlet(true, false, 602U, 28587U, 23.23f, 2, true, true));
            Assert.False(PartyGrindBot.ShouldPushThroughRespawningGauntlet(true, true, 602U, 28587U, 45.0f, 2, true, true));

            var ownedDest = new WoWPoint(1332.77f, -120.00f, 23.23f);
            var nearbyRequestedDest = new WoWPoint(1332.77f, -121.25f, 23.23f);
            var farRequestedDest = new WoWPoint(1332.77f, -132.00f, 23.23f);
            var foreignDest = new WoWPoint(1332.77f, -108.00f, 23.23f);
            Assert.Equal(ownedDest, PartyGrindBot.ResolveAcceptedGauntletDestination(
                nearbyRequestedDest, 1.5f, true, ownedDest, false, WoWPoint.Zero, ownedDest, ownedDest));
            Assert.Equal(farRequestedDest, PartyGrindBot.ResolveAcceptedGauntletDestination(
                farRequestedDest, 1.5f, false, WoWPoint.Zero, true, farRequestedDest, WoWPoint.Zero, WoWPoint.Zero));
            Assert.Equal(WoWPoint.Zero, PartyGrindBot.ResolveAcceptedGauntletDestination(
                farRequestedDest, 1.5f, true, foreignDest, false, WoWPoint.Zero, foreignDest, WoWPoint.Zero));
            Assert.Equal(WoWPoint.Zero, PartyGrindBot.ResolveAcceptedGauntletDestination(
                new WoWPoint(1332.77f, -109.25f, 23.23f), 1.5f, true, foreignDest, false, WoWPoint.Zero, foreignDest, WoWPoint.Zero));
            Assert.Equal(ownedDest, PartyGrindBot.ResolveAcceptedGauntletDestination(
                farRequestedDest, 1.5f, false, WoWPoint.Zero, false, WoWPoint.Zero, ownedDest, ownedDest));
        }

        [Fact]
        public void EvaluateTick_SkipsLootWindowOnlyForPureGauntletCombat()
        {
            Assert.True(SquadCoordinatorService.ShouldSkipPostCombatLootWindow(true, false));
            Assert.False(SquadCoordinatorService.ShouldSkipPostCombatLootWindow(false, false));
            Assert.False(SquadCoordinatorService.ShouldSkipPostCombatLootWindow(true, true));
            Assert.False(SquadCoordinatorService.ShouldSkipPostCombatLootWindow(false, true));

            var coord = new SquadCoordinatorService();
            var settings = CreateDungeonSettings(SquadDungeonEntryMode.LfgSpecificByBracket);
            settings.DungeonLootMode = SquadDungeonLootMode.AllTrashAndBosses;
            settings.MaxLootWindowSeconds = 6;
            var snapInside = new SquadDungeonSnapshot
            {
                IsInsideDungeon = true,
                ActiveDungeonId = 207U,
                ActiveDungeonMapId = 602U,
                IsInPartyOrRaid = true,
                AllExpectedMembersInParty = true
            };

            var leader = MakeMemberState("TankA", 1UL, SquadRole.TankLeader, WoWClass.Paladin, 80, insideDungeon: true);
            leader.MapId = 602U;
            leader.IsInCombat = true;
            coord.EvaluateTick(settings, leader, Array.Empty<SquadConnectedMemberSnapshot>(), new SquadProfileSnapshot(),
                0, 0, 0, 0f, 10_000L, dungeon: snapInside, combatTickGauntletOnly: true);
            coord.EvaluateTick(settings, leader, Array.Empty<SquadConnectedMemberSnapshot>(), new SquadProfileSnapshot(),
                0, 0, 0, 0f, 11_000L, dungeon: snapInside, combatTickGauntletOnly: null);
            leader.IsInCombat = false;
            var afterSlag = coord.EvaluateTick(settings, leader, Array.Empty<SquadConnectedMemberSnapshot>(), new SquadProfileSnapshot(),
                0, 0, 0, 0f, 12_000L, dungeon: snapInside, combatTickGauntletOnly: null);
            Assert.False(afterSlag.IsLootWindowActive);
            Assert.NotEqual(SquadPhase.Looting, afterSlag.Phase);

            leader.IsInCombat = true;
            coord.EvaluateTick(settings, leader, Array.Empty<SquadConnectedMemberSnapshot>(), new SquadProfileSnapshot(),
                0, 0, 0, 0f, 13_000L, dungeon: snapInside, combatTickGauntletOnly: true);
            coord.EvaluateTick(settings, leader, Array.Empty<SquadConnectedMemberSnapshot>(), new SquadProfileSnapshot(),
                0, 0, 0, 0f, 14_000L, dungeon: snapInside, combatTickGauntletOnly: false);
            leader.IsInCombat = false;
            var afterMixed = coord.EvaluateTick(settings, leader, Array.Empty<SquadConnectedMemberSnapshot>(), new SquadProfileSnapshot(),
                0, 0, 0, 0f, 15_000L, dungeon: snapInside, combatTickGauntletOnly: null);
            Assert.True(afterMixed.IsLootWindowActive);
            Assert.Equal(SquadPhase.Looting, afterMixed.Phase);
        }

        [Fact]
        public void IsStackOnBossEncounter_AndHealerOverride_MatchLokenRules()
        {
            Assert.True(PartyGrindBot.IsStackOnBossEncounter(true, 602U, 28923U));
            Assert.False(PartyGrindBot.IsStackOnBossEncounter(false, 602U, 28923U));
            Assert.False(PartyGrindBot.IsStackOnBossEncounter(true, 604U, 28923U));
            Assert.False(PartyGrindBot.IsStackOnBossEncounter(true, 602U, 28587U));
            Assert.False(PartyGrindBot.IsStackOnBossEncounter(true, 602U, null));

            Assert.False(PartyGrindBot.ShouldSuppressEncounterScriptForHealer(SquadRole.Healer, true, 602U, 28923U, true, true, true, 18f));
            Assert.False(PartyGrindBot.ShouldSuppressEncounterScriptForHealer(SquadRole.Healer, true, 602U, 28923U, false, true, false, 18f));
            Assert.True(PartyGrindBot.ShouldSuppressEncounterScriptForHealer(SquadRole.Healer, true, 602U, 28923U, false, true, true, 18f));
            Assert.False(PartyGrindBot.ShouldSuppressEncounterScriptForHealer(SquadRole.Healer, true, 602U, 28923U, false, true, true, 41f));
            Assert.True(PartyGrindBot.ShouldSuppressEncounterScriptForHealer(SquadRole.Healer, true, 602U, 28587U, false, true, false));
            Assert.False(PartyGrindBot.ShouldSuppressEncounterScriptForHealer(SquadRole.Healer, true, 602U, 28587U, false, false, false));
            Assert.False(PartyGrindBot.ShouldSuppressEncounterScriptForHealer(SquadRole.DpsRanged, true, 602U, 28923U, false, true, true));
            Assert.False(PartyGrindBot.ShouldSuppressEncounterScriptForHealer(SquadRole.TankLeader, true, 602U, 28923U, false, true, true));
            Assert.True(PartyGrindBot.ShouldSuppressEncounterScriptForHealer(SquadRole.Healer, true, SquadTankBridge.NexusMapId, PartyGrindBot.KeristraszaEntry, false, true, false, 18f, healerNeedsBossMechanic: false));
            Assert.False(PartyGrindBot.ShouldSuppressEncounterScriptForHealer(SquadRole.Healer, true, SquadTankBridge.NexusMapId, PartyGrindBot.KeristraszaEntry, false, true, false, 18f, healerNeedsBossMechanic: true));
            Assert.False(PartyGrindBot.ShouldSuppressEncounterScriptForHealer(SquadRole.Healer, true, SquadTankBridge.NexusMapId, PartyGrindBot.KeristraszaEntry, false, true, true, 18f, healerNeedsBossMechanic: true));
        }

        [Fact]
        public void HallsOfLightning_LokenEncounter_UsesCombatGuardAndSafeRangeDeadband()
        {
            string scriptDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Dungeon Scripts", "Wrath of the Lich King");
            foreach (var fileName in new[] { "Halls of Lightning.cs", "Halls of Lightning Heroic.cs" })
            {
                string path = System.IO.Path.Combine(scriptDir, fileName);
                string source = System.IO.File.ReadAllText(path);
                Assert.Contains("() => _loken.Location, 40, 30, 28923", source);
                Assert.Contains("_loken.IsAlive && _loken.Combat", source);
                Assert.Contains("_loken.CastingSpellId != 59835 && _loken.CastingSpellId != 52960", source);
                Assert.Contains("StyxWoW.Me.IsHealer() && _loken.DistanceSqr > 22 * 22", source);
                Assert.Contains("SpellManager.StopCasting()", source);
                Assert.Contains("Navigator.GeneratePath(StyxWoW.Me.Location, stackPoint)", source);
                Assert.Contains("previewPath[previewPath.Length - 1].Distance(_loken.Location)", source);
                Assert.Contains("restackRetryAfterMs", source);
                Assert.True(source.Contains("_loken.DistanceSqr > 15 * 15") || source.Contains("_loken.DistanceSqr > 15*15"));

                var loader = new global::Styx.Loaders.DynamicLoader<global::Bots.DungeonBuddy.Dungeon>(path, true);
                var dungeon = loader.First();
                var method = dungeon.GetType().GetMethod("LokenEncounter");
                Assert.NotNull(method);
            }
        }

        [Fact]
        public void HasReachedDungeonStep_AllowsVerticalMeshOffsetWithinSameFloorAndRejectsOtherFloors()
        {
            var farBossObjective = new WoWPoint(1186.47f, 33.83f, 60.73f);
            Assert.True(PartyGrindBot.HasReachedDungeonStep(new WoWPoint(1326.8f, 152.8f, 53.5f), new WoWPoint(1326.7f, 152.4f, 49.1f), 1.5f, farBossObjective));
            Assert.True(PartyGrindBot.HasReachedDungeonStep(new WoWPoint(1332.5f, 185.5f, 53.7f), new WoWPoint(1332.5f, 185.0f, 50.2f), 1.5f, farBossObjective));
            Assert.False(PartyGrindBot.HasReachedDungeonStep(new WoWPoint(1332.5f, 185.5f, 53.7f), new WoWPoint(1332.5f, 185.0f, 47.0f), 1.5f, farBossObjective));
            Assert.False(PartyGrindBot.HasReachedDungeonStep(new WoWPoint(1332.5f, 185.5f, 53.7f), new WoWPoint(1332.5f, 180.0f, 53.7f), 1.5f, farBossObjective));
            Assert.False(PartyGrindBot.HasReachedDungeonStep(new WoWPoint(1332.5f, 185.5f, 53.7f), WoWPoint.Zero, 1.5f, farBossObjective));

            var finalObj = new WoWPoint(1332.5f, 185.0f, 50.2f);
            Assert.False(PartyGrindBot.HasReachedDungeonStep(new WoWPoint(1332.5f, 185.5f, 55.2f), finalObj, 1.5f, finalObj));
            Assert.True(PartyGrindBot.ComputeDungeonStepDistance(new WoWPoint(1332.5f, 185.5f, 55.2f), finalObj, finalObj) > 5.0f);
            Assert.InRange(PartyGrindBot.ComputeDungeonStepDistance(new WoWPoint(1332.5f, 185.5f, 53.7f), new WoWPoint(1332.5f, 185.0f, 50.2f), farBossObjective), 0.49f, 0.51f);
            Assert.True(PartyGrindBot.ComputeDungeonStepDistance(new WoWPoint(1332.5f, 185.5f, 53.7f), new WoWPoint(1332.5f, 185.0f, 47.0f), farBossObjective) > 6.5f);
        }

        [Fact]
        public void VioletHold_LockedPrisonBossesPortalPriorityAndBarrierRulesMatchContract()
        {
            foreach (uint entry in new[] { 29315U, 29395U, 29316U, 29313U, 29266U, 29312U, 29314U })
            {
                Assert.True(SquadTankBridge.IsLockedVioletHoldBoss(608U, entry, false, false, false, 0UL, false));
                Assert.False(SquadTankBridge.IsLockedVioletHoldBoss(608U, entry, true, false, false, 0UL, false));
                Assert.False(SquadTankBridge.IsLockedVioletHoldBoss(608U, entry, false, true, false, 0UL, false));
                Assert.False(SquadTankBridge.IsLockedVioletHoldBoss(608U, entry, false, false, true, 0UL, false));
                Assert.False(SquadTankBridge.IsLockedVioletHoldBoss(608U, entry, false, false, false, 123UL, false));
                Assert.False(SquadTankBridge.IsLockedVioletHoldBoss(608U, entry, false, false, false, 0UL, true));
                Assert.False(SquadTankBridge.IsLockedVioletHoldBoss(602U, entry, false, false, false, 0UL, false));
            }
            Assert.False(SquadTankBridge.IsLockedVioletHoldBoss(602U, 29315U, false, false, false, 0UL, false));
            Assert.False(SquadTankBridge.IsLockedVioletHoldBoss(608U, 31134U, false, false, false, 0UL, false));
            Assert.True(SquadTankBridge.IsLockedVioletHoldBoss(608U, 29314U, false, false, false, 0UL, false, isNonAttackable: true, hasAnyCellDoorNearby: true, nearestCellDoorWithinRange: true, nearestCellDoorOpen: true));
            Assert.True(SquadTankBridge.IsLockedVioletHoldBoss(608U, 29314U, false, false, false, 0UL, false, canSelect: false, hasAnyCellDoorNearby: true, nearestCellDoorWithinRange: true, nearestCellDoorOpen: true));
            Assert.True(SquadTankBridge.IsLockedVioletHoldBoss(608U, 29314U, false, false, false, 0UL, false, attackable: false, hasAnyCellDoorNearby: true, nearestCellDoorWithinRange: true, nearestCellDoorOpen: true));
            Assert.True(SquadTankBridge.IsLockedVioletHoldBoss(608U, 29314U, false, false, false, 0UL, false, hasAnyCellDoorNearby: true, nearestCellDoorWithinRange: true, nearestCellDoorOpen: false));
            Assert.False(SquadTankBridge.IsLockedVioletHoldBoss(608U, 29314U, false, false, false, 0UL, false, hasAnyCellDoorNearby: true, nearestCellDoorWithinRange: true, nearestCellDoorOpen: true));
            Assert.False(SquadTankBridge.IsLockedVioletHoldBoss(608U, 29314U, false, false, false, 0UL, false, hasAnyCellDoorNearby: true, nearestCellDoorWithinRange: false, nearestCellDoorOpen: false));
            Assert.True(SquadTankBridge.IsLockedVioletHoldBoss(608U, 29314U, false, false, false, 0UL, false, hasAnyCellDoorNearby: false, nearestCellDoorWithinRange: false, nearestCellDoorOpen: false));
            Assert.True(PartyGrindBot.IsEligiblePullCandidateDistance(85.0, 608U));
            Assert.False(PartyGrindBot.IsEligiblePullCandidateDistance(85.0, 602U));
            Assert.False(PartyGrindBot.EvaluatePullCommitRelease(true, false, 85f, false, false, false, 1000L, 5000L, maxTargetDistance: 100f));
            Assert.True(PartyGrindBot.EvaluatePullCommitRelease(true, false, 85f, false, false, false, 1000L, 5000L));

            Assert.True(SquadTankBridge.IsVioletHoldPortalUnit(608U, 30893U));
            Assert.True(SquadTankBridge.IsVioletHoldPortalUnit(608U, 30695U));
            Assert.True(SquadTankBridge.IsVioletHoldPortalUnit(608U, 30660U));
            Assert.False(SquadTankBridge.IsVioletHoldPortalUnit(608U, 30679U));
            Assert.False(SquadTankBridge.IsVioletHoldPortalUnit(608U, 32174U));
            Assert.False(SquadTankBridge.IsVioletHoldPortalUnit(602U, 30893U));

            Assert.True(SquadTankBridge.ShouldPrioritizeVioletHoldPortalMob(608U, 30660U, false, true));
            Assert.True(SquadTankBridge.ShouldPrioritizeVioletHoldPortalMob(608U, 30660U, true, false));
            Assert.False(SquadTankBridge.ShouldPrioritizeVioletHoldPortalMob(608U, 30660U, false, false));
            Assert.False(SquadTankBridge.ShouldPrioritizeVioletHoldPortalMob(608U, 30661U, true, true));
            Assert.False(SquadTankBridge.ShouldPrioritizeVioletHoldPortalMob(602U, 30660U, true, true));

            foreach (uint entry in new[] { 30893U, 30695U, 30660U })
            {
                Assert.True(SquadTankBridge.ShouldBypassIdleHostileSafetyForVioletHoldPortal(608U, entry, "pull-approach"));
                Assert.True(SquadTankBridge.ShouldBypassIdleHostileSafetyForVioletHoldPortal(608U, entry, "combat"));
                Assert.True(SquadTankBridge.ShouldBypassIdleHostileSafetyForVioletHoldPortal(608U, entry, "combat-melee"));
                Assert.False(SquadTankBridge.ShouldBypassIdleHostileSafetyForVioletHoldPortal(608U, entry, "follow"));
                Assert.False(SquadTankBridge.ShouldBypassIdleHostileSafetyForVioletHoldPortal(608U, entry, "advance"));
                Assert.False(SquadTankBridge.ShouldBypassIdleHostileSafetyForVioletHoldPortal(602U, entry, "combat"));
            }
            Assert.False(SquadTankBridge.ShouldBypassIdleHostileSafetyForVioletHoldPortal(608U, 30661U, "pull-approach"));

            Assert.True(PartyGrindBot.ShouldSkipBossPrePullBarrier(608U));
            Assert.False(PartyGrindBot.ShouldSkipBossPrePullBarrier(602U));
            Assert.False(PartyGrindBot.ShouldSkipBossPrePullBarrier(599U));

            Assert.False(PartyGrindBot.ShouldRetainCombatFocus(
                currentFocusGuid: 100UL,
                candidateFocusGuid: 200UL,
                currentFocusActiveInCombat: true,
                candidateTargetsHealer: false,
                currentTargetsHealer: false,
                candidateIsBoss: false,
                currentIsBoss: false,
                focusChangedUtcMs: 1000L,
                nowUtcMs: 1500L,
                candidateIsDeprioritizedFrayer: false,
                currentIsDeprioritizedFrayer: false,
                candidateIsPriorityTarget: true,
                currentIsPriorityTarget: false));
            Assert.True(PartyGrindBot.ShouldRetainCombatFocus(
                currentFocusGuid: 100UL,
                candidateFocusGuid: 200UL,
                currentFocusActiveInCombat: true,
                candidateTargetsHealer: false,
                currentTargetsHealer: false,
                candidateIsBoss: false,
                currentIsBoss: false,
                focusChangedUtcMs: 1000L,
                nowUtcMs: 20000L,
                candidateIsDeprioritizedFrayer: false,
                currentIsDeprioritizedFrayer: false,
                candidateIsPriorityTarget: false,
                currentIsPriorityTarget: true));
            Assert.False(PartyGrindBot.ShouldRetainCombatFocus(
                currentFocusGuid: 100UL,
                candidateFocusGuid: 200UL,
                currentFocusActiveInCombat: true,
                candidateTargetsHealer: true,
                currentTargetsHealer: false,
                candidateIsBoss: false,
                currentIsBoss: false,
                focusChangedUtcMs: 1000L,
                nowUtcMs: 20000L,
                candidateIsDeprioritizedFrayer: false,
                currentIsDeprioritizedFrayer: false,
                candidateIsPriorityTarget: false,
                currentIsPriorityTarget: true));

            string scriptDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Dungeon Scripts", "Wrath of the Lich King");
            foreach (var fileName in new[] { "Violet Hold.cs", "Violet Hold Heroic.cs" })
            {
                string path = System.IO.Path.Combine(scriptDir, fileName);
                string source = System.IO.File.ReadAllText(path);
                Assert.Contains("IsLockedPrisonBoss", source);
                Assert.Contains("30893", source);
                Assert.Contains("30695", source);
                Assert.Contains("30660", source);
                Assert.Contains("IsLockedVioletHoldBossUnit", source);
                Assert.Contains("u => !IsLockedPrisonBoss(u)", source);
                Assert.Contains("u.Location.DistanceSqr(sealLoc) <= 45 * 45", source);
                Assert.DoesNotContain("ScriptHelpers.CreateClearArea", source);
                Assert.Contains("DungeonManager.MarkContinuousObjectEvent()", source);
                Assert.Contains("RunStatus.Running", source);
                Assert.Contains("sinclari.DistanceSqr > 5 * 5", source);
                Assert.Contains("nowMs - lastSinclariProgressMs >= 10000L", source);
                Assert.Contains("dist <= bestSinclariDistance - 1.5d", source);
                Assert.True(source.IndexOf("sinclari.DistanceSqr > 5 * 5", StringComparison.Ordinal) <
                            source.IndexOf("ScriptHelpers.CreateTalkToNpc(30658)", StringComparison.Ordinal));
                Assert.DoesNotContain("new WaitContinue(15, ctx => false", source);

                var loader = new global::Styx.Loaders.DynamicLoader<global::Bots.DungeonBuddy.Dungeon>(path, true);
                Assert.Single(loader);
            }
        }

        [Fact]
        public void VioletHold_CellDoorEntriesAndObjectNameCacheabilityMatchContract()
        {
            foreach (uint entry in new[] { 191556U, 191562U, 191563U, 191564U, 191565U, 191566U, 191606U, 191722U })
            {
                Assert.True(SquadTankBridge.IsVioletHoldCellDoorEntry(entry));
                Assert.True(SquadTankBridge.IsVioletHoldCellDoor(entry, WoWGameObjectType.Door, null));
                Assert.True(SquadTankBridge.IsVioletHoldCellDoor(entry, WoWGameObjectType.Door, string.Empty));
                Assert.False(SquadTankBridge.IsVioletHoldCellDoor(entry, WoWGameObjectType.Chest, "Cell"));
            }

            Assert.False(SquadTankBridge.IsVioletHoldCellDoorEntry(191723U));
            Assert.False(SquadTankBridge.IsVioletHoldCellDoor(191723U, WoWGameObjectType.Door, "Prison Seal"));
            Assert.False(SquadTankBridge.IsVioletHoldCellDoor(191723U, WoWGameObjectType.Door, string.Empty));
            Assert.True(SquadTankBridge.IsVioletHoldCellDoor(999999U, WoWGameObjectType.Door, "Cell"));
            Assert.True(SquadTankBridge.IsVioletHoldCellDoor(999999U, WoWGameObjectType.Door, "cell"));
            Assert.False(SquadTankBridge.IsVioletHoldCellDoor(999999U, WoWGameObjectType.Door, string.Empty));

            Assert.True(SquadTankBridge.IsCellDoorForVioletHoldBoss(29266U, 191556U));
            Assert.True(SquadTankBridge.IsCellDoorForVioletHoldBoss(29312U, 191566U));
            Assert.True(SquadTankBridge.IsCellDoorForVioletHoldBoss(29313U, 191722U));
            Assert.True(SquadTankBridge.IsCellDoorForVioletHoldBoss(29314U, 191565U));
            Assert.True(SquadTankBridge.IsCellDoorForVioletHoldBoss(29315U, 191564U));
            Assert.True(SquadTankBridge.IsCellDoorForVioletHoldBoss(29395U, 191562U));
            Assert.True(SquadTankBridge.IsCellDoorForVioletHoldBoss(29395U, 191563U));
            Assert.True(SquadTankBridge.IsCellDoorForVioletHoldBoss(29316U, 191606U));
            Assert.False(SquadTankBridge.IsCellDoorForVioletHoldBoss(29313U, 191557U));
            Assert.False(SquadTankBridge.IsCellDoorForVioletHoldBoss(29313U, 191556U));
            Assert.False(SquadTankBridge.IsCellDoorForVioletHoldBoss(29315U, 191562U));
            Assert.False(SquadTankBridge.IsCellDoorForVioletHoldBoss(31134U, 191557U));
            Assert.False(SquadTankBridge.IsLockedVioletHoldBoss(
                608U, 29313U, false, false, false, 0UL, false,
                isNonAttackable: false, canSelect: true, attackable: true,
                hasAnyCellDoorNearby: true, nearestCellDoorWithinRange: false, nearestCellDoorOpen: false));
            Assert.True(SquadTankBridge.IsLockedVioletHoldBoss(
                608U, 29313U, false, false, false, 0UL, false,
                isNonAttackable: true, canSelect: true, attackable: true,
                hasAnyCellDoorNearby: true, nearestCellDoorWithinRange: false, nearestCellDoorOpen: false));

            var mixedDoors = new (uint Entry, WoWPoint Location, Styx.WoWInternals.WoWObjects.WoWGameObjectState State)[]
            {
                (191557U, new WoWPoint(5f, 0f, 0f), Styx.WoWInternals.WoWObjects.WoWGameObjectState.Active),
                (191722U, new WoWPoint(15f, 0f, 0f), Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready)
            };
            bool mixedNearby = SquadTankBridge.EvaluateVioletHoldBossCellDoors(
                29313U, WoWPoint.Zero, mixedDoors,
                out bool mixedOwnFound, out uint mixedEntry, out Styx.WoWInternals.WoWObjects.WoWGameObjectState mixedState,
                out float mixedDist, out bool mixedInRange, out bool mixedOpen);
            Assert.True(mixedNearby);
            Assert.True(mixedOwnFound);
            Assert.Equal(191722U, mixedEntry);
            Assert.Equal(Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready, mixedState);
            Assert.InRange(mixedDist, 14.9f, 15.1f);
            Assert.True(SquadTankBridge.IsLockedVioletHoldBoss(
                608U, 29313U, false, false, false, 0UL, false,
                isNonAttackable: false, canSelect: true, attackable: true,
                hasAnyCellDoorNearby: mixedNearby, nearestCellDoorWithinRange: mixedInRange, nearestCellDoorOpen: mixedOpen));

            var foreignClosedOnly = new (uint Entry, WoWPoint Location, Styx.WoWInternals.WoWObjects.WoWGameObjectState State)[]
            {
                (191557U, new WoWPoint(20.6f, 0f, 0f), Styx.WoWInternals.WoWObjects.WoWGameObjectState.Ready)
            };
            bool foreignNearby = SquadTankBridge.EvaluateVioletHoldBossCellDoors(
                29313U, WoWPoint.Zero, foreignClosedOnly,
                out bool foreignOwnFound, out _, out _, out _, out bool foreignInRange, out bool foreignOpen);
            Assert.True(foreignNearby);
            Assert.False(foreignOwnFound);
            Assert.False(SquadTankBridge.IsLockedVioletHoldBoss(
                608U, 29313U, false, false, false, 0UL, false,
                isNonAttackable: false, canSelect: true, attackable: true,
                hasAnyCellDoorNearby: foreignNearby, nearestCellDoorWithinRange: foreignInRange, nearestCellDoorOpen: foreignOpen));

            Assert.False(Styx.WoWInternals.WoWObjects.WoWObject.IsCacheableObjectName(null));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWObject.IsCacheableObjectName(string.Empty));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWObject.IsCacheableObjectName("   "));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWObject.IsCacheableObjectName("Unknown"));
            Assert.False(Styx.WoWInternals.WoWObjects.WoWObject.IsCacheableObjectName("Object_191564"));
            Assert.True(Styx.WoWInternals.WoWObjects.WoWObject.IsCacheableObjectName("Cell"));
            Assert.True(Styx.WoWInternals.WoWObjects.WoWObject.IsCacheableObjectName("Prison Seal"));
            Assert.True(Styx.WoWInternals.WoWObjects.WoWObject.IsCacheableObjectName("Erekem"));
        }

        [Fact]
        public void VioletHold_IchoronGlobulesDrainedCrystalAndHealerRangeMatchContract()
        {
            Assert.True(SquadTankBridge.IsIchoronDrained(608U, 29313U, true));
            Assert.False(SquadTankBridge.IsIchoronDrained(608U, 29313U, false));
            Assert.False(SquadTankBridge.IsIchoronDrained(608U, 29321U, true));
            Assert.False(SquadTankBridge.IsIchoronDrained(601U, 29313U, true));

            Assert.True(SquadTankBridge.ShouldPrioritizeIchorGlobule(608U, 29321U, true, false));
            Assert.True(SquadTankBridge.ShouldPrioritizeIchorGlobule(608U, 29321U, false, true));
            Assert.False(SquadTankBridge.ShouldPrioritizeIchorGlobule(608U, 29321U, false, false));
            Assert.False(SquadTankBridge.ShouldPrioritizeIchorGlobule(608U, 29313U, true, true));
            Assert.False(SquadTankBridge.ShouldPrioritizeIchorGlobule(601U, 29321U, true, true));
            Assert.True(SquadTankBridge.VioletHoldIchorGlobuleTankBonus > 12000.0);
            Assert.True(SquadTankBridge.VioletHoldIchorGlobuleDpsBonus > 60000.0);

            var leader = new SquadLeaderState
            {
                HasValidMap = true,
                Members = new List<SquadMemberSummary>
                {
                    new() { CharacterName = "Bedogie", Guid = 1, Role = SquadRole.TankLeader, MapId = 608U, IsConnected = true },
                    new() { CharacterName = "Ksionc", Guid = 2, Role = SquadRole.Healer, MapId = 608U, IsConnected = true },
                    new() { CharacterName = "Sentino", Guid = 3, Role = SquadRole.DpsRanged, MapId = 608U, IsConnected = true },
                    new() { CharacterName = "Belmondo", Guid = 4, Role = SquadRole.DpsRanged, MapId = 608U, IsConnected = true },
                    new() { CharacterName = "Bedoes", Guid = 5, Role = SquadRole.DpsRanged, MapId = 608U, IsConnected = true }
                }
            };
            Assert.False(SquadTankBridge.IsDesignatedVioletHoldCrystalClicker(SquadRole.TankLeader, "Bedogie", leader));
            Assert.False(SquadTankBridge.IsDesignatedVioletHoldCrystalClicker(SquadRole.Healer, "Ksionc", leader));
            Assert.True(SquadTankBridge.IsDesignatedVioletHoldCrystalClicker(SquadRole.DpsRanged, "Bedoes", leader));
            Assert.False(SquadTankBridge.IsDesignatedVioletHoldCrystalClicker(SquadRole.DpsRanged, "Belmondo", leader));
            Assert.False(SquadTankBridge.IsDesignatedVioletHoldCrystalClicker(SquadRole.DpsRanged, "Sentino", leader));
            leader.Members.First(m => m.CharacterName == "Bedoes").IsDead = true;
            Assert.True(SquadTankBridge.IsDesignatedVioletHoldCrystalClicker(SquadRole.DpsRanged, "Belmondo", leader));
            Assert.False(SquadTankBridge.IsDesignatedVioletHoldCrystalClicker(SquadRole.DpsRanged, "Sentino", leader));
            Assert.True(SquadTankBridge.IsDesignatedVioletHoldCrystalClicker(SquadRole.DpsRanged, "Sentino", null));
            Assert.False(SquadTankBridge.IsDesignatedVioletHoldCrystalClicker(SquadRole.TankLeader, "Bedogie", null));
            Assert.False(SquadTankBridge.IsDesignatedVioletHoldCrystalClicker(SquadRole.Healer, "Ksionc", null));

            var hybridOnlyLeader = new SquadLeaderState
            {
                HasValidMap = true,
                Members = new List<SquadMemberSummary>
                {
                    new() { CharacterName = "Bedogie", Guid = 1, Role = SquadRole.TankLeader, MapId = 608U, IsConnected = true },
                    new() { CharacterName = "Off", Guid = 6, Role = SquadRole.HybridOffHeal, MapId = 608U, IsConnected = true }
                }
            };
            Assert.True(SquadTankBridge.IsDesignatedVioletHoldCrystalClicker(SquadRole.HybridOffHeal, "Off", hybridOnlyLeader));

            Assert.True(SquadTankBridge.ShouldTriggerVioletHoldCrystal(true, true, false, 0L, 1000L));
            Assert.False(SquadTankBridge.ShouldTriggerVioletHoldCrystal(false, true, false, 0L, 1000L));
            Assert.False(SquadTankBridge.ShouldTriggerVioletHoldCrystal(true, false, false, 0L, 1000L));
            Assert.False(SquadTankBridge.ShouldTriggerVioletHoldCrystal(true, true, true, 0L, 1000L));
            Assert.False(SquadTankBridge.ShouldTriggerVioletHoldCrystal(true, true, false, 1000L, 15999L));
            Assert.True(SquadTankBridge.ShouldTriggerVioletHoldCrystal(true, true, false, 1000L, 16000L));

            Assert.Equal(45.0, SquadHealBridge.GetHealCandidateMaxDistance(false));
            Assert.Equal(100.0, SquadHealBridge.GetHealCandidateMaxDistance(true));
            var farAlly = new[]
            {
                new SquadHealCandidate { Guid = 1, Name = "Bedogie", HealthPercent = 50.0, Distance = 65.0, InCombat = true, IsTankLeader = true }
            };
            Assert.Null(SquadHealBridge.SelectPriorityHealTarget(farAlly, 75.0));
            Assert.NotNull(SquadHealBridge.SelectPriorityHealTarget(farAlly, 75.0, maxDistance: SquadHealBridge.DungeonHealCandidateMaxDistance));

            Assert.True(PartyGrindBot.ShouldHealerRejoinTankInCombat(true, true, true, 64.6f));
            Assert.False(PartyGrindBot.ShouldHealerRejoinTankInCombat(true, true, true, 35.0f));
            Assert.False(PartyGrindBot.ShouldHealerRejoinTankInCombat(false, true, true, 64.6f));
            Assert.False(PartyGrindBot.ShouldHealerRejoinTankInCombat(true, false, true, 64.6f));
            Assert.False(PartyGrindBot.ShouldHealerRejoinTankInCombat(true, true, false, 64.6f));

            string scriptDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Dungeon Scripts", "Wrath of the Lich King");
            foreach (var fileName in new[] { "Violet Hold.cs", "Violet Hold Heroic.cs" })
            {
                string path = System.IO.Path.Combine(scriptDir, fileName);
                string source = System.IO.File.ReadAllText(path);
                Assert.Contains("29321", source);
                Assert.Contains("CanLocalPlayerUseVioletHoldCrystal", source);
                Assert.Contains("ShouldTriggerVioletHoldCrystal", source);
                Assert.Contains("IsIchoronDrainedUnit", source);
                Assert.Contains("WoWGameObjectState.Ready", source);
                Assert.Contains("CanUseNow()", source);
                Assert.Contains("40 * 40", source);
                Assert.Contains("8000L", source);
                Assert.Contains("failedCrystalGuidsThisPhase", source);
                Assert.Contains("nextRetryMs", source);
                Assert.DoesNotContain("CreateInteractWithObject(() => activationCrystal", source);

                var loader = new global::Styx.Loaders.DynamicLoader<global::Bots.DungeonBuddy.Dungeon>(path, true);
                Assert.Single(loader);
            }
        }

        [Fact]
        public void ResolvePathBackedPullApproachPoint_FollowsCurvedBalconyAndHandlesEdgeCases()
        {
            var balconyPath = new[]
            {
                new WoWPoint(1924.40f, 811.66f, 50.39f),
                new WoWPoint(1929.20f, 794.36f, 51.68f),
                new WoWPoint(1932.10f, 778.14f, 52.41f),
                new WoWPoint(1928.57f, 757.67f, 51.08f)
            };
            var portalKeeperLoc = new WoWPoint(1928.57f, 757.67f, 51.08f);

            WoWPoint approach = SquadTankBridge.ResolvePathBackedPullApproachPoint(
                balconyPath, portalKeeperLoc, approachRange: 28.5f, pathPrecision: 2.0f, targetInLineOfSpellSight: false);
            Assert.NotEqual(WoWPoint.Zero, approach);
            Assert.True(approach.X > 1929.0f);
            Assert.True(approach.Distance(portalKeeperLoc) <= 26.6f);
            Assert.True(approach.Distance(balconyPath[0]) > 2.0f);

            var closeNoLosPath = new[]
            {
                new WoWPoint(1931.0f, 778.0f, 52.4f),
                new WoWPoint(1930.0f, 768.0f, 51.8f),
                portalKeeperLoc
            };
            WoWPoint closerForLos = SquadTankBridge.ResolvePathBackedPullApproachPoint(
                closeNoLosPath, portalKeeperLoc, approachRange: 28.5f, pathPrecision: 2.0f, targetInLineOfSpellSight: false);
            Assert.Equal(closeNoLosPath[1], closerForLos);

            var truncatedPath = new[]
            {
                new WoWPoint(1924.40f, 811.66f, 50.39f),
                new WoWPoint(1929.20f, 794.36f, 51.68f)
            };
            Assert.Equal(WoWPoint.Zero, SquadTankBridge.ResolvePathBackedPullApproachPoint(
                truncatedPath, portalKeeperLoc, approachRange: 28.5f, pathPrecision: 2.0f, targetInLineOfSpellSight: false));
            Assert.Equal(WoWPoint.Zero, SquadTankBridge.ResolvePathBackedPullApproachPoint(
                Array.Empty<WoWPoint>(), portalKeeperLoc, approachRange: 28.5f, pathPrecision: 2.0f, targetInLineOfSpellSight: false));
        }

        [Fact]
        public void ResolvePathBackedPullApproachCandidates_ReturnsInterpolatedThenWaypointsAndTargetWithoutDuplicates()
        {
            var portalKeeperPath = new[]
            {
                new WoWPoint(1877.43f, 848.03f, 43.33f),
                new WoWPoint(1879.26f, 830.15f, 38.65f),
                new WoWPoint(1880.91f, 813.89f, 38.65f),
                new WoWPoint(1887.31f, 780.30f, 38.65f),
                new WoWPoint(1891.47f, 757.74f, 47.67f),
                new WoWPoint(1892.14f, 754.53f, 47.67f)
            };
            var portalKeeperLoc = portalKeeperPath[^1];

            var candidates = SquadTankBridge.ResolvePathBackedPullApproachCandidates(
                portalKeeperPath, portalKeeperLoc, approachRange: 28.5f, pathPrecision: 2.0f, targetInLineOfSpellSight: true);

            WoWPoint expectedPrimary = SquadTankBridge.ResolvePathBackedPullApproachPoint(
                portalKeeperPath, portalKeeperLoc, approachRange: 28.5f, pathPrecision: 2.0f, targetInLineOfSpellSight: true);

            Assert.True(candidates.Count >= 5);
            Assert.Equal(expectedPrimary, candidates[0]);
            Assert.Equal(portalKeeperPath[4], candidates[1]);
            Assert.Equal(portalKeeperPath[3], candidates[2]);
            Assert.Equal(portalKeeperPath[2], candidates[3]);
            Assert.Equal(portalKeeperPath[1], candidates[4]);
            Assert.Equal(portalKeeperLoc, candidates[^1]);

            for (int i = 0; i < candidates.Count; i++)
            {
                Assert.True(candidates[i].Distance(portalKeeperPath[0]) > 2.0f);
                for (int j = i + 1; j < candidates.Count; j++)
                    Assert.True(candidates[i].Distance(candidates[j]) > 0.25f);
            }

            var truncatedPath = new[] { portalKeeperPath[0], portalKeeperPath[1] };
            Assert.Empty(SquadTankBridge.ResolvePathBackedPullApproachCandidates(
                truncatedPath, portalKeeperLoc, approachRange: 28.5f, pathPrecision: 2.0f, targetInLineOfSpellSight: true));
            Assert.Empty(SquadTankBridge.ResolvePathBackedPullApproachCandidates(
                Array.Empty<WoWPoint>(), portalKeeperLoc, approachRange: 28.5f, pathPrecision: 2.0f, targetInLineOfSpellSight: true));
        }

        [Fact]
        public void SquadApproach_TryMoveCandidates_TriesSecondDestinationWhenFirstFailsAndDefersOnlyExhausted()
        {
            var approach = new SquadApproach();
            ulong targetGuid = 42UL;
            var meLoc = new WoWPoint(1877.43f, 848.03f, 43.33f);
            var targetLoc = new WoWPoint(1892.14f, 754.53f, 47.67f);
            var first = new WoWPoint(1888.00f, 780.00f, 38.65f);
            var second = new WoWPoint(1891.47f, 757.74f, 47.67f);
            var attempted = new List<WoWPoint>();
            long clock = 1000L;

            bool moved = approach.TryMoveCandidates(
                targetGuid,
                meLoc,
                targetLoc,
                new[] { first, second },
                "Approaching",
                out bool allDeferred,
                moveFunc: dest =>
                {
                    attempted.Add(dest);
                    return dest == first ? Styx.Logic.Pathing.MoveResult.PathGenerationFailed : Styx.Logic.Pathing.MoveResult.Moved;
                },
                clearNavFunc: () => { },
                logFunc: _ => { },
                nowProvider: () => clock);

            Assert.True(moved);
            Assert.False(allDeferred);
            Assert.Equal(new[] { first, second }, attempted);

            attempted.Clear();
            clock = 2000L;
            bool bothFailed = approach.TryMoveCandidates(
                targetGuid,
                meLoc,
                targetLoc,
                new[] { first, second },
                "Approaching",
                out bool deferredOnFail,
                moveFunc: dest =>
                {
                    attempted.Add(dest);
                    return Styx.Logic.Pathing.MoveResult.Failed;
                },
                clearNavFunc: () => { },
                logFunc: _ => { },
                nowProvider: () => clock);

            Assert.False(bothFailed);
            Assert.False(deferredOnFail);
            Assert.Equal(new[] { second }, attempted);

            attempted.Clear();
            clock = 3000L;
            bool skippedWhileBackedOff = approach.TryMoveCandidates(
                targetGuid,
                meLoc,
                targetLoc,
                new[] { first, second },
                "Approaching",
                out bool deferredWhileBackedOff,
                moveFunc: dest =>
                {
                    attempted.Add(dest);
                    return Styx.Logic.Pathing.MoveResult.Moved;
                },
                clearNavFunc: () => { },
                logFunc: _ => { },
                nowProvider: () => clock);

            Assert.False(skippedWhileBackedOff);
            Assert.True(deferredWhileBackedOff);
            Assert.Empty(attempted);

            approach.ResetTarget(targetGuid);
            clock = 3500L;
            bool retriedAfterReset = approach.TryMoveCandidates(
                targetGuid,
                meLoc,
                targetLoc,
                new[] { first, second },
                "Approaching",
                out bool deferredAfterReset,
                moveFunc: dest =>
                {
                    attempted.Add(dest);
                    return Styx.Logic.Pathing.MoveResult.Moved;
                },
                clearNavFunc: () => { },
                logFunc: _ => { },
                nowProvider: () => clock);

            Assert.True(retriedAfterReset);
            Assert.False(deferredAfterReset);
            Assert.Equal(new[] { first }, attempted);

            attempted.Clear();
            var safetyChecked = new List<WoWPoint>();
            var third = new WoWPoint(1885.00f, 790.00f, 38.65f);
            approach.ResetTarget(targetGuid);
            bool lazyStopped = approach.TryMoveCandidates(
                targetGuid,
                meLoc,
                targetLoc,
                new[] { first, second, third },
                "Approaching",
                out bool deferredLazy,
                moveFunc: dest =>
                {
                    attempted.Add(dest);
                    return Styx.Logic.Pathing.MoveResult.Moved;
                },
                clearNavFunc: () => { },
                logFunc: _ => { },
                nowProvider: () => clock,
                isCandidateSafe: (_, dest) =>
                {
                    safetyChecked.Add(dest);
                    return dest != first;
                });

            Assert.True(lazyStopped);
            Assert.False(deferredLazy);
            Assert.Equal(new[] { first, second }, safetyChecked);
            Assert.Equal(new[] { second }, attempted);
        }

        [Fact]
        public void SquadApproach_TryMoveCandidates_ExtendsMovingChaseProgressUpTo15sCap()
        {
            var approach = new SquadApproach();
            ulong targetGuid = 77UL;
            var destination = new WoWPoint(1867.59f, 787.14f, 38.76f);
            long clock = 1000L;

            for (int tick = 0; tick <= 6; tick++)
            {
                clock = 1000L + tick * 1000L;
                var meLoc = new WoWPoint(1920f - tick * 3f, 756f, 47.67f);
                var targetLoc = new WoWPoint(1890f - tick * 3f, 756f, 47.67f);
                bool moved = approach.TryMoveCandidates(
                    targetGuid,
                    meLoc,
                    targetLoc,
                    new[] { destination },
                    "Approaching",
                    out _,
                    moveFunc: _ => Styx.Logic.Pathing.MoveResult.Moved,
                    clearNavFunc: () => { },
                    logFunc: _ => { },
                    nowProvider: () => clock);
                Assert.True(moved);
            }

            bool timedOutAfterCap = false;
            for (int tick = 7; tick <= 22; tick++)
            {
                clock = 1000L + tick * 1000L;
                var meLoc = new WoWPoint(1920f - tick * 3f, 756f, 47.67f);
                var targetLoc = new WoWPoint(1890f - tick * 3f, 756f, 47.67f);
                bool moved = approach.TryMoveCandidates(
                    targetGuid,
                    meLoc,
                    targetLoc,
                    new[] { destination },
                    "Approaching",
                    out _,
                    moveFunc: _ => Styx.Logic.Pathing.MoveResult.Moved,
                    clearNavFunc: () => { },
                    logFunc: _ => { },
                    nowProvider: () => clock);
                if (!moved)
                {
                    timedOutAfterCap = true;
                    break;
                }
            }
            Assert.True(timedOutAfterCap);

            approach.ResetTarget(targetGuid);
            var fixedMe = new WoWPoint(1920f, 756f, 47.67f);
            var fixedTarget = new WoWPoint(1890f, 756f, 47.67f);
            bool stationaryTimedOut = false;
            for (int tick = 0; tick <= 6; tick++)
            {
                clock = 50000L + tick * 1000L;
                bool moved = approach.TryMoveCandidates(
                    targetGuid,
                    fixedMe,
                    fixedTarget,
                    new[] { destination },
                    "Approaching",
                    out _,
                    moveFunc: _ => Styx.Logic.Pathing.MoveResult.Moved,
                    clearNavFunc: () => { },
                    logFunc: _ => { },
                    nowProvider: () => clock);
                if (!moved)
                {
                    stationaryTimedOut = true;
                    Assert.True(tick <= 6);
                    break;
                }
            }
            Assert.True(stationaryTimedOut);
        }

        [Fact]
        public void VioletHold_BlacklistedIdlePullTargetIsRejectedButEngagedIsRetained()
        {
            Assert.True(SquadTankBridge.ShouldRejectIdlePullTarget(isTemporarilyBlacklisted: true, targetEngaged: false));
            Assert.False(SquadTankBridge.ShouldRejectIdlePullTarget(isTemporarilyBlacklisted: true, targetEngaged: true));
            Assert.False(SquadTankBridge.ShouldRejectIdlePullTarget(isTemporarilyBlacklisted: false, targetEngaged: false));
        }

        [Fact]
        public void MeshNavigator_ExcludesVioletHoldActivationCrystalOnlyOnMap608()
        {
            Assert.True(MeshNavigator.IsDoorExcludedFromAutoOpen(608U, 193611U));
            Assert.False(MeshNavigator.IsDoorExcludedFromAutoOpen(608U, 191556U));
            Assert.False(MeshNavigator.IsDoorExcludedFromAutoOpen(601U, 193611U));
            Assert.False(MeshNavigator.IsDoorExcludedFromAutoOpen(0U, 193611U));
        }

        [Fact]
        public void VioletHold_ArcaneBuffetAuraMatchIsScopedToSpellIdsOrVioletHoldName()
        {
            Assert.True(SquadTankBridge.IsArcaneBuffetMatch(608U, hasNormalId: true, hasHeroicId: false, hasName: false));
            Assert.True(SquadTankBridge.IsArcaneBuffetMatch(608U, hasNormalId: false, hasHeroicId: true, hasName: false));
            Assert.True(SquadTankBridge.IsArcaneBuffetMatch(608U, hasNormalId: false, hasHeroicId: false, hasName: true));
            Assert.False(SquadTankBridge.IsArcaneBuffetMatch(601U, hasNormalId: false, hasHeroicId: false, hasName: true));
            Assert.False(SquadTankBridge.IsArcaneBuffetMatch(608U, hasNormalId: false, hasHeroicId: false, hasName: false));
        }

        [Fact]
        public void XevozzKiteTracker_PullsToStartKitesOnNewSphereAndReversesOnlyAfterArrival()
        {
            var tracker = new SquadTankBridge.XevozzKiteTracker();
            var waypoints = SquadTankBridge.XevozzKiteWaypoints;
            var empty = Array.Empty<(ulong Guid, WoWPoint Location)>();

            Assert.True(tracker.TryUpdateTankTarget(new WoWPoint(1905.5f, 814.6f, 38.8f), empty, 1000L, out WoWPoint pullDest, out bool pullKiting, out bool pullSkipAvoid));
            Assert.Equal(waypoints[0], pullDest);
            Assert.False(pullKiting);
            Assert.True(pullSkipAvoid);

            Assert.False(tracker.TryUpdateTankTarget(waypoints[0], empty, 2000L, out _, out bool holdKiting, out bool holdSkipAvoid));
            Assert.False(holdKiting);
            Assert.False(holdSkipAvoid);

            var wave1 = new[] { (101UL, new WoWPoint(1908f, 825f, 38.7f)) };
            Assert.True(tracker.TryUpdateTankTarget(waypoints[0], wave1, 2500L, out WoWPoint step1, out bool kiting1, out bool skip1));
            Assert.True(kiting1);
            Assert.True(skip1);
            Assert.Equal(waypoints.Length - 1, tracker.TargetAnchorIndex);
            Assert.Equal(waypoints[1], step1);

            var midWave = new[] { (101UL, waypoints[2]), (102UL, waypoints[4]) };
            Assert.True(tracker.TryUpdateTankTarget(waypoints[3], midWave, 5000L, out WoWPoint midStep, out bool kitingMid, out bool skipMid));
            Assert.True(kitingMid);
            Assert.True(skipMid);
            Assert.Equal(waypoints.Length - 1, tracker.TargetAnchorIndex);
            Assert.Equal(waypoints[4], midStep);

            Assert.False(tracker.TryUpdateTankTarget(waypoints[^1], midWave, 9000L, out _, out bool arrivedKiting, out _));
            Assert.False(arrivedKiting);
            Assert.False(tracker.TryUpdateTankTarget(waypoints[^1], midWave, 9500L, out _, out _, out _));

            var wave2 = new[] { (103UL, new WoWPoint(1910f, 758f, 47.8f)) };
            Assert.True(tracker.TryUpdateTankTarget(waypoints[^1], wave2, 10000L, out WoWPoint returnStep, out bool returning, out bool returnSkip));
            Assert.True(returning);
            Assert.True(returnSkip);
            Assert.Equal(0, tracker.TargetAnchorIndex);
            Assert.Equal(waypoints[^2], returnStep);

            tracker.Reset();
            Assert.Equal(0, tracker.TargetAnchorIndex);
            Assert.Equal(0, tracker.WaypointIndex);
            Assert.False(tracker.IsKiting);
        }

        [Fact]
        public void XevozzKiteTracker_TriggersOnCloseSphereAfterCooldownAndSkipsFailedWaypoint()
        {
            var tracker = new SquadTankBridge.XevozzKiteTracker();
            var waypoints = SquadTankBridge.XevozzKiteWaypoints;
            var farSphere = new[] { (201UL, new WoWPoint(1880f, 800f, 38.4f)) };

            Assert.False(tracker.TryUpdateTankTarget(waypoints[0], farSphere, 1000L, out _, out _, out _));
            var closeSphere = new[] { (201UL, new WoWPoint(1915.66f, 833f, 39.44f)) };
            Assert.False(tracker.TryUpdateTankTarget(waypoints[0], closeSphere, 2500L, out _, out _, out _));
            Assert.True(tracker.TryUpdateTankTarget(waypoints[0], closeSphere, 3000L, out WoWPoint dest, out bool isKiting, out _));
            Assert.True(isKiting);
            Assert.Equal(waypoints[1], dest);

            Assert.True(tracker.TryHandleMoveFailure());
            Assert.Equal(2, tracker.WaypointIndex);
        }

        [Fact]
        public void XevozzRangedPositioning_StaysAheadOfPathWithinRangeAndLetsSafeHealerCast()
        {
            var waypoints = SquadTankBridge.XevozzKiteWaypoints;
            var corner = new WoWPoint(1950.33f, 780.88f, 52.37f);
            var northSphere = new[] { waypoints[0] };

            Assert.True(SquadTankBridge.TrySelectXevozzRangedDestination(
                isHealer: false,
                isMeleeDps: false,
                meLocation: waypoints[1],
                tankLocation: waypoints[2],
                hasTankLos: true,
                sphereLocations: northSphere,
                out WoWPoint dpsDest,
                out bool dpsUrgent));
            Assert.True(dpsUrgent);
            Assert.True(dpsDest.Distance(waypoints[2]) <= SquadTankBridge.XevozzRangedMaxTankDistance);
            Assert.True(dpsDest.Distance(northSphere[0]) >= SquadTankBridge.XevozzSphereAvoidRadius + 0.5f);
            Assert.True(dpsDest.Distance(corner) > 10f);

            var farSphere = new[] { new WoWPoint(1880f, 845f, 38.6f) };
            Assert.False(SquadTankBridge.TrySelectXevozzRangedDestination(
                isHealer: true,
                isMeleeDps: false,
                meLocation: waypoints[4],
                tankLocation: waypoints[3],
                hasTankLos: true,
                sphereLocations: farSphere,
                out _,
                out bool healerUrgent));
            Assert.False(healerUrgent);

            Assert.True(SquadTankBridge.TrySelectXevozzRangedDestination(
                isHealer: true,
                isMeleeDps: false,
                meLocation: waypoints[0],
                tankLocation: waypoints[8],
                hasTankLos: false,
                sphereLocations: farSphere,
                out WoWPoint healerCatchup,
                out bool catchupUrgent));
            Assert.False(catchupUrgent);
            Assert.True(healerCatchup.Distance(waypoints[8]) <= SquadTankBridge.XevozzRangedMaxTankDistance);
        }

        [Fact]
        public void XevozzMeleeDps_StaysInMeleeWithoutSphereAndStillEscapesNearbySphere()
        {
            var waypoints = SquadTankBridge.XevozzKiteWaypoints;
            var farSphere = new[] { new WoWPoint(1880f, 845f, 38.6f) };
            Assert.False(SquadTankBridge.TrySelectXevozzRangedDestination(
                isHealer: false,
                isMeleeDps: true,
                meLocation: waypoints[0],
                tankLocation: waypoints[2],
                hasTankLos: false,
                sphereLocations: farSphere,
                out _,
                out bool safeUrgent));
            Assert.False(safeUrgent);

            var northSphere = new[] { waypoints[0] };
            Assert.True(SquadTankBridge.TrySelectXevozzRangedDestination(
                isHealer: false,
                isMeleeDps: true,
                meLocation: waypoints[1],
                tankLocation: waypoints[2],
                hasTankLos: true,
                sphereLocations: northSphere,
                out WoWPoint meleeEscape,
                out bool meleeUrgent));
            Assert.True(meleeUrgent);
            Assert.True(meleeEscape.Distance(northSphere[0]) >= SquadTankBridge.XevozzSphereAvoidRadius + 0.5f);
        }

        [Fact]
        public void XevozzTankMoveLease_IsScopedToVioletHoldExpiresAndClears()
        {
            SquadTankBridge.MarkXevozzTankMoveActive(1000L);
            Assert.True(SquadTankBridge.IsXevozzTankMoveActive(608U, 1000L));
            Assert.True(SquadTankBridge.IsXevozzTankMoveActive(608U, 1499L));
            Assert.False(SquadTankBridge.IsXevozzTankMoveActive(608U, 1500L));
            Assert.False(SquadTankBridge.IsXevozzTankMoveActive(601U, 1200L));
            SquadTankBridge.ClearXevozzTankMoveActive();
            Assert.False(SquadTankBridge.IsXevozzTankMoveActive(608U, 1200L));
        }

        [Fact]
        public void XevozzRangedPositioning_AvoidsUnsafeDestinationWhenOutOfRangeAndRejectsCrossingPath()
        {
            var waypoints = SquadTankBridge.XevozzKiteWaypoints;
            var sphereAtWp1 = new[] { waypoints[1] };

            Assert.True(SquadTankBridge.TrySelectXevozzRangedDestination(
                isHealer: false,
                isMeleeDps: false,
                meLocation: waypoints[8],
                tankLocation: waypoints[0],
                hasTankLos: false,
                sphereLocations: sphereAtWp1,
                out WoWPoint recoveryDest,
                out bool recoveryUrgent));
            Assert.False(recoveryUrgent);
            Assert.True(recoveryDest.Distance(sphereAtWp1[0]) >= SquadTankBridge.XevozzSphereAvoidRadius + 0.5f);
            Assert.True(recoveryDest.Distance(waypoints[0]) <= SquadTankBridge.XevozzRangedMaxTankDistance);

            Assert.False(SquadTankBridge.IsXevozzPathSafeFromSpheres(
                waypoints[0],
                new[] { waypoints[1], waypoints[2], waypoints[3] },
                sphereAtWp1));
            Assert.False(SquadTankBridge.IsXevozzPathSafeFromSpheres(
                new WoWPoint(1900f, 780f, 52.4f),
                new[] { new WoWPoint(1950f, 780f, 52.4f) },
                new[] { new WoWPoint(1925f, 780f, 52.4f) }));
            Assert.True(SquadTankBridge.IsXevozzPathSafeFromSpheres(
                waypoints[4],
                new[] { waypoints[5], waypoints[6] },
                new[] { waypoints[0] }));

            Assert.True(SquadTankBridge.TrySelectXevozzRangedDestination(
                isHealer: true,
                isMeleeDps: false,
                meLocation: waypoints[2],
                tankLocation: waypoints[0],
                hasTankLos: false,
                sphereLocations: Array.Empty<WoWPoint>(),
                out WoWPoint losFallbackDest,
                out bool losFallbackUrgent));
            Assert.False(losFallbackUrgent);
            Assert.Equal(waypoints[0], losFallbackDest);

            var midRecovery = new WoWPoint(
                waypoints[2].X + (waypoints[0].X - waypoints[2].X) * 0.3f,
                waypoints[2].Y + (waypoints[0].Y - waypoints[2].Y) * 0.3f,
                waypoints[2].Z + (waypoints[0].Z - waypoints[2].Z) * 0.3f);
            Assert.True(SquadTankBridge.TrySelectXevozzRangedDestination(
                isHealer: true,
                isMeleeDps: false,
                meLocation: midRecovery,
                tankLocation: waypoints[0],
                hasTankLos: false,
                sphereLocations: Array.Empty<WoWPoint>(),
                out WoWPoint losStableDest,
                out bool losStableUrgent));
            Assert.False(losStableUrgent);
            Assert.Equal(waypoints[0], losStableDest);
        }

        [Fact]
        public void XevozzCastStop_ThrottlesRequestsAndClearsWhenCastFinishes()
        {
            int stops = 0;
            long last = 0L;
            Assert.False(SquadTankBridge.PrepareXevozzCastStop(true, 1000L, () => stops++, ref last));
            Assert.Equal(1, stops);
            Assert.False(SquadTankBridge.PrepareXevozzCastStop(true, 1100L, () => stops++, ref last));
            Assert.Equal(1, stops);
            Assert.False(SquadTankBridge.PrepareXevozzCastStop(true, 1250L, () => stops++, ref last));
            Assert.Equal(2, stops);
            Assert.True(SquadTankBridge.PrepareXevozzCastStop(false, 1300L, () => stops++, ref last));
            Assert.Equal(2, stops);
            Assert.Equal(0L, last);
        }

        [Fact]
        public void PartyGrind_ScriptControlledPositionEncounterTargetsOnlyXevozzInVioletHold()
        {
            Assert.True(PartyGrindBot.IsScriptControlledPositionEncounter(true, 608U, 29266U));
            Assert.False(PartyGrindBot.IsScriptControlledPositionEncounter(true, 608U, 29313U));
            Assert.False(PartyGrindBot.IsScriptControlledPositionEncounter(true, 608U, 31134U));
            Assert.False(PartyGrindBot.IsScriptControlledPositionEncounter(true, 576U, 29266U));
            Assert.False(PartyGrindBot.IsScriptControlledPositionEncounter(false, 608U, 29266U));
            Assert.False(PartyGrindBot.ShouldSuppressEncounterScriptForHealer(
                SquadRole.Healer, true, 608U, 31134U, false, hasAnyHealCandidate: true, hasEmergencyHealCandidate: true, distanceToBoss: 20f, healerNeedsBossMechanic: true));
        }

        [Fact]
        public void VioletHold_XevozzScriptsUseKiteTrackerAndKeepSphereTargetFilter()
        {
            string scriptDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Dungeon Scripts", "Wrath of the Lich King");
            foreach (var fileName in new[] { "Violet Hold.cs", "Violet Hold Heroic.cs" })
            {
                string source = System.IO.File.ReadAllText(System.IO.Path.Combine(scriptDir, fileName));
                Assert.Contains("ret.Entry == 29271", source);
                Assert.Contains("XevozzKiteTracker", source);
                Assert.Contains("TrySelectXevozzRangedDestination", source);
                Assert.Contains("PrepareXevozzCastStop", source);
                Assert.Contains("MarkXevozzTankMoveActive", source);
                Assert.Contains("ClearXevozzTankMoveActive", source);
                Assert.Contains("IsDungeonModeActive", source);
                Assert.Contains("ComputeRawPath", source);
                Assert.Contains("GetRemainingNavPath", source);
                Assert.Contains("lastRangedDest", source);
                Assert.Contains("IsXevozzPathSafeFromSpheres", source);
                Assert.Contains("me.IsMelee()", source);
                Assert.DoesNotContain("new WoWPoint(1937.878, 793.6298, 52.41381)", source);
            }
        }
    }
}
