using System;
using System.Collections.Generic;
using System.Linq;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Helpers;
using Styx.Logic.Combat;
using Styx.Logic.Inventory;
using Styx.Logic.Inventory.Frames.LootFrame;
using Styx.Logic.Inventory.Frames.Merchant;
using Styx.Logic.Inventory.Frames.Trade;
using Styx.Logic.Pathing;
using Styx.PartyGrind;
using Styx.PartyGrind.IPC;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;

namespace CopilotBuddy.Bots.PartyGrind.Logic
{
    /// <summary>
    /// Pure snapshot of a consumable item candidate in bags for unit-testable trade selection.
    /// </summary>
    public sealed class TradableConsumableCandidate
    {
        public uint Entry { get; init; }
        public string Name { get; init; } = string.Empty;
        public int RequiredLevel { get; init; }
        public int StackCount { get; init; }
        public bool IsSoulbound { get; init; }
        public bool IsFood { get; init; }
        public bool IsDrink { get; init; }
        public bool IsHealthstone { get; init; }
    }

    public readonly struct DungeonItemRecipe
    {
        public DungeonItemRecipe(uint componentA, uint componentB, uint resultEntry, uint? dungeonId = null)
        {
            ComponentA = componentA;
            ComponentB = componentB;
            ResultEntry = resultEntry;
            DungeonId = dungeonId;
        }

        public uint ComponentA { get; }
        public uint ComponentB { get; }
        public uint ResultEntry { get; }
        public uint? DungeonId { get; }
    }

    public readonly struct ConsumableNeedEvaluation
    {
        public bool WantsFood { get; init; }
        public bool WantsDrink { get; init; }
        public bool WantsHealthstone { get; init; }
    }

    /// <summary>
    /// Handles Mage food/water/refreshment conjuring & trading, Ritual of Refreshment tables,
    /// Warlock Healthstones/Soulwell/Soulstone, and secure TradeFrame arbitration.
    /// </summary>
    public sealed class SquadProvisioningService
    {
        public const uint RefreshmentTableObjectEntry = 186812U;
        public const uint RefreshmentTableRank2ObjectEntry = 193061U;
        public const uint SoulwellObjectEntry = 181621U;

        public static bool IsRefreshmentTableObjectEntry(uint entry) =>
            entry == RefreshmentTableObjectEntry || entry == RefreshmentTableRank2ObjectEntry;

        public static bool CanMemberUseRefreshmentTable(uint tableEntry, int memberLevel)
        {
            if (!IsRefreshmentTableObjectEntry(tableEntry))
                return false;
            return tableEntry == RefreshmentTableRank2ObjectEntry
                ? memberLevel >= 80
                : memberLevel >= 65;
        }
        public const uint ArcanePowderItemEntry = 17020U;
        public const int RitualTableTargetMinCount = 41;
        private const uint SoulShardItemEntry = 6265U;
        private const long SoulwellSetupWindowMs = 12000L;
        private const long RefreshmentTableSetupWindowMs = 12000L;
        private const long RitualInteractWaitWindowMs = 2000L;
        private const long RitualAssistHoldWindowMs = 10000L;
        private const long TableInteractCooldownMs = 1200L;
        private const long SoulwellInteractCooldownMs = 1000L;
        private const int MaxTableClicksPerObject = 5;
        private const int MaxSoulwellClicksPerObject = 3;
        private const long DungeonItemCraftCooldownMs = 1500L;
        private const uint ItemFlagSoulbound = 0x1U;

        internal static readonly DungeonItemRecipe[] DungeonConsolidationRecipes =
        {
            // Uldaman: Gni'kiv Medallion (7740) + The Shaft of Tsol (7741) -> Staff of Prehistoria (7733)
            new DungeonItemRecipe(7740U, 7741U, 7733U, 22U)
        };

        private static readonly (int Rank, int CasterLevel, int ItemReqLevel)[] ConjureWaterRanks =
        {
            (1, 4, 1), (2, 10, 5), (3, 20, 15), (4, 30, 25),
            (5, 40, 35), (6, 50, 45), (7, 60, 55), (8, 65, 60), (9, 70, 65)
        };

        private static readonly (int Rank, int CasterLevel, int ItemReqLevel)[] ConjureFoodRanks =
        {
            (1, 6, 1), (2, 12, 5), (3, 22, 15), (4, 32, 25),
            (5, 42, 35), (6, 52, 45), (7, 62, 55), (8, 68, 65)
        };

        private static readonly (int Rank, int CasterLevel, int ItemReqLevel)[] CreateHealthstoneRanks =
        {
            (1, 10, 10), (2, 22, 22), (3, 34, 34), (4, 46, 46), (5, 58, 58), (6, 68, 68)
        };

        internal const float MaxDungeonTransferDistance = 45f;
        private readonly Dictionary<string, long> _cooldownUntilUtcMs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private string _activeTradeTarget = string.Empty;
        private bool _activeTradeIsDungeonItemTransfer;
        private long _tradeStartedUtcMs;
        private long _lastTradeOfferRetryUtcMs;
        private bool _tradeItemsPlaced;
        private bool _tradeCompletionPending;
        private readonly List<(int Slot, uint Entry, int Count)> _offeredItems = new();
        private ulong _assistedRitualGuid;
        private byte _assistedRitualProgress;
        private int _assistedRitualInteractCount;
        private long _ritualInteractWaitUntilUtcMs;
        private long _assistedRitualUntilUtcMs;
        private long _soulwellStartedUtcMs;
        private long _soulwellPendingUntilUtcMs;
        private long _refreshmentStartedUtcMs;
        private long _refreshmentPendingUntilUtcMs;
        private long _nextTableInteractUtcMs;
        private long _nextSoulwellInteractUtcMs;
        private long _nextSoulwellCheckUtcMs;
        private long _lastDungeonCraftAttemptUtcMs;
        private readonly Dictionary<ulong, int> _tableInteractCounts = new();
        private readonly Dictionary<ulong, int> _soulwellInteractCounts = new();

        public bool IsTradeBusy => !string.IsNullOrEmpty(_activeTradeTarget) || TradeFrame.Instance.IsVisible;

        internal bool IsRitualOrTableBusy(long now)
        {
            if (now < _ritualInteractWaitUntilUtcMs || now < _nextTableInteractUtcMs || now < _nextSoulwellInteractUtcMs)
                return true;

            if (now < _assistedRitualUntilUtcMs && _assistedRitualGuid != 0)
            {
                var me = StyxWoW.Me;
                if (me != null && ObjectManager.GetObjectsOfType<WoWGameObject>(false, false)
                    .Any(g => g != null && g.IsValid && g.Guid == _assistedRitualGuid && g.Location.Distance(me.Location) <= 25f))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool ShouldPreferRitualOfRefreshment(
            bool useRitualTablesWhenAvailable,
            int mageLevel,
            bool hasRitualSpell,
            bool hasArcanePowder,
            int otherNeedingMemberCount,
            bool isInsideDungeon = true,
            bool mageNeedsFoodOrDrink = true)
        {
            int totalNeedingCount = otherNeedingMemberCount + (mageNeedsFoodOrDrink ? 1 : 0);
            return isInsideDungeon &&
                   useRitualTablesWhenAvailable &&
                   mageLevel >= 70 &&
                   hasRitualSpell &&
                   hasArcanePowder &&
                   otherNeedingMemberCount >= 1 &&
                   totalNeedingCount >= 2;
        }

        internal static bool ShouldSuppressSelfConjureForRitual(
            bool useRitualTablesWhenAvailable,
            bool preferRitual,
            bool canCastRitual,
            bool ritualPending,
            bool tableNearby,
            long startedUtcMs,
            long nowUtcMs)
        {
            if (!useRitualTablesWhenAvailable)
                return false;
            if (ritualPending || tableNearby)
                return true;
            if (startedUtcMs > 0 && nowUtcMs >= startedUtcMs && nowUtcMs - startedUtcMs < 20000L)
                return true;
            return preferRitual && canCastRitual;
        }

        public static bool ShouldTakeFromRefreshmentTable(
            int foodCount,
            int drinkCount,
            bool usesMana,
            int freeBagSlots,
            int minTargetCount = RitualTableTargetMinCount)
        {
            if (freeBagSlots < 2)
                return false;

            return foodCount < minTargetCount || (usesMana && drinkCount < minTargetCount);
        }

        internal static bool IsTradeTargetReady(SquadMemberSummary? target) => target?.IsMounted != true;

        internal static IEnumerable<DungeonItemRecipe> GetActiveDungeonRecipes(uint activeDungeonId)
        {
            foreach (var recipe in DungeonConsolidationRecipes)
            {
                if (!recipe.DungeonId.HasValue || (activeDungeonId != 0U && recipe.DungeonId.Value == activeDungeonId))
                    yield return recipe;
            }
        }

        private static bool CarrierMustSelfCraftRecipe(
            DungeonItemRecipe recipe,
            IReadOnlyCollection<uint>? carrierTradableItems,
            IReadOnlyCollection<uint>? carrierHeldItems)
        {
            if (carrierHeldItems == null ||
                !carrierHeldItems.Contains(recipe.ComponentA) ||
                !carrierHeldItems.Contains(recipe.ComponentB))
            {
                return false;
            }

            return carrierTradableItems == null ||
                   !carrierTradableItems.Contains(recipe.ComponentA) ||
                   !carrierTradableItems.Contains(recipe.ComponentB);
        }

        internal static List<uint> GetNeededDungeonTransferEntries(
            IReadOnlyCollection<uint>? carrierTradableItems,
            IReadOnlyCollection<uint>? receiverHeldItems,
            uint activeDungeonId,
            IReadOnlyCollection<uint>? carrierHeldItems = null)
        {
            var result = new List<uint>();
            if (carrierTradableItems == null || carrierTradableItems.Count == 0)
                return result;

            foreach (var recipe in GetActiveDungeonRecipes(activeDungeonId))
            {
                if (receiverHeldItems != null && receiverHeldItems.Contains(recipe.ResultEntry))
                    continue;
                if (CarrierMustSelfCraftRecipe(recipe, carrierTradableItems, carrierHeldItems))
                    continue;

                foreach (uint component in new[] { recipe.ComponentA, recipe.ComponentB })
                {
                    if (carrierTradableItems.Contains(component) &&
                        (receiverHeldItems == null || !receiverHeldItems.Contains(component)) &&
                        !result.Contains(component))
                    {
                        result.Add(component);
                    }
                }
            }

            return result;
        }

        internal static uint? SelectDungeonRecipeCraftComponent(
            IReadOnlyCollection<uint>? localHeldItems,
            IReadOnlyCollection<uint>? localTradableItems,
            uint activeDungeonId,
            bool isDesignatedReceiver,
            bool hasOtherEligibleTankReceiver)
        {
            if (localHeldItems == null || localHeldItems.Count == 0)
                return null;

            foreach (var recipe in GetActiveDungeonRecipes(activeDungeonId))
            {
                if (localHeldItems.Contains(recipe.ResultEntry))
                    continue;
                if (!localHeldItems.Contains(recipe.ComponentA) || !localHeldItems.Contains(recipe.ComponentB))
                    continue;

                if (isDesignatedReceiver || !hasOtherEligibleTankReceiver || CarrierMustSelfCraftRecipe(recipe, localTradableItems, localHeldItems))
                    return recipe.ComponentA;
            }

            return null;
        }

        internal static void CaptureDungeonItemTelemetry(
            LocalPlayer? me,
            uint activeDungeonId,
            out List<uint> heldItems,
            out List<uint> tradableItems)
        {
            heldItems = new List<uint>();
            tradableItems = new List<uint>();
            if (me == null)
                return;

            var relevantEntries = new HashSet<uint>();
            var tradableComponents = new HashSet<uint>();
            foreach (var recipe in GetActiveDungeonRecipes(activeDungeonId))
            {
                relevantEntries.Add(recipe.ComponentA);
                relevantEntries.Add(recipe.ComponentB);
                relevantEntries.Add(recipe.ResultEntry);
                tradableComponents.Add(recipe.ComponentA);
                tradableComponents.Add(recipe.ComponentB);
            }

            if (relevantEntries.Count == 0)
                return;

            foreach (var item in me.BagItems)
            {
                if (item == null || !item.IsValid || item.StackCount == 0 || !relevantEntries.Contains(item.Entry))
                    continue;

                if (!heldItems.Contains(item.Entry))
                    heldItems.Add(item.Entry);

                bool isSoulbound = (item.Flags & ItemFlagSoulbound) != 0;
                if (!isSoulbound && tradableComponents.Contains(item.Entry) && !tradableItems.Contains(item.Entry))
                    tradableItems.Add(item.Entry);
            }
        }

        public bool TryCraftDungeonConsolidationItems(SquadSettings settings, SquadLeaderState? leader)
        {
            var me = StyxWoW.Me;
            if (me == null || me.Combat || me.Dead || me.IsGhost || me.Mounted ||
                me.IsCasting || me.ChanneledCastingSpellId != 0 ||
                TradeFrame.Instance.IsVisible || MerchantFrame.Instance.IsVisible)
                return false;

            if (!SquadContext.IsDungeonModeActive || !SquadDungeonService.IsInDungeonMap(me))
                return false;

            long now = Environment.TickCount64;
            if (now - _lastDungeonCraftAttemptUtcMs < DungeonItemCraftCooldownMs)
                return false;

            uint activeDungeonId = leader != null && leader.ActiveDungeonId != 0U
                ? leader.ActiveDungeonId
                : (global::Bots.DungeonBuddy.DungeonManager.CurrentDungeon?.DungeonId ?? 0U);
            CaptureDungeonItemTelemetry(me, activeDungeonId, out var heldItems, out var tradableItems);

            ulong effectiveTankGuid = leader?.EffectiveTankGuid ?? 0UL;
            bool isDesignatedReceiver = PartyGrindBot.IsDesignatedDungeonChestLooter(
                SquadContext.ResolveBotMode(leader, settings),
                isInsideDungeonMap: true,
                settings.Role,
                me.Guid,
                effectiveTankGuid);

            var tankReceiver = leader?.Members?.FirstOrDefault(m =>
                m.IsConnected && !m.IsDead && !m.IsGhost && m.MapId == me.MapId &&
                me.Location.Distance(new WoWPoint(m.X, m.Y, m.Z)) <= MaxDungeonTransferDistance &&
                !IsOnCooldown(m.CharacterName, isDungeonTransfer: true) &&
                (effectiveTankGuid != 0UL ? m.Guid == effectiveTankGuid : m.Role == SquadRole.TankLeader) &&
                m.Guid != me.Guid);
            bool hasOtherEligibleTankReceiver = tankReceiver != null &&
                GetNeededDungeonTransferEntries(tradableItems, tankReceiver.HeldDungeonItems, activeDungeonId, heldItems).Count > 0 &&
                HasRequiredTankReceiverBagSpace(tankReceiver.HeldDungeonItems, tankReceiver.FreeBagSlots, tradableItems, activeDungeonId, heldItems);

            uint? componentEntry = SelectDungeonRecipeCraftComponent(
                heldItems, tradableItems, activeDungeonId, isDesignatedReceiver, hasOtherEligibleTankReceiver);
            if (!componentEntry.HasValue)
                return false;

            WoWItem? component = me.BagItems.FirstOrDefault(i =>
                i != null && i.IsValid && i.Entry == componentEntry.Value && i.StackCount > 0);
            if (component == null)
                return false;

            if (me.IsMoving)
                WoWMovement.MoveStop();

            _lastDungeonCraftAttemptUtcMs = now;
            SquadPartySyncService.LogAction("Dungeon craft: combining " + (component.Name ?? componentEntry.Value.ToString()));
            component.UseContainerItem();
            return true;
        }

        internal static bool HasRequiredTankReceiverBagSpace(
            IReadOnlyCollection<uint>? receiverHeldItems,
            int receiverFreeBagSlots,
            IReadOnlyCollection<uint>? carrierTradableItems,
            uint activeDungeonId,
            IReadOnlyCollection<uint>? carrierHeldItems = null)
        {
            int missing = CountTotalMissingRecipeSlotsForReceiver(receiverHeldItems, carrierTradableItems, activeDungeonId, carrierHeldItems);
            return missing == 0 || receiverFreeBagSlots >= missing;
        }

        internal static int CountTotalMissingRecipeSlotsForReceiver(
            IReadOnlyCollection<uint>? receiverHeldItems,
            IReadOnlyCollection<uint>? carrierTradableItems,
            uint activeDungeonId,
            IReadOnlyCollection<uint>? carrierHeldItems = null)
        {
            if (carrierTradableItems == null || carrierTradableItems.Count == 0)
                return 0;

            var missingTotal = new HashSet<uint>();
            foreach (var recipe in GetActiveDungeonRecipes(activeDungeonId))
            {
                if (receiverHeldItems != null && receiverHeldItems.Contains(recipe.ResultEntry))
                    continue;
                if (CarrierMustSelfCraftRecipe(recipe, carrierTradableItems, carrierHeldItems))
                    continue;
                bool carrierHasComponent = carrierTradableItems.Contains(recipe.ComponentA) ||
                                           carrierTradableItems.Contains(recipe.ComponentB);
                if (!carrierHasComponent)
                    continue;

                if (receiverHeldItems == null || !receiverHeldItems.Contains(recipe.ComponentA))
                    missingTotal.Add(recipe.ComponentA);
                if (receiverHeldItems == null || !receiverHeldItems.Contains(recipe.ComponentB))
                    missingTotal.Add(recipe.ComponentB);
            }
            return missingTotal.Count;
        }

        private static List<WoWItem> GetNeededDungeonItemsToTrade(
            LocalPlayer me,
            SquadMemberSummary? targetSummary,
            uint activeDungeonId)
        {
            if (targetSummary == null)
                return new List<WoWItem>();

            CaptureDungeonItemTelemetry(me, activeDungeonId, out var localHeld, out var localTradable);
            var neededEntries = GetNeededDungeonTransferEntries(localTradable, targetSummary.HeldDungeonItems, activeDungeonId, localHeld);
            if (neededEntries.Count == 0)
                return new List<WoWItem>();

            var items = new List<WoWItem>(neededEntries.Count);
            foreach (uint entry in neededEntries)
            {
                WoWItem? bagItem = me.BagItems.FirstOrDefault(i =>
                    i != null && i.IsValid && i.Entry == entry &&
                    IsTradableStack((i.Flags & ItemFlagSoulbound) != 0, i.StackCount));
                if (bagItem != null)
                    items.Add(bagItem);
            }
            return items;
        }

        private static bool IsActiveDungeonTransferAssignment(
            LocalPlayer me,
            SquadLeaderState? leader,
            string expectedTradeTarget)
        {
            return leader != null &&
                   leader.IsDungeonItemTransferAssignment &&
                   TradeFrame.IsPartnerAuthorized(me.Name, leader.ActiveProvisionerName) &&
                   TradeFrame.IsPartnerAuthorized(leader.ActiveTradeTargetName, expectedTradeTarget);
        }

        private bool RunDungeonItemTransferTick(
            LocalPlayer me,
            SquadLeaderState leader,
            long now)
        {
            if (!leader.IsDungeonItemTransferAssignment)
                return false;

            var members = leader.Members ?? new List<SquadMemberSummary>();
            string targetName = leader.ActiveTradeTargetName;
            if (string.IsNullOrEmpty(targetName) || IsOnCooldown(targetName, isDungeonTransfer: true))
                return false;

            var targetSummary = members.FirstOrDefault(m =>
                string.Equals(m.CharacterName, targetName, StringComparison.OrdinalIgnoreCase));
            var neededItems = GetNeededDungeonItemsToTrade(me, targetSummary, leader.ActiveDungeonId);
            if (neededItems.Count == 0 || targetSummary == null ||
                !HasRequiredTankReceiverBagSpace(
                    targetSummary.HeldDungeonItems,
                    targetSummary.FreeBagSlots,
                    neededItems.Select(i => i.Entry).ToList(),
                    leader.ActiveDungeonId))
                return false;

            return InitiateTradeWithMember(me, targetSummary, now, isDungeonItemTransfer: true);
        }

        /// <summary>
        /// Evaluates what consumables the local player needs based on stacks, mana class, and bag space.
        /// </summary>
        public static ConsumableNeedEvaluation EvaluateConsumableNeeds(
            bool inCombat,
            int freeNormalBagSlots,
            int foodCount,
            int drinkCount,
            bool usesMana,
            bool hasHealthstone,
            bool squadHasWarlock,
            SquadSettings settings)
        {
            if (inCombat || freeNormalBagSlots < 2)
            {
                return default;
            }

            return new ConsumableNeedEvaluation
            {
                WantsFood = foodCount < settings.MinMemberFoodStack,
                WantsDrink = usesMana && drinkCount < settings.MinMemberDrinkStack,
                WantsHealthstone = squadHasWarlock && !hasHealthstone
            };
        }

        /// <summary>
        /// Selects the best non-soulbound bag item that satisfies <c>RequiredLevel &lt;= receiverLevel</c>.
        /// </summary>
        public static TradableConsumableCandidate? SelectBestTradableItem(
            IEnumerable<TradableConsumableCandidate> bagItems,
            int receiverLevel,
            bool wantFood,
            bool wantDrink,
            bool wantHealthstone)
        {
            if (bagItems == null)
                return null;

            return bagItems
                .Where(i => IsTradableStack(i.IsSoulbound, i.StackCount) && i.RequiredLevel <= receiverLevel)
                .Where(i =>
                    (wantFood && i.IsFood) ||
                    (wantDrink && i.IsDrink) ||
                    (wantHealthstone && i.IsHealthstone))
                .OrderByDescending(i => i.RequiredLevel)
                .ThenByDescending(i => i.StackCount)
                .FirstOrDefault();
        }

        /// <summary>
        /// Collects each learned spell record (ID plus rank metadata) for a base spell name.
        /// Uses the individual spell book entries so duplicate names and every learned rank
        /// are preserved, rather than the name-deduplicated SpellManager dictionary.
        /// </summary>
        private static List<(int Rank, int SpellId)> GetKnownRankSpells(string baseSpellName)
        {
            var known = new List<(int Rank, int SpellId)>();
            var me = StyxWoW.Me;
            if (me == null)
                return known;

            foreach (var spell in me.KnownSpells)
            {
                if (spell == null || !string.Equals(spell.Name, baseSpellName, StringComparison.OrdinalIgnoreCase))
                    continue;

                string rankText = spell.Rank ?? string.Empty;
                int space = rankText.LastIndexOf(' ');
                string digits = space >= 0 ? rankText.Substring(space + 1) : rankText;
                if (int.TryParse(digits.Trim(), out int rank))
                    known.Add((rank, spell.Id));
            }
            return known;
        }

        /// <summary>
        /// Selects the highest WotLK rank for Conjure Water / Conjure Food / Create Healthstone
        /// whose created item RequiredLevel &lt;= <paramref name="receiverLevel"/>.
        /// When supplied, <paramref name="knownRankSpells"/> restricts candidates to ranks
        /// the provider actually knows (learned spell ID plus rank metadata).
        /// </summary>
        public static int? SelectBestConjureRank(
            bool isWater,
            int receiverLevel,
            int casterLevel,
            IReadOnlyList<(int Rank, int SpellId)>? knownRankSpells = null)
        {
            var table = isWater ? ConjureWaterRanks : ConjureFoodRanks;
            int? best = null;
            foreach (var row in table)
            {
                if (knownRankSpells != null && !knownRankSpells.Any(k => k.Rank == row.Rank))
                    continue;
                if (casterLevel >= row.CasterLevel && receiverLevel >= row.ItemReqLevel)
                    best = row.Rank;
            }
            return best;
        }

        public static int? SelectBestHealthstoneRank(
            int receiverLevel,
            int casterLevel,
            IReadOnlyList<(int Rank, int SpellId)>? knownRankSpells = null)
        {
            int? best = null;
            foreach (var row in CreateHealthstoneRanks)
            {
                if (knownRankSpells != null && !knownRankSpells.Any(k => k.Rank == row.Rank))
                    continue;
                if (casterLevel >= row.CasterLevel && receiverLevel >= row.ItemReqLevel)
                    best = row.Rank;
            }
            return best;
        }

        public static bool IsHealthstoneName(string? name)
        {
            return !string.IsNullOrEmpty(name) &&
                   name.Contains("Healthstone", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsSoulstoneName(string? name)
        {
            return !string.IsNullOrEmpty(name) &&
                   name.Contains("Soulstone", StringComparison.OrdinalIgnoreCase);
        }

        public static int CountFoodInBags()
        {
            var me = StyxWoW.Me;
            if (me == null) return 0;
            int minReq = me.Level;
            return Consumable.GetFood()
                .Where(i => i != null && i.IsValid && i.RequiredLevel <= minReq)
                .Sum(i => (int)i.StackCount);
        }

        public static int CountDrinksInBags()
        {
            var me = StyxWoW.Me;
            if (me == null) return 0;
            int minReq = me.Level;
            return Consumable.GetDrinks()
                .Where(i => i != null && i.IsValid && i.RequiredLevel <= minReq)
                .Sum(i => (int)i.StackCount);
        }

        public static bool HasHealthstoneInBags()
        {
            var me = StyxWoW.Me;
            if (me == null) return false;
            return me.BagItems.Any(i => i != null && i.IsValid && IsHealthstoneName(i.Name));
        }

        private static bool HasSoulShard(IEnumerable<WoWItem> bagItems) =>
            bagItems.Any(i => i != null && i.IsValid && i.Entry == SoulShardItemEntry && i.StackCount > 0);

        private static bool IsTradableStack(bool isSoulbound, long count) => !isSoulbound && count > 0;

        public static int? GetHealthstoneMinReceiverLevel(
            int casterLevel,
            bool canCreate,
            IReadOnlyList<(int Rank, int SpellId)> knownRanks,
            int? readyStoneMinLevel)
        {
            int? minLevel = readyStoneMinLevel;
            if (canCreate)
            {
                foreach (var row in CreateHealthstoneRanks)
                {
                    if (casterLevel >= row.CasterLevel && knownRanks.Any(k => k.Rank == row.Rank) &&
                        (!minLevel.HasValue || row.ItemReqLevel < minLevel.Value))
                        minLevel = row.ItemReqLevel;
                }
            }
            return minLevel;
        }

        internal static int? GetHealthstoneMinReceiverLevel(LocalPlayer me)
        {
            var bagItems = me.BagItems;
            int? readyStoneMinLevel = bagItems.Where(i => i != null && i.IsValid &&
                    IsTradableStack((i.Flags & ItemFlagSoulbound) != 0, i.StackCount) && IsHealthstoneName(i.Name))
                .Select(i => (int?)i.RequiredLevel).Min();
            bool canCreate = HasSoulShard(bagItems) && me.FreeNormalBagSlots > 0;
            IReadOnlyList<(int Rank, int SpellId)> knownRanks = canCreate
                ? GetKnownRankSpells("Create Healthstone")
                : Array.Empty<(int, int)>();
            return GetHealthstoneMinReceiverLevel(me.Level, canCreate, knownRanks, readyStoneMinLevel);
        }

        internal bool IsSoulwellPending(long now)
        {
            UpdatePendingRitualWindow(StyxWoW.Me, now, entry => entry == SoulwellObjectEntry, _soulwellStartedUtcMs, ref _soulwellPendingUntilUtcMs);
            return now < _soulwellPendingUntilUtcMs;
        }

        internal bool IsRefreshmentRitualPending(long now)
        {
            UpdatePendingRitualWindow(StyxWoW.Me, now, IsRefreshmentTableObjectEntry, _refreshmentStartedUtcMs, ref _refreshmentPendingUntilUtcMs);
            return now < _refreshmentPendingUntilUtcMs;
        }

        private static bool HasArcanePowder(LocalPlayer me) =>
            me.BagItems.Any(i => i != null && i.IsValid && i.Entry == ArcanePowderItemEntry && i.StackCount > 0);

        internal static bool CanMageCastRefreshmentRitual(LocalPlayer me, SquadSettings settings) =>
            me.Class == WoWClass.Mage &&
            settings.EnableMageProvisioning &&
            settings.UseRitualTablesWhenAvailable &&
            me.Level >= 70 &&
            SpellManager.HasSpell("Ritual of Refreshment") &&
            HasArcanePowder(me);

        private static int CountOtherFoodOrDrinkNeeders(LocalPlayer me, SquadLeaderState? leader)
        {
            if (leader?.Members == null)
                return 0;

            return leader.Members.Count(m =>
                m.IsConnected && !m.IsDead && !m.IsGhost && m.MapId == me.MapId &&
                !string.Equals(m.CharacterName, me.Name, StringComparison.OrdinalIgnoreCase) &&
                (m.WantsFood || m.WantsDrink));
        }

        private static bool HasUsableNearbyRefreshmentTable(
            LocalPlayer me,
            IReadOnlyDictionary<ulong, int>? tableInteractCounts)
        {
            bool usesMana = me.PowerType == WoWPowerType.Mana || me.Class == WoWClass.Druid;
            if (!ShouldTakeFromRefreshmentTable(CountFoodInBags(), CountDrinksInBags(), usesMana, (int)me.FreeNormalBagSlots))
                return false;

            return ObjectManager.GetObjectsOfType<WoWGameObject>(false, false)
                .Any(g => g != null && g.IsValid && CanMemberUseRefreshmentTable(g.Entry, me.Level) &&
                          g.Location.Distance(me.Location) <= 25f &&
                          (tableInteractCounts == null ||
                           !tableInteractCounts.TryGetValue(g.Guid, out int clicks) ||
                           clicks < MaxTableClicksPerObject));
        }

        private static bool DoesMageNeedFoodOrDrink(LocalPlayer me, SquadSettings settings)
        {
            bool usesMana = me.PowerType == WoWPowerType.Mana;
            return CountFoodInBags() < settings.MinMemberFoodStack ||
                   (usesMana && CountDrinksInBags() < settings.MinMemberDrinkStack);
        }

        private static bool IsRefreshmentRitualPreferredForMage(LocalPlayer me, SquadSettings settings, SquadLeaderState? leader) =>
            ShouldPreferRitualOfRefreshment(
                settings.UseRitualTablesWhenAvailable,
                me.Level,
                SpellManager.HasSpell("Ritual of Refreshment"),
                HasArcanePowder(me),
                CountOtherFoodOrDrinkNeeders(me, leader),
                SquadDungeonService.IsInDungeonMap(me),
                DoesMageNeedFoodOrDrink(me, settings));

        private static void UpdatePendingRitualWindow(
            LocalPlayer? me,
            long now,
            Func<uint, bool> isSpawnedObject,
            long startedUtcMs,
            ref long pendingUntilUtcMs)
        {
            if (now >= pendingUntilUtcMs)
                return;

            if (me == null || !StyxWoW.IsInWorld)
                return;

            var nearby = ObjectManager.GetObjectsOfType<WoWGameObject>(false, false)
                .Where(g => g != null && g.IsValid && g.Location.Distance(me.Location) <= 25f)
                .ToList();
            if (nearby.Any(g => isSpawnedObject(g.Entry) && g.CreatedByGuid == me.Guid))
            {
                pendingUntilUtcMs = 0;
                return;
            }

            if (startedUtcMs > 0 && now - startedUtcMs >= 2000L &&
                !me.IsCasting && me.ChanneledCastingSpellId == 0 &&
                !nearby.Any(g => g.SubType == WoWGameObjectType.Ritual && g.CreatedByGuid == me.Guid))
            {
                pendingUntilUtcMs = 0;
            }
        }

        public static bool TryConjureForSelf(SquadSettings settings) =>
            TryConjureForSelf(settings, null, 0L, false, 0L, null);

        public static bool TryConjureForSelf(SquadSettings settings, SquadLeaderState? leader) =>
            TryConjureForSelf(settings, leader, 0L, false, 0L, null);

        private static bool TryConjureForSelf(
            SquadSettings settings,
            SquadLeaderState? leader,
            long nowUtcMs,
            bool ritualPending,
            long ritualStartedUtcMs,
            IReadOnlyDictionary<ulong, int>? tableInteractCounts)
        {
            var me = StyxWoW.Me;
            if (me == null || me.Class != WoWClass.Mage || !settings.EnableMageProvisioning ||
                me.Combat || me.Dead || me.IsCasting || me.ChanneledCastingSpellId != 0)
                return false;

            bool preferRitual = IsRefreshmentRitualPreferredForMage(me, settings, leader);
            bool canCastRitual = SpellManager.CanCast("Ritual of Refreshment", me, false, false);
            bool tableNearby = settings.UseRitualTablesWhenAvailable && HasUsableNearbyRefreshmentTable(me, tableInteractCounts);
            if (ShouldSuppressSelfConjureForRitual(
                    settings.UseRitualTablesWhenAvailable,
                    preferRitual,
                    canCastRitual,
                    ritualPending,
                    tableNearby,
                    ritualStartedUtcMs,
                    nowUtcMs))
                return false;

            bool usesMana = me.PowerType == WoWPowerType.Mana;
            bool needFood = CountFoodInBags() < settings.MinMemberFoodStack;
            bool needDrink = usesMana && CountDrinksInBags() < settings.MinMemberDrinkStack;
            if (!needFood && !needDrink)
                return false;

            if (me.FreeNormalBagSlots == 0)
                return false;

            if (me.Level >= 75 && CanUseRefreshment(me.Level) && SpellManager.CanCast("Conjure Refreshment", me, false, false))
            {
                if (me.IsMoving) WoWMovement.MoveStop();
                SquadPartySyncService.LogAction("Provision: conjuring refreshment for self");
                return SpellManager.Cast("Conjure Refreshment", me);
            }

            var foodKnown = GetKnownRankSpells("Conjure Food");
            int? foodRank = needFood ? SelectBestConjureRank(isWater: false, me.Level, me.Level, foodKnown) : null;
            var waterKnown = GetKnownRankSpells("Conjure Water");
            int? waterRank = needDrink ? SelectBestConjureRank(isWater: true, me.Level, me.Level, waterKnown) : null;

            bool isWater;
            int rank;
            if (foodRank != null)
            {
                isWater = false;
                rank = foodRank.Value;
            }
            else if (waterRank != null)
            {
                isWater = true;
                rank = waterRank.Value;
            }
            else
            {
                SquadPartySyncService.LogAction("Conjure: no known rank for self");
                return false;
            }

            string baseName = isWater ? "Conjure Water" : "Conjure Food";
            var known = isWater ? waterKnown : foodKnown;
            int spellId = known.First(r => r.Rank == rank).SpellId;
            var selectedSpell = me.KnownSpells.FirstOrDefault(s => s.Id == spellId);
            if (selectedSpell == null || !SpellManager.CanCast(selectedSpell, me, false, false))
                return false;
            if (me.FreeNormalBagSlots == 0)
                return false;

            if (me.IsMoving) WoWMovement.MoveStop();
            SquadPartySyncService.LogAction("Provision: conjuring for self");
            WoWSpell? conjureSpell = WoWSpell.FromId(spellId);
            string castName = !string.IsNullOrEmpty(conjureSpell?.Name)
                ? conjureSpell!.Name
                : $"{baseName}(Rank {rank})";
            Lua.DoString($"CastSpellByName('{castName}')");
            return true;
        }

        private static string BuildTradeCooldownKey(string targetName, bool isDungeonTransfer)
        {
            string trimmed = targetName.Trim();
            return isDungeonTransfer ? "dungeon:" + trimmed : trimmed;
        }

        private void OnTradeCancelledOrTimeout(string targetName, int cooldownSeconds)
        {
            if (!TradeFrame.IsPartnerAuthorized(targetName, _activeTradeTarget)) return;
            if (!string.IsNullOrWhiteSpace(targetName))
            {
                long until = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Math.Max(1, cooldownSeconds) * 1000L;
                _cooldownUntilUtcMs[BuildTradeCooldownKey(targetName, _activeTradeIsDungeonItemTransfer)] = until;
            }
            ResetActiveTradeState();
        }

        public void Stop()
        {
            _soulwellStartedUtcMs = 0;
            _soulwellPendingUntilUtcMs = 0;
            _refreshmentStartedUtcMs = 0;
            _refreshmentPendingUntilUtcMs = 0;
            _assistedRitualGuid = 0;
            _assistedRitualProgress = 0;
            _assistedRitualInteractCount = 0;
            _ritualInteractWaitUntilUtcMs = 0;
            _assistedRitualUntilUtcMs = 0;
            _nextTableInteractUtcMs = 0;
            _nextSoulwellInteractUtcMs = 0;
            _nextSoulwellCheckUtcMs = 0;
            _tableInteractCounts.Clear();
            _soulwellInteractCounts.Clear();
            if (!string.IsNullOrEmpty(_activeTradeTarget) && (!TradeFrame.Instance.IsVisible ||
                TradeFrame.IsPartnerAuthorized(TradeFrame.Instance.PartnerName, _activeTradeTarget)))
                TradeFrame.Instance.CancelTrade();
            ResetActiveTradeState();
        }


        /// <summary>
        /// Verifies the entire outgoing offer against the provisioning plan: no gold,
        /// no untracked or extra items, and every planned consumable in its slot.
        /// </summary>
        private bool IsExactPlayerOffer()
        {
            if (_offeredItems.Count == 0 || TradeFrame.Instance.PlayerTradeMoney != 0)
                return false;

            var actual = new Dictionary<int, (uint Entry, int Count)>();
            foreach (string part in TradeFrame.Instance.PlayerOfferSignature.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] fields = part.Split(':');
                if (fields.Length != 3 || !int.TryParse(fields[0], out int slot) ||
                    !uint.TryParse(fields[1], out uint entry) || !int.TryParse(fields[2], out int count))
                    return false;
                if (entry != 0 && count > 0)
                    actual[slot] = (entry, count);
            }

            if (actual.Count != _offeredItems.Count)
                return false;
            foreach (var planned in _offeredItems)
            {
                if (!actual.TryGetValue(planned.Slot, out var offered) ||
                    offered.Entry != planned.Entry || offered.Count != planned.Count)
                    return false;
            }
            return true;
        }

        private void ResetActiveTradeState()
        {
            _activeTradeTarget = string.Empty;
            _activeTradeIsDungeonItemTransfer = false;
            _tradeStartedUtcMs = 0;
            _lastTradeOfferRetryUtcMs = 0;
            _tradeItemsPlaced = false;
            _tradeCompletionPending = false;
            _offeredItems.Clear();
        }

        private bool IsOnCooldown(string targetName, bool isDungeonTransfer = false)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return !string.IsNullOrWhiteSpace(targetName) &&
                   _cooldownUntilUtcMs.TryGetValue(BuildTradeCooldownKey(targetName, isDungeonTransfer), out long until) &&
                   now < until;
        }

        /// <summary>
        /// Runs one provisioning tick for either a provider (Mage / Warlock) or a receiver.
        /// </summary>
        public bool RunProvisioningTick(SquadSettings settings, SquadLeaderState? leader)
        {
            var me = StyxWoW.Me;
            if (me == null || !me.IsAlive || me.Combat || me.Mounted)
                return false;

            if (me.IsCasting || me.ChanneledCastingSpellId != 0)
                return true;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            // 1. Handle currently open TradeFrame first (both receiver and provider safety checks).
            if (TradeFrame.Instance.IsVisible)
            {
                return HandleOpenTradeFrame(me, settings, leader, now);
            }

            // 2. Clean up stale initiated trade timeout if frame never opened.
            if (!string.IsNullOrEmpty(_activeTradeTarget))
            {
                // A confirmed mutual acceptance closes the frame on success; do not
                // misclassify that as a timeout and penalize the recipient.
                if (_tradeCompletionPending)
                {
                    ResetActiveTradeState();
                    return false;
                }
                bool transferMismatch = _activeTradeIsDungeonItemTransfer
                    ? !IsActiveDungeonTransferAssignment(me, leader, _activeTradeTarget)
                    : leader?.IsDungeonItemTransferAssignment == true;
                if (transferMismatch)
                {
                    ResetActiveTradeState();
                    return false;
                }
                long elapsed = now - _tradeStartedUtcMs;
                if (elapsed > Math.Max(4, settings.TradeOfferTimeoutSeconds) * 1000L)
                {
                    DiagnosticLog.TryWrite(() => Logging.WriteDebug("[PartyGrind Provision] Trade request timeout: target={0} elapsedMs={1} timeoutMs={2} cooldownSeconds={3} dungeonItems={4} frameVisible={5} retriesSinceMs={6}",
                        _activeTradeTarget, elapsed, Math.Max(4, settings.TradeOfferTimeoutSeconds) * 1000L,
                        settings.ProvisionCooldownSeconds, _activeTradeIsDungeonItemTransfer, TradeFrame.Instance.IsVisible,
                        now - _lastTradeOfferRetryUtcMs));
                    if (TradeFrame.Instance.IsVisible)
                        TradeFrame.Instance.CancelTrade();
                    OnTradeCancelledOrTimeout(_activeTradeTarget, settings.ProvisionCooldownSeconds);
                    return false;
                }

                if (now - _lastTradeOfferRetryUtcMs >= 1500L)
                {
                    var retrySummary = leader?.Members?.FirstOrDefault(m =>
                        string.Equals(m.CharacterName, _activeTradeTarget, StringComparison.OrdinalIgnoreCase));
                    WoWPlayer? retryPlayer = retrySummary != null && retrySummary.Guid != 0
                        ? ObjectManager.GetObjectByGuid<WoWPlayer>(retrySummary.Guid)
                        : ObjectManager.GetObjectsOfType<WoWPlayer>(false, false)
                            .FirstOrDefault(p => string.Equals(p.Name, _activeTradeTarget, StringComparison.OrdinalIgnoreCase));

                    if (retryPlayer != null && retryPlayer.IsValid && !retryPlayer.Dead)
                    {
                        if (!retryPlayer.WithinInteractRange)
                        {
                            Navigator.MoveTo(retryPlayer.Location, "Moving to trade " + retryPlayer.Name);
                            return true;
                        }

                        if (IsTradeTargetReady(retrySummary))
                        {
                            if (me.IsMoving)
                                WoWMovement.MoveStop();
                            else
                            {
                                if (me.CurrentTargetGuid != retryPlayer.Guid)
                                    retryPlayer.Target();
                                _lastTradeOfferRetryUtcMs = now;
                                if (me.CurrentTargetGuid == retryPlayer.Guid)
                                {
                                    _tradeItemsPlaced = false;
                                    _offeredItems.Clear();
                                    TradeFrame.Instance.InitiateTrade("target");
                                }
                            }
                        }
                    }
                }

                SquadPartySyncService.LogAction("Provision: trade offer pending " + _activeTradeTarget);
                return true;
            }

            if (SquadContext.IsDungeonModeActive &&
                leader != null &&
                leader.IsDungeonItemTransferAssignment &&
                !string.IsNullOrEmpty(leader.ActiveProvisionerName))
            {
                if (string.Equals(leader.ActiveProvisionerName, me.Name, StringComparison.OrdinalIgnoreCase))
                    return RunDungeonItemTransferTick(me, leader, now);
                if (string.Equals(leader.ActiveTradeTargetName, me.Name, StringComparison.OrdinalIgnoreCase))
                    return RunReceiverApproachProvisioner(me, leader);
            }

            if (settings.UseRitualTablesWhenAvailable && TryUseNearbyRitualOrTable(me, settings, now))
                return true;

            bool ritualPending = IsRefreshmentRitualPending(now);
            if (TryConjureForSelf(settings, leader, now, ritualPending, _refreshmentStartedUtcMs, _tableInteractCounts))
                return true;

            // 4. Warlock Soulstone on Healer (or Tank fallback) out of combat when missing.
            if (me.Class == WoWClass.Warlock && settings.EnableWarlockHealthstones &&
                !IsSoulwellPending(now) && TryMaintainSoulstone(me, leader))
                return true;

            // 5. Provider behavior when Coordinator authorized us (or solo in phase Provisioning).
            if (leader == null || string.IsNullOrEmpty(leader.ActiveProvisionerName) ||
                !string.Equals(leader.ActiveProvisionerName, me.Name, StringComparison.OrdinalIgnoreCase))
            {
                if (leader != null &&
                    !string.IsNullOrEmpty(leader.ActiveProvisionerName) &&
                    string.Equals(leader.ActiveTradeTargetName, me.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return RunReceiverApproachProvisioner(me, leader);
                }
                return false;
            }

            if (leader.IsDungeonItemTransferAssignment)
                return SquadContext.IsDungeonModeActive && RunDungeonItemTransferTick(me, leader, now);

            if (me.Class == WoWClass.Mage && settings.EnableMageProvisioning)
                return RunMageProvisionerTick(me, settings, leader, now);

            if (me.Class == WoWClass.Warlock && settings.EnableWarlockHealthstones)
                return RunWarlockProvisionerTick(me, settings, leader, now);

            return false;
        }

        private static bool RunReceiverApproachProvisioner(LocalPlayer me, SquadLeaderState leader)
        {
            var prov = leader.Members?.FirstOrDefault(m =>
                string.Equals(m.CharacterName, leader.ActiveProvisionerName, StringComparison.OrdinalIgnoreCase));
            if (prov == null || prov.MapId != me.MapId)
                return false;
            if (me.Location.Distance(new WoWPoint(prov.X, prov.Y, prov.Z)) > 5f)
            {
                SquadPartySyncService.LogAction("Provision: approaching " + prov.CharacterName);
                Navigator.MoveTo(new WoWPoint(prov.X, prov.Y, prov.Z), "Approaching provisioner " + prov.CharacterName);
                return true;
            }
            if (me.IsMoving)
                WoWMovement.MoveStop();
            if (LootFrame.Instance.IsVisible)
                Lua.DoString("CloseLoot()");
            Lua.DoString("if MerchantFrame and MerchantFrame:IsVisible() then CloseMerchant() end if GossipFrame and GossipFrame:IsVisible() then CloseGossip() end");
            SquadPartySyncService.LogAction("Provision: waiting for offer");
            return true;
        }

        private bool HandleOpenTradeFrame(LocalPlayer me, SquadSettings settings, SquadLeaderState? leader, long now)
        {
            string partner = TradeFrame.Instance.PartnerName;

            // If we are the provisioner currently trading with _activeTradeTarget:
            if (!string.IsNullOrEmpty(_activeTradeTarget))
            {
                if (!TradeFrame.IsPartnerAuthorized(partner, _activeTradeTarget))
                {
                    TradeFrame.Instance.CancelTrade();
                    ResetActiveTradeState();
                    return true;
                }

                bool transferMismatch = _activeTradeIsDungeonItemTransfer
                    ? !IsActiveDungeonTransferAssignment(me, leader, _activeTradeTarget)
                    : leader?.IsDungeonItemTransferAssignment == true;
                if (transferMismatch)
                {
                    TradeFrame.Instance.CancelTrade();
                    ResetActiveTradeState();
                    return true;
                }

                if ((now - _tradeStartedUtcMs) > Math.Max(4, settings.TradeOfferTimeoutSeconds) * 1000L)
                {
                    TradeFrame.Instance.CancelTrade();
                    OnTradeCancelledOrTimeout(_activeTradeTarget, settings.ProvisionCooldownSeconds);
                    return true;
                }

                if (!_tradeItemsPlaced)
                {
                    var targetSummary = leader?.Members?.FirstOrDefault(m =>
                        string.Equals(m.CharacterName, _activeTradeTarget, StringComparison.OrdinalIgnoreCase));
                    int receiverLevel = targetSummary?.Level ?? me.Level;
                    var dungeonTransferItems = SquadContext.IsDungeonModeActive && _activeTradeIsDungeonItemTransfer
                        ? (leader?.IsDungeonItemTransferAssignment == true
                            ? GetNeededDungeonItemsToTrade(me, targetSummary, leader.ActiveDungeonId)
                            : new List<WoWItem>())
                        : new List<WoWItem>();

                    int tradeSlot = 1;
                    bool placed = true;
                    if (_activeTradeIsDungeonItemTransfer)
                    {
                        foreach (var dungeonItem in dungeonTransferItems)
                        {
                            if (tradeSlot > 6)
                                break;
                            int count = 1;
                            if (_offeredItems.Any(i => i.Entry == dungeonItem.Entry && i.Count >= count))
                                continue;
                            if (!TradeFrame.Instance.PutItem(dungeonItem, tradeSlot, count) ||
                                !TradeFrame.Instance.ContainsPlayerItem(tradeSlot, dungeonItem.Entry, count))
                            {
                                placed = false;
                                break;
                            }
                            _offeredItems.Add((tradeSlot, dungeonItem.Entry, count));
                            tradeSlot++;
                        }
                    }
                    else
                    {
                        bool wantFood = me.Class == WoWClass.Mage && settings.EnableMageProvisioning && SpellManager.HasSpell("Conjure Food") && (targetSummary?.WantsFood ?? false);
                        bool wantDrink = me.Class == WoWClass.Mage && settings.EnableMageProvisioning && SpellManager.HasSpell("Conjure Water") && (targetSummary?.WantsDrink ?? false);
                        bool wantHs = me.Class == WoWClass.Warlock && settings.EnableWarlockHealthstones && (targetSummary?.WantsHealthstone ?? false);

                        foreach (var request in new[] { (wantFood, true, false, false, settings.TargetMemberFoodStack),
                            (wantDrink, false, true, false, settings.TargetMemberDrinkStack), (wantHs, false, false, true, 1) })
                        {
                            if (!request.Item1) continue;
                            var item = FindTradableBagItem(me, receiverLevel, request.Item2, request.Item3, request.Item4);
                            if (item == null) { placed = false; break; }
                            int count = (int)Math.Min(item.StackCount, (uint)Math.Max(1, request.Item5));
                            if (_offeredItems.Any(i => i.Entry == item.Entry && i.Count >= count)) continue;
                            if (!TradeFrame.Instance.PutItem(item, tradeSlot, count) ||
                                !TradeFrame.Instance.ContainsPlayerItem(tradeSlot, item.Entry, count))
                            { placed = false; break; }
                            _offeredItems.Add((tradeSlot, item.Entry, count));
                            tradeSlot++;
                        }
                    }
                    if (!placed || tradeSlot == 1)
                    {
                        TradeFrame.Instance.CancelTrade();
                        OnTradeCancelledOrTimeout(_activeTradeTarget, settings.ProvisionCooldownSeconds);
                        return true;
                    }

                    _tradeItemsPlaced = true;
                }

                if (!IsExactPlayerOffer())
                {
                    TradeFrame.Instance.CancelTrade();
                    OnTradeCancelledOrTimeout(_activeTradeTarget, settings.ProvisionCooldownSeconds);
                    return true;
                }
                if (!TradeFrame.Instance.PlayerAccepted)
                {
                    // Only treat a frame close as success when the recipient had
                    // already accepted before we confirmed our own acceptance.
                    bool targetAccepted = TradeFrame.Instance.TargetAccepted;
                    _tradeCompletionPending = TradeFrame.Instance.AcceptExactPlayerOffer(_activeTradeTarget, _offeredItems) && targetAccepted;
                }

                return true;
            }

            // Otherwise we are the RECEIVER: enforce strict partner check against ActiveProvisionerName.
            if (!TradeFrame.IsPartnerAuthorized(me.Name, leader?.ActiveTradeTargetName))
                return false;
            string expectedProvisioner = leader?.ActiveProvisionerName ?? string.Empty;
            if (!TradeFrame.IsPartnerAuthorized(partner, expectedProvisioner) ||
                !TradeFrame.IsPartnerAuthorized(me.Name, leader?.ActiveTradeTargetName))
            {
                Logging.Write("[PartyGrind Provision] Rejecting unauthorized trade from '{0}' (expected '{1}').",
                    partner, expectedProvisioner);
                TradeFrame.Instance.CancelTrade();
                return true;
            }

            if (TradeFrame.Instance.HasEmptyPlayerOffer && TradeFrame.Instance.TargetAccepted && !TradeFrame.Instance.PlayerAccepted)
            {
                TradeFrame.Instance.AcceptExactPlayerOffer(expectedProvisioner, Array.Empty<(int Slot, uint Entry, int Count)>());
            }
            return true;
        }

        private static bool CanUseRefreshment(int receiverLevel)
        {
            if (!SpellManager.Spells.TryGetValue("Conjure Refreshment", out var spell) || spell.CreatesItemId <= 0) return false;
            var item = ItemInfo.FromId((uint)spell.CreatesItemId);
            return item != null && item.RequiredLevel <= receiverLevel;
        }

        private bool RunMageProvisionerTick(LocalPlayer me, SquadSettings settings, SquadLeaderState leader, long now)
        {
            if (IsRefreshmentRitualPending(now))
                return true;

            var members = leader.Members ?? new List<SquadMemberSummary>();
            string targetName = leader.ActiveTradeTargetName;
            var targetSummary = !string.IsNullOrEmpty(targetName)
                ? members.FirstOrDefault(m =>
                    string.Equals(m.CharacterName, targetName, StringComparison.OrdinalIgnoreCase))
                : null;
            bool preferRitual = IsRefreshmentRitualPreferredForMage(me, settings, leader);
            if (preferRitual)
            {
                var nearbyTables = ObjectManager.GetObjectsOfType<WoWGameObject>(false, false)
                    .Where(g => g != null && g.IsValid && IsRefreshmentTableObjectEntry(g.Entry) && g.Location.Distance(me.Location) <= 25f)
                    .ToList();
                bool tableNearby = nearbyTables.Count > 0;
                if (!tableNearby)
                {
                    if (SpellManager.CanCast("Ritual of Refreshment", me, false, false))
                    {
                        if (me.IsMoving)
                        {
                            Navigator.Clear();
                            WoWMovement.MoveStop();
                            return true;
                        }
                        if (SpellManager.Cast("Ritual of Refreshment", me))
                        {
                            _refreshmentStartedUtcMs = now;
                            _refreshmentPendingUntilUtcMs = now + RefreshmentTableSetupWindowMs;
                            return true;
                        }
                    }

                    bool ritualOnCooldown = SpellManager.Spells.TryGetValue("Ritual of Refreshment", out var rSpell) && rSpell.Cooldown;
                    if (!ritualOnCooldown || (_refreshmentStartedUtcMs > 0 && now >= _refreshmentStartedUtcMs && now - _refreshmentStartedUtcMs < 20000L))
                        return false;
                }
                else
                {
                    bool targetCanUseNearbyTable = targetSummary == null ||
                        targetSummary.Level <= 0 ||
                        nearbyTables.Any(g => CanMemberUseRefreshmentTable(g.Entry, targetSummary.Level));
                    if (targetCanUseNearbyTable)
                        return false;
                }
            }

            if (string.IsNullOrEmpty(targetName) || IsOnCooldown(targetName))
                return false;
            if (targetSummary == null || targetSummary.FreeBagSlots < 2)
                return false;

            int receiverLevel = Math.Max(1, targetSummary.Level);

            // Ensure we have tradable food if receiver wants food.
            if (targetSummary.WantsFood && FindTradableBagItem(me, receiverLevel, true, false, false) == null)
            {
                if (me.Level >= 75 && CanUseRefreshment(receiverLevel) && SpellManager.CanCast("Conjure Refreshment", me, false, false))
                {
                    if (me.IsMoving) WoWMovement.MoveStop();
                    return SpellManager.Cast("Conjure Refreshment", me);
                }

                var foodRanks = GetKnownRankSpells("Conjure Food");
                int? foodRank = SelectBestConjureRank(isWater: false, receiverLevel, me.Level, foodRanks);
                if (foodRank.HasValue)
                {
                    var selectedSpell = me.KnownSpells.FirstOrDefault(s => s.Id == foodRanks.First(r => r.Rank == foodRank.Value).SpellId);
                    if (selectedSpell == null || !SpellManager.CanCast(selectedSpell, me, false, false))
                    {
                        SquadPartySyncService.LogAction("Conjure: not ready");
                        return true;
                    }
                    if (me.IsMoving) WoWMovement.MoveStop();
                    Lua.DoString($"CastSpellByName('Conjure Food(Rank {foodRank.Value})')");
                    return true;
                }
            }

            // Ensure we have tradable water if receiver wants drink.
            if (targetSummary.WantsDrink && FindTradableBagItem(me, receiverLevel, false, true, false) == null)
            {
                if (me.Level >= 75 && CanUseRefreshment(receiverLevel) && SpellManager.CanCast("Conjure Refreshment", me, false, false))
                {
                    if (me.IsMoving) WoWMovement.MoveStop();
                    return SpellManager.Cast("Conjure Refreshment", me);
                }

                var waterRanks = GetKnownRankSpells("Conjure Water");
                int? waterRank = SelectBestConjureRank(isWater: true, receiverLevel, me.Level, waterRanks);
                if (waterRank.HasValue)
                {
                    var selectedSpell = me.KnownSpells.FirstOrDefault(s => s.Id == waterRanks.First(r => r.Rank == waterRank.Value).SpellId);
                    if (selectedSpell == null || !SpellManager.CanCast(selectedSpell, me, false, false))
                    {
                        SquadPartySyncService.LogAction("Conjure: not ready");
                        return true;
                    }
                    if (me.IsMoving) WoWMovement.MoveStop();
                    Lua.DoString($"CastSpellByName('Conjure Water(Rank {waterRank.Value})')");
                    return true;
                }
            }

            return InitiateTradeWithMember(me, targetSummary, now);
        }

        private bool RunWarlockProvisionerTick(LocalPlayer me, SquadSettings settings, SquadLeaderState leader, long now)
        {
            if (IsSoulwellPending(now))
                return true;

            var members = leader.Members ?? new List<SquadMemberSummary>();
            string targetName = leader.ActiveTradeTargetName;
            if (string.IsNullOrEmpty(targetName) || IsOnCooldown(targetName))
                return false;

            var targetSummary = members.FirstOrDefault(m =>
                string.Equals(m.CharacterName, targetName, StringComparison.OrdinalIgnoreCase));
            if (targetSummary == null || targetSummary.FreeBagSlots < 2 || !targetSummary.WantsHealthstone)
                return false;

            bool hasShard = HasSoulShard(me.BagItems);
            if (hasShard && settings.UseRitualTablesWhenAvailable && me.Level >= 68 &&
                members.Count(m => m.IsConnected && !m.IsDead && !m.IsGhost && m.WantsHealthstone &&
                    !string.Equals(m.CharacterName, me.Name, StringComparison.OrdinalIgnoreCase)) >= 2 &&
                SpellManager.CanCast("Ritual of Souls", me, false, false))
            {
                if (me.IsMoving)
                {
                    Navigator.Clear();
                    WoWMovement.MoveStop();
                    return true;
                }
                if (SpellManager.Cast("Ritual of Souls", me))
                {
                    _soulwellStartedUtcMs = now;
                    _soulwellPendingUntilUtcMs = now + SoulwellSetupWindowMs;
                    return true;
                }
            }

            if (FindTradableBagItem(me, targetSummary.Level, false, false, true) == null)
            {
                if (!hasShard || me.FreeNormalBagSlots == 0)
                    return false;

                var hsRanks = GetKnownRankSpells("Create Healthstone");
                int? hsRank = SelectBestHealthstoneRank(targetSummary.Level, me.Level, hsRanks);
                if (hsRank.HasValue)
                {
                    var selectedSpell = me.KnownSpells.FirstOrDefault(s => s.Id == hsRanks.First(r => r.Rank == hsRank.Value).SpellId);
                    if (selectedSpell == null || !SpellManager.CanCast(selectedSpell, me, false, false))
                    {
                        SquadPartySyncService.LogAction("Healthstone: conjure not ready");
                        return false;
                    }
                    if (me.IsMoving) WoWMovement.MoveStop();
                    Lua.DoString($"CastSpellByName('Create Healthstone(Rank {hsRank.Value})')");
                    return true;
                }
                SquadPartySyncService.LogAction("Healthstone: no conjure rank");
                return false;
            }

            return InitiateTradeWithMember(me, targetSummary, now);
        }

        private bool InitiateTradeWithMember(
            LocalPlayer me,
            SquadMemberSummary targetSummary,
            long now,
            bool isDungeonItemTransfer = false)
        {
            WoWPlayer? targetPlayer = targetSummary.Guid != 0
                ? ObjectManager.GetObjectByGuid<WoWPlayer>(targetSummary.Guid)
                : ObjectManager.GetObjectsOfType<WoWPlayer>(false, false)
                    .FirstOrDefault(p => string.Equals(p.Name, targetSummary.CharacterName, StringComparison.OrdinalIgnoreCase));

            if (targetPlayer == null || !targetPlayer.IsValid || targetPlayer.Dead)
                return false;

            if (!targetPlayer.WithinInteractRange)
            {
                Navigator.MoveTo(targetPlayer.Location, "Moving to trade " + targetPlayer.Name);
                return true;
            }

            if (me.IsMoving)
            {
                WoWMovement.MoveStop();
                SquadPartySyncService.LogAction("Provision: stopping to trade " + targetSummary.CharacterName);
                return true;
            }
            if (!IsTradeTargetReady(targetSummary))
            {
                if (me.IsMoving)
                    WoWMovement.MoveStop();
                SquadPartySyncService.LogAction("Provision: waiting for " + targetSummary.CharacterName + " to be ready");
                return true;
            }

            if (me.CurrentTargetGuid != targetPlayer.Guid)
            {
                targetPlayer.Target();
                if (me.CurrentTargetGuid != targetPlayer.Guid)
                {
                    SquadPartySyncService.LogAction("Provision: targeting " + targetSummary.CharacterName);
                    return true;
                }
            }

            _activeTradeTarget = targetSummary.CharacterName;
            _activeTradeIsDungeonItemTransfer = isDungeonItemTransfer;
            _tradeStartedUtcMs = now;
            _lastTradeOfferRetryUtcMs = now;
            _tradeItemsPlaced = false;
            _offeredItems.Clear();
            SquadPartySyncService.LogAction("Provision: offering trade to " + targetSummary.CharacterName);
            TradeFrame.Instance.InitiateTrade("target");
            return true;
        }

        private static bool TryApproachAndInteractObject(WoWGameObject targetObject, LocalPlayer me, string moveReason, out bool interactDispatched)
        {
            interactDispatched = false;
            if (targetObject.Location.Distance(me.Location) > 4.5f)
            {
                MoveResult result = Navigator.MoveTo(targetObject.Location, moveReason);
                return result is not (MoveResult.Failed or MoveResult.PathGenerationFailed);
            }

            if (me.IsMoving)
            {
                Navigator.Clear();
                WoWMovement.MoveStop();
                return true;
            }

            targetObject.Interact();
            interactDispatched = true;
            return true;
        }

        private bool TryUseNearbyRitualOrTable(LocalPlayer me, SquadSettings settings, long now)
        {
            var gameObjects = ObjectManager.GetObjectsOfType<WoWGameObject>(false, false)
                .Where(g => g != null && g.IsValid && g.Location.Distance(me.Location) <= 25f)
                .ToList();

            var memberGuids = SquadContext.GetKnownMemberGuids();
            var ritual = gameObjects.FirstOrDefault(g =>
                g.SubType == WoWGameObjectType.Ritual &&
                g.CreatedByGuid != me.Guid &&
                memberGuids.Contains(g.CreatedByGuid));
            if (ritual == null && _assistedRitualGuid != 0)
            {
                _assistedRitualGuid = 0;
                _assistedRitualProgress = 0;
                _assistedRitualInteractCount = 0;
                _ritualInteractWaitUntilUtcMs = 0;
                _assistedRitualUntilUtcMs = 0;
            }

            if (ritual != null)
            {
                if (ritual.Location.Distance(me.Location) > 4.5f)
                {
                    MoveResult moveResult = Navigator.MoveTo(ritual.Location, "Assisting party ritual");
                    return moveResult is not (MoveResult.Failed or MoveResult.PathGenerationFailed);
                }

                if (me.IsMoving)
                {
                    Navigator.Clear();
                    WoWMovement.MoveStop();
                    _ritualInteractWaitUntilUtcMs = now + 400L;
                    return true;
                }

                byte progress = ritual.AnimationProgress;
                if (_assistedRitualGuid != ritual.Guid)
                {
                    _assistedRitualGuid = ritual.Guid;
                    _assistedRitualProgress = progress;
                    _assistedRitualInteractCount = 0;
                    _ritualInteractWaitUntilUtcMs = 0;
                    _assistedRitualUntilUtcMs = now + RitualAssistHoldWindowMs;
                }

                bool shouldClick = !me.IsCasting &&
                                   me.ChanneledCastingSpellId == 0 &&
                                   now >= _ritualInteractWaitUntilUtcMs &&
                                   (_assistedRitualInteractCount == 0 ||
                                    progress != _assistedRitualProgress ||
                                    _assistedRitualInteractCount < 3);
                if (shouldClick)
                {
                    _assistedRitualProgress = progress;
                    _assistedRitualInteractCount++;
                    _ritualInteractWaitUntilUtcMs = now + RitualInteractWaitWindowMs;
                    ritual.Interact();
                    return true;
                }

                if (now < _ritualInteractWaitUntilUtcMs || now < _assistedRitualUntilUtcMs)
                    return true;
            }

            bool usesMana = me.PowerType == WoWPowerType.Mana || me.Class == WoWClass.Druid;
            if (ShouldTakeFromRefreshmentTable(CountFoodInBags(), CountDrinksInBags(), usesMana, (int)me.FreeNormalBagSlots))
            {
                var table = gameObjects.FirstOrDefault(g =>
                    CanMemberUseRefreshmentTable(g.Entry, me.Level) &&
                    (!_tableInteractCounts.TryGetValue(g.Guid, out int clicks) || clicks < MaxTableClicksPerObject));
                if (table != null)
                {
                    if (now < _nextTableInteractUtcMs)
                        return true;
                    if (!TryApproachAndInteractObject(table, me, "Moving to Refreshment Table", out bool interactDispatched))
                        return false;
                    if (interactDispatched)
                    {
                        _nextTableInteractUtcMs = now + TableInteractCooldownMs;
                        _tableInteractCounts[table.Guid] = (_tableInteractCounts.TryGetValue(table.Guid, out int prev) ? prev : 0) + 1;
                    }
                    return true;
                }
            }

            if (me.FreeNormalBagSlots < 2)
                return false;

            return TryUseSoulwell(me, settings, gameObjects, now, out _);
        }

        internal bool TryUseSoulwellWhileGrinding(SquadSettings settings)
        {
            var me = StyxWoW.Me;
            if (!settings.UseRitualTablesWhenAvailable ||
                me == null || !me.IsAlive || me.Combat || me.Mounted || me.IsCasting || me.ChanneledCastingSpellId != 0)
                return false;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (IsRitualOrTableBusy(now))
                return TryUseNearbyRitualOrTable(me, settings, now);

            if (now < _nextSoulwellCheckUtcMs)
                return false;

            _nextSoulwellCheckUtcMs = now + 1000L;
            if (!TryUseNearbyRitualOrTable(me, settings, now))
                return false;

            _nextSoulwellCheckUtcMs = 0;
            return true;
        }

        private bool TryUseSoulwell(LocalPlayer me, SquadSettings settings,
            IEnumerable<WoWGameObject> gameObjects, long now, out bool approaching)
        {
            approaching = false;
            if (!settings.EnableWarlockHealthstones || me.FreeNormalBagSlots < 2)
                return false;

            var memberGuids = SquadContext.GetKnownMemberGuids();
            memberGuids.Remove(0);
            var well = gameObjects.FirstOrDefault(g => g != null && g.IsValid && g.Entry == SoulwellObjectEntry &&
                memberGuids.Contains(g.CreatedByGuid) && g.Location.Distance(me.Location) <= 25f &&
                (!_soulwellInteractCounts.TryGetValue(g.Guid, out int clicks) || clicks < MaxSoulwellClicksPerObject));
            if (well == null || HasHealthstoneInBags())
                return false;

            if (well.Location.Distance(me.Location) > 4.5f)
            {
                var result = Navigator.MoveTo(well.Location, "Moving to Soulwell");
                approaching = result is not (MoveResult.Failed or MoveResult.PathGenerationFailed);
                return approaching;
            }

            if (me.IsMoving)
            {
                Navigator.Clear();
                WoWMovement.MoveStop();
                approaching = true;
                return true;
            }

            if (now < _nextSoulwellInteractUtcMs)
                return true;

            _nextSoulwellInteractUtcMs = now + SoulwellInteractCooldownMs;
            _soulwellInteractCounts[well.Guid] = (_soulwellInteractCounts.TryGetValue(well.Guid, out int prev) ? prev : 0) + 1;
            well.Interact();
            return true;
        }

        private static bool TryMaintainSoulstone(LocalPlayer me, SquadLeaderState? leader)
        {
            var target = leader?.Members?
                .Where(m => m.IsConnected && !m.IsDead && !m.IsGhost &&
                    (m.Role == SquadRole.Healer || m.Role == SquadRole.TankLeader))
                .Select(m => new { Member = m, Unit = ObjectManager.GetObjectByGuid<WoWPlayer>(m.Guid) })
                .Where(p => p.Unit != null && p.Unit.IsValid && !p.Unit.Dead && !p.Unit.IsGhost &&
                    p.Unit.Distance <= 30f && !p.Unit.HasAura("Soulstone Resurrection"))
                .OrderBy(p => p.Member.Role == SquadRole.Healer ? 0 : 1)
                .Select(p => p.Unit).FirstOrDefault();
            if (target == null) return false;

            var bagItems = me.BagItems;
            WoWItem? stone = bagItems.FirstOrDefault(i => i != null && i.IsValid && IsSoulstoneName(i.Name));
            if (stone != null)
            {
                if (stone.Cooldown == 0)
                {
                    if (me.IsMoving) WoWMovement.MoveStop();
                    return stone.Use(target.Guid);
                }
                return false;
            }

            if (HasSoulShard(bagItems) && me.FreeNormalBagSlots > 0 &&
                SpellManager.CanCast("Create Soulstone", me, false, false))
            {
                if (me.IsMoving) WoWMovement.MoveStop();
                return SpellManager.Cast("Create Soulstone", me);
            }

            return false;
        }

        private static WoWItem? FindTradableBagItem(
            LocalPlayer me,
            int receiverLevel,
            bool isFood,
            bool isDrink,
            bool isHealthstone)
        {
            IEnumerable<WoWItem> candidates;
            if (isFood)
                candidates = Consumable.GetFood();
            else if (isDrink)
                candidates = Consumable.GetDrinks();
            else if (isHealthstone)
                candidates = me.BagItems.Where(i => i != null && i.IsValid && IsHealthstoneName(i.Name));
            else
                return null;

            // Route live bag offers through the same selector the tests exercise, so
            // level, binding and stack rules have a single implementation.
            var eligible = candidates
                .Where(i => i != null && i.IsValid &&
                            IsTradableStack((i.Flags & ItemFlagSoulbound) != 0, i.StackCount) &&
                            i.RequiredLevel <= receiverLevel)
                .ToList();
            // Keep each snapshot paired with its live item so the chosen stack is the
            // exact one evaluated (entry alone can match a different stack).
            var offers = eligible.Select(i => (Item: i, Snapshot: new TradableConsumableCandidate
            {
                Entry = i.Entry,
                Name = i.Name ?? string.Empty,
                RequiredLevel = i.RequiredLevel,
                StackCount = (int)i.StackCount,
                IsSoulbound = (i.Flags & ItemFlagSoulbound) != 0,
                IsFood = isFood,
                IsDrink = isDrink,
                IsHealthstone = isHealthstone
            })).ToList();

            var best = SelectBestTradableItem(offers.Select(o => o.Snapshot).ToList(),
                receiverLevel, isFood, isDrink, isHealthstone);
            if (best == null)
                return null;
            var selected = offers.FirstOrDefault(o => ReferenceEquals(o.Snapshot, best));
            return selected.Item;
        }
    }
}
