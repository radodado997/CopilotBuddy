using System.Linq;
using System.Threading;
using Singular.Dynamics;
using Singular.Helpers;
using Singular.Managers;
using Singular.Settings;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Logic.Combat;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;
using TreeSharp;
using CommonBehaviors.Actions;

namespace Singular.ClassSpecific.Warlock
{
    public class Common
    {
        // All WotLK healthstone item entry IDs (Minor/Lesser/Healthstone/Greater/Major/Fel ranks)
        private static readonly uint[] HealthstoneEntries = { 5512, 5511, 5509, 5510, 9421, 22103, 36892, 36893, 36894 };
        private static readonly uint[] SoulstoneEntries = { 5232, 16892, 16893, 16895, 16896, 22116, 36895 };
        internal const uint SoulShardEntry = 6265;

        internal static int SoulShardCount
        {
            get
            {
                return (int)StyxWoW.Me.BagItems.Sum(i => i != null && i.IsValid && i.Entry == SoulShardEntry ? i.StackCount : 0);
            }
        }

        private static bool NeedToCreateHealthStone
        {
            get
            {
                // ActualSpell is null for item-use spells not in the player's spellbook;
                // check by item entry ID instead.
                return SoulShardCount >= 2 && !StyxWoW.Me.CarriedItems.Any(i => HealthstoneEntries.Contains(i.Entry));
            }
        }

        private static bool NeedToCreateSoulStone
        {
            get
            {
                return SoulShardCount >= 2 && !StyxWoW.Me.CarriedItems.Any(i => i != null && SoulstoneEntries.Contains(i.Entry));
            }
        }

        [Class(WoWClass.Warlock)]
        [Spec(TalentSpec.AfflictionWarlock)]
        [Spec(TalentSpec.DemonologyWarlock)]
        [Spec(TalentSpec.DestructionWarlock)]
        [Spec(TalentSpec.Lowbie)]
        [Behavior(BehaviorType.PreCombatBuffs)]
        [Context(WoWContext.All)]
        public static Composite CreateWarlockPreCombatBuffs()
        {
            return new PrioritySelector(
                Spell.WaitForCastOrChannel(),
                Spell.BuffSelf("Create Healthstone", ret => NeedToCreateHealthStone),
                Spell.BuffSelf("Create Soulstone", ret => NeedToCreateSoulStone),
                new Throttle(30, new Decorator(
                    ret => !StyxWoW.Me.HasAura("Soulstone Resurrection"),
                    new PrioritySelector(
                        ctx => Item.FindFirstUsableItemBySpell("Soulstone Resurrection"),
                        new Decorator(
                            ret => ret != null,
                            new Sequence(
                                new Action(ret => Logger.Write("Using soulstone on myself")),
                                new Action(ret => WoWMovement.MoveStop()),
                                new Action(ret => ((WoWItem)ret).Use(StyxWoW.Me.Guid)),
                                new WaitContinue(System.TimeSpan.FromMilliseconds(500), ret => false, new ActionAlwaysSucceed())))))),
                Spell.BuffSelf("Demon Armor", ret => !StyxWoW.Me.HasAura("Demon Armor") && !SpellManager.HasSpell("Fel Armor")),
                // WotLK Level 60: Fel Armor requires level 62 — Demon Armor/Skin cover level 60.
                Spell.BuffSelf("Fel Armor", ret => SpellManager.HasSpell("Fel Armor") && !StyxWoW.Me.HasAura("Fel Armor")),
                Spell.BuffSelf("Demon Skin", ret => !StyxWoW.Me.HasAura("Demon Skin") && !SpellManager.HasSpell("Demon Armor") && !SpellManager.HasSpell("Fel Armor")),
                Spell.BuffSelf("Soul Link", ret => !StyxWoW.Me.HasAura("Soul Link") && StyxWoW.Me.GotAlivePet),
                Spell.BuffSelf("Health Funnel", ret => StyxWoW.Me.GotAlivePet && PetManager.PetTimer.IsFinished && StyxWoW.Me.Pet.HealthPercent < 60 && StyxWoW.Me.HealthPercent > 40)
                );
        }

        internal static bool ShouldCombatLifeTap(
            bool isDungeonMode,
            bool isMoving,
            double manaPercent,
            double healthPercent,
            bool hasLivingTank)
        {
            if (isDungeonMode && (!hasLivingTank || healthPercent <= (isMoving ? 80.0 : 65.0)))
                return false;

            return (!isMoving && manaPercent < 35.0 && healthPercent > 50.0) ||
                   (isMoving && manaPercent < 65.0 && healthPercent > 75.0);
        }

        private static bool HasLivingDungeonTank()
        {
            if (!Styx.PartyGrind.SquadContext.IsDungeonModeActive)
                return true;

            if (Group.Tanks.Any(t => t != null && t.IsValid && t.IsAlive))
                return true;

            var leader = Styx.PartyGrind.SquadContext.GetLeaderStateSnapshot();
            ulong effectiveTankGuid = leader?.EffectiveTankGuid ?? 0UL;
            if (effectiveTankGuid == 0UL)
                return false;

            var tankUnit = ObjectManager.GetObjectByGuid<WoWUnit>(effectiveTankGuid);
            if (tankUnit != null && tankUnit.IsValid)
                return tankUnit.IsAlive && !tankUnit.Dead;

            var tankMember = leader?.Members?.FirstOrDefault(m => m.Guid == effectiveTankGuid);
            return tankMember != null && tankMember.HasTelemetry && !tankMember.IsDead && !tankMember.IsGhost;
        }

        [Class(WoWClass.Warlock)]
        [Spec(TalentSpec.AfflictionWarlock)]
        [Spec(TalentSpec.DemonologyWarlock)]
        [Spec(TalentSpec.DestructionWarlock)]
        [Spec(TalentSpec.Lowbie)]
        [Behavior(BehaviorType.CombatBuffs)]
        [Context(WoWContext.All)]
        public static Composite CreateWarlockCombatBuffs()
        {
            return new PrioritySelector(
                // Tap earlier and only when health allows, so we never run dry mid-fight.
                Spell.BuffSelf("Life Tap", ret => !StyxWoW.Me.IsMoving && ShouldCombatLifeTap(
                    Styx.PartyGrind.SquadContext.IsDungeonModeActive,
                    isMoving: false,
                    StyxWoW.Me.ManaPercent,
                    StyxWoW.Me.HealthPercent,
                    HasLivingDungeonTank())),
                Spell.BuffSelf("Life Tap", ret => StyxWoW.Me.IsMoving && ShouldCombatLifeTap(
                    Styx.PartyGrind.SquadContext.IsDungeonModeActive,
                    isMoving: true,
                    StyxWoW.Me.ManaPercent,
                    StyxWoW.Me.HealthPercent,
                    HasLivingDungeonTank())),
                Item.CreateUsePotionAndHealthstone(50, 10)
                );
        }

        internal static bool ShouldRestLifeTap(
            bool isDungeonMode,
            double manaPercent,
            double healthPercent,
            bool hasDrinkOrFoodAura,
            bool hasDrinkInBag) =>
            manaPercent < 80.0 &&
            healthPercent > 60.0 &&
            !hasDrinkOrFoodAura &&
            !(isDungeonMode && hasDrinkInBag);

        [Class(WoWClass.Warlock)]
        [Spec(TalentSpec.AfflictionWarlock)]
        [Spec(TalentSpec.DemonologyWarlock)]
        [Spec(TalentSpec.DestructionWarlock)]
        [Spec(TalentSpec.Lowbie)]
        [Behavior(BehaviorType.Rest)]
        [Context(WoWContext.All)]
        public static Composite CreateWarlockRest()
        {
            return new PrioritySelector(
                new Decorator(ctx => SingularSettings.Instance.DisablePetUsage && StyxWoW.Me.GotAlivePet,
                    new Action(ctx => Lua.DoString("PetDismiss()"))),
                new Decorator(
                    ctx => StyxWoW.Me.CastingSpell != null && StyxWoW.Me.CastingSpell.Name.Contains("Summon") && StyxWoW.Me.GotAlivePet,
                    new Action(ctx => SpellManager.StopCasting())),
                Spell.WaitForCast(false),
                Spell.BuffSelf("Life Tap", ret => ShouldRestLifeTap(
                    Styx.PartyGrind.SquadContext.IsDungeonModeActive,
                    StyxWoW.Me.ManaPercent,
                    StyxWoW.Me.HealthPercent,
                    StyxWoW.Me.HasAnyAura("Drink", "Food", "Refreshment"),
                    Styx.Logic.Inventory.Consumable.GetBestDrink(false) != null)),
                Rest.CreateDefaultRestBehaviour()
                );
        }
    }
}