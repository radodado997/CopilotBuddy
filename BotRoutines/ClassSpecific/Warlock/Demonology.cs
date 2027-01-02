using System.Collections.Generic;
using System.Linq;
using Singular.Dynamics;
using Singular.Helpers;
using Singular.Managers;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Logic;
using Styx.Logic.Combat;
using Styx.Logic.Pathing;
using Styx.WoWInternals.WoWObjects;
using TreeSharp;

namespace Singular.ClassSpecific.Warlock
{
    public class Demonology
    {
        private static WoWUnit GetSoulShardDrainTarget(bool urgent)
        {
            if (StyxWoW.Me.IsMoving)
                return null;

            var target = StyxWoW.Me.CurrentTarget;
            if (target != null && target.IsValid && target.IsAlive && target.Attackable && !target.IsTrainingDummy())
            {
                double maxHp = urgent ? (target.IsBoss() ? 25.0 : 40.0) : (target.IsBoss() ? 0.0 : 25.0);
                if (target.HealthPercent <= maxHp && target.InLineOfSpellSight && target.DistanceSqr <= 30 * 30)
                    return target;
            }

            if (!urgent)
                return null;

            return Unit.NearbyUnfriendlyUnits
                .Where(u => u.Combat &&
                            !u.IsTrainingDummy() &&
                            u.InLineOfSpellSight &&
                            u.DistanceSqr <= 30 * 30 &&
                            (u.IsTargetingMeOrPet || u.IsTargetingMyPartyMember || u.IsTargetingMyRaidMember) &&
                            u.HealthPercent <= (u.IsBoss() ? 25.0 : 35.0))
                .OrderBy(u => u.HealthPercent)
                .FirstOrDefault();
        }

        private static Composite CreateSoulShardDrainBehavior(bool urgentOnly)
        {
            return new PrioritySelector(
                ctx => GetSoulShardDrainTarget(Common.SoulShardCount == 0),
                Spell.Cast(
                    "Drain Soul",
                    ret => (WoWUnit)ret,
                    ret => !StyxWoW.Me.IsMoving &&
                           (urgentOnly ? Common.SoulShardCount == 0 : Common.SoulShardCount < 3)));
        }

        private static IEnumerable<WoWUnit> GetEngagedInstanceUnits()
        {
            return Unit.GetEngagedInstanceUnits();
        }

        private static bool ShouldCastFelguardCleave(bool requireCombat)
        {
            if (!StyxWoW.Me.GotAlivePet || StyxWoW.Me.Pet.ManaPercent < 10)
                return false;

            var target = StyxWoW.Me.CurrentTarget;
            if (target == null || !target.IsValid || !target.IsAlive)
                return false;

            if (StyxWoW.Me.Pet.Location.Distance(target.Location) > Spell.GetMeleeRange(target))
                return false;

            return Unit.NearbyUnfriendlyUnits.Count(u =>
                (!requireCombat || u.Combat) &&
                u.Location.DistanceSqr(StyxWoW.Me.Pet.Location) < 10 * 10) >= 2;
        }

        private static bool ShouldCastFelguardIntercept(bool requireFleeing)
        {
            if (!StyxWoW.Me.GotAlivePet || StyxWoW.Me.Pet.ManaPercent < 10)
                return false;

            var target = StyxWoW.Me.CurrentTarget;
            if (target == null || !target.IsValid || !target.IsAlive)
                return false;

            if (requireFleeing && !target.Fleeing)
                return false;

            double distance = StyxWoW.Me.Pet.Location.Distance(target.Location);
            return distance >= 8.0 && distance <= 25.0;
        }

        #region Common

        [Class(WoWClass.Warlock)]
        [Spec(TalentSpec.DemonologyWarlock)]
        [Behavior(BehaviorType.PreCombatBuffs)]
        [Context(WoWContext.All)]
        [Priority(1)]
        public static Composite CreateDemonologyWarlockPreCombatBuffs()
        {
            return new PrioritySelector(
                Spell.WaitForCastOrChannel(),
                new Decorator(
                    ret => SpellManager.HasSpell("Summon Felguard") && Common.SoulShardCount >= 1,
                    new PrioritySelector(
                        Pet.CreateSummonPet("Felguard"),
                        Spell.Cast(
                            "Summon Felguard",
                            ret => StyxWoW.Me,
                            ret => !StyxWoW.Me.Combat &&
                                   StyxWoW.Me.GotAlivePet &&
                                   PetManager.CurrentPetType != PetType.Felguard &&
                                   Common.SoulShardCount >= 2))),
                new Decorator(
                    ret => !SpellManager.HasSpell("Summon Felguard") || Common.SoulShardCount == 0,
                    Pet.CreateSummonPet("Imp"))
                );
        }

        #endregion

        #region Normal Rotation

        [Class(WoWClass.Warlock)]
        [Spec(TalentSpec.DemonologyWarlock)]
        [Behavior(BehaviorType.Pull)]
        [Context(WoWContext.Normal)]
        public static Composite CreateDemonologyWarlockNormalPull()
        {
            return new PrioritySelector(
                Safers.EnsureTarget(),
                Movement.CreateMoveToLosBehavior(),
                Movement.CreateEnsureMovementStoppedWithinRange(26f),
                Movement.CreateFaceTargetBehavior(),
                Spell.PreventDoubleCast("Immolate"),
                Spell.WaitForCastOrChannel(),
                Helpers.Common.CreatePetAttack(),
                Spell.Buff("Immolate", true),
                Movement.CreateMoveToTargetBehavior(true, 28f)
                );
        }

        [Class(WoWClass.Warlock)]
        [Spec(TalentSpec.DemonologyWarlock)]
        [Behavior(BehaviorType.Combat)]
        [Context(WoWContext.Normal)]
        public static Composite CreateDemonologyWarlockNormalCombat()
        {
            return new PrioritySelector(
                Safers.EnsureTarget(),
                Movement.CreateMoveToLosBehavior(),
                Movement.CreateEnsureMovementStoppedWithinRange(26f),
                Movement.CreateFaceTargetBehavior(),
                Spell.PreventDoubleCast("Immolate"),
                Spell.WaitForCastOrChannel(),
                Helpers.Common.CreatePetAttack(),
                Helpers.Common.CreateInterruptSpellCast(ret => StyxWoW.Me.CurrentTarget),

                // Cooldowns
                Spell.Cast(
                    "Soulshatter",
                    ret => StyxWoW.Me,
                    ret => SpellManager.HasSpell("Soulshatter") &&
                           (Common.SoulShardCount >= 2 || StyxWoW.Me.HealthPercent <= 45) &&
                           Unit.NearbyUnfriendlyUnits.Any(u => u.IsTargetingMeOrPet)),
                new Throttle(2, Spell.Cast(
                    "Demonic Empowerment",
                    ret => StyxWoW.Me,
                    ret => StyxWoW.Me.GotAlivePet && !StyxWoW.Me.Pet.HasAura("Demonic Empowerment"))),
                Spell.Cast("Death Coil", ret => StyxWoW.Me.HealthPercent <= 70),

                CreateSoulShardDrainBehavior(urgentOnly: true),

                new Decorator(ret => ShouldCastFelguardIntercept(requireFleeing: true),
                    Pet.CreateCastPetAction("Intercept")),
                // WotLK: Felguard AoE is Cleave, not Felstorm (Felstorm replaced Cleave in Cata 4.0.1)
                new Decorator(ret => ShouldCastFelguardCleave(requireCombat: false),
                    Pet.CreateCastPetAction("Cleave")),
                // AoE rotation
                Spell.BuffSelf("Shadowflame",
                            ret => SpellManager.HasSpell("Shadowflame") &&
                                   Unit.NearbyUnfriendlyUnits.Count(u => u.DistanceSqr < 10 * 10 && StyxWoW.Me.IsSafelyFacing(u, 90)) >= 3),

                Spell.BuffSelf("Howl of Terror", ret => Unit.NearbyUnfriendlyUnits.Count(u => u.DistanceSqr < 10 * 10) >= 3),
                Spell.Buff("Fear", ret => Targeting.Instance.TargetList.ElementAtOrDefault(1), ret => StyxWoW.Me.CurrentTarget != null && !StyxWoW.Me.CurrentTarget.HasAura("Fear")),

                CreateSoulShardDrainBehavior(urgentOnly: false),

                // Single target rotation
                Spell.BuffSelf("Metamorphosis", ret => StyxWoW.Me.CurrentTarget != null && StyxWoW.Me.CurrentTarget.HealthPercent > 35),
                Spell.Buff("Immolate", true, ret => StyxWoW.Me.CurrentTarget != null && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire) && StyxWoW.Me.CurrentTarget.HealthPercent > 25),
                Spell.Buff("Curse of Agony", true, ret => StyxWoW.Me.CurrentTarget != null && StyxWoW.Me.CurrentTarget.HealthPercent > 30),
                Spell.Buff("Corruption", true, ret => StyxWoW.Me.CurrentTarget != null && StyxWoW.Me.CurrentTarget.HealthPercent > 25),
                Spell.Cast("Shadow Bolt", ret => StyxWoW.Me.ActiveAuras.ContainsKey("Shadow Trance")),
                Spell.Cast("Soul Fire", ret => StyxWoW.Me.ActiveAuras.ContainsKey("Decimation")),
                Spell.Cast("Incinerate", ret => StyxWoW.Me.ActiveAuras.ContainsKey("Molten Core") && StyxWoW.Me.CurrentTarget != null && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire)),
                Spell.Cast("Shadow Bolt"),
                Helpers.Common.CreateUseWand(ret => StyxWoW.Me.ManaPercent < 15 && (!SpellManager.CanCast("Life Tap") || StyxWoW.Me.HealthPercent <= 50)),

                Movement.CreateMoveToTargetBehavior(true, 28f)
                );
        }

        #endregion

        #region Battleground Rotation

        [Class(WoWClass.Warlock)]
        [Spec(TalentSpec.DemonologyWarlock)]
        [Behavior(BehaviorType.Pull)]
        [Behavior(BehaviorType.Combat)]
        [Context(WoWContext.Battlegrounds)]
        public static Composite CreateDemonologyWarlockPvPPullAndCombat()
        {
            return new PrioritySelector(
                Safers.EnsureTarget(),
                Movement.CreateMoveToLosBehavior(),
                Movement.CreateEnsureMovementStoppedWithinRange(26f),
                Movement.CreateFaceTargetBehavior(),
                Spell.WaitForCast(true),
                Helpers.Common.CreatePetAttack(),
                Helpers.Common.CreateInterruptSpellCast(ret => StyxWoW.Me.CurrentTarget),

                // Cooldowns
                Spell.BuffSelf("Soulshatter", ret => Unit.NearbyUnfriendlyUnits.Any(u => u.IsTargetingMeOrPet)),
                Spell.Cast("Death Coil", ret => StyxWoW.Me.HealthPercent <= 70), 
                    
                new Decorator(ret => ShouldCastFelguardIntercept(requireFleeing: false),
                    Pet.CreateCastPetAction("Intercept")),
                // WotLK: Felguard AoE is Cleave, not Felstorm (Felstorm replaced Cleave in Cata 4.0.1)
                new Decorator(ret => ShouldCastFelguardCleave(requireCombat: false),
                    Pet.CreateCastPetAction("Cleave")),

                // AoE rotation
                Spell.BuffSelf("Shadowflame",
                            ret => Unit.NearbyUnfriendlyUnits.Count(u => u.DistanceSqr < 10 * 10 && StyxWoW.Me.IsSafelyFacing(u, 90)) >= 3),

                Spell.BuffSelf("Howl of Terror", ret => Unit.NearbyUnfriendlyUnits.Count(u => u.DistanceSqr < 10 * 10) >= 3),
                // Dimishing returns fucks Fear up. Avoid using it until a proper DR logic.
                //Spell.Buff("Fear", ret => Targeting.Instance.TargetList.ElementAtOrDefault(1)),

                Spell.Buff("Curse of Tongues", ret => StyxWoW.Me.CurrentTarget.PowerType == WoWPowerType.Mana),
                // WotLK QC: Fixed spell name — "Curse of the Elements" (with "the")
                Spell.Buff("Curse of the Elements", ret => StyxWoW.Me.CurrentTarget.PowerType != WoWPowerType.Mana),
                // Single target rotation
                Spell.BuffSelf("Metamorphosis"),
                Spell.Buff("Immolate", true),
                // WotLK: Curse of Doom removed from PvP — CoT/CoE above are more valuable, only one curse allowed per target
                Spell.Buff("Corruption", true),
                Spell.Cast("Shadow Bolt", ret => StyxWoW.Me.ActiveAuras.ContainsKey("Shadow Trance")),
                Spell.Cast("Incinerate", ret => StyxWoW.Me.ActiveAuras.ContainsKey("Molten Core")),
                Spell.Cast("Soul Fire", ret => StyxWoW.Me.ActiveAuras.ContainsKey("Decimation")),
                Spell.Cast("Shadow Bolt"),

                Movement.CreateMoveToTargetBehavior(true, 28f)
                );
        }

        #endregion

        #region Instance Rotation

        [Class(WoWClass.Warlock)]
        [Spec(TalentSpec.DemonologyWarlock)]
        [Behavior(BehaviorType.Pull)]
        [Behavior(BehaviorType.Combat)]
        [Context(WoWContext.Instances)]
        public static Composite CreateDemonologyWarlockInstancePullAndCombat()
        {
            return new PrioritySelector(
                Safers.EnsureTarget(),
                Movement.CreateMoveToLosBehavior(),
                Movement.CreateEnsureMovementStoppedWithinRange(26f),
                Movement.CreateFaceTargetBehavior(),
                Spell.PreventDoubleCast("Immolate"),
                Spell.PreventDoubleCast("Seed of Corruption"),
                Spell.WaitForCastOrChannel(),
                Helpers.Common.CreatePetAttack(),
                Helpers.Common.CreateInterruptSpellCast(ret => StyxWoW.Me.CurrentTarget),

                // Cooldowns
                Spell.Cast(
                    "Soulshatter",
                    ret => StyxWoW.Me,
                    ret => SpellManager.HasSpell("Soulshatter") &&
                           StyxWoW.Me.Combat &&
                           (Common.SoulShardCount >= 2 || StyxWoW.Me.HealthPercent <= 45) &&
                           Unit.NearbyUnfriendlyUnits.Any(u => u.CurrentTargetGuid == StyxWoW.Me.Guid)),
                new Throttle(2, Spell.Cast(
                    "Demonic Empowerment",
                    ret => StyxWoW.Me,
                    ret => StyxWoW.Me.GotAlivePet && !StyxWoW.Me.Pet.HasAura("Demonic Empowerment"))),
                Spell.Cast(
                    "Death Coil",
                    ret => StyxWoW.Me.HealthPercent <= 30 &&
                           Unit.NearbyUnfriendlyUnits.Any(u => u.CurrentTargetGuid == StyxWoW.Me.Guid)),

                new Decorator(
                    ret => ShouldCastFelguardCleave(requireCombat: true),
                    Pet.CreateCastPetAction("Cleave")),
                new Decorator(
                    ret => ShouldCastFelguardIntercept(requireFleeing: true),
                    Pet.CreateCastPetAction("Intercept")),

                CreateSoulShardDrainBehavior(urgentOnly: true),

                // AoE rotation
                new Decorator(
                    ret => GetEngagedInstanceUnits().Count() >= 3,
                    new PrioritySelector(
                        Spell.BuffSelf("Metamorphosis"),
                        Spell.BuffSelf(
                            "Immolation Aura",
                            ret => StyxWoW.Me.ActiveAuras.ContainsKey("Metamorphosis") &&
                                   Unit.NearbyUnfriendlyUnits.Any(u => u.Combat && u.DistanceSqr <= 10 * 10)),
                        Spell.BuffSelf(
                            "Shadowflame",
                            ret => SpellManager.HasSpell("Shadowflame") &&
                                   Unit.NearbyUnfriendlyUnits.Count(u => u.Combat && u.DistanceSqr < 10 * 10 && StyxWoW.Me.IsSafelyFacing(u, 90)) >= 3),
                        Spell.Buff(
                            "Seed of Corruption",
                            true,
                            ret =>
                            {
                                var engaged = GetEngagedInstanceUnits().ToList();
                                bool allowBossSeed = engaged.Count(a => !a.IsBoss() && a.HealthPercent > 25) >= 2;
                                return engaged.FirstOrDefault(u => u.HealthPercent > 25 &&
                                                                   (!u.IsBoss() || allowBossSeed) &&
                                                                   Unit.CanOffTargetDotUnit(u) &&
                                                                   !u.HasMyAura("Seed of Corruption") &&
                                                                   u.InLineOfSpellSight &&
                                                                   u.DistanceSqr <= 30 * 30);
                            },
                            ret => SpellManager.HasSpell("Seed of Corruption") &&
                                   StyxWoW.Me.ManaPercent > 20 &&
                                   (StyxWoW.Me.CurrentTarget == null ||
                                    !CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.IsPriorityEnemyHealerAddUnit(StyxWoW.Me.CurrentTarget))),
                        Spell.CastOnGround(
                            "Rain of Fire",
                            ret =>
                            {
                                var cluster = Clusters.GetBestUnitForCluster(GetEngagedInstanceUnits(), ClusterType.Radius, 8f);
                                return cluster != null ? cluster.Location : WoWPoint.Zero;
                            },
                            ret => !StyxWoW.Me.IsMoving &&
                                   StyxWoW.Me.ManaPercent > 30 &&
                                   (!SpellManager.HasSpell("Seed of Corruption") || GetEngagedInstanceUnits().Count() >= 4) &&
                                   GetEngagedInstanceUnits().Count(u => u.HealthPercent > 30) >= 3),
                        Spell.Buff(
                            "Corruption",
                            true,
                            ret => GetEngagedInstanceUnits()
                                .FirstOrDefault(u => u.HealthPercent > 30 && Unit.CanOffTargetDotUnit(u) && !u.HasMyAura("Corruption") && u.InLineOfSpellSight && u.DistanceSqr <= 30 * 30),
                            ret => GetEngagedInstanceUnits().Count(u => u.HasMyAura("Corruption")) < 3)
                        )),

                CreateSoulShardDrainBehavior(urgentOnly: false),

                // Single target rotation
                Spell.BuffSelf(
                    "Metamorphosis",
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           (StyxWoW.Me.CurrentTarget.IsBoss() || (StyxWoW.Me.CurrentTarget.Elite && StyxWoW.Me.CurrentTarget.HealthPercent > 80))),
                Spell.Cast("Shadow Bolt", ret => StyxWoW.Me.ActiveAuras.ContainsKey("Shadow Trance")),
                Spell.Cast(
                    "Soul Fire",
                    ret => StyxWoW.Me.ActiveAuras.ContainsKey("Decimation") &&
                           StyxWoW.Me.CurrentTarget != null &&
                           !StyxWoW.Me.CurrentTarget.IsBoss() &&
                           StyxWoW.Me.CurrentTarget.HealthPercent <= 35),
                Spell.Buff(
                    "Curse of the Elements",
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           (StyxWoW.Me.CurrentTarget.IsBoss() || (StyxWoW.Me.CurrentTarget.Elite && StyxWoW.Me.CurrentTarget.HealthPercent > 65)) &&
                           !StyxWoW.Me.CurrentTarget.HasAnyAura("Curse of the Elements", "Earth and Moon", "Ebon Plague")),
                Spell.Buff(
                    "Curse of Doom",
                    true,
                    ret => SpellManager.HasSpell("Curse of Doom") &&
                           StyxWoW.Me.CurrentTarget != null &&
                           StyxWoW.Me.CurrentTarget.IsBoss() &&
                           StyxWoW.Me.CurrentTarget.HealthPercent > 50 &&
                           !StyxWoW.Me.CurrentTarget.HasMyAura("Curse of the Elements") &&
                           !Spell.DoubleCastPreventionDict.ContainsKey("Curse of the Elements") &&
                           StyxWoW.Me.CurrentTarget.HasAnyAura("Curse of the Elements", "Earth and Moon", "Ebon Plague")),
                Spell.Buff(
                    "Curse of Agony",
                    true,
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           !Spell.DoubleCastPreventionDict.ContainsKey("Curse of the Elements") &&
                           !Spell.DoubleCastPreventionDict.ContainsKey("Curse of Doom") &&
                           !StyxWoW.Me.CurrentTarget.HasMyAura("Curse of the Elements") &&
                           !StyxWoW.Me.CurrentTarget.HasMyAura("Curse of Doom") &&
                           (StyxWoW.Me.CurrentTarget.IsBoss() || StyxWoW.Me.CurrentTarget.HealthPercent > 35)),
                Spell.Buff(
                    "Corruption",
                    true,
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           (StyxWoW.Me.CurrentTarget.IsBoss() || StyxWoW.Me.CurrentTarget.HealthPercent > 25)),
                Spell.Buff(
                    "Immolate",
                    true,
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire) &&
                           (StyxWoW.Me.CurrentTarget.IsBoss() || StyxWoW.Me.CurrentTarget.HealthPercent > 30)),
                Spell.Cast("Shadow Bolt", ret => StyxWoW.Me.ActiveAuras.ContainsKey("Shadow Trance")),
                Spell.Cast("Soul Fire", ret => StyxWoW.Me.ActiveAuras.ContainsKey("Decimation")),
                Spell.Cast(
                    "Incinerate",
                    ret => StyxWoW.Me.ActiveAuras.ContainsKey("Molten Core") &&
                           StyxWoW.Me.CurrentTarget != null &&
                           !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire)),
                Spell.Cast("Shadow Bolt"),
                Helpers.Common.CreateUseWand(ret => StyxWoW.Me.ManaPercent < 15 && (!SpellManager.CanCast("Life Tap") || StyxWoW.Me.HealthPercent <= 50)),

                Movement.CreateMoveToTargetBehavior(true, 28f)
                );
        }

        #endregion
    }
}