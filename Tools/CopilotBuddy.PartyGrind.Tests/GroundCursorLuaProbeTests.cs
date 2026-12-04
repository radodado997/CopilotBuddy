using System.Collections.Generic;
using Styx.Logic.Combat;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class GroundCursorLuaProbeTests
    {
        [Fact]
        public void LuaQueryResolvesCursorSpellbookSlotToSpellId()
        {
            Assert.Contains("GetCursorInfo()", GroundCursorLuaProbe.Query);
            Assert.Contains("GetSpellBookItemInfo(slot, bookType)", GroundCursorLuaProbe.Query);
            Assert.Contains("SpellIsTargeting()", GroundCursorLuaProbe.Query);
        }

        [Fact]
        public void SnapshotIdentifiesOnlyTheExpectedActivelyTargetedSpell()
        {
            Assert.True(GroundCursorLuaProbe.TryParse(
                new List<string> { "1", "spell", "27", "spell", "SPELL", "11678" }, out var snapshot));
            Assert.True(snapshot.MatchesSpell(11678));
            Assert.False(snapshot.MatchesSpell(11679));
            Assert.Contains("spellId=11678", snapshot.ToDiagnosticString());
        }

        [Theory]
        [InlineData("0", "spell", "SPELL", "11678", false)]
        [InlineData("1", "item", "", "11678", false)]
        [InlineData("1", "spell", "SPELL", "11679", false)]
        [InlineData("1", "spell", "FUTURESPELL", "11678", false)]
        [InlineData("1", "spell", "SPELL", "0", false)]
        [InlineData("1", "spell", "SPELL", "11678", true)]
        public void OwnershipRequiresTargetingSpellCursorAndExactSpellId(
            string targeting, string cursorType, string spellType, string spellId, bool expected)
        {
            Assert.True(GroundCursorLuaProbe.TryParse(
                new List<string> { targeting, cursorType, "27", "spell", spellType, spellId }, out var snapshot));
            Assert.Equal(expected, snapshot.MatchesSpell(11678));
        }

        [Fact]
        public void MissingAndShortSnapshotsFailClosed()
        {
            Assert.False(GroundCursorLuaProbe.TryParse(null, out var missing));
            Assert.False(missing.Available);
            Assert.False(missing.MatchesSpell(11678));

            Assert.False(GroundCursorLuaProbe.TryParse(new List<string> { "1", "spell" }, out var shortResult));
            Assert.False(shortResult.Available);
        }
    }
}
