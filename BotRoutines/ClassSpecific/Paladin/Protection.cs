using System.Linq;
using Singular.Dynamics;
using Singular.Helpers;
using Singular.Managers;
using Singular.Settings;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Logic.Combat;
using Styx.WoWInternals.WoWObjects;

using TreeSharp;

namespace Singular.ClassSpecific.Paladin
{
    public class Protection
    {
        [Class(WoWClass.Paladin)]
        [Spec(TalentSpec.ProtectionPaladin)]
        [Behavior(BehaviorType.Heal)]
        [Context(WoWContext.All)]
        public static Composite CreateProtectionPaladinHeal()
        {
            return new PrioritySelector(
                Spell.Cast("Lay on Hands", ret => StyxWoW.Me,
                           ret => StyxWoW.Me.HealthPercent <= SingularSettings.Instance.Paladin.LayOnHandsHealth &&
                                  !StyxWoW.Me.HasAura("Forbearance")),
                Spell.Heal("Holy Light", ret => StyxWoW.Me,
                           ret => StyxWoW.Me.HealthPercent <= SingularSettings.Instance.Paladin.HolyLightHealth),
                Spell.Heal("Flash of Light", ret => StyxWoW.Me,
                           ret => StyxWoW.Me.HealthPercent <= SingularSettings.Instance.Paladin.FlashOfLightHealth));
        }

        [Class(WoWClass.Paladin)]
        [Spec(TalentSpec.ProtectionPaladin)]
        [Behavior(BehaviorType.Rest)]
        [Context(WoWContext.All)]
        public static Composite CreateProtectionPaladinRest()
        {
            return new PrioritySelector(
                new Decorator(ret => !StyxWoW.Me.HasAura("Drink") && !StyxWoW.Me.HasAura("Food"),
                    CreateProtectionPaladinHeal()),
                Rest.CreateDefaultRestBehaviour(),
                Spell.Resurrect("Redemption"));
        }


        [Class(WoWClass.Paladin)]
        [Spec(TalentSpec.ProtectionPaladin)]
        [Behavior(BehaviorType.Combat)]
        [Context(WoWContext.All)]
        public static Composite CreateProtectionPaladinCombat()
        {
            return new PrioritySelector(
                ctx => Styx.PartyGrind.SquadContext.IsActive &&
                       StyxWoW.Me.CurrentTarget != null &&
                       StyxWoW.Me.CurrentTarget.IsValid &&
                       StyxWoW.Me.CurrentTarget.IsAlive &&
                       StyxWoW.Me.CurrentTarget.Attackable
                    ? StyxWoW.Me.CurrentTarget
                    : (TankManager.Instance.FirstUnit ?? StyxWoW.Me.CurrentTarget),
                Safers.EnsureTarget(),
                Spell.WaitForCast(false),
                Movement.CreateMoveToLosBehavior(),
                Movement.CreateFaceTargetBehavior(),
                Helpers.Common.CreateAutoAttack(true),
                Helpers.Common.CreateInterruptSpellCast(ret => (WoWUnit)ret),
                // WotLK 969 rotation: keep Holy Shield up for block chance + holy damage on block
                // WotLK Level 60: Righteous Fury must always be up for threat, solo included.
                Spell.BuffSelf("Righteous Fury"),
                Spell.BuffSelf("Holy Shield"),

                // Seal twisting. If our mana gets stupid low, just throw on wisdom to get some mana back quickly, then put our main seal back on.
                // This is Seal of Vengeance (Alliance) / Seal of Corruption (Horde) once we get it, Righteousness when we dont.
                // WotLK uses Seal of Wisdom for mana regen (renamed to Seal of Insight in Cata 4.0.1)
                // WotLK Level 60: Seal of Vengeance/Corruption need level 64 — guards fall back to Seal of Righteousness.
                Spell.BuffSelf("Seal of Wisdom", ret => SpellManager.HasSpell("Seal of Wisdom") && StyxWoW.Me.ManaPercent < 25),
                Spell.BuffSelf("Seal of Vengeance", ret => SpellManager.HasSpell("Seal of Vengeance") && StyxWoW.Me.ManaPercent >= 25 && !SpellManager.HasSpell("Seal of Corruption")),
                Spell.BuffSelf("Seal of Corruption", ret => SpellManager.HasSpell("Seal of Corruption") && StyxWoW.Me.ManaPercent >= 25),
                Spell.BuffSelf("Seal of Righteousness", ret => SpellManager.HasSpell("Seal of Righteousness") && StyxWoW.Me.ManaPercent >= 25 && !SpellManager.HasSpell("Seal of Vengeance") && !SpellManager.HasSpell("Seal of Corruption")),

                // Defensive
                Spell.BuffSelf("Hand of Freedom",
                    ret => StyxWoW.Me.HasAuraWithMechanic(WoWSpellMechanic.Dazed,
                                                          WoWSpellMechanic.Disoriented,
                                                          WoWSpellMechanic.Frozen,
                                                          WoWSpellMechanic.Incapacitated,
                                                          WoWSpellMechanic.Rooted,
                                                          WoWSpellMechanic.Slowed,
                                                          WoWSpellMechanic.Snared)),

                Spell.BuffSelf("Divine Shield",
                    ret => StyxWoW.Me.CurrentMap.IsBattleground && StyxWoW.Me.HealthPercent <= 20 && !StyxWoW.Me.HasAura("Forbearance")),

                Spell.Cast("Hand of Reckoning",
                    ret => TankManager.Instance.NeedToTaunt.FirstOrDefault(),
                    ret => SingularSettings.Instance.EnableTaunting && StyxWoW.Me.IsInInstance && !Styx.PartyGrind.SquadContext.IsActive),

                Common.CreatePaladinCombatSelfHeal(),

                new Decorator(
                    ret => !SingularSettings.Instance.DisableAllMovement &&
                           global::Bots.DungeonBuddy.Helpers.ScriptHelpers.MovementEnabled &&
                           StyxWoW.Me.CurrentTarget != null &&
                           StyxWoW.Me.CurrentTarget.IsValid &&
                           StyxWoW.Me.CurrentTarget.IsAlive &&
                           StyxWoW.Me.CurrentTarget.Attackable &&
                           StyxWoW.Me.CurrentTarget.Distance > Spell.GetMeleeRange(StyxWoW.Me.CurrentTarget),
                    new Action(ret =>
                    {
                        Styx.Logic.Pathing.Navigator.MoveTo(StyxWoW.Me.CurrentTarget.Location);
                        return RunStatus.Failure;
                    })),

                //Multi target
                new Decorator(
                    ret => Unit.UnfriendlyUnitsNearTarget(8f).Any(),
                    new PrioritySelector(
			// WotLK Level 60: Divine Plea is a level 71 spell — guarded, and never used below 70% health.
			Spell.BuffSelf("Divine Plea", ret => SpellManager.HasSpell("Divine Plea") && StyxWoW.Me.ManaPercent < 75 && StyxWoW.Me.HealthPercent > 70),
                        Spell.Cast("Hammer of the Righteous"),
                        Spell.Cast("Hammer of Justice", ctx => SingularSettings.Instance.Paladin.StunMobsWhileSolo && !StyxWoW.Me.IsInParty),
                        Spell.Cast("Consecration", ret => Unit.NearbyUnfriendlyUnits.Count(u => u.Distance <= 8) >= SingularSettings.Instance.Paladin.ProtConsecrationCount),
                        // WotLK: Holy Wrath is a self-centred AoE — it hits undead/demons within 10 yds of us,
                        // regardless of what the current target is.
                        Spell.Cast("Holy Wrath", ret => Unit.NearbyUnfriendlyUnits.Any(u => u.IsUndeadOrDemon() && u.Distance <= 10)),
                        Spell.Cast("Avenger's Shield", ret => !SingularSettings.Instance.Paladin.AvengersPullOnly),
                        // WotLK: one judgement slot — prefer Wisdom, fall back to Light only if Wisdom is unknown.
                        Spell.Cast("Judgement of Wisdom", ret => SpellManager.HasSpell("Judgement of Wisdom")),
                        Safers.EnsureTarget(),
                        Spell.WaitForCast(false),
                        Movement.CreateMoveToLosBehavior(),
                        Movement.CreateFaceTargetBehavior(),
                        Helpers.Common.CreateAutoAttack(true),
                        Spell.Cast("Judgement of Light", ret => !SpellManager.HasSpell("Judgement of Wisdom") && SpellManager.HasSpell("Judgement of Light")),
                        // WotLK Level 60: Shield of Righteousness needs level 75 — guarded, so 75+ keeps the filler.
                        Spell.Cast("Shield of Righteousness", ret => SpellManager.HasSpell("Shield of Righteousness")),
                        Spell.Cast("Exorcism", ret => StyxWoW.Me.CurrentTarget != null && StyxWoW.Me.CurrentTarget.IsUndeadOrDemon()),
                        Movement.CreateMoveToMeleeBehavior(true)
                        )),
                //Single target
		// WotLK Level 60: Divine Plea needs level 71 — guarded, so it is simply skipped at 60.
		Spell.BuffSelf("Divine Plea", ret => SpellManager.HasSpell("Divine Plea") && StyxWoW.Me.ManaPercent < 75 && StyxWoW.Me.HealthPercent > 70),
                Safers.EnsureTarget(),
                // WotLK Level 60: Shield of Righteousness needs level 75 — guarded, so 75+ keeps the filler.
                Spell.Cast("Shield of Righteousness", ret => SpellManager.HasSpell("Shield of Righteousness")),
                Spell.Cast("Hammer of Justice", ret => SingularSettings.Instance.Paladin.StunMobsWhileSolo && !StyxWoW.Me.IsInParty),
                Spell.Cast("Judgement of Wisdom", ret => SpellManager.HasSpell("Judgement of Wisdom")),
                Spell.WaitForCast(false),
                Movement.CreateMoveToLosBehavior(),
                Movement.CreateFaceTargetBehavior(),
                Helpers.Common.CreateAutoAttack(true),
                Spell.Cast("Judgement of Light", ret => !SpellManager.HasSpell("Judgement of Wisdom") && SpellManager.HasSpell("Judgement of Light")),
                Spell.Cast("Exorcism", ret => StyxWoW.Me.CurrentTarget != null && StyxWoW.Me.CurrentTarget.IsUndeadOrDemon()),
                // WotLK: Hammer of Wrath is usable only on targets at 20% health or less.
                Spell.Cast("Hammer of Wrath", ret => StyxWoW.Me.CurrentTarget != null && StyxWoW.Me.CurrentTarget.HealthPercent <= 20),
                Spell.Cast("Avenger's Shield", ret => !SingularSettings.Instance.Paladin.AvengersPullOnly),
                // Don't waste mana on cons if its not a boss.
                Spell.Cast("Consecration", ret => Unit.NearbyUnfriendlyUnits.Count(u => u.Distance <= 8) >= SingularSettings.Instance.Paladin.ProtConsecrationCount),
                // WotLK: Holy Wrath is a self-centred AoE — it hits undead/demons within 10 yds of us,
                // regardless of what the current target is.
                Spell.Cast("Holy Wrath", ret => Unit.NearbyUnfriendlyUnits.Any(u => u.IsUndeadOrDemon() && u.Distance <= 10)),
                Movement.CreateMoveToMeleeBehavior(true));
        }

        [Class(WoWClass.Paladin)]
        [Spec(TalentSpec.ProtectionPaladin)]
        [Behavior(BehaviorType.Pull)]
        [Context(WoWContext.All)]
        public static Composite CreateProtectionPaladinPull()
        {
            return
                new PrioritySelector(
                    Safers.EnsureTarget(),
                    Spell.WaitForCast(false),
                    Movement.CreateMoveToLosBehavior(),
                    Movement.CreateFaceTargetBehavior(),
                    Helpers.Common.CreateAutoAttack(true),
                    Spell.Cast("Avenger's Shield"),
                    Spell.Cast("Hand of Reckoning", ret => !SpellManager.HasSpell("Avenger's Shield")),
                    Spell.Cast("Judgement of Wisdom", ret => SpellManager.HasSpell("Judgement of Wisdom")),
                    Spell.Cast("Judgement of Light", ret => !SpellManager.HasSpell("Judgement of Wisdom") && SpellManager.HasSpell("Judgement of Light")),
                    // Use dynamic melee range so we always close into actual weapon swing distance.
                    Movement.CreateMoveToMeleeBehavior(true)
                    );
        }

        [Class(WoWClass.Paladin)]
        [Spec(TalentSpec.ProtectionPaladin)]
        [Behavior(BehaviorType.CombatBuffs)]
        [Context(WoWContext.All)]
        public static Composite CreateProtectionPaladinCombatBuffs()
        {
            return
                new PrioritySelector(
                    Spell.Cast(
                        "Hand of Reckoning",
                        ret => TankManager.Instance.NeedToTaunt.FirstOrDefault(),
                        ret => SingularSettings.Instance.EnableTaunting && !Styx.PartyGrind.SquadContext.IsActive && TankManager.Instance.NeedToTaunt.Count != 0),
                    // WotLK Level 60: Avenging Wrath is a level 70 trainer ability — guarded, used again from 70.
                    Spell.BuffSelf("Avenging Wrath", ret => SpellManager.HasSpell("Avenging Wrath")),
                    Spell.BuffSelf(
                        "Lay on Hands",
                        ret => StyxWoW.Me.HealthPercent <= SingularSettings.Instance.Paladin.LayOnHandsHealth && !StyxWoW.Me.HasAura("Forbearance")),
                    // WotLK: Ardent Defender is a passive talent, not an active cooldown (became active in Cata)
                    Spell.BuffSelf(
                        "Divine Protection",
                        ret => StyxWoW.Me.HealthPercent <= SingularSettings.Instance.Paladin.DivineProtectionHealthProt)
                    );
        }

        [Class(WoWClass.Paladin)]
        [Spec(TalentSpec.ProtectionPaladin)]
        [Behavior(BehaviorType.PullBuffs)]
        [Context(WoWContext.All)]
        public static Composite CreateProtectionPaladinPullBuffs()
        {
            return
                new PrioritySelector(
                    // WotLK Level 60: Divine Plea needs level 71 — guarded.
                    Spell.BuffSelf("Divine Plea", ret => SpellManager.HasSpell("Divine Plea") && StyxWoW.Me.HealthPercent > 70)
                    );
        }
    }
}
