using System;
using System.Collections.Generic;
using System.Globalization;
using Styx.WoWInternals;

namespace Styx.Logic.Combat
{
    /// <summary>
    /// Reads the active spell cursor through the 3.3.5a Lua API rather than relying
    /// on unverified absolute memory addresses for spell-target state.
    /// </summary>
    public static class GroundCursorLuaProbe
    {
        // In 3.3.5a GetCursorInfo returns "spell", spellbook slot, and book type.
        // GetSpellBookItemInfo maps that slot back to the actual spell ID.
        internal const string Query =
            "local targeting = type(SpellIsTargeting) == 'function' and SpellIsTargeting() or false; " +
            "local cursorType, slot, bookType; " +
            "if type(GetCursorInfo) == 'function' then cursorType, slot, bookType = GetCursorInfo() end; " +
            "local spellType, spellId; " +
            "if cursorType == 'spell' and slot and bookType and type(GetSpellBookItemInfo) == 'function' then " +
            "spellType, spellId = GetSpellBookItemInfo(slot, bookType) end; " +
            "return targeting and '1' or '0', cursorType or '', tostring(slot or 0), " +
            "bookType or '', spellType or '', tostring(spellId or 0)";

        /// <summary>Executes one read-only Lua query and returns the current cursor snapshot.</summary>
        public static GroundCursorLuaSnapshot Read()
        {
            try
            {
                List<string> values = Lua.GetReturnValues(Query, "CopilotBuddy.GroundCursor");
                return TryParse(values, out var snapshot)
                    ? snapshot
                    : GroundCursorLuaSnapshot.Unavailable("lua-results-unavailable");
            }
            catch (Exception ex)
            {
                return GroundCursorLuaSnapshot.Unavailable("lua-read-error:" + ex.GetType().Name);
            }
        }

        internal static bool TryParse(IReadOnlyList<string>? values, out GroundCursorLuaSnapshot snapshot)
        {
            snapshot = GroundCursorLuaSnapshot.Unavailable("lua-results-unavailable");
            if (values == null || values.Count < 6 ||
                (values[0] != "0" && values[0] != "1") ||
                !int.TryParse(values[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int slot) ||
                !int.TryParse(values[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int spellId) ||
                slot < 0 || spellId < 0)
                return false;

            snapshot = new GroundCursorLuaSnapshot(
                true,
                values[0] == "1",
                values[1] ?? string.Empty,
                slot,
                values[3] ?? string.Empty,
                values[4] ?? string.Empty,
                spellId,
                string.Empty);
            return true;
        }
    }

    /// <summary>A single Lua-side snapshot of spell targeting and cursor identity.</summary>
    public readonly struct GroundCursorLuaSnapshot
    {
        internal GroundCursorLuaSnapshot(bool available, bool targeting, string cursorType, int spellbookSlot,
            string bookType, string spellType, int spellId, string error)
        {
            Available = available;
            IsTargeting = targeting;
            CursorType = cursorType ?? string.Empty;
            SpellbookSlot = spellbookSlot;
            BookType = bookType ?? string.Empty;
            SpellType = spellType ?? string.Empty;
            SpellId = spellId;
            Error = error ?? string.Empty;
        }

        public bool Available { get; }
        public bool IsTargeting { get; }
        public string CursorType { get; }
        public int SpellbookSlot { get; }
        public string BookType { get; }
        public string SpellType { get; }
        public int SpellId { get; }
        public string Error { get; }

        public bool MatchesSpell(int expectedSpellId) =>
            Available && IsTargeting &&
            string.Equals(CursorType, "spell", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(SpellType, "SPELL", StringComparison.OrdinalIgnoreCase) &&
            expectedSpellId > 0 && SpellId == expectedSpellId;

        public string ToDiagnosticString() => !Available
            ? "available=false error=" + (string.IsNullOrEmpty(Error) ? "unknown" : Error)
            : string.Format(CultureInfo.InvariantCulture,
                "available=true targeting={0} cursor={1} slot={2} book={3} spellType={4} spellId={5}",
                IsTargeting ? "on" : "off", CursorType.Length == 0 ? "none" : CursorType,
                SpellbookSlot, BookType.Length == 0 ? "none" : BookType,
                SpellType.Length == 0 ? "none" : SpellType, SpellId);

        internal static GroundCursorLuaSnapshot Unavailable(string error) =>
            new GroundCursorLuaSnapshot(false, false, string.Empty, 0, string.Empty, string.Empty, 0, error);
    }
}
