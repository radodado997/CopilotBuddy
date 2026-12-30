using System;
using System.Collections.Generic;
using System.Diagnostics;
using GreenMagic;
using Styx.Offsets;
using Styx.WoWInternals;

namespace CopilotBuddy.UI
{
    internal readonly record struct DiscoveredWoWProcess(int ProcessId, string CharacterName)
    {
        internal string DisplayName => string.IsNullOrEmpty(CharacterName) ? "Unknown" : CharacterName;
    }

    internal enum CharacterMatchStatus
    {
        Matched = 0,
        NotFound = 1,
        AlreadyClaimed = 2,
        Ambiguous = 3
    }

    internal readonly record struct CharacterMatchResult(
        CharacterMatchStatus Status,
        int ProcessId,
        IReadOnlyList<DiscoveredWoWProcess> Matches);

    internal static class WoWProcessDiscovery
    {
        internal static readonly string[] ProcessNames = { "Wow", "Luacct" };

        internal static bool IsSupportedProcess(Process proc)
        {
            if (proc.HasExited)
                return false;

            int build = proc.MainModule?.FileVersionInfo.FilePrivatePart ?? 0;
            return build == ObjectManager.SupportedBuild || build == 0;
        }

        internal static List<DiscoveredWoWProcess> EnumerateLoggedInProcesses()
        {
            var results = new List<DiscoveredWoWProcess>();
            var seenPids = new HashSet<int>();

            foreach (string processName in ProcessNames)
            {
                Process[] processes;
                try
                {
                    processes = Process.GetProcessesByName(processName);
                }
                catch
                {
                    continue;
                }

                foreach (Process proc in processes)
                {
                    using (proc)
                    {
                        try
                        {
                            if (!seenPids.Add(proc.Id))
                                continue;

                            if (!IsSupportedProcess(proc))
                                continue;

                            using var memory = new Memory(proc.Id);
                            if (memory.Read<byte>(GlobalOffsets.InGame) == 0)
                                continue;

                            string characterName = (memory.ReadString(GlobalOffsets.PlayerName) ?? string.Empty).Trim();

                            results.Add(new DiscoveredWoWProcess(proc.Id, characterName));
                        }
                        catch
                        {
                        }
                    }
                }
            }

            return results;
        }

        internal static CharacterMatchResult SelectByCharacterName(
            IReadOnlyList<DiscoveredWoWProcess> processes,
            string characterName,
            Func<int, bool> isClaimed)
        {
            var matches = new List<DiscoveredWoWProcess>();
            var freeMatches = new List<DiscoveredWoWProcess>();

            foreach (DiscoveredWoWProcess proc in processes)
            {
                if (!string.Equals(proc.CharacterName, characterName, StringComparison.OrdinalIgnoreCase))
                    continue;

                matches.Add(proc);
                if (!isClaimed(proc.ProcessId))
                    freeMatches.Add(proc);
            }

            if (matches.Count == 0)
                return new CharacterMatchResult(CharacterMatchStatus.NotFound, 0, Array.Empty<DiscoveredWoWProcess>());

            if (freeMatches.Count == 0)
                return new CharacterMatchResult(CharacterMatchStatus.AlreadyClaimed, 0, matches);

            if (freeMatches.Count == 1)
                return new CharacterMatchResult(CharacterMatchStatus.Matched, freeMatches[0].ProcessId, freeMatches);

            return new CharacterMatchResult(CharacterMatchStatus.Ambiguous, 0, freeMatches);
        }
    }
}
