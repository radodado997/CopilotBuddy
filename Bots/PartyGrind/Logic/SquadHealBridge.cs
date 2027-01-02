using System;
using System.Collections.Generic;
using System.Linq;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.CommonBot;
using Styx.Helpers;
using Styx.Logic.Combat;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;
using TreeSharp;

namespace CopilotBuddy.Bots.PartyGrind.Logic
{
    /// <summary>
    /// Lightweight candidate representation used for priority heal selection and unit tests.
    /// </summary>
    public sealed class SquadHealCandidate
    {
        public ulong Guid { get; init; }
        public string Name { get; init; } = string.Empty;
        public double HealthPercent { get; init; }
        public double Distance { get; init; }
        public bool InCombat { get; init; }
        public bool IsTankLeader { get; init; }
        public bool IsSelf { get; init; }
    }

    /// <summary>
    /// Two-stage healer & hybrid off-heal bridge that guarantees reliable party healing
    /// from level 1–80 even when Singular lowbie/open-world HealBehavior only self-heals.
    /// </summary>
    public static class SquadHealBridge
    {
        private static readonly SquadApproach HealApproach = new();
        private static readonly Dictionary<ulong, (int Failures, long RetryUntil)> _resApproaches = new();
        private static readonly Dictionary<ulong, (double Distance, long Progress)> _resProgress = new();
        private static readonly Dictionary<ulong, long> _resPending = new();
        private static readonly Dictionary<ulong, long> _resCastRetry = new();
        private static readonly Dictionary<string, long> _healDiagRetry = new();
        private static long _lastIdleDispelUtcMs;
        private static long _lastEmergencyHealthUseUtcMs;
        private static long _lastEmergencyManaUseUtcMs;
        private static long _lastEmptyHealthSearchUtcMs;
        private static long _lastEmptyManaSearchUtcMs;
        private static uint _lastEmergencyUsedEntry;
        private static long _lastEmergencyUsedUtcMs;
        private static bool _manaPotionAttemptedInCombat;
        private static double _manaPotionAttemptManaPct;
        private static long _manaPotionBlockedUntilMs;
        private static Composite? _activeHealBehavior;

        internal static bool IsLiveHealTarget(bool isValid, bool isAlive, bool dead, int currentHealth) =>
            isValid && isAlive && !dead && currentHealth > 0;

        private static bool IsLiveHealUnit(WoWUnit? unit) =>
            unit != null && unit.IsValid && IsLiveHealTarget(true, unit.IsAlive, unit.Dead, unit.CurrentHealth);

        internal static bool ShouldAttemptEmergencyManaPotion(
            bool hasMana,
            double manaPercent,
            double threshold,
            long nowMs,
            long lastUseMs,
            long lastEmptySearchMs,
            long blockedUntilMs) =>
            hasMana &&
            manaPercent < threshold &&
            nowMs >= blockedUntilMs &&
            nowMs - lastUseMs >= 2000L &&
            nowMs - lastEmptySearchMs >= 2000L;

        internal static bool ShouldBackoffRepeatedManaPotion(
            bool repeatedSameEntryWithinWindow,
            float cooldown,
            bool usable,
            double manaBefore,
            double manaNow) =>
            repeatedSameEntryWithinWindow &&
            cooldown <= 0f &&
            usable &&
            manaNow <= manaBefore + 5.0;

        internal static void ResetCombatManaPotionState()
        {
            _manaPotionAttemptedInCombat = false;
            _manaPotionBlockedUntilMs = 0;
        }

        internal static void ResetEmergencyConsumableState()
        {
            _lastEmergencyHealthUseUtcMs = 0;
            _lastEmergencyManaUseUtcMs = 0;
            _lastEmptyHealthSearchUtcMs = 0;
            _lastEmptyManaSearchUtcMs = 0;
            _lastEmergencyUsedEntry = 0;
            _lastEmergencyUsedUtcMs = 0;
            _manaPotionAttemptedInCombat = false;
            _manaPotionAttemptManaPct = 0.0;
            _manaPotionBlockedUntilMs = 0;
        }

        private static readonly HashSet<uint> HealthstoneEntryIds = new()
        {
            5512, 5511, 5509, 5510, 9421,
            22103, 22104, 22105,
            36889, 36890, 36891,
            36892, 36893, 36894
        };
        private const uint EndlessHealingPotionEntry = 43569U;
        private const uint EndlessManaPotionEntry = 43570U;

        internal static bool IsHealthstoneItem(uint entry, string? name) =>
            HealthstoneEntryIds.Contains(entry) || SquadProvisioningService.IsHealthstoneName(name);

        internal static bool TryUseEmergencyConsumable(LocalPlayer me, double healthPercent = 30.0, double manaPercent = 30.0)
        {
            if (me == null || PartyGrindBot.IsSpiritOfRedemption(me))
                return false;

            long now = Environment.TickCount64;

            if (me.HealthPercent < healthPercent &&
                now - _lastEmergencyHealthUseUtcMs >= 2000L &&
                now - _lastEmptyHealthSearchUtcMs >= 2000L)
            {
                WoWItem? item = me.CarriedItems
                    .Where(i => i != null && i.IsValid &&
                                IsHealthstoneItem(i.Entry, i.Name) &&
                                (i.ItemInfo == null || i.ItemInfo.RequiredLevel <= me.Level) &&
                                i.Usable && i.Cooldown <= 0)
                    .OrderByDescending(i => i.ItemInfo?.Level ?? 0)
                    .FirstOrDefault()
                    ?? me.CarriedItems.FirstOrDefault(i => i != null && i.IsValid &&
                        i.Entry == EndlessHealingPotionEntry &&
                        (i.ItemInfo == null || i.ItemInfo.RequiredLevel <= me.Level) &&
                        i.Usable && i.Cooldown <= 0)
                    ?? me.CarriedItems
                        .Where(i => i != null && i.IsValid &&
                                    (i.ItemInfo == null || i.ItemInfo.RequiredLevel <= me.Level) &&
                                    i.ItemSpells != null &&
                                    i.ItemSpells.Any(s => s.IsValid && s.ActualSpell != null &&
                                        (s.ActualSpell.Name == "Healing Potion" || s.ActualSpell.Name == "Restore Health")) &&
                                    i.Usable && i.Cooldown <= 0)
                        .OrderByDescending(i => i.ItemInfo?.Level ?? 0)
                        .FirstOrDefault();

                if (item != null)
                {
                    if (_lastEmergencyUsedEntry == item.Entry && now - _lastEmergencyUsedUtcMs < 10000L)
                        Logging.WriteDebug($"[PartyGrind Heal {me.Name}] Using {item.Name} (repeat entry={item.Entry} elapsedMs={now - _lastEmergencyUsedUtcMs} cd={item.Cooldown:F1} usable={item.Usable})");
                    else
                        Logging.WriteDebug($"[PartyGrind Heal {me.Name}] Using {item.Name}");
                    _lastEmergencyUsedEntry = item.Entry;
                    _lastEmergencyUsedUtcMs = now;
                    _lastEmergencyHealthUseUtcMs = now;
                    item.UseContainerItem();
                    return true;
                }
                _lastEmptyHealthSearchUtcMs = now;
            }

            if (!me.Combat)
            {
                _manaPotionAttemptedInCombat = false;
                _manaPotionBlockedUntilMs = 0;
            }

            if (ShouldAttemptEmergencyManaPotion(
                    me.PowerType == WoWPowerType.Mana,
                    me.ManaPercent,
                    manaPercent,
                    now,
                    _lastEmergencyManaUseUtcMs,
                    _lastEmptyManaSearchUtcMs,
                    _manaPotionBlockedUntilMs))
            {
                WoWItem? manaItem = me.CarriedItems.FirstOrDefault(i => i != null && i.IsValid &&
                        i.Entry == EndlessManaPotionEntry &&
                        (i.ItemInfo == null || i.ItemInfo.RequiredLevel <= me.Level) &&
                        i.Usable && i.Cooldown <= 0)
                    ?? me.CarriedItems
                        .Where(i => i != null && i.IsValid &&
                                    (i.ItemInfo == null || i.ItemInfo.RequiredLevel <= me.Level) &&
                                    i.ItemSpells != null &&
                                    i.ItemSpells.Any(s => s.IsValid && s.ActualSpell != null &&
                                        (s.ActualSpell.Name == "Restore Mana" || s.ActualSpell.Name == "Mana Potion")) &&
                                    i.Usable && i.Cooldown <= 0)
                        .OrderByDescending(i => i.ItemInfo?.Level ?? 0)
                        .FirstOrDefault();

                if (manaItem != null)
                {
                    bool repeatedWithinWindow = _lastEmergencyUsedEntry == manaItem.Entry && now - _lastEmergencyUsedUtcMs < 10000L;
                    if (me.Combat && _manaPotionAttemptedInCombat &&
                        ShouldBackoffRepeatedManaPotion(repeatedWithinWindow, manaItem.Cooldown, manaItem.Usable, _manaPotionAttemptManaPct, me.ManaPercent))
                    {
                        _manaPotionBlockedUntilMs = now + 15000L;
                        Logging.WriteDebug($"[PartyGrind Heal {me.Name}] Skipping repeated {manaItem.Name} entry={manaItem.Entry} manaBefore={_manaPotionAttemptManaPct:F1} manaNow={me.ManaPercent:F1} cd={manaItem.Cooldown:F1} usable={manaItem.Usable} backoffMs=15000");
                        return false;
                    }
                    if (repeatedWithinWindow)
                        Logging.WriteDebug($"[PartyGrind Heal {me.Name}] Using {manaItem.Name} (repeat entry={manaItem.Entry} elapsedMs={now - _lastEmergencyUsedUtcMs} cd={manaItem.Cooldown:F1} usable={manaItem.Usable} manaBefore={me.ManaPercent:F1})");
                    else
                        Logging.WriteDebug($"[PartyGrind Heal {me.Name}] Using {manaItem.Name} manaBefore={me.ManaPercent:F1}");
                    _lastEmergencyUsedEntry = manaItem.Entry;
                    _lastEmergencyUsedUtcMs = now;
                    _lastEmergencyManaUseUtcMs = now;
                    _manaPotionAttemptedInCombat = me.Combat;
                    _manaPotionAttemptManaPct = me.ManaPercent;
                    manaItem.UseContainerItem();
                    return true;
                }
                _lastEmptyManaSearchUtcMs = now;
            }

            return false;
        }

        /// <summary>Stops a retained routine when healing is no longer being ticked.</summary>
        public static void StopActiveHealBehavior()
        {
            if (_activeHealBehavior == null)
                return;
            try { _activeHealBehavior.Stop(null); } catch { }
            _activeHealBehavior = null;
        }

        private static void LogHealDiagnostic(string key, string message)
        {
            long now = Environment.TickCount64;
            if (_healDiagRetry.TryGetValue(key, out long allowedAt) && now < allowedAt)
                return;
            _healDiagRetry[key] = now + 15000;
            Logging.WriteDebug($"[PartyGrind Heal {StyxWoW.Me?.Name}] {message}");
        }
        private static readonly HashSet<string> RangedAssistSpellSet = new(StringComparer.OrdinalIgnoreCase)
        {
            "Smite", "Holy Fire", "Shadow Word: Pain",
            "Lightning Bolt", "Flame Shock", "Earth Shock",
            "Wrath", "Moonfire", "Starfire",
            "Exorcism", "Judgement of Light", "Judgement of Wisdom"
        };

        internal static bool IsCancellableCastForHeal(string? spellName) =>
            !string.IsNullOrEmpty(spellName) &&
            (RangedAssistSpellSet.Contains(spellName) ||
             string.Equals(spellName, "Shackle Undead", StringComparison.OrdinalIgnoreCase));
        private static readonly string[] RangedAssistSpells =
        {
            "Smite", "Holy Fire", "Shadow Word: Pain",
            "Lightning Bolt", "Flame Shock", "Earth Shock",
            "Wrath", "Moonfire", "Starfire",
            "Exorcism", "Judgement of Light", "Judgement of Wisdom"
        };

        /// <summary>
        /// Selects the highest-priority heal target. Applies a -15% effective HP priority bonus
        /// for the TankLeader (unless emergency self-preservation puts self below critical HP).
        /// </summary>
        internal const double DefaultHealCandidateMaxDistance = 45.0;
        internal const double DungeonHealCandidateMaxDistance = 100.0;

        internal static double GetHealCandidateMaxDistance(bool inDungeon) =>
            inDungeon ? DungeonHealCandidateMaxDistance : DefaultHealCandidateMaxDistance;

        public static SquadHealCandidate? SelectPriorityHealTarget(
            IEnumerable<SquadHealCandidate> candidates,
            double healthThresholdPct,
            bool prioritizeSelfCritical = true,
            double maxDistance = DefaultHealCandidateMaxDistance)
        {
            if (candidates == null)
                return null;

            var eligible = candidates
                .Where(c => c.Distance <= maxDistance && c.HealthPercent < healthThresholdPct)
                .ToList();

            if (eligible.Count == 0)
                return null;

            if (prioritizeSelfCritical)
            {
                var selfCrit = eligible.FirstOrDefault(c => c.IsSelf && c.HealthPercent < 35.0);
                if (selfCrit != null)
                    return selfCrit;
            }

            return eligible
                .OrderBy(c => c.HealthPercent - (c.IsTankLeader ? 15.0 : 0.0))
                .ThenBy(c => c.HealthPercent)
                .ThenBy(c => c.Distance)
                .First();
        }

        public static int CountInjuredAllies(IEnumerable<SquadHealCandidate> candidates, double healthThresholdPct)
        {
            if (candidates == null)
                return 0;
            return candidates.Count(c => c.Distance <= 38.0 && c.HealthPercent < healthThresholdPct);
        }

        // Out-of-combat healing is deliberately below the rest hysteresis
        // (SquadSettings.TriggerRestHealthPct = 50 by default): food/drink regenerate the party
        // for free, so the healer only spends mana on real damage.
        internal const double HealThresholdCombat = 75.0;
        internal const double HealThresholdOutOfCombat = 40.0;
        internal const double HealThresholdResting = 40.0;
        internal const double HealThresholdDrinking = 35.0;
        // The routine healer owns its own (much greedier) targeting, so the bridge hands over
        // control only when somebody actually needs a heal right now, never for top-ups.
        internal const double RoutineHealHandoffThreshold = 70.0;
        internal const double LowManaSpellSwapPercent = 25.0;
        internal const long HealDuplicateWindowMs = 1500L;
        private static readonly Dictionary<ulong, (string Spell, long AtUtcMs)> _recentHealCasts = new();

        /// <summary>
        /// Computes the maximum health percentage at which a healer or off-healer should act,
        /// conserving mana out of combat and avoiding interrupting active drinking/eating
        /// unless a squadmate is in combat or critically injured.
        /// </summary>
        public static double ComputeEffectiveHealThreshold(
            bool emergencyOnly,
            bool anyCombat,
            bool healerActivelyDrinkingOrEating,
            bool healerInRestPhase,
            bool mainHealerUnavailableOrOom = false)
        {
            if (emergencyOnly)
            {
                if (healerActivelyDrinkingOrEating && !anyCombat)
                    return HealThresholdDrinking;
                if (mainHealerUnavailableOrOom)
                    return anyCombat ? 70.0 : 55.0;
                return anyCombat ? 50.0 : HealThresholdOutOfCombat;
            }

            if (anyCombat)
                return HealThresholdCombat;

            if (healerActivelyDrinkingOrEating)
                return HealThresholdDrinking;

            if (healerInRestPhase)
                return HealThresholdResting;

            return HealThresholdOutOfCombat;
        }

        /// <summary>
        /// Caps the heal threshold by the healer's own mana pool: a low-mana healer only reacts to
        /// targets that would otherwise die, instead of topping the party off and going OOM.
        /// </summary>
        public static double ApplyManaReserveThreshold(double threshold, double healerManaPercent)
        {
            if (threshold <= 0.0 || healerManaPercent >= 45.0)
                return threshold;

            double reserveCap = healerManaPercent < 15.0 ? 35.0
                : healerManaPercent < 30.0 ? 50.0
                : 60.0;
            return Math.Min(threshold, reserveCap);
        }

        internal static void RecordHealCast(ulong targetGuid, string? spellName, long nowUtcMs)
        {
            if (targetGuid == 0 || string.IsNullOrEmpty(spellName))
                return;

            if (_recentHealCasts.Count > 32)
            {
                var stale = _recentHealCasts
                    .Where(kv => nowUtcMs - kv.Value.AtUtcMs > HealDuplicateWindowMs)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (ulong guid in stale)
                    _recentHealCasts.Remove(guid);
            }

            _recentHealCasts[targetGuid] = (spellName!, nowUtcMs);
        }

        internal static bool IsHealCastDuplicate(ulong targetGuid, string? spellName, long nowUtcMs)
        {
            if (targetGuid == 0 || string.IsNullOrEmpty(spellName))
                return false;
            if (!_recentHealCasts.TryGetValue(targetGuid, out var last))
                return false;
            if (nowUtcMs - last.AtUtcMs > HealDuplicateWindowMs)
                return false;
            return string.Equals(last.Spell, spellName, StringComparison.OrdinalIgnoreCase);
        }

        internal static void ResetHealCastHistory() => _recentHealCasts.Clear();

        private static double ReadManaPercent(LocalPlayer me)
        {
            if (me.MaxMana <= 0)
                return 100.0;
            return me.PowerType == WoWPowerType.Mana ? me.PowerPercent : me.ManaPercent;
        }

        private static double ResolveHealThreshold(LocalPlayer me, double baseThreshold) =>
            ApplyManaReserveThreshold(baseThreshold, ReadManaPercent(me));

        private static bool IsSquadCombatActive(LocalPlayer me, SquadLeaderState? leader, IReadOnlyCollection<SquadHealCandidate> candidates)
        {
            if (me.Combat)
                return true;
            if (leader != null && (leader.InCombat || leader.Members?.Any(m => m.IsConnected && !m.IsDead && m.IsInCombat) == true))
                return true;
            return candidates.Any(c => c.InCombat);
        }

        internal static bool IsSquadMidWipe(SquadLeaderState? leader)
        {
            if (leader?.Members == null)
                return false;

            int alive = 0;
            int down = 0;
            float lowestAliveHealth = 100f;
            foreach (var member in leader.Members)
            {
                if (!member.IsConnected)
                    continue;
                if (member.IsDead || member.IsGhost)
                {
                    down++;
                    continue;
                }

                alive++;
                if (member.HealthPercent < lowestAliveHealth)
                    lowestAliveHealth = member.HealthPercent;
            }

            return down > 0 && alive >= 2 && lowestAliveHealth < 80f;
        }

        private static bool IsActivelyConsumingRestAura(LocalPlayer me)
        {
            bool drinking = (me.HasAura("Drink") || me.HasAura("Refreshment")) &&
                            (me.PowerType != WoWPowerType.Mana || me.PowerPercent < 95.0);
            bool eating = (me.HasAura("Food") || me.HasAura("Refreshment")) &&
                          me.HealthPercent < 95.0;
            return drinking || eating;
        }

        /// <summary>
        /// Checks whether any nearby squadmate meets the current combat/OOC/rest heal threshold.
        /// </summary>
        public static bool HasHealCandidate(SquadLeaderState? leader, bool emergencyOnly = false)
        {
            var me = StyxWoW.Me;
            if (me == null || !me.IsAlive)
                return false;

            var candidates = CollectLiveHealCandidates(leader);
            if (candidates.Count == 0)
                return false;

            bool squadCombat = IsSquadCombatActive(me, leader, candidates);
            bool midWipe = IsSquadMidWipe(leader);
            bool anyCombat = squadCombat || midWipe;
            bool activelyDrinking = !anyCombat && IsActivelyConsumingRestAura(me);
            bool inRestPhase = !anyCombat &&
                ((leader != null && leader.Phase == SquadPhase.Resting) ||
                 SquadContext.GetLocalMemberStateSnapshot()?.NeedsRest == true);
            bool mainHealerDown = false;
            if (emergencyOnly && leader?.Members != null)
            {
                var mainHealer = leader.Members.FirstOrDefault(m => m.Role == SquadRole.Healer);
                mainHealerDown = mainHealer != null &&
                    (mainHealer.IsDead || mainHealer.IsGhost || !mainHealer.IsConnected || mainHealer.PowerPercent < 20f);
            }
            double threshold = ResolveHealThreshold(me, ComputeEffectiveHealThreshold(
                emergencyOnly: emergencyOnly,
                anyCombat: anyCombat,
                healerActivelyDrinkingOrEating: activelyDrinking,
                healerInRestPhase: inRestPhase,
                mainHealerUnavailableOrOom: mainHealerDown));

            if (!candidates.Any(c => c.HealthPercent < threshold))
                return false;

            if (!emergencyOnly && me.Level >= 10 && RoutineManager.Current?.HealBehavior != null)
                return true;

            int injured78 = CountInjuredAllies(candidates, 78.0);
            int injured82 = CountInjuredAllies(candidates, 82.0);
            foreach (var c in candidates)
            {
                if (c.HealthPercent >= threshold)
                    continue;

                WoWUnit? targetUnit = c.IsSelf ? me : ObjectManager.GetObjectByGuid<WoWUnit>(c.Guid);
                if (!IsLiveHealUnit(targetUnit))
                    continue;

                bool combatActive = anyCombat || targetUnit.Combat;
                var (spellName, _) = SelectHealSpellForClass(me, targetUnit, injured78, injured82, emergencyOnly, combatActive);
                if (spellName != null)
                    return true;

                if (!c.IsSelf)
                {
                    var (approachSpell, _) = SelectHealSpellForClass(me, targetUnit, injured78, injured82, emergencyOnly, combatActive, checkRange: false);
                    if (approachSpell != null)
                        return true;
                }
            }

            return false;
        }

        internal static SquadHealCandidate? SelectSpiritHealTarget(
            IEnumerable<SquadHealCandidate> candidates, Func<SquadHealCandidate, bool> canHeal) =>
            candidates.Where(c => !c.IsSelf && c.Guid != 0 && c.Distance <= 40.0 && c.HealthPercent < 95.0)
                .OrderBy(c => c.HealthPercent - (c.IsTankLeader ? 15.0 : 0.0))
                .ThenBy(c => c.HealthPercent)
                .ThenBy(c => c.Distance)
                .FirstOrDefault(canHeal);

        internal static string? SelectSpiritHealSpell(double healthPercent, Func<string, bool> canCast)
        {
            if (healthPercent < 50.0 && canCast("Flash Heal"))
                return "Flash Heal";
            if (canCast("Greater Heal"))
                return "Greater Heal";
            if (healthPercent >= 50.0 && canCast("Flash Heal"))
                return "Flash Heal";
            if (canCast("Heal"))
                return "Heal";
            return canCast("Lesser Heal") ? "Lesser Heal" : null;
        }

        internal static bool CanDispatchSpiritHeal(bool valid, int currentHealth, bool ghost, bool spirit) =>
            valid && currentHealth > 0 && !ghost && !spirit;

        internal static bool CanAttemptSpiritHeal(bool casting, bool channeling, bool moving, bool globalCooldown,
            long nowMs, long lastRequestMs) =>
            !casting && !channeling && !moving && !globalCooldown &&
            (lastRequestMs == 0 || nowMs - lastRequestMs >= 1000L);

        private static long _lastSpiritHealRequestMs;
        private static readonly DiagnosticThrottle SpiritDiagnostic = new(5000L);
        private static readonly DiagnosticThrottle SpiritNoHealDiagnostic = new(5000L);

        internal static void RunSpiritOfRedemptionTick(SquadLeaderState? leader)
        {
            var me = StyxWoW.Me;
            if (me == null || !PartyGrindBot.IsSpiritOfRedemption(me))
                return;

            long now = Environment.TickCount64;
            if (SpiritDiagnostic.TryAcquire(now))
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                    "[PartyGrind Spirit] owner={0} form={1} dead={2} ghost={3} casting={4} phase={5}",
                    me.Name, me.Shapeshift, me.Dead, me.IsGhost, me.IsCasting || me.ChanneledCastingSpellId != 0,
                    leader?.Phase.ToString() ?? "none"));

            if (!CanAttemptSpiritHeal(me.IsCasting, me.ChanneledCastingSpellId != 0, me.IsMoving,
                    SpellManager.GlobalCooldown, now, _lastSpiritHealRequestMs))
                return;

            WoWUnit? selectedUnit = null;
            string? selectedSpell = null;
            var candidates = CollectLiveHealCandidates(leader);
            var candidate = SelectSpiritHealTarget(candidates, c =>
            {
                var unit = ObjectManager.GetObjectByGuid<WoWUnit>(c.Guid);
                if (unit == null || !unit.IsValid || !unit.IsAlive || unit.IsGhost || !unit.InLineOfSpellSight ||
                    PartyGrindBot.IsSpiritOfRedemption(unit))
                    return false;
                string? spell = SelectSpiritHealSpell(unit.HealthPercent,
                    name => SpellManager.CanCast(name, unit, true, true));
                if (spell == null)
                    return false;
                selectedUnit = unit;
                selectedSpell = spell;
                return true;
            });

            if (candidate == null || selectedUnit == null || selectedSpell == null)
            {
                if (SpiritNoHealDiagnostic.TryAcquire(now))
                    DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                        "[PartyGrind Spirit] no-castable-heal owner={0} otherCandidates={1}",
                        me.Name, candidates.Count(c => !c.IsSelf)));
                return;
            }
            if (!selectedUnit.IsValid)
                return;
            int healthBefore = selectedUnit.CurrentHealth;
            int maxHealthBefore = selectedUnit.MaxHealth;
            if (!CanDispatchSpiritHeal(selectedUnit.IsValid, healthBefore, selectedUnit.IsGhost,
                    PartyGrindBot.IsSpiritOfRedemption(selectedUnit)))
                return;

            if (SpellManager.Cast(selectedSpell, selectedUnit))
            {
                _lastSpiritHealRequestMs = now;
                SquadPartySyncService.LogAction("Spirit healing " + selectedUnit.Name + " with " + selectedSpell);
                DiagnosticLog.TryWrite(() => Logging.WriteDiagnostic(
                    "[PartyGrind Spirit] heal-request owner={0} target={1}:{2} health={3:F1} distance={4:F1} spell={5} healthBefore={6} maxHealthBefore={7}",
                    me.Name, selectedUnit.Name, selectedUnit.Guid, selectedUnit.HealthPercent, selectedUnit.Distance, selectedSpell,
                    healthBefore, maxHealthBefore));
            }
        }

        public static bool RunHealerTick(bool emergencyOnly, SquadSettings settings, SquadLeaderState? leader)
        {
            var me = StyxWoW.Me;
            if (me == null || !me.IsAlive)
                return false;

            long nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            double maxCandidateDistance = GetHealCandidateMaxDistance(
                SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(me));
            var candidates = CollectLiveHealCandidates(leader);
            bool squadCombat = IsSquadCombatActive(me, leader, candidates);
            bool midWipe = IsSquadMidWipe(leader);
            bool anyCombat = squadCombat || midWipe;
            bool activelyDrinking = !anyCombat && IsActivelyConsumingRestAura(me);
            bool inRestPhase = !anyCombat &&
                ((leader != null && leader.Phase == SquadPhase.Resting) ||
                 SquadContext.GetLocalMemberStateSnapshot()?.NeedsRest == true);

            // Check if a HybridOffHeal should step in aggressively because main healer is dead or < 20% mana.
            bool mainHealerDown = false;
            if (emergencyOnly && leader?.Members != null)
            {
                var mainHealer = leader.Members.FirstOrDefault(m => m.Role == SquadRole.Healer);
                mainHealerDown = mainHealer != null &&
                    (mainHealer.IsDead || mainHealer.IsGhost || !mainHealer.IsConnected || mainHealer.PowerPercent < 20f);
            }

            double threshold = ResolveHealThreshold(me, ComputeEffectiveHealThreshold(
                emergencyOnly: emergencyOnly,
                anyCombat: anyCombat,
                healerActivelyDrinkingOrEating: activelyDrinking,
                healerInRestPhase: inRestPhase,
                mainHealerUnavailableOrOom: mainHealerDown));

            if (me.IsCasting || me.ChanneledCastingSpellId != 0)
            {
                string? castingName = me.CastingSpell?.Name;
                double cancelThreshold = Math.Min(75.0, threshold);
                if (IsCancellableCastForHeal(castingName) &&
                    SelectPriorityHealTarget(candidates, cancelThreshold, prioritizeSelfCritical: settings.UseEmergencySelfHealBeforeParty, maxDistance: maxCandidateDistance) != null)
                {
                    SpellManager.StopCasting();
                }
                else
                {
                    return true;
                }
            }

            if (candidates.Count == 0 || (!emergencyOnly && me.Level < 10))
                StopActiveHealBehavior();

            var remaining = candidates.ToList();
            bool triedRoutine = false;
            while (remaining.Count > 0)
            {
                var priorityCandidate = SelectPriorityHealTarget(
                    remaining,
                    threshold,
                    prioritizeSelfCritical: settings.UseEmergencySelfHealBeforeParty,
                    maxDistance: maxCandidateDistance);

                if (priorityCandidate == null)
                    return TryRunDungeonHealerIdleUtilities(me, candidates, anyCombat, emergencyOnly, nowUtcMs);

                remaining.Remove(priorityCandidate);
                WoWUnit? targetUnit = priorityCandidate.IsSelf
                    ? me
                    : ObjectManager.GetObjectByGuid<WoWUnit>(priorityCandidate.Guid);

                if (!IsLiveHealUnit(targetUnit))
                    continue;

                // Stage 1: Try Routine's HealBehavior when level >= 10 and not in Hybrid emergency-only mode.
                // The routine targets on its own thresholds (it happily heals 80-90% members), so it
                // only takes over during combat and only when a target is genuinely low.
                bool routineHandoffAllowed = anyCombat &&
                    priorityCandidate.HealthPercent < Math.Min(threshold, RoutineHealHandoffThreshold);
                if (!routineHandoffAllowed)
                    StopActiveHealBehavior();
                if (!triedRoutine && routineHandoffAllowed && !emergencyOnly && me.Level >= 10 &&
                    targetUnit.Distance <= 35f && targetUnit.InLineOfSpellSight)
                {
                    triedRoutine = true;
                    var healBehavior = RoutineManager.Current?.HealBehavior;
                    if (healBehavior != null)
                    {
                        try
                        {
                            HealTargeting.Instance.Pulse();
                            if (!ReferenceEquals(_activeHealBehavior, healBehavior))
                            {
                                _activeHealBehavior?.Stop(null);
                                _activeHealBehavior = null;
                                healBehavior.Start(null);
                                _activeHealBehavior = healBehavior;
                            }
                            RunStatus status = healBehavior.Tick(null);
                            int handoffSerendipity = GetAuraStackCount(me, "Serendipity");
                            LogHealDiagnostic(
                                "handoff|" + targetUnit.Guid,
                                "Heal handoff: target=" + targetUnit.Name +
                                " hp=" + (int)targetUnit.HealthPercent +
                                " status=" + status +
                                " gcd=" + SpellManager.GlobalCooldown +
                                " casting=" + (me.IsCasting || me.ChanneledCastingSpellId != 0) +
                                " cast=" + (me.CastingSpell?.Name ?? "-") +
                                " moving=" + me.IsMoving +
                                " serendipity=" + handoffSerendipity +
                                " mana=" + (int)me.ManaPercent);
                            if (status == RunStatus.Running || me.IsCasting || me.ChanneledCastingSpellId != 0)
                            {
                                RecordHealCast(targetUnit.Guid, me.CastingSpell?.Name, nowUtcMs);
                                SquadPartySyncService.LogAction("Running heal routine");
                                return true;
                            }
                            healBehavior.Stop(null);
                            _activeHealBehavior = null;
                            if (status == RunStatus.Success && (SpellManager.GlobalCooldown || me.IsMoving))
                            {
                                SquadPartySyncService.LogAction("Running heal routine");
                                return true;
                            }
                        }
                        catch (Exception ex)
                        {
                            // Start may have succeeded before Tick threw — clean up either way.
                            try { healBehavior.Stop(null); } catch { }
                            _activeHealBehavior = null;
                            Logging.WriteDebug("[PartyGrind Heal] Routine HealBehavior fallback: {0}", ex.Message);
                        }
                    }
                }

                // Stage 2: Explicit class-aware party heal fallback (Level 1-80, open world & instances).
                if (targetUnit.Distance > 35f || !targetUnit.InLineOfSpellSight)
                {
                    WoWPoint? requestedDest = null;
                    if (targetUnit.Distance > 35f && targetUnit.InLineOfSpellSight)
                    {
                        float dx = me.Location.X - targetUnit.Location.X;
                        float dy = me.Location.Y - targetUnit.Location.Y;
                        float len = MathF.Sqrt(dx * dx + dy * dy);
                        if (len > 0.1f)
                        {
                            var standoff = new WoWPoint(
                                targetUnit.Location.X + dx / len * 22f,
                                targetUnit.Location.Y + dy / len * 22f,
                                targetUnit.Location.Z);
                            if (!global::Bots.DungeonBuddy.Avoidance.AvoidanceManager.IsInAvoidance(standoff) &&
                                Navigator.CanNavigateFully(me.Location, standoff))
                                requestedDest = standoff;
                        }
                    }
                    if (HealApproach.TryMove(targetUnit, "Moving to heal " + targetUnit.Name, out _, requestedDest)) return true;
                    continue;
                }

                int injured78 = CountInjuredAllies(candidates, 78.0);
                int injured82 = CountInjuredAllies(candidates, 82.0);
                bool combatActive = anyCombat || targetUnit.Combat;

                if (SpellManager.GlobalCooldown)
                    return true;

                var (spellName, blockedSpell) = SelectHealSpellForClass(me, targetUnit, injured78, injured82, emergencyOnly, combatActive);
                if (spellName != null && IsHealCastDuplicate(targetUnit.Guid, spellName, nowUtcMs))
                    continue;
                if (spellName == null)
                {
                    if (!IsLiveHealUnit(targetUnit))
                        continue;
                    if (blockedSpell != null)
                    {
                        if (targetUnit.HealthPercent < 50 && !SpellManager.GlobalCooldown)
                            LogHealDiagnostic(targetUnit.Guid + "|blocked",
                                "Heal blocked: " + blockedSpell + " for " + targetUnit.Name +
                                " hp=" + (int)targetUnit.HealthPercent +
                                " dist=" + targetUnit.Distance.ToString("F1") +
                                " los=" + targetUnit.InLineOfSpellSight +
                                " mana=" + (int)me.ManaPercent +
                                " gcd=" + SpellManager.GlobalCooldown);
                    }
                    else if (targetUnit.HealthPercent < 60)
                        LogHealDiagnostic(targetUnit.Guid + "|no-spell", "Heal: no spell for " + targetUnit.Name + " (" + targetUnit.Class + ")");
                    continue;
                }

                if (me.Class == WoWClass.Priest &&
                    targetUnit.HealthPercent >= 35.0 &&
                    (spellName == "Heal" || spellName == "Lesser Heal"))
                {
                    WoWSpell? greaterHealSpell = SpellManager.GetSpellByName("Greater Heal");
                    bool greaterHealAffordable = greaterHealSpell != null && greaterHealSpell.PowerCost <= me.CurrentMana;
                    bool greaterHealOnCooldown = greaterHealSpell != null &&
                        (SpellManager.GlobalCooldown || greaterHealSpell.CooldownTimeLeft.TotalMilliseconds > 0);
                    if (ShouldSkipLowTierPriestHeal(
                            me.Class,
                            me.Level,
                            me.ManaPercent,
                            spellName,
                            greaterHealSpell != null,
                            greaterHealAffordable,
                            greaterHealOnCooldown))
                    {
                        LogHealDiagnostic(targetUnit.Guid + "|low-tier-skipped",
                            "Skipped low-tier heal: " + spellName +
                            " blocked=" + (blockedSpell ?? "-") +
                            " ghCdMs=" + (int)(greaterHealSpell?.CooldownTimeLeft.TotalMilliseconds ?? -1) +
                            " ghCanCast=" + (greaterHealSpell?.CanCast ?? false) +
                            " ghCost=" + (greaterHealSpell?.PowerCost ?? -1) +
                            " mana=" + (int)me.ManaPercent +
                            " gcd=" + SpellManager.GlobalCooldown);
                        return true;
                    }
                }

                if (ShouldPreemptHealWithShadowfiend(
                        me.Class,
                        combatActive,
                        SquadContext.IsDungeonModeActive,
                        emergencyOnly,
                        targetUnit.HealthPercent,
                        spellName,
                        me.ManaPercent) &&
                    TryCastDungeonShadowfiend(me))
                {
                    return true;
                }

                if (SpellManager.Spells.TryGetValue(spellName, out WoWSpell? spellInfo) && spellInfo.CastTime > 0 && me.IsMoving)
                {
                    WoWMovement.MoveStop();
                }

                if (me.Class == WoWClass.Priest &&
                    combatActive &&
                    SquadContext.IsDungeonModeActive &&
                    !me.HasAura("Fade") &&
                    SpellManager.HasSpell("Fade") &&
                    SpellManager.CanCast("Fade") &&
                    ObjectManager.CachedUnits.Any(u => u != null && u.IsValid && !u.Dead && u.Combat && u.CurrentTargetGuid == me.Guid))
                {
                    SpellManager.Cast("Fade");
                }

                if (me.Class == WoWClass.Priest &&
                    combatActive &&
                    SquadContext.IsDungeonModeActive &&
                    (spellName == "Greater Heal" || spellName == "Prayer of Healing") &&
                    me.ManaPercent <= 55 &&
                    !me.HasAura("Inner Focus") &&
                    SpellManager.HasSpell("Inner Focus") &&
                    SpellManager.CanCast("Inner Focus"))
                {
                    SpellManager.Cast("Inner Focus");
                }

                if (!IsLiveHealUnit(targetUnit))
                    continue;

                if (SpellManager.CanCast(spellName, targetUnit, true, false))
                {
                    if (SpellManager.Cast(spellName, targetUnit))
                    {
                        if (me.Level >= 70 && me.Class == WoWClass.Priest &&
                            (spellName == "Heal" || spellName == "Lesser Heal"))
                        {
                            WoWSpell? ghInfo = SpellManager.GetSpellByName("Greater Heal");
                            LogHealDiagnostic(targetUnit.Guid + "|low-tier-heal",
                                "Low-tier heal cast: " + spellName +
                                " blocked=" + (blockedSpell ?? "-") +
                                " target=" + targetUnit.Name +
                                " hp=" + (int)targetUnit.HealthPercent +
                                " dist=" + targetUnit.Distance.ToString("F1") +
                                " los=" + targetUnit.InLineOfSpellSight +
                                " mana=" + (int)me.ManaPercent +
                                " emergency=" + emergencyOnly +
                                " ghCdMs=" + (int)(ghInfo?.CooldownTimeLeft.TotalMilliseconds ?? -1) +
                                " ghCanCast=" + (ghInfo?.CanCast ?? false) +
                                " ghCost=" + (ghInfo?.PowerCost ?? -1) +
                                " gcd=" + SpellManager.GlobalCooldown);
                        }
                        RecordHealCast(targetUnit.Guid, spellName, nowUtcMs);
                        SquadPartySyncService.LogAction("Healing " + targetUnit.Name + " with " + spellName);
                        return true;
                    }
                }
                else if (IsLiveHealUnit(targetUnit) &&
                         targetUnit.HealthPercent < 50 && !SpellManager.GlobalCooldown)
                {
                    LogHealDiagnostic(targetUnit.Guid + "|blocked",
                        "Heal blocked: " + spellName + " for " + targetUnit.Name +
                        " hp=" + (int)targetUnit.HealthPercent +
                        " dist=" + targetUnit.Distance.ToString("F1") +
                        " los=" + targetUnit.InLineOfSpellSight +
                        " mana=" + (int)me.ManaPercent +
                        " gcd=" + SpellManager.GlobalCooldown);
                }

            }
            return TryRunDungeonHealerIdleUtilities(me, candidates, anyCombat, emergencyOnly, nowUtcMs);
        }

        internal static bool ShouldSkipLowTierPriestHeal(
            WoWClass healerClass,
            int healerLevel,
            double healerManaPercent,
            string spellName,
            bool hasGreaterHeal,
            bool greaterHealAffordable,
            bool greaterHealOnCooldown) =>
            healerClass == WoWClass.Priest &&
            healerLevel >= 70 &&
            healerManaPercent >= LowManaSpellSwapPercent &&
            (string.Equals(spellName, "Heal", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(spellName, "Lesser Heal", StringComparison.OrdinalIgnoreCase)) &&
            hasGreaterHeal &&
            greaterHealAffordable &&
            greaterHealOnCooldown;

        internal static bool ShouldPreemptHealWithShadowfiend(
            WoWClass healerClass,
            bool combatActive,
            bool isDungeonMode,
            bool emergencyOnly,
            double targetHpPercent,
            string spellName,
            double healerManaPercent) =>
            healerClass == WoWClass.Priest &&
            combatActive &&
            isDungeonMode &&
            !emergencyOnly &&
            targetHpPercent > 35.0 &&
            !string.Equals(spellName, "Guardian Spirit", StringComparison.OrdinalIgnoreCase) &&
            (healerManaPercent < LowManaSpellSwapPercent ||
             string.Equals(spellName, "Heal", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(spellName, "Lesser Heal", StringComparison.OrdinalIgnoreCase));

        private static bool TryCastDungeonShadowfiend(LocalPlayer me)
        {
            if (me.Level < 10 || me.Class != WoWClass.Priest || me.IsCasting ||
                me.ChanneledCastingSpellId != 0 || SpellManager.GlobalCooldown ||
                !SpellManager.HasSpell("Shadowfiend") || me.ManaPercent > 50 ||
                !SpellManager.CanCast("Shadowfiend"))
            {
                return false;
            }

            WoWUnit? shadowfiendTarget = ObjectManager.CachedUnits
                .Where(u => u != null && u.IsValid && !u.Dead && u.Attackable && !u.IsFriendly &&
                            !u.IsPlayer && !u.IsPet && u.Combat && !u.IsCrowdControlled &&
                            u.InLineOfSpellSight && u.Location.DistanceSqr(me.Location) <= 30f * 30f &&
                            (u.IsTargetingMyPartyMember || u.IsTargetingMyRaidMember || u.IsTargetingMeOrPet) &&
                            SquadPetGuard.AllowTemporarySummon("Shadowfiend", u, u.Location))
                .OrderByDescending(u => u.CurrentHealth)
                .FirstOrDefault();
            if (shadowfiendTarget == null)
                return false;

            if (SpellManager.CanCast("Shadowfiend", shadowfiendTarget, true, false))
            {
                if (SpellManager.Cast("Shadowfiend", shadowfiendTarget))
                {
                    SquadPartySyncService.LogAction("Casting Shadowfiend on " + shadowfiendTarget.Name);
                    return true;
                }
            }
            else
            {
                LogHealDiagnostic("shadowfiend|blocked",
                    "Shadowfiend blocked: target=" + shadowfiendTarget.Name +
                    " dist=" + shadowfiendTarget.Distance.ToString("F1") +
                    " los=" + shadowfiendTarget.InLineOfSpellSight +
                    " mana=" + (int)me.ManaPercent +
                    " gcd=" + SpellManager.GlobalCooldown);
            }

            return false;
        }

        private static bool TryRunDungeonHealerIdleUtilities(
            LocalPlayer me,
            IReadOnlyList<SquadHealCandidate> candidates,
            bool anyCombat,
            bool emergencyOnly,
            long nowUtcMs)
        {
            if (emergencyOnly || !anyCombat || !SquadContext.IsDungeonModeActive || me.Level < 10 ||
                me.Class != WoWClass.Priest || me.IsCasting || me.ChanneledCastingSpellId != 0 ||
                SpellManager.GlobalCooldown)
                return false;

            if (TryCastDungeonShadowfiend(me))
                return true;

            if (me.ManaPercent > 25 && candidates.All(c => c.HealthPercent >= 55) &&
                nowUtcMs - _lastIdleDispelUtcMs >= 2000)
            {
                var squadMembers = SquadContext.GetKnownMemberGuids();
                var friendlyUnits = ObjectManager.CachedUnits
                    .OfType<WoWPlayer>()
                    .Where(p => p.IsValid && p.IsAlive && !p.Dead && !p.IsGhost &&
                                (p.IsMe || p.IsInMyPartyOrRaid || squadMembers.Contains(p.Guid)) &&
                                p.Location.DistanceSqr(me.Location) <= 30f * 30f &&
                                p.InLineOfSpellSight)
                    .OrderByDescending(p => SquadContext.GetLeaderStateSnapshot()?.LeaderGuid == p.Guid)
                    .ThenBy(p => p.HealthPercent)
                    .ToList();

                if (SpellManager.HasSpell("Dispel Magic"))
                {
                    WoWPlayer? magicTarget = friendlyUnits.FirstOrDefault(p =>
                        HasDispellableDebuff(p, WoWDispelType.Magic));
                    if (magicTarget != null && SpellManager.CanCast("Dispel Magic", magicTarget, true, false) &&
                        SpellManager.Cast("Dispel Magic", magicTarget))
                    {
                        _lastIdleDispelUtcMs = nowUtcMs;
                        return true;
                    }
                }

                string? diseaseSpell = SpellManager.HasSpell("Abolish Disease")
                    ? "Abolish Disease"
                    : (SpellManager.HasSpell("Cure Disease") ? "Cure Disease" : null);
                if (diseaseSpell != null)
                {
                    WoWPlayer? diseaseTarget = friendlyUnits.FirstOrDefault(p =>
                        !p.HasAura("Abolish Disease") && HasDispellableDebuff(p, WoWDispelType.Disease));
                    if (diseaseTarget != null && SpellManager.CanCast(diseaseSpell, diseaseTarget, true, false) &&
                        SpellManager.Cast(diseaseSpell, diseaseTarget))
                    {
                        _lastIdleDispelUtcMs = nowUtcMs;
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool HasDispellableDebuff(WoWPlayer player, WoWDispelType dispelType)
        {
            foreach (var aura in player.Debuffs.Values)
            {
                if (aura?.Spell != null && aura.Spell.DispelType == dispelType)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Out-of-combat resurrection behavior for Healer / HybridOffHeal / res-capable classes.
        /// </summary>
        public static string? GetResurrectionSpell(WoWClass wowClass) => wowClass switch
            {
                WoWClass.Priest => "Resurrection",
                WoWClass.Paladin => "Redemption",
                WoWClass.Druid => "Revive",
                WoWClass.Shaman => "Ancestral Spirit",
                _ => null
            };


        internal static bool IsPostCombatResurrectionCast(WoWClass playerClass, string? castSpellName, bool channeling)
        {
            string? resSpell = GetResurrectionSpell(playerClass);
            return !channeling && !string.IsNullOrEmpty(resSpell) &&
                   string.Equals(resSpell, castSpellName, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsPendingResCastTimely(long dispatched, long now) =>
            now >= dispatched && now - dispatched < 2000;

        public static bool RunPostCombatResurrectionTick()
        {
            var me = StyxWoW.Me;
            if (me == null || !me.IsAlive || me.Combat || me.Mounted)
                return false;

            string? resSpell = GetResurrectionSpell(me.Class);
            if (string.IsNullOrEmpty(resSpell) || !SpellManager.HasSpell(resSpell))
                return false;

            int channelId = me.ChanneledCastingSpellId;
            int castId = me.NonChanneledCastingSpellId;
            if (me.IsCasting || channelId != 0 || castId != 0)
            {
                string? castName = castId != 0 && channelId == 0 ? WoWSpell.FromId(castId)?.Name : null;
                if (!IsPostCombatResurrectionCast(me.Class, castName, channelId != 0))
                    return false;

                long castObservedAt = Environment.TickCount64;
                foreach (var pending in _resPending.ToList())
                {
                    if (!IsPendingResCastTimely(pending.Value, castObservedAt))
                        continue;
                    _resCastRetry[pending.Key] = castObservedAt + 15000;
                    _resPending.Remove(pending.Key);
                }
                return true;
            }

            var memberGuids = SquadContext.GetKnownMemberGuids();
            long now = Environment.TickCount64;
            foreach (ulong stale in _resApproaches.Keys.Where(g => !memberGuids.Contains(g)).ToList())
                _resApproaches.Remove(stale);
            // A new death episode starts with a clean slate.
            foreach (var player in ObjectManager.GetObjectsOfType<WoWPlayer>(false, false))
                if (player != null && _resApproaches.ContainsKey(player.Guid) && (!player.Dead || player.IsGhost))
                    _resApproaches.Remove(player.Guid);

            var deadAllies = ObjectManager.GetObjectsOfType<WoWPlayer>(false, false)
                .Where(p => p != null && p.IsValid && p.Dead && !p.IsGhost &&
                            memberGuids.Contains(p.Guid) && p.Location.Distance(me.Location) <= 45f)
                .OrderBy(p => p.Location.Distance(me.Location))
                .ToList();

            var active = deadAllies.Select(p => p.Guid).ToHashSet();
            foreach (ulong guid in _resProgress.Keys.Concat(_resPending.Keys).Concat(_resCastRetry.Keys).Distinct().Where(g => !active.Contains(g)).ToList())
            {
                _resProgress.Remove(guid);
                _resPending.Remove(guid);
                _resCastRetry.Remove(guid);
            }
            foreach (var deadAlly in deadAllies)
            {
                if (_resPending.TryGetValue(deadAlly.Guid, out long dispatched))
                {
                    if (now - dispatched < 2000) return true;
                    _resPending.Remove(deadAlly.Guid);
                    _resCastRetry[deadAlly.Guid] = now + 15000;
                    continue;
                }
                if (_resCastRetry.TryGetValue(deadAlly.Guid, out long retry) && now < retry)
                    continue;
                _resApproaches.TryGetValue(deadAlly.Guid, out var attempt);
                if (deadAlly.Distance > 28f || !deadAlly.InLineOfSpellSight)
                {
                    // Exhausted approaches suppress further movement, but the corpse
                    // remains eligible for a direct cast if it comes into range/LoS.
                    if (attempt.Failures >= 3 || now < attempt.RetryUntil)
                        continue;
                    if (!_resProgress.TryGetValue(deadAlly.Guid, out var progress) || deadAlly.Distance < progress.Distance - 1f)
                        _resProgress[deadAlly.Guid] = progress = (deadAlly.Distance, now);
                    var result = Navigator.MoveTo(deadAlly.Location, "Moving to resurrect " + deadAlly.Name);
                    // Path failures and arrival without line of sight count against this
                    // corpse; try the next one instead of retrying it forever.
                    if (result is MoveResult.Failed or MoveResult.PathGenerationFailed or MoveResult.ReachedDestination || now - progress.Progress >= 5000)
                    {
                        int failures = _resApproaches.TryGetValue(deadAlly.Guid, out var previous) ? previous.Failures + 1 : 1;
                        _resApproaches[deadAlly.Guid] = (failures, now + 15000);
                        _resProgress.Remove(deadAlly.Guid);
                        Navigator.Clear();
                        continue;
                    }
                    return true;
                }

                if (me.IsMoving)
                    WoWMovement.MoveStop();

                if (SpellManager.CanCast(resSpell, deadAlly, true, false))
                {
                    Logging.Write("[PartyGrind] Resurrecting {0} with {1}", deadAlly.Name, resSpell);
                    // A failed cast is not success: drop this corpse only when the cast
                    // actually lands, otherwise try the next eligible corpse.
                    if (SpellManager.Cast(resSpell, deadAlly))
                    {
                        _resPending[deadAlly.Guid] = now;
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Safe ranged assist DPS for Healer when all squadmates are healthy and mana >= threshold.
        /// Never walks into melee range.
        /// </summary>
        public static bool TryHealerAssistDps(SquadSettings settings, SquadLeaderState? leader)
        {
            var me = StyxWoW.Me;
            if (me == null || !me.IsAlive || !settings.HealerAssistDps || leader == null)
                return false;

            // Keep a mana reserve for healing: assisting below the reserve is what turned
            // harmless Smite filler into an out-of-mana wipe.
            int assistManaFloor = Math.Max(settings.HealerDpsAboveManaPct, 80);
            if (me.PowerType == WoWPowerType.Mana && me.PowerPercent < assistManaFloor)
                return false;

            var candidates = CollectLiveHealCandidates(leader);
            if (candidates.Any(c => c.HealthPercent < 94.0))
                return false;

            ulong targetGuid = leader.FocusTargetGuid != 0 ? leader.FocusTargetGuid : leader.SecondaryTargetGuid;
            if (targetGuid == 0)
                return false;

            WoWUnit? target = ObjectManager.GetObjectByGuid<WoWUnit>(targetGuid);
            if (target == null || !target.IsValid || target.Dead || !target.Attackable || target.IsFriendly ||
                SquadTankBridge.IsExcludedNexusFrayerUnit(target))
                return false;

            if (target.Distance > 30f || !target.InLineOfSpellSight)
                return false;

            if (me.CurrentTargetGuid != target.Guid)
                target.Target();

            if (!me.IsFacing(target))
                target.Face();

            foreach (string spell in RangedAssistSpells)
            {
                if (SpellManager.HasSpell(spell) && SpellManager.CanCast(spell, target, true, false))
                {
                    if (SpellManager.Spells.TryGetValue(spell, out WoWSpell? info) && info.CastTime > 0 && me.IsMoving)
                        WoWMovement.MoveStop();
                    return SpellManager.Cast(spell, target);
                }
            }

            return false;
        }

        private static List<SquadHealCandidate> CollectLiveHealCandidates(SquadLeaderState? leader)
        {
            var me = StyxWoW.Me;
            var result = new List<SquadHealCandidate>();
            if (me == null)
                return result;

            var seenGuids = new HashSet<ulong>();
            ulong tankGuid = leader?.LeaderGuid ?? 0UL;

            result.Add(new SquadHealCandidate
            {
                Guid = me.Guid,
                Name = me.Name ?? "Me",
                HealthPercent = me.HealthPercent,
                Distance = 0,
                InCombat = me.Combat,
                IsTankLeader = me.Guid == tankGuid || SquadContext.ActiveRole == SquadRole.TankLeader,
                IsSelf = true
            });
            seenGuids.Add(me.Guid);

            foreach (ulong guid in SquadContext.GetKnownMemberGuids())
            {
                if (!seenGuids.Add(guid))
                    continue;

                WoWUnit? unit = ObjectManager.GetObjectByGuid<WoWUnit>(guid);
                if (unit == null || !unit.IsValid || unit.Dead || unit.IsGhost)
                    continue;

                double maxDistance = GetHealCandidateMaxDistance(
                    SquadContext.IsDungeonModeActive && SquadDungeonService.IsInDungeonMap(me));
                double dist = unit.Location.Distance(me.Location);
                if (dist > maxDistance)
                    continue;

                bool isTank = guid == tankGuid || SquadContext.IsMemberRole(guid, SquadRole.TankLeader);
                result.Add(new SquadHealCandidate
                {
                    Guid = guid,
                    Name = unit.Name ?? string.Empty,
                    HealthPercent = unit.HealthPercent,
                    Distance = dist,
                    InCombat = unit.Combat,
                    IsTankLeader = isTank,
                    IsSelf = false
                });
            }

            return result;
        }

        internal static int CountEnemiesTargetingUnit(ulong unitGuid)
        {
            if (unitGuid == 0UL)
                return 0;

            return ObjectManager.CachedUnits.Count(u =>
                u != null && u.IsValid && !u.Dead && u.Combat && u.CurrentTargetGuid == unitGuid);
        }

        internal static int GetAuraStackCount(WoWUnit unit, string auraName)
        {
            if (unit == null || !unit.IsValid || string.IsNullOrEmpty(auraName))
                return 0;

            uint maxStacks = 0u;
            foreach (WoWAura aura in unit.GetAllAuras())
            {
                if (aura != null &&
                    string.Equals(aura.Name, auraName, StringComparison.OrdinalIgnoreCase) &&
                    aura.StackCount > maxStacks)
                {
                    maxStacks = aura.StackCount;
                }
            }
            return (int)maxStacks;
        }

        internal static (string? SpellName, string? BlockedSpell) EvaluateClassHealSpell(
            WoWClass healerClass,
            double hp,
            bool isTank,
            bool inCombat,
            bool emergencyOnly,
            int injured78Count,
            int injured82Count,
            bool hasWeakenedSoul,
            Func<string, bool> hasAuraFromHealer,
            Func<string, bool> hasSpell,
            Func<string, bool> canCastSpell,
            double healerManaPercent = 100.0,
            int tankAttackerCount = 0,
            int serendipityStacks = 0)
        {
            string? blockedSpell = null;
            bool lowMana = healerManaPercent < LowManaSpellSwapPercent;

            bool CanCastHeal(string spellName)
            {
                if (!hasSpell(spellName))
                    return false;
                if (canCastSpell(spellName))
                    return true;

                blockedSpell ??= spellName;
                return false;
            }

            switch (healerClass)
            {
                case WoWClass.Priest:
                    if (inCombat && isTank && hp <= 40.0 &&
                        !hasAuraFromHealer("Guardian Spirit") && CanCastHeal("Guardian Spirit"))
                        return ("Guardian Spirit", null);
                    if (lowMana)
                    {
                        if (hp < 30.0 && CanCastHeal("Flash Heal"))
                            return ("Flash Heal", null);
                        if (inCombat && isTank && hp < 95.0 &&
                            !hasAuraFromHealer("Prayer of Mending") && CanCastHeal("Prayer of Mending"))
                            return ("Prayer of Mending", null);
                        if (hp < (inCombat ? 70.0 : 60.0) && !hasAuraFromHealer("Renew") && CanCastHeal("Renew"))
                            return ("Renew", null);
                        if (hp < (inCombat ? 62.0 : 52.0) && CanCastHeal("Heal"))
                            return ("Heal", blockedSpell);
                        if (hp < (inCombat ? 62.0 : 52.0) && CanCastHeal("Lesser Heal"))
                            return ("Lesser Heal", blockedSpell);
                        break;
                    }
                    double pwsThreshold = isTank ? (tankAttackerCount > 2 ? 95.0 : 85.0) : 50.0;
                    double renewThreshold = isTank && inCombat ? (tankAttackerCount > 2 ? 98.0 : 96.0) : (inCombat ? 88.0 : 78.0);
                    if (hp < 35.0 && CanCastHeal("Flash Heal"))
                        return ("Flash Heal", null);
                    if (hp < 25.0 && CanCastHeal("Greater Heal"))
                        return ("Greater Heal", null);
                    if (inCombat &&
                        hp < pwsThreshold &&
                        !hasWeakenedSoul &&
                        !hasAuraFromHealer("Power Word: Shield") &&
                        CanCastHeal("Power Word: Shield"))
                        return ("Power Word: Shield", null);
                    if (!emergencyOnly && inCombat && isTank && hp < 95.0 &&
                        !hasAuraFromHealer("Prayer of Mending") && CanCastHeal("Prayer of Mending"))
                        return ("Prayer of Mending", null);
                    if (!emergencyOnly && inCombat && isTank && hp >= 35.0 && hp < renewThreshold &&
                        !hasAuraFromHealer("Renew") && CanCastHeal("Renew"))
                        return ("Renew", null);
                    if (!emergencyOnly && serendipityStacks >= 2 && (injured78Count >= 2 || injured82Count >= 3) &&
                        CanCastHeal("Prayer of Healing"))
                        return ("Prayer of Healing", null);
                    if (!emergencyOnly && injured78Count >= 3 && CanCastHeal("Prayer of Healing"))
                        return ("Prayer of Healing", null);
                    if (!emergencyOnly && injured78Count >= 2 && CanCastHeal("Circle of Healing"))
                        return ("Circle of Healing", null);
                    if (hp < (serendipityStacks >= 2 ? 85.0 : (inCombat ? 78.0 : 70.0)) && CanCastHeal("Greater Heal"))
                        return ("Greater Heal", null);
                    if (!emergencyOnly &&
                        hp < renewThreshold &&
                        !hasAuraFromHealer("Renew") &&
                        CanCastHeal("Renew"))
                        return ("Renew", null);
                    if (hp < 55.0 && CanCastHeal("Flash Heal"))
                        return ("Flash Heal", null);
                    if (hp < (inCombat ? 75.0 : 68.0) && CanCastHeal("Heal"))
                        return ("Heal", blockedSpell);
                    if (hp < (inCombat ? 75.0 : 68.0) && CanCastHeal("Lesser Heal"))
                        return ("Lesser Heal", blockedSpell);
                    break;

                case WoWClass.Paladin:
                    if (lowMana)
                    {
                        if (hp < 35.0 && CanCastHeal("Holy Shock"))
                            return ("Holy Shock", null);
                        if (hp < (inCombat ? 70.0 : 55.0) && CanCastHeal("Flash of Light"))
                            return ("Flash of Light", null);
                        break;
                    }
                    if (!emergencyOnly && inCombat && isTank && !hasAuraFromHealer("Beacon of Light") &&
                        CanCastHeal("Beacon of Light"))
                        return ("Beacon of Light", null);
                    if (!emergencyOnly && inCombat && isTank && !hasAuraFromHealer("Sacred Shield") &&
                        CanCastHeal("Sacred Shield"))
                        return ("Sacred Shield", null);
                    if (hp < (inCombat ? 50.0 : 40.0) && CanCastHeal("Holy Shock"))
                        return ("Holy Shock", null);
                    if (hp < (inCombat ? 78.0 : 60.0) && CanCastHeal("Flash of Light"))
                        return ("Flash of Light", null);
                    if (hp < (inCombat ? 55.0 : 45.0) && CanCastHeal("Holy Light"))
                        return ("Holy Light", null);
                    break;

                case WoWClass.Druid:
                    if (lowMana)
                    {
                        if (hp < (inCombat ? 70.0 : 60.0) && !hasAuraFromHealer("Rejuvenation") && CanCastHeal("Rejuvenation"))
                            return ("Rejuvenation", null);
                        if (hp < (inCombat ? 60.0 : 50.0) && CanCastHeal("Nourish"))
                            return ("Nourish", null);
                        if (hp < (inCombat ? 60.0 : 50.0) && CanCastHeal("Healing Touch"))
                            return ("Healing Touch", null);
                        break;
                    }
                    if (!emergencyOnly && injured78Count >= 2 && CanCastHeal("Wild Growth"))
                        return ("Wild Growth", null);
                    if (!emergencyOnly && inCombat && isTank && hp < 92.0 && !hasAuraFromHealer("Lifebloom") &&
                        CanCastHeal("Lifebloom"))
                        return ("Lifebloom", null);
                    if (!emergencyOnly && hp < (inCombat ? 88.0 : 78.0) && !hasAuraFromHealer("Rejuvenation") &&
                        CanCastHeal("Rejuvenation"))
                        return ("Rejuvenation", null);
                    if (hp < (inCombat ? 72.0 : 65.0) && !hasAuraFromHealer("Regrowth") &&
                        CanCastHeal("Regrowth"))
                        return ("Regrowth", null);
                    if (hp < (inCombat ? 75.0 : 68.0) && CanCastHeal("Nourish"))
                        return ("Nourish", null);
                    if (hp < (inCombat ? 72.0 : 65.0) && CanCastHeal("Healing Touch"))
                        return ("Healing Touch", null);
                    break;

                case WoWClass.Shaman:
                    if (lowMana)
                    {
                        if (hp < 35.0 && CanCastHeal("Riptide"))
                            return ("Riptide", null);
                        if (hp < (inCombat ? 68.0 : 58.0) && CanCastHeal("Lesser Healing Wave"))
                            return ("Lesser Healing Wave", null);
                        if (hp < (inCombat ? 58.0 : 48.0) && CanCastHeal("Healing Wave"))
                            return ("Healing Wave", null);
                        break;
                    }
                    if (!emergencyOnly && (inCombat || hp < 85.0) && isTank && !hasAuraFromHealer("Earth Shield") &&
                        CanCastHeal("Earth Shield"))
                        return ("Earth Shield", null);
                    if (!emergencyOnly && injured82Count >= 2 && CanCastHeal("Chain Heal"))
                        return ("Chain Heal", null);
                    if (hp < (inCombat ? 86.0 : 78.0) && CanCastHeal("Riptide"))
                        return ("Riptide", null);
                    if (hp < (inCombat ? 78.0 : 72.0) && CanCastHeal("Lesser Healing Wave"))
                        return ("Lesser Healing Wave", null);
                    if (hp < (inCombat ? 70.0 : 65.0) && CanCastHeal("Healing Wave"))
                        return ("Healing Wave", null);
                    break;
            }

            return (null, blockedSpell);
        }

        private static (string? SpellName, string? BlockedSpell) SelectHealSpellForClass(
            LocalPlayer me,
            WoWUnit target,
            int injured78Count,
            int injured82Count,
            bool emergencyOnly,
            bool inCombat,
            bool checkRange = true)
        {
            bool isTank = SquadContext.IsMemberRole(target.Guid, SquadRole.TankLeader);
            int tankAttackerCount = isTank && inCombat && me.Class == WoWClass.Priest
                ? CountEnemiesTargetingUnit(target.Guid)
                : 0;
            int serendipityStacks = me.Class == WoWClass.Priest ? GetAuraStackCount(me, "Serendipity") : 0;
            return EvaluateClassHealSpell(
                healerClass: me.Class,
                hp: target.HealthPercent,
                isTank: isTank,
                inCombat: inCombat,
                emergencyOnly: emergencyOnly,
                injured78Count: injured78Count,
                injured82Count: injured82Count,
                hasWeakenedSoul: target.HasAura("Weakened Soul") || target.HasAura("Power Word: Shield"),
                hasAuraFromHealer: aura => HasMyAura(me.Guid, target, aura),
                hasSpell: SpellManager.HasSpell,
                canCastSpell: spell => SpellManager.CanCast(spell, target, checkRange, false),
                healerManaPercent: ReadManaPercent(me),
                tankAttackerCount: tankAttackerCount,
                serendipityStacks: serendipityStacks);
        }

        private static bool HasMyAura(ulong myGuid, WoWUnit unit, string auraName)
        {
            foreach (WoWAura aura in unit.GetAllAuras())
            {
                if (aura.CreatorGuid == myGuid &&
                    string.Equals(aura.Name, auraName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
    }
}
