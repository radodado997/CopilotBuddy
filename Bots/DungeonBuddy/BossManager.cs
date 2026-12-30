using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Styx;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;
using Styx.Logic.Pathing;
using Styx.Helpers;
using Bots.DungeonBuddy.Attributes;
using Bots.DungeonBuddy.Enums;
using Bots.DungeonBuddy.Profiles;
using TreeSharp;

namespace Bots.DungeonBuddy
{
    /// <summary>
    /// Gère les boss du donjon actuel.
    /// Track les boss tués et le boss actuel à target.
    /// </summary>
    public static class BossManager
    {
        private static readonly HashSet<uint> _killedBossIds = new();
        private static readonly List<Boss> _bosses = new();
        private static readonly HashSet<uint> _multiPhaseBossEntries = new() { 23954U, 31673U };
        private static readonly Dictionary<uint, long> _deadBossFirstSeenUtcMs = new();
        public const long MultiPhaseDeadBossGraceMs = 22000L;
        public static readonly Stopwatch BossTimer = new Stopwatch();

        /// <summary>
        /// Fired after a boss is marked as dead. Payload is the killed boss.
        /// </summary>
        public static event Action<Boss> OnBossKill;

        public class Boss
        {
            public uint Entry { get; set; }
            public uint EntryId { get { return Entry; } set { Entry = value; } }
            public string Name { get; set; }
            public bool IsOptional { get; set; }
            public bool Optional { get { return IsOptional; } set { IsOptional = value; } }
            public bool IsFinal { get; set; }
            public BossAvailableToFaction FinalFaction { get; set; } = BossAvailableToFaction.Both;
            public BossAvailableToFaction Faction { get; set; } = BossAvailableToFaction.Both;
            public bool IsDead { get; set; }
            public bool IsAlive => !IsDead;
            public int CastingSpellId { get; set; }
            public bool HasNavigationData { get; set; } = true;
            public CircularQueue<WoWPoint> PathBreadCrumbs { get; set; } = new CircularQueue<WoWPoint>();

            public WoWUnit ToWoWUnit()
            {
                return ObjectManager.GetObjectsOfType<WoWUnit>().FirstOrDefault(u => u.Entry == this.Entry);
            }

            /// <summary>
            /// Best-effort world location: uses live ObjectManager unit if in range,
            /// otherwise WoWPoint.Zero. Callers should guard for Zero.
            /// </summary>
            public WoWPoint Location => ToWoWUnit()?.Location ?? WoWPoint.Zero;

            /// <summary>
            /// Marks this boss as dead. Called by dungeon scripts (HB Boss.MarkAsDead() parity).
            /// </summary>
            public void MarkAsDead() { IsDead = true; }

            /// <summary>
            /// Resets this boss to alive. Called by BossManager.Reset().
            /// </summary>
            public void Reset() { IsDead = false; }
        }

        /// <summary>
        /// Uses <see cref="Styx.PartyGrind.SquadContext.ActiveKillOptionalBosses"/>
        /// in squad dungeon mode and <c>DungeonBuddySettings.Instance.KillOptionalBosses</c> otherwise.
        /// </summary>
        public static bool KillOptionalBossesEnabled =>
            Styx.PartyGrind.SquadContext.IsDungeonModeActive
                ? Styx.PartyGrind.SquadContext.ActiveKillOptionalBosses
                : DungeonBuddySettings.Instance.KillOptionalBosses;

        /// <summary>
        /// HB 4.3.4 parity: returns the first boss not marked dead, subject to the optional boss policy,
        /// in registration order — the profile's KillOrder, then any script-only bosses.
        /// Does NOT require the boss to be in ObjectManager range — using ObjectManager
        /// here would return null when bosses are out of draw distance at the dungeon
        /// entrance, causing IsComplete = true and premature 'dungeon complete'.
        /// Matches HB smethod_9: IsAlive check + Optional/KillOptionalBosses guard.
        /// </summary>
        public static Boss? CurrentBoss => SelectCurrentBoss(KillOptionalBossesEnabled, TryGetLocalIsHorde());

        internal static Boss? SelectCurrentBoss(
            bool killOptionalBosses,
            bool? isHorde,
            Func<uint, bool>? isLiveUnitPresent = null)
        {
            if (IsFinalBossDeadForFaction(isHorde))
                return null;

            Func<uint, bool> liveCheck = isLiveUnitPresent ?? IsLiveBossUnitPresent;
            Boss? fallback = null;
            foreach (var boss in _bosses)
            {
                if (boss.IsDead ||
                    !IsBossAvailableToFaction(boss, isHorde) ||
                    (boss.IsOptional && !killOptionalBosses))
                {
                    continue;
                }

                fallback ??= boss;
                if (boss.HasNavigationData || liveCheck(boss.Entry))
                    return boss;
            }

            return fallback;
        }

        private static bool IsLiveBossUnitPresent(uint entry)
        {
            try
            {
                if (!StyxWoW.IsInGame)
                    return false;
                return ObjectManager.GetObjectsOfType<WoWUnit>()
                    .Any(u => u != null && u.IsValid && u.IsAlive && u.Entry == entry);
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsBossAvailableToFaction(BossAvailableToFaction faction, bool? isHorde)
        {
            if (faction == BossAvailableToFaction.Both || !isHorde.HasValue)
                return true;
            return isHorde.Value
                ? faction == BossAvailableToFaction.Horde
                : faction == BossAvailableToFaction.Alliance;
        }

        internal static bool IsBossAvailableToFaction(Boss boss, bool? isHorde) =>
            IsBossAvailableToFaction(boss.Faction, isHorde);

        internal static bool? TryGetLocalIsHorde()
        {
            try
            {
                return StyxWoW.IsInGame ? StyxWoW.Me?.IsHorde : null;
            }
            catch
            {
                return null;
            }
        }

        internal static bool IsBossFinalForFaction(Boss boss, bool? isHorde)
        {
            if (!boss.IsFinal || !IsBossAvailableToFaction(boss, isHorde))
                return false;
            if (boss.FinalFaction == BossAvailableToFaction.Both || !isHorde.HasValue)
                return true;
            return isHorde.Value
                ? boss.FinalFaction == BossAvailableToFaction.Horde
                : boss.FinalFaction == BossAvailableToFaction.Alliance;
        }

        internal static bool IsFinalBossDeadForFaction(bool? isHorde) =>
            _bosses.Any(b => b.IsDead && IsBossFinalForFaction(b, isHorde));

        public static bool IsFinalBossDead => IsFinalBossDeadForFaction(TryGetLocalIsHorde());

        public static bool IsBossDead(uint entryId) =>
            _killedBossIds.Contains(entryId) || _bosses.Any(b => b.EntryId == entryId && b.IsDead);

        /// <summary>
        /// Liste de tous les boss du donjon
        /// </summary>
        public static IReadOnlyList<Boss> Bosses => _bosses;
        public static IReadOnlyList<Boss> BossEncounters => _bosses;

        /// <summary>
        /// Initialise les boss pour le donjon actuel.
        /// Remet à zéro les boss tués et re-peuple la liste depuis le profil XML, puis les attributs [EncounterHandler].
        /// </summary>
        public static void Initialize(Dungeon dungeon)
        {
            if (dungeon == null)
            {
                _killedBossIds.Clear();
                _bosses.Clear();
                return;
            }

            PopulateFromProfileAndType(ProfileManager.CurrentProfile, dungeon.GetType());
        }

        internal static void PopulateFromProfileAndType(Profile? profile, Type? dungeonType)
        {
            _killedBossIds.Clear();
            _bosses.Clear();
            _deadBossFirstSeenUtcMs.Clear();

            var profileBossEntries = new HashSet<uint>();
            if (profile != null)
            {
                var ordered = profile.BossEncounters.OrderBy(b => b.KillOrder).ToList();
                bool hasExplicitAllianceFinal = ordered.Any(b => b.IsFinal && b.Faction != BossAvailableToFaction.Horde);
                bool hasExplicitHordeFinal = ordered.Any(b => b.IsFinal && b.Faction != BossAvailableToFaction.Alliance);
                uint? inferredAllianceFinal = !hasExplicitAllianceFinal
                    ? (ordered.LastOrDefault(b => !b.Optional && b.Faction != BossAvailableToFaction.Horde)?.Entry ??
                       ordered.LastOrDefault(b => b.Faction != BossAvailableToFaction.Horde)?.Entry)
                    : null;
                uint? inferredHordeFinal = !hasExplicitHordeFinal
                    ? (ordered.LastOrDefault(b => !b.Optional && b.Faction != BossAvailableToFaction.Alliance)?.Entry ??
                       ordered.LastOrDefault(b => b.Faction != BossAvailableToFaction.Alliance)?.Entry)
                    : null;

                foreach (var profileBoss in ordered)
                {
                    profileBossEntries.Add(profileBoss.Entry);
                    bool isAllianceFinal = inferredAllianceFinal.HasValue && profileBoss.Entry == inferredAllianceFinal.Value;
                    bool isHordeFinal = inferredHordeFinal.HasValue && profileBoss.Entry == inferredHordeFinal.Value;
                    bool isFinal = profileBoss.IsFinal || isAllianceFinal || isHordeFinal;
                    BossAvailableToFaction finalFaction = profileBoss.IsFinal
                        ? profileBoss.Faction
                        : (isAllianceFinal && isHordeFinal
                            ? BossAvailableToFaction.Both
                            : (isAllianceFinal
                                ? BossAvailableToFaction.Alliance
                                : (isHordeFinal ? BossAvailableToFaction.Horde : BossAvailableToFaction.Both)));
                    bool hasNavigationData = profileBoss.Location != WoWPoint.Zero || profileBoss.Path.Count > 0;
                    RegisterBoss(
                        profileBoss.Entry,
                        profileBoss.Name,
                        profileBoss.Optional,
                        isFinal,
                        profileBoss.Faction,
                        finalFaction,
                        hasNavigationData);
                }
            }

            if (dungeonType != null)
            {
                foreach (var method in dungeonType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    foreach (EncounterHandlerAttribute attr in method.GetCustomAttributes(typeof(EncounterHandlerAttribute), false))
                    {
                        if (attr.BossEntry != 0)
                        {
                            uint entry = (uint)attr.BossEntry;
                            bool isScriptOnly = profileBossEntries.Count > 0 && !profileBossEntries.Contains(entry);
                            bool effectiveNavData = isScriptOnly
                                ? false
                                : (_bosses.FirstOrDefault(b => b.Entry == entry)?.HasNavigationData ?? true);
                            RegisterBoss(entry, attr.BossName, isOptional: isScriptOnly, hasNavigationData: effectiveNavData);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Marque un boss comme tué et fire l'événement OnBossKill.
        /// Also syncs Profile.Boss.MarkAsDead() so PathBreadCrumbs advances to the next boss.
        /// </summary>
        public static IReadOnlyCollection<uint> KilledBossIds => _killedBossIds;

        public static void RestoreKilledBosses(IEnumerable<uint> killedBossIds)
        {
            if (killedBossIds == null)
                return;

            foreach (uint entryId in killedBossIds)
            {
                _killedBossIds.Add(entryId);
                var boss = _bosses.FirstOrDefault(b => b.EntryId == entryId);
                if (boss != null)
                {
                    boss.IsDead = true;
                }
                ProfileManager.CurrentProfile?.BossEncounters
                    .FirstOrDefault(b => b.Entry == entryId)
                    ?.MarkAsDead();
            }
        }

        internal static void RestoreAliveBosses(IEnumerable<uint> aliveBossIds)
        {
            if (aliveBossIds == null)
                return;

            foreach (uint entryId in aliveBossIds)
            {
                _killedBossIds.Remove(entryId);
                _deadBossFirstSeenUtcMs.Remove(entryId);
                var boss = _bosses.FirstOrDefault(b => b.EntryId == entryId);
                if (boss != null)
                {
                    boss.IsDead = false;
                }
                ProfileManager.CurrentProfile?.BossEncounters
                    .FirstOrDefault(b => b.Entry == entryId)
                    ?.Reset();
            }
        }

        public static bool IsMultiPhaseBoss(uint entryId) => _multiPhaseBossEntries.Contains(entryId);

        internal static bool ShouldMarkObservedDeadBoss(
            uint entryId,
            bool unitIsDead,
            bool isLfgCompleted,
            long nowUtcMs,
            ref long firstSeenUtcMs)
        {
            if (!unitIsDead)
            {
                firstSeenUtcMs = 0L;
                return false;
            }

            if (!IsMultiPhaseBoss(entryId) || isLfgCompleted)
                return true;

            if (firstSeenUtcMs == 0L)
            {
                firstSeenUtcMs = nowUtcMs;
                return false;
            }

            return nowUtcMs - firstSeenUtcMs >= MultiPhaseDeadBossGraceMs;
        }

        internal static int ReconcileAliveBosses(IEnumerable<uint> liveAliveEntries)
        {
            if (liveAliveEntries == null)
                return 0;

            var aliveSet = new HashSet<uint>(liveAliveEntries);
            foreach (uint entry in aliveSet)
                _deadBossFirstSeenUtcMs.Remove(entry);

            int restored = 0;
            foreach (var boss in _bosses)
            {
                if (boss.IsDead && aliveSet.Contains(boss.EntryId))
                {
                    boss.IsDead = false;
                    _killedBossIds.Remove(boss.EntryId);
                    ProfileManager.CurrentProfile?.BossEncounters
                        .FirstOrDefault(b => b.Entry == boss.EntryId)
                        ?.Reset();
                    restored++;
                }
            }

            return restored;
        }

        public static void MarkBossDead(uint entryId)
        {
            _deadBossFirstSeenUtcMs.Remove(entryId);
            _killedBossIds.Add(entryId);

            var boss = _bosses.FirstOrDefault(b => b.EntryId == entryId);
            if (boss != null && !boss.IsDead)
            {
                boss.IsDead = true;
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] boss marked dead: entry={0} name='{1}' map={2} source=MarkBossDead",
                    entryId, boss.Name, StyxWoW.Me?.MapId ?? 0U));
                BossTimer.Reset();
                OnBossKill?.Invoke(boss);
            }

            // Sync to Profile.Boss so GetSoloFarmMoveToPoint advances to the next boss.
            ProfileManager.CurrentProfile?.BossEncounters
                .FirstOrDefault(b => b.Entry == entryId)
                ?.MarkAsDead();
        }

        /// <summary>
        /// HB 4.3.4 parity: poll one dead boss candidate per tick and mark it dead.
        /// Used as a dedicated root branch (DungeonBot.method_12 array[2]).
        /// </summary>
        public static Composite CreateCheckForDeadBossBehavior()
        {
            return new PrioritySelector(
                new ContextChangeHandler(ctx =>
                {
                    var units = ObjectManager.GetObjectsOfType<WoWUnit>();
                    var aliveBossEntries = new HashSet<uint>();
                    foreach (var u in units)
                    {
                        if (u != null && u.IsValid && u.IsAlive)
                            aliveBossEntries.Add(u.Entry);
                    }
                    int restored = ReconcileAliveBosses(aliveBossEntries);
                    if (restored > 0)
                    {
                        DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] restored {0} boss(es) back to alive after observing living unit", restored));
                    }

                    return _bosses
                        .Where(b => !b.IsDead && !aliveBossEntries.Contains(b.EntryId))
                        .Select(b => b.ToWoWUnit())
                        .FirstOrDefault(u => u != null && u.IsDead);
                }),
                new Decorator(
                    ctx => ctx is WoWUnit,
                    new global::TreeSharp.Action(ctx =>
                    {
                        var bossUnit = ctx as WoWUnit;
                        if (bossUnit != null)
                        {
                            long nowUtcMs = Environment.TickCount64;
                            _deadBossFirstSeenUtcMs.TryGetValue(bossUnit.Entry, out long firstSeen);
                            bool shouldMark = ShouldMarkObservedDeadBoss(
                                bossUnit.Entry,
                                unitIsDead: true,
                                isLfgCompleted: LfgManager.DungeonCompletedReason != CompleteReason.None,
                                nowUtcMs: nowUtcMs,
                                ref firstSeen);
                            if (shouldMark)
                            {
                                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic("[Dungeon Diagnostic] dead boss observed: entry={0} guid={1} name='{2}' location={3}",
                                    bossUnit.Entry, bossUnit.Guid, bossUnit.Name, bossUnit.Location));
                                MarkBossDead(bossUnit.Entry);
                                return RunStatus.Success;
                            }

                            _deadBossFirstSeenUtcMs[bossUnit.Entry] = firstSeen;
                            return RunStatus.Failure;
                        }

                        return RunStatus.Success;
                    })
                )
            );
        }

        /// <summary>
        /// Register un boss (appelé par DungeonManager lors du chargement des scripts)
        /// </summary>
        public static void RegisterBoss(
            uint entryId,
            string name,
            bool isOptional = false,
            bool isFinal = false,
            BossAvailableToFaction faction = BossAvailableToFaction.Both,
            BossAvailableToFaction finalFaction = BossAvailableToFaction.Both,
            bool hasNavigationData = true)
        {
            var existing = _bosses.FirstOrDefault(b => b.EntryId == entryId);
            if (existing == null)
            {
                _bosses.Add(new Boss
                {
                    EntryId = entryId,
                    Name = name,
                    IsOptional = isOptional,
                    IsFinal = isFinal,
                    FinalFaction = finalFaction,
                    Faction = faction,
                    IsDead = _killedBossIds.Contains(entryId),
                    HasNavigationData = hasNavigationData
                });
            }
            else
            {
                if (isFinal)
                {
                    if (!existing.IsFinal)
                        existing.FinalFaction = finalFaction;
                    else if (existing.FinalFaction != finalFaction)
                        existing.FinalFaction = BossAvailableToFaction.Both;
                    existing.IsFinal = true;
                }
                if (faction != BossAvailableToFaction.Both)
                    existing.Faction = faction;
                if (hasNavigationData)
                    existing.HasNavigationData = true;
            }
        }

        /// <summary>
        /// Marque un boss comme tué (par nom, utilisé par l'UI)
        /// </summary>
        public static void MarkBossDead(string name)
        {
            var boss = _bosses.FirstOrDefault(b => b.Name == name);
            if (boss != null)
            {
                boss.IsDead = true;
                _killedBossIds.Add(boss.EntryId);
            }
        }

        public static void ResetBoss(uint entryId)
        {
            _killedBossIds.Remove(entryId);
            _deadBossFirstSeenUtcMs.Remove(entryId);
            var boss = _bosses.FirstOrDefault(b => b.EntryId == entryId);
            if (boss != null)
                boss.IsDead = false;

            ProfileManager.CurrentProfile?.BossEncounters
                .FirstOrDefault(b => b.Entry == entryId)
                ?.Reset();
        }

        /// <summary>
        /// Remet un boss à vivant (par nom, utilisé par l'UI)
        /// </summary>
        public static void ResetBoss(string name)
        {
            var boss = _bosses.FirstOrDefault(b => b.Name == name);
            if (boss != null)
                ResetBoss(boss.EntryId);
        }

        /// <summary>
        /// Vérifie si tous les boss obligatoires sont morts
        /// </summary>
        public static bool AreAllRequiredBossesDead()
        {
            return _bosses.Where(b => !b.IsOptional).All(b => b.IsDead);
        }

        /// <summary>
        /// Reset pour nouveau donjon
        /// </summary>
        public static void Reset()
        {
            _killedBossIds.Clear();
            _bosses.Clear();
            _deadBossFirstSeenUtcMs.Clear();
        }
    }
}