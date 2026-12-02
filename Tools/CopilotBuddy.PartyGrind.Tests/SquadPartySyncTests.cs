using System.Threading;
using System.Threading.Tasks;
using CopilotBuddy.Bots.PartyGrind.Logic;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class SquadPartySyncTests
    {
        [Fact]
        public void InviteScriptChecksPartyInSameExecutionBeforeInviting()
        {
            string script = SquadPartySyncService.BuildInviteScript("Sentino", true);
            Assert.StartsWith("if UnitInParty('Sentino') then return 'member' end;", script);
            Assert.Contains("InviteUnit('Sentino')", script);
            string waiting = SquadPartySyncService.BuildInviteScript("Sentino", false);
            Assert.StartsWith("if UnitInParty('Sentino') then return 'member' end;", waiting);
            Assert.DoesNotContain("InviteUnit", waiting);
        }

        [Fact]
        public void MemberIsNeverInvitedAndCanBeReinvitedAfterLeaving()
        {
            var tracker = new SquadInviteTracker();
            bool inParty = false;
            int invites = 0;
            string Check(bool mayInvite)
            {
                if (inParty) return "member";
                if (mayInvite) { invites++; return "invited"; }
                return "waiting";
            }

            tracker.Check("Sentino", 0, Check); // invite
            inParty = true;
            tracker.Check("Sentino", 100, Check); // membership clears pending cooldown
            tracker.Check("Sentino", 200, Check); // still in party
            Assert.Equal(1, invites);
            inParty = false;
            tracker.Check("Sentino", 300, Check); // left or kicked, even within old cooldown
            Assert.Equal(2, invites);
        }

        [Fact]
        public void AlreadyGroupedPlayerIsNotInvitedAcrossRepeatedChecks()
        {
            var tracker = new SquadInviteTracker();
            int invites = 0;
            for (long now = 0; now <= 30000; now += 10000)
                tracker.Check("Sentino", now, mayInvite =>
                {
                    // Mirrors the Lua guard: membership takes precedence over mayInvite.
                    bool inParty = true;
                    if (inParty) return "member";
                    if (mayInvite) invites++;
                    return "invited";
                });
            Assert.Equal(0, invites);
        }

        [Fact]
        public void PendingOrDeclinedInvitationIsRetriedAfterCooldown()
        {
            var tracker = new SquadInviteTracker();
            int invites = 0, checks = 0;
            string Check(bool mayInvite)
            {
                checks++;
                if (mayInvite) { invites++; return "invited"; }
                return "waiting";
            }

            tracker.Check("Ksionc", 0, Check);
            tracker.Check("KSIONC", 9999, Check);
            Assert.Equal(1, invites);
            Assert.Equal(2, checks); // membership is still queried during cooldown
            tracker.Check("Ksionc", 10000, Check);
            Assert.Equal(2, invites); // rejection and expiry do not permanently suppress retries
        }

        [Fact]
        public void SimultaneousUpdatesOnlyInviteEachPlayerOnce()
        {
            var tracker = new SquadInviteTracker();
            int invites = 0;
            Parallel.For(0, 100, _ => tracker.Check("Sentino", 1000, mayInvite =>
            {
                if (mayInvite) { Interlocked.Increment(ref invites); return "invited"; }
                return "waiting";
            }));
            tracker.Check("Belmondo", 1000, mayInvite =>
            {
                if (mayInvite) { Interlocked.Increment(ref invites); return "invited"; }
                return "waiting";
            });
            Assert.Equal(2, invites);
        }

        [Fact]
        public void UnknownLuaResultDoesNotCauseImmediateDuplicate()
        {
            var tracker = new SquadInviteTracker();
            tracker.Check("Sentino", 0, _ => string.Empty);
            bool allowed = true;
            tracker.Check("Sentino", 100, mayInvite => { allowed = mayInvite; return "waiting"; });
            Assert.False(allowed);
        }

        [Fact]
        public void RollOnLootScripts_ConfirmAndHideBindPopupsOnlyForNonPassRolls()
        {
            string passScript = SquadPartySyncService.BuildRollOnLootScript(17, 0);
            Assert.Equal("RollOnLoot(17, 0)", passScript);

            foreach (int rollType in new[] { 1, 2, 3 })
            {
                string rollScript = SquadPartySyncService.BuildRollOnLootScript(17, rollType);
                Assert.Contains($"RollOnLoot(17, {rollType})", rollScript);
                Assert.Contains($"ConfirmLootRoll(17, {rollType})", rollScript);
                Assert.Contains("StaticPopup_Hide('CONFIRM_LOOT_ROLL', 17)", rollScript);
                Assert.Contains("StaticPopup_Hide('CONFIRM_DISENCHANT_ROLL', 17)", rollScript);
            }

            string confirmScript = SquadPartySyncService.BuildConfirmLootRollScript(42, 1);
            Assert.Contains("if ConfirmLootRoll then ConfirmLootRoll(42, 1); StaticPopup_Hide('CONFIRM_LOOT_ROLL', 42); StaticPopup_Hide('CONFIRM_DISENCHANT_ROLL', 42); end", confirmScript);
        }

        [Fact]
        public void TryParseLuaIntArg_ParsesIntegerStringsInvariantCultureAndRejectsInvalid()
        {
            Assert.True(SquadPartySyncService.TryParseLuaIntArg("14", out int parsed14));
            Assert.Equal(14, parsed14);
            Assert.True(SquadPartySyncService.TryParseLuaIntArg(2, out int parsed2));
            Assert.Equal(2, parsed2);
            Assert.False(SquadPartySyncService.TryParseLuaIntArg(null, out _));
            Assert.False(SquadPartySyncService.TryParseLuaIntArg("abc", out _));
        }

        [Fact]
        public void LootConfirmationTracker_ConfirmsOnlyMatchingPendingAutomatedRolls()
        {
            var tracker = new SquadLootConfirmationTracker();

            tracker.RecordPendingRoll(42, 2, 1000L);
            Assert.False(tracker.IsPendingRollActive(41, 2, 1100L));
            Assert.False(tracker.IsPendingRollActive(42, 1, 1100L));
            Assert.True(tracker.IsPendingRollActive(42, 2, 1100L));
            Assert.True(tracker.TryConsumePendingRoll(42, 2, 1100L));
            Assert.False(tracker.IsPendingRollActive(42, 2, 1200L));
            Assert.False(tracker.TryConsumePendingRoll(42, 2, 1200L));

            tracker.RecordPendingRoll(43, 1, 2000L);
            Assert.False(tracker.IsPendingRollActive(43, 1, 2000L + SquadLootConfirmationTracker.RollConfirmationTtlMs + 1));
            Assert.False(tracker.TryConsumePendingRoll(43, 1, 2000L + SquadLootConfirmationTracker.RollConfirmationTtlMs + 1));

            tracker.RecordPendingRoll(44, 1, 3000L);
            tracker.Clear();
            Assert.False(tracker.IsPendingRollActive(44, 1, 3100L));
        }
    }
}
