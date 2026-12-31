using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using CommonBehaviors.Actions;
using Styx;
using Styx.Helpers;
using Styx.Logic;
using Styx.Logic.Pathing;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;
using TreeSharp;
using Action = TreeSharp.Action;

#if USE_DUNGEONBUDDY_DLL
using Bots.DungeonBuddyDll;
using Bots.DungeonBuddyDll.Profiles;
using Bots.DungeonBuddyDll.Attributes;
using Bots.DungeonBuddyDll.Helpers;
namespace Bots.DungeonBuddyDll.Dungeon_Scripts.Wrath_of_the_Lich_King
#else
    using Bots.DungeonBuddy.Profiles;
    using Bots.DungeonBuddy.Attributes;
    using Bots.DungeonBuddy.Helpers;
namespace Bots.DungeonBuddy.Dungeon_Scripts.Wrath_of_the_Lich_King
#endif
{
    public class TheNexusHeroic : Dungeon
    {
        #region Overrides of Dungeon

        public override uint DungeonId { get { return 226; } }

        public override WoWPoint Entrance { get { return new WoWPoint(3900.531, 6985.386, 69.4887); } }

        public override void RemoveTargetsFilter(List<WoWObject> units)
        {
            units.RemoveAll(
                obj =>
                    {
                        var unit = obj as WoWUnit;
                        if (unit != null)
                        {
                            if (unit.IsNonAttackable)
                                return true;
                            if (unit.Entry == 26763 && unit.HasAura("Rift Shield")) // Anomalus
                                return true;
                            if (unit.Entry == 26793 &&
                                (unit.HasAura(48082) || unit.HasAura("Seed Pod") ||
                                 (!unit.Combat && !unit.IsTargetingMyPartyMember && !unit.IsTargetingMeOrPet)))
                                return true;
                        }
                        return false;
                    });
        }

        public override void IncludeTargetsFilter(List<WoWObject> incomingunits, HashSet<WoWObject> outgoingunits)
        {
            foreach (var obj in incomingunits)
            {
                var unit = obj as WoWUnit;
                if (unit != null)
                {
                    if (unit.Entry == 26918 && !unit.Dead && unit.Attackable && unit.Combat) // Chaotic Rift
                        outgoingunits.Add(unit);
                }
            }
        }

        public override void WeighTargetsFilter(List<Targeting.TargetPriority> units)
        {
            bool ormorokDead = BossManager.Bosses.Any(b => b.Entry == 26794 && b.IsDead);
            bool hasNonFrayerCombatTarget = !ormorokDead && units.Any(p =>
            {
                var u = p.Object as WoWUnit;
                return u != null && u.IsValid && !u.Dead &&
                       (u.Combat || u.IsTargetingMyPartyMember || u.IsTargetingMeOrPet) &&
                       u.Entry != 26793;
            });

            foreach (var priority in units)
            {
                var unit = priority.Object as WoWUnit;
                if (unit != null)
                {
                    if (!StyxWoW.Me.IsHealer() && unit.Entry == 26918) // Chaotic Rift
                        priority.Score += 500;
                    else if (!StyxWoW.Me.IsHealer() &&
                             !unit.Dead &&
                             !unit.IsNonAttackable &&
                             (unit.Combat || unit.IsTargetingMyPartyMember || unit.IsTargetingMeOrPet) &&
                             (string.Equals(unit.Name, "Alliance Cleric", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(unit.Name, "Horde Cleric", StringComparison.OrdinalIgnoreCase)))
                        priority.Score += 2500;
                    else if (hasNonFrayerCombatTarget && unit.Entry == 26793) // Crystalline Frayer (Seed Pod while Ormorok alive)
                        priority.Score -= 5000;
                }
            }
        }

        #endregion

        [EncounterHandler(26731, "Grand Magus Telestra", Mode = CallBehaviorMode.Proximity, BossRange = 65)]
        public Composite GrandMagusTelestraEncounter()
        {
            var trashTankLoc = new WoWPoint(545.6187, 108.4139, -16.63844);
            var trashLoc = new WoWPoint(518.0992, 90.58775, -16.12559);

            WoWUnit boss = null, trash = null;
            return new PrioritySelector(
                ctx => boss = ctx as WoWUnit,
                new Decorator(
                    ctx => !boss.Combat && !StyxWoW.Me.Combat && Math.Abs(boss.Z - StyxWoW.Me.Z) < 8f,
                    new PrioritySelector(
                        ctx => trash = ScriptHelpers.GetUnfriendlyNpsAtLocation(() => trashLoc, 10, u => true).FirstOrDefault(),
                        ScriptHelpers.CreatePullNpcToLocation(ctx => trash != null, () => trash, () => trashTankLoc, 10)))
                );
        }

        [EncounterHandler(26763, "Anomalus")]
        public Composite AnomalusEncounter()
        {
            WoWUnit boss = null;
            return new PrioritySelector(
                ctx => boss = ctx as WoWUnit
                );
        }

        [EncounterHandler(26794, "Ormorok the Tree-Shaper")]
        public Composite OrmorokTheTreeShaperEncounter()
        {
            WoWUnit boss = null;
            return new PrioritySelector(
                ctx => boss = ctx as WoWUnit,
                ScriptHelpers.CreateRunAwayFromBad(ctx => true, 10, 27079) // Crystal Spike Trigger
                );
        }

        [EncounterHandler(26723, "Keristrasza", Mode = CallBehaviorMode.Proximity)]
        public Composite KeristraszaEncounter()
        {
            var faceTimer = new Stopwatch();
            var jumpTimer = new Stopwatch();
            WoWUnit boss = null;
            return new PrioritySelector(
                ctx => boss = ctx as WoWUnit,
                ScriptHelpers.CreateClearAreaThenInteractWithObjects(
                    () => boss.Location,
                    60,
                    u => u != boss && !u.IsNonAttackable,
                    ScriptHelpers.SelectNexusSphereToInteract,
                    u => u != boss,
                    () => !boss.Combat && (BossManager.CurrentBoss == null || BossManager.CurrentBoss.Entry == 26723)),
                new Decorator(
                    ctx => boss.Combat,
                    new PrioritySelector(
                        ctx => { return ctx; },
                        new Action(
                            ctx =>
                            {
                                if (jumpTimer.IsRunning && jumpTimer.ElapsedMilliseconds >= 150)
                                {
                                    WoWMovement.MoveStop(WoWMovement.MovementDirection.JumpAscend);
                                    jumpTimer.Reset();
                                }
                                else if (!jumpTimer.IsRunning &&
                                         StyxWoW.Me.HasAura("Intense Cold") &&
                                         StyxWoW.Me.Auras["Intense Cold"].StackCount >= 2)
                                {
                                    WoWMovement.Move(WoWMovement.MovementDirection.JumpAscend);
                                    jumpTimer.Restart();
                                }
                                return RunStatus.Failure;
                            }),
                        new Action(
                            ctx =>
                                {
                                    var bossToMeFacing = WoWMathHelper.CalculateNeededFacing(boss.Location, StyxWoW.Me.Location);
                                    var bossRotation = WoWMathHelper.NormalizeRadian(boss.Rotation);
                                    var facingDifference = WoWMathHelper.NormalizeRadian(bossToMeFacing - bossRotation);
                                    var moveTo = WoWMathHelper.CalculatePointAtSide(
                                        boss.Location, boss.Rotation, (float) boss.Distance, facingDifference > Math.PI);
                                    // make sure
                                    if (StyxWoW.Me.IsFollower() &&
                                        !StyxWoW.Me.IsCasting &&
                                        !StyxWoW.Me.IsChanneling &&
                                        !boss.IsCasting &&
                                        StyxWoW.Me.Location.DistanceSqr(moveTo) > 5 * 5 &&
                                        (!Navigator.IsNavigatorLoaded || Navigator.FindDistanceToWall(moveTo, 5f) > 1.25f))
                                    {
                                        if (!faceTimer.IsRunning)
                                            faceTimer.Start();
                                        if (faceTimer.ElapsedMilliseconds > 2000)
                                            Navigator.MoveTo(moveTo);
                                    }
                                    else if (faceTimer.IsRunning)
                                        faceTimer.Reset();
                                    return RunStatus.Failure;
                                })
                        ))
                );
        }
    }
}