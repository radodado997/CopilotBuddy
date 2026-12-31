using System.Collections.Generic;
using System.Linq;
using CommonBehaviors.Actions;
using Singular.Dynamics;
using Singular.Helpers;
using Singular.Managers;
using Singular.Settings;
using Styx;
using Styx.Combat.CombatRoutine;
using Styx.Helpers;
using Styx.Logic.Combat;
using Styx.Logic.Pathing;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;
using TreeSharp;
using Action = TreeSharp.Action;

namespace Singular.ClassSpecific.Mage
{
    public class Frost
    {
        // WotLK Level 60: Ice Lance (66), Frostfire Bolt (75) and Mirror Image (80) are not trainable — the
        // level 80 lists below use these to fall back to Frostbolt / Fire Blast instead of dead entries.
        private static bool HasIceLance { get { return SpellManager.HasSpell("Ice Lance"); } }
        private static bool HasFrostfireBolt { get { return SpellManager.HasSpell("Frostfire Bolt"); } }
        private static bool HasMirrorImage { get { return SpellManager.HasSpell("Mirror Image"); } }

        private static IEnumerable<WoWUnit> GetEngagedInstanceUnits()
        {
            return Unit.GetEngagedInstanceUnits();
        }

        #region Normal Rotation

        [Class(WoWClass.Mage)]
        [Spec(TalentSpec.FrostMage)]
        [Behavior(BehaviorType.Pull)]
        [Context(WoWContext.Normal)]
        public static Composite CreateFrostMageNormalPull()
        {
            return new PrioritySelector(
                Safers.EnsureTarget(),
                Common.CreateStayAwayFromFrozenTargetsBehavior(),
                Movement.CreateMoveToLosBehavior(),
                Movement.CreateFaceTargetBehavior(),
                Spell.WaitForCastOrChannel(),
                Helpers.Common.CreatePetAttack(),
                new Decorator(ctx => SingularSettings.Instance.DisablePetUsage && StyxWoW.Me.GotAlivePet,
                    new Action(ctx => Lua.DoString("PetDismiss()"))),
                // We want our pet alive !
                new Decorator(
                    ret => !SingularSettings.Instance.DisablePetUsage && !StyxWoW.Me.GotAlivePet && PetManager.PetTimer.IsFinished && SpellManager.CanCast("Summon Water Elemental"),
                    new Sequence(
                        new Action(ret => PetManager.CallPet("Summon Water Elemental")),
                        Helpers.Common.CreateWaitForLagDuration())),
                Spell.Cast("Frostbolt", ret => !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Frost)),
                // WotLK Level 60: no Frostfire Bolt (75) — Fireball is the frost-immune fallback.
                Spell.Cast("Frostfire Bolt", ret => HasFrostfireBolt),
                Spell.Cast("Fireball"),
                Movement.CreateMoveToTargetBehavior(true, 29f)
                );
        }

        [Class(WoWClass.Mage)]
        [Spec(TalentSpec.FrostMage)]
        [Behavior(BehaviorType.Combat)]
        [Context(WoWContext.Normal)]
        public static Composite CreateFrostMageNormalCombat()
        {
            return new PrioritySelector(
                Safers.EnsureTarget(),
                Common.CreateStayAwayFromFrozenTargetsBehavior(),
                Movement.CreateMoveToLosBehavior(),
                Movement.CreateFaceTargetBehavior(),
                Spell.WaitForCastOrChannel(),
                Helpers.Common.CreatePetAttack(),
                new Decorator(
                    ret => !Spell.IsGlobalCooldown(),
                    new PrioritySelector(

                // We want our pet alive !
                new Decorator(
                    ret => !StyxWoW.Me.GotAlivePet && PetManager.PetTimer.IsFinished && SpellManager.CanCast("Summon Water Elemental"),
                    new Sequence(
                        new Action(ret => PetManager.CallPet("Summon Water Elemental")),
                        Helpers.Common.CreateWaitForLagDuration())),

                // Defensive stuff
                new Decorator(
                    ret => StyxWoW.Me.ActiveAuras.ContainsKey("Ice Block"),
                    new ActionIdle()),
                Spell.BuffSelf("Ice Block", ret => StyxWoW.Me.HealthPercent < 20 && !StyxWoW.Me.ActiveAuras.ContainsKey("Hypothermia")),

                // Cooldowns
                Spell.BuffSelf("Evocation",
                    ret => StyxWoW.Me.ManaPercent < 30 || (TalentManager.HasGlyph("Evocation") && StyxWoW.Me.HealthPercent < 50)),
                Spell.BuffSelf("Fire Ward", ret => StyxWoW.Me.HealthPercent <= 80),
                Spell.BuffSelf("Mana Shield", ret => StyxWoW.Me.HealthPercent <= 60),

                new Decorator(
                    ret => Unit.NearbyUnfriendlyUnits.Count(u => u.IsTargetingMeOrPet) >= 3,
                    new PrioritySelector(
                        // WotLK Level 60: Mirror Image is level 80.
                        Spell.BuffSelf("Mirror Image", ret => HasMirrorImage),
                        Spell.BuffSelf("Icy Veins")
                        )),
                Common.CreateUseManaGemBehavior(ret => StyxWoW.Me.ManaPercent < 80),

                new Decorator(
                    ret => !Unit.NearbyUnfriendlyUnits.Any(u => u.DistanceSqr < 10 * 10 && u.IsCrowdControlled()),
                    new PrioritySelector(
                        Pet.CreateCastPetActionOnLocation("Freeze", ret => !StyxWoW.Me.Mounted && !StyxWoW.Me.CurrentTarget.HasAura("Frost Nova") && StyxWoW.Me.GotAlivePet && StyxWoW.Me.Pet.ManaPercent >= 12),
                        Spell.BuffSelf("Frost Nova", 
                            ret => Unit.NearbyUnfriendlyUnits.Any(u => 
                                            u.DistanceSqr <= 8 * 8 && !u.HasAura("Freeze") && 
                                            !u.HasAura("Frost Nova") && !u.Stunned))
                        )),
                
                Common.CreateMagePolymorphOnAddBehavior(),
                // Rotation
                Spell.Cast("Deep Freeze", 
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           (StyxWoW.Me.ActiveAuras.ContainsKey("Fingers of Frost") ||
                            StyxWoW.Me.CurrentTarget.HasAura("Freeze") ||
                            StyxWoW.Me.CurrentTarget.HasAura("Frost Nova"))),
                new Decorator(
                    ret => StyxWoW.Me.HasAnyAura("Fireball!", "Brain Freeze") && StyxWoW.Me.CurrentTarget != null,
                    new PrioritySelector(
                        Spell.Cast("Frostfire Bolt", ret => HasFrostfireBolt && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire) && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Frost)),
                        Spell.Cast("Fireball", ret => !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire))
                        )),
                // WotLK Level 60: Ice Lance is level 66 — inert until trained.
                Spell.Cast("Ice Lance",
                    ret => HasIceLance &&
                           StyxWoW.Me.CurrentTarget != null &&
                           (StyxWoW.Me.ActiveAuras.ContainsKey("Fingers of Frost") ||
                            StyxWoW.Me.CurrentTarget.HasAura("Freeze") ||
                            StyxWoW.Me.CurrentTarget.HasAura("Frost Nova") ||
                            StyxWoW.Me.IsMoving)),
                // Level 60 movement filler: instant Fire Blast instead of Ice Lance.
                Spell.Cast("Fire Blast",
                    ret => StyxWoW.Me.IsMoving && StyxWoW.Me.CurrentTarget != null && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire)),
                Spell.Cast("Frostbolt", ret => StyxWoW.Me.CurrentTarget != null && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Frost)),
                // Frost-immune targets.
                Spell.Cast("Fireball", ret => StyxWoW.Me.CurrentTarget != null && StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Frost)),
                Spell.Cast("Frostfire Bolt", ret => HasFrostfireBolt && StyxWoW.Me.CurrentTarget != null && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire)))),
                Movement.CreateMoveToTargetBehavior(true, 29f)
                );
        }

        #endregion

        #region Battleground Rotation

        [Class(WoWClass.Mage)]
        [Spec(TalentSpec.FrostMage)]
        [Behavior(BehaviorType.Pull)]
        [Behavior(BehaviorType.Combat)]
        [Context(WoWContext.Battlegrounds)]
        public static Composite CreateFrostMagePvPPullAndCombat()
        {
            return new PrioritySelector(
                Safers.EnsureTarget(),
                Common.CreateStayAwayFromFrozenTargetsBehavior(),
                Movement.CreateMoveToLosBehavior(),
                Movement.CreateFaceTargetBehavior(),
                Spell.WaitForCastOrChannel(),
                Helpers.Common.CreatePetAttack(),
                new Decorator(
                    ret => !Spell.IsGlobalCooldown(),
                    new PrioritySelector(

                // We want our pet alive !
                new Decorator(
                    ret => !StyxWoW.Me.GotAlivePet && PetManager.PetTimer.IsFinished && SpellManager.CanCast("Summon Water Elemental"),
                    new Sequence(
                        new Action(ret => PetManager.CallPet("Summon Water Elemental")),
                        Helpers.Common.CreateWaitForLagDuration())),

                // Defensive stuff
                new Decorator(
                    ret => StyxWoW.Me.ActiveAuras.ContainsKey("Ice Block"),
                    new ActionIdle()),
                Spell.BuffSelf("Ice Block", ret => StyxWoW.Me.HealthPercent < 10 && !StyxWoW.Me.ActiveAuras.ContainsKey("Hypothermia")),
                Spell.BuffSelf("Blink", ret => StyxWoW.Me.IsStunned() || StyxWoW.Me.IsRooted()),
                Spell.BuffSelf("Mana Shield", ret => StyxWoW.Me.HealthPercent <= 75),
                Pet.CreateCastPetActionOnLocation("Freeze", ret => !StyxWoW.Me.Mounted && !StyxWoW.Me.CurrentTarget.HasAura("Frost Nova") && StyxWoW.Me.GotAlivePet && StyxWoW.Me.Pet.ManaPercent >= 12),
                Spell.BuffSelf("Frost Nova", ret => Unit.NearbyUnfriendlyUnits.Any(u => u.DistanceSqr <= 8 * 8 && !u.HasAura("Freeze") && !u.HasAura("Frost Nova") && !u.Stunned)),

                Common.CreateUseManaGemBehavior(ret => StyxWoW.Me.ManaPercent < 80),
                // Cooldowns
                Spell.BuffSelf("Evocation", ret => StyxWoW.Me.ManaPercent < 30),
                // WotLK Level 60: Mirror Image is level 80.
                Spell.BuffSelf("Mirror Image", ret => HasMirrorImage),
                Spell.BuffSelf("Fire Ward", ret => StyxWoW.Me.HealthPercent <= 75),
                Spell.BuffSelf("Icy Veins"),

                // Rotation
                Spell.Cast("Deep Freeze",
                    ret => StyxWoW.Me.ActiveAuras.ContainsKey("Fingers of Frost") ||
                           StyxWoW.Me.CurrentTarget.HasAura("Freeze") ||
                           StyxWoW.Me.CurrentTarget.HasAura("Frost Nova")),
                new Decorator(
                    ret => StyxWoW.Me.HasAnyAura("Fireball!", "Brain Freeze") && StyxWoW.Me.CurrentTarget != null,
                    new PrioritySelector(
                        Spell.Cast("Frostfire Bolt", ret => HasFrostfireBolt && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire) && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Frost)),
                        Spell.Cast("Fireball", ret => !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire))
                        )),
                // WotLK Level 60: Ice Lance is level 66 — inert until trained.
                Spell.Cast("Ice Lance",
                    ret => HasIceLance &&
                           (StyxWoW.Me.ActiveAuras.ContainsKey("Fingers of Frost") ||
                            StyxWoW.Me.CurrentTarget.HasAura("Freeze") ||
                            StyxWoW.Me.CurrentTarget.HasAura("Frost Nova") ||
                            StyxWoW.Me.IsMoving)),
                // Level 60 movement filler: instant Fire Blast instead of Ice Lance.
                Spell.Cast("Fire Blast",
                    ret => StyxWoW.Me.IsMoving && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire)),
                Spell.Cast("Frostbolt"))),

                Movement.CreateMoveToTargetBehavior(true, 29f)
                );
        }

        #endregion

        #region Instance Rotation

        private static WoWUnit? GetDungeonCounterspellTarget()
        {
            var me = StyxWoW.Me;
            if (me == null || !Styx.PartyGrind.SquadContext.IsDungeonModeActive)
                return null;

            bool IsInterruptibleCandidate(WoWUnit? unit) =>
                unit != null && unit.IsValid && !unit.Dead && unit.Attackable &&
                !unit.IsFriendly && !unit.IsCrowdControlled() &&
                (unit.Combat || unit.IsTargetingMeOrPet || unit.IsTargetingMyPartyMember) &&
                unit.IsCasting && unit.CanInterruptCurrentSpellCast;

            if (IsInterruptibleCandidate(me.CurrentTarget))
                return me.CurrentTarget;

            return GetEngagedInstanceUnits()
                .FirstOrDefault(u =>
                    IsInterruptibleCandidate(u) &&
                    u.Distance <= 30.0 &&
                    u.InLineOfSpellSight &&
                    CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.IsEnemyHealerUnitName(u.Name) &&
                    CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.IsEnemyCastingHealSpell(u.CurrentCastingSpell?.Name));
        }

        [Class(WoWClass.Mage)]
        [Spec(TalentSpec.FrostMage)]
        [Behavior(BehaviorType.Pull)]
        [Behavior(BehaviorType.Combat)]
        [Context(WoWContext.Instances)]
        public static Composite CreateFrostMageInstancePullAndCombat()
        {
            return new PrioritySelector(
                Safers.EnsureTarget(),
                Movement.CreateMoveToLosBehavior(),
                Movement.CreateFaceTargetBehavior(),
                new Decorator(
                    ret =>
                    {
                        if (!Styx.PartyGrind.SquadContext.IsDungeonModeActive)
                            return false;
                        WoWUnit csTarget = GetDungeonCounterspellTarget();
                        return csTarget != null &&
                               CopilotBuddy.Bots.PartyGrind.Logic.SquadTankBridge.IsEnemyCastingHealSpell(csTarget.CurrentCastingSpell?.Name) &&
                               SpellManager.HasSpell("Counterspell") &&
                               SpellManager.Spells.TryGetValue("Counterspell", out WoWSpell csSpell) &&
                               csSpell != null && csSpell.CooldownTimeLeft <= System.TimeSpan.Zero &&
                               csTarget.Distance <= 30.0 && csTarget.InLineOfSpellSight;
                    },
                    new Sequence(
                        new Action(ret =>
                        {
                            if (StyxWoW.Me.IsCasting || StyxWoW.Me.ChanneledCastingSpellId != 0)
                                SpellManager.StopCasting();
                            return RunStatus.Success;
                        }),
                        Spell.Cast("Counterspell", ret => GetDungeonCounterspellTarget()))),
                Spell.Cast("Counterspell", ret => GetDungeonCounterspellTarget(),
                    ret => Styx.PartyGrind.SquadContext.IsDungeonModeActive && GetDungeonCounterspellTarget() != null),
                Spell.WaitForCastOrChannel(),
                Helpers.Common.CreatePetAttack(),
                new Decorator(
                    ret => !Spell.IsGlobalCooldown(),
                    new PrioritySelector(

                new Decorator(ctx => SingularSettings.Instance.DisablePetUsage && StyxWoW.Me.GotAlivePet,
                    new Action(ctx => Lua.DoString("PetDismiss()"))),
                // We want our pet alive !
                new Decorator(
                    ret => !SingularSettings.Instance.DisablePetUsage && !StyxWoW.Me.GotAlivePet && PetManager.PetTimer.IsFinished && SpellManager.CanCast("Summon Water Elemental"),
                    new Sequence(
                        new Action(ret => PetManager.CallPet("Summon Water Elemental")),
                        Helpers.Common.CreateWaitForLagDuration())),

                // Defensive stuff
                new Decorator(
                    ret => StyxWoW.Me.ActiveAuras.ContainsKey("Ice Block"),
                    new ActionIdle()),
                Spell.BuffSelf("Ice Block", ret => StyxWoW.Me.HealthPercent < 20 && !StyxWoW.Me.ActiveAuras.ContainsKey("Hypothermia")),
                Spell.BuffSelf("Ice Barrier", ret => StyxWoW.Me.HealthPercent <= 80 || Unit.NearbyUnfriendlyUnits.Any(u => u.Combat && u.CurrentTargetGuid == StyxWoW.Me.Guid)),

                Common.CreateMageRemoveCurseBehavior(),
                Common.CreateUseManaGemBehavior(ret => StyxWoW.Me.ManaPercent < 75),

                // Cooldowns
                Spell.BuffSelf("Evocation",
                    ret => !StyxWoW.Me.IsMoving &&
                           (StyxWoW.Me.ManaPercent < 25 || (TalentManager.HasGlyph("Evocation") && StyxWoW.Me.HealthPercent < 40))),
                // WotLK Level 60: Mirror Image is level 80.
                Spell.BuffSelf("Mirror Image",
                    ret => HasMirrorImage &&
                           StyxWoW.Me.CurrentTarget != null &&
                           (StyxWoW.Me.CurrentTarget.IsBoss() || GetEngagedInstanceUnits().Count() >= 3)),
                Spell.BuffSelf("Icy Veins",
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           (StyxWoW.Me.CurrentTarget.IsBoss() ||
                            (StyxWoW.Me.CurrentTarget.Elite && StyxWoW.Me.CurrentTarget.HealthPercent > 50) ||
                            GetEngagedInstanceUnits().Count() >= 3)),
                Spell.BuffSelf("Arcane Torrent",
                    ret => SpellManager.HasSpell("Arcane Torrent") && StyxWoW.Me.ManaPercent < 80),
                Spell.BuffSelf("Cold Snap",
                    ret => SpellManager.HasSpell("Cold Snap") &&
                           StyxWoW.Me.CurrentTarget != null &&
                           StyxWoW.Me.CurrentTarget.IsBoss() &&
                           StyxWoW.Me.CurrentTarget.HealthPercent > 20 &&
                           ((!StyxWoW.Me.HasAura("Icy Veins") &&
                             SpellManager.HasSpell("Icy Veins") &&
                             SpellManager.Spells["Icy Veins"].Cooldown) ||
                            (HasMirrorImage &&
                             SpellManager.Spells["Mirror Image"].Cooldown))),

                Pet.CreateCastPetActionOnLocation(
                    "Freeze",
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           !StyxWoW.Me.CurrentTarget.IsBoss() &&
                           !StyxWoW.Me.Mounted &&
                           !StyxWoW.Me.ActiveAuras.ContainsKey("Fingers of Frost") &&
                           !StyxWoW.Me.CurrentTarget.HasAura("Freeze") &&
                           !StyxWoW.Me.CurrentTarget.HasAura("Frost Nova") &&
                           StyxWoW.Me.GotAlivePet &&
                           StyxWoW.Me.Pet.ManaPercent >= 12),

                // AoE comes first
                new Decorator(
                    ret => GetEngagedInstanceUnits().Count() >= 3,
                    new PrioritySelector(
                        Spell.CastOnGround("Flamestrike", 
                            ret =>
                            {
                                var cluster = Clusters.GetBestUnitForCluster(GetEngagedInstanceUnits(), ClusterType.Radius, 8f);
                                return cluster != null ? cluster.Location : WoWPoint.Zero;
                            },
                            ret => !StyxWoW.Me.IsMoving &&
                                   StyxWoW.Me.ManaPercent > 35 &&
                                   GetEngagedInstanceUnits().Count(u => u.HealthPercent > 35) >= 4 &&
                                   !ObjectManager.GetObjectsOfType<WoWDynamicObject>().Any(o => 
                                   {
                                       var cluster = Clusters.GetBestUnitForCluster(GetEngagedInstanceUnits(), ClusterType.Radius, 8f);
                                       return o.CasterGuid == StyxWoW.Me.Guid &&
                                              o.Spell.Name == "Flamestrike" &&
                                              cluster != null &&
                                              o.Location.Distance(cluster.Location) < o.Radius;
                                   })),
                        Spell.CastOnGround("Blizzard",
                            ret =>
                            {
                                var cluster = Clusters.GetBestUnitForCluster(GetEngagedInstanceUnits(), ClusterType.Radius, 8f);
                                return cluster != null ? cluster.Location : WoWPoint.Zero;
                            },
                            ret =>
                            {
                                if (StyxWoW.Me.IsMoving || StyxWoW.Me.ManaPercent <= 25)
                                    return false;
                                var engaged = GetEngagedInstanceUnits().ToList();
                                if (engaged.Count(u => u.HealthPercent > 25) < 3)
                                    return false;
                                var cluster = Clusters.GetBestUnitForCluster(engaged, ClusterType.Radius, 8f);
                                return cluster != null && Clusters.GetClusterCount(cluster, engaged, ClusterType.Radius, 8f) >= 3;
                            }),
                        Spell.Cast("Cone of Cold", 
                            ret => Clusters.GetClusterCount(StyxWoW.Me, 
                                                            GetEngagedInstanceUnits(),
                                                            ClusterType.Cone, 10f) >= 3),
                        Spell.Cast("Arcane Explosion",
                            ret => StyxWoW.Me.ManaPercent > 30 &&
                                   Clusters.GetClusterCount(StyxWoW.Me,
                                                            GetEngagedInstanceUnits(),
                                                            ClusterType.Radius,
                                                            10f) >= 3)
                        )),

                // Rotation
                Spell.Cast("Deep Freeze",
                    ret => StyxWoW.Me.CurrentTarget != null &&
                           (StyxWoW.Me.ActiveAuras.ContainsKey("Fingers of Frost") ||
                            StyxWoW.Me.CurrentTarget.HasAura("Freeze") ||
                            StyxWoW.Me.CurrentTarget.HasAura("Frost Nova"))),
                new Decorator(
                    ret => StyxWoW.Me.HasAnyAura("Fireball!", "Brain Freeze") && StyxWoW.Me.CurrentTarget != null,
                    new PrioritySelector(
                        Spell.Cast("Frostfire Bolt", ret => HasFrostfireBolt && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire) && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Frost)),
                        Spell.Cast("Fireball", ret => !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire))
                        )),
                // WotLK Level 60: Ice Lance is level 66 — inert until trained.
                Spell.Cast("Ice Lance",
                    ret => HasIceLance &&
                           StyxWoW.Me.CurrentTarget != null &&
                           (StyxWoW.Me.ActiveAuras.ContainsKey("Fingers of Frost") ||
                            StyxWoW.Me.CurrentTarget.HasAura("Freeze") ||
                            StyxWoW.Me.CurrentTarget.HasAura("Frost Nova") ||
                            StyxWoW.Me.IsMoving)),
                // Level 60 movement filler: instant Fire Blast instead of Ice Lance.
                Spell.Cast("Fire Blast",
                    ret => StyxWoW.Me.IsMoving && StyxWoW.Me.CurrentTarget != null && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire)),
                Spell.Cast("Frostbolt", ret => StyxWoW.Me.CurrentTarget != null && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Frost)),
                // Frost-immune targets.
                Spell.Cast("Fireball", ret => StyxWoW.Me.CurrentTarget != null && StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Frost)),
                Spell.Cast("Frostfire Bolt", ret => HasFrostfireBolt && StyxWoW.Me.CurrentTarget != null && !StyxWoW.Me.CurrentTarget.IsImmune(WoWSpellSchool.Fire)),
                Helpers.Common.CreateUseWand(ret => StyxWoW.Me.ManaPercent < 10))),
                Movement.CreateMoveToTargetBehavior(true, 29f)
                );
        }

        #endregion
    }
}
