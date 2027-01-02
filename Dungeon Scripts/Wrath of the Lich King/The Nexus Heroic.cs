using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using CommonBehaviors.Actions;
using Styx;
using Styx.Helpers;
using Styx.Logic;
using Styx.Logic.Combat;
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
            var jumpTimer = new Stopwatch();
            var jumpGraceTimer = new Stopwatch();
            var jumpRetryTimer = new Stopwatch();
            var diagTimer = new Stopwatch();
            var debuffDiagTimer = new Stopwatch();
            var stepTimer = new Stopwatch();
            bool preferClockwise = false;
            WoWPoint activeMoveTarget = WoWPoint.Zero;
            float? tankAxisFacing = null;
            ulong lastBossGuid = 0UL;
            int lastColdStacks = -1;
            bool lastImmobilized = false;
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
                    ctx => !boss.Combat,
                    new Action(ctx =>
                    {
                        if (jumpTimer.IsRunning)
                        {
                            WoWMovement.MoveStop(WoWMovement.MovementDirection.JumpAscend);
                            jumpTimer.Reset();
                        }
                        jumpGraceTimer.Reset();
                        jumpRetryTimer.Reset();
                        debuffDiagTimer.Reset();
                        stepTimer.Reset();
                        activeMoveTarget = WoWPoint.Zero;
                        tankAxisFacing = null;
                        lastBossGuid = 0UL;
                        return RunStatus.Failure;
                    })),
                new Decorator(
                    ctx => boss.Combat,
                    new PrioritySelector(
                        ctx => { return ctx; },
                        new Action(
                            ctx =>
                            {
                                var me = StyxWoW.Me;
                                if (me == null || !me.IsValid || me.Dead || me.IsGhost)
                                    return RunStatus.Failure;

                                if (lastBossGuid != boss.Guid)
                                {
                                    lastBossGuid = boss.Guid;
                                    tankAxisFacing = null;
                                    activeMoveTarget = WoWPoint.Zero;
                                    stepTimer.Reset();
                                    jumpGraceTimer.Reset();
                                    jumpRetryTimer.Reset();
                                    debuffDiagTimer.Reset();
                                }

                                int coldStacks = CopilotBuddy.Bots.PartyGrind.Logic.SquadFormationService.GetIntenseColdStacks(me, out int c48094, out int c48095);
                                bool isImmobilized = CopilotBuddy.Bots.PartyGrind.Logic.SquadFormationService.IsPlayerImmobilized(me, out string rootSource);
                                bool hasCrystalChains = me.HasAura(CopilotBuddy.Bots.PartyGrind.Logic.SquadFormationService.KeristraszaCrystalChainsSpellId) ||
                                                        me.HasAura("Crystal Chains");
                                string bossCast = boss.IsCasting ? (boss.CurrentCastingSpell?.Name ?? string.Empty) : string.Empty;
                                bool castingBreath = bossCast.IndexOf("Crystalfire Breath", StringComparison.OrdinalIgnoreCase) >= 0;

                                if (jumpTimer.IsRunning && (isImmobilized || jumpTimer.ElapsedMilliseconds >= 250))
                                {
                                    WoWMovement.MoveStop(WoWMovement.MovementDirection.JumpAscend);
                                    jumpTimer.Reset();
                                }
                                if (coldStacks < 2 || isImmobilized)
                                {
                                    jumpGraceTimer.Reset();
                                    jumpRetryTimer.Reset();
                                }
                                else if (!jumpTimer.IsRunning &&
                                         (!jumpGraceTimer.IsRunning ||
                                          (jumpRetryTimer.IsRunning && jumpRetryTimer.ElapsedMilliseconds >= 2000)))
                                {
                                    WoWMovement.Move(WoWMovement.MovementDirection.JumpAscend);
                                    jumpTimer.Restart();
                                    if (!jumpGraceTimer.IsRunning)
                                        jumpGraceTimer.Restart();
                                    jumpRetryTimer.Restart();
                                }

                                WoWPlayer tank = boss.CurrentTarget as WoWPlayer;
                                if (tank == null || !tank.IsValid || tank.Dead)
                                    tank = null;
                                bool isMeTank = tank != null && tank.IsMe;
                                if (isMeTank && !tankAxisFacing.HasValue)
                                    tankAxisFacing = WoWMathHelper.CalculateNeededFacing(boss.Location, me.Location);

                                float refFacing;
                                float angleDeg = -1f;
                                if (tank != null && !tank.IsMe)
                                {
                                    float tx = tank.X - boss.X;
                                    float ty = tank.Y - boss.Y;
                                    float mx = me.X - boss.X;
                                    float my = me.Y - boss.Y;
                                    float lt = (float)Math.Sqrt(tx * tx + ty * ty);
                                    float lm = (float)Math.Sqrt(mx * mx + my * my);
                                    refFacing = WoWMathHelper.CalculateNeededFacing(boss.Location, tank.Location);
                                    if (lt > 0.25f && lm > 0.25f)
                                    {
                                        float cosA = (tx * mx + ty * my) / (lt * lm);
                                        if (cosA > 1f) cosA = 1f;
                                        if (cosA < -1f) cosA = -1f;
                                        angleDeg = (float)(Math.Acos(cosA) * (180.0 / Math.PI));
                                    }
                                }
                                else
                                {
                                    refFacing = tankAxisFacing ?? WoWMathHelper.NormalizeRadian(boss.Rotation);
                                    float bossToMeFacing = WoWMathHelper.CalculateNeededFacing(boss.Location, me.Location);
                                    float diff = WoWMathHelper.NormalizeRadian(bossToMeFacing - refFacing);
                                    if (diff > Math.PI) diff = (float)(2.0 * Math.PI - diff);
                                    angleDeg = (float)(diff * (180.0 / Math.PI));
                                }

                                float activeStepDist = activeMoveTarget != WoWPoint.Zero ? (float)me.Location.Distance(activeMoveTarget) : 0f;
                                bool logDue = !diagTimer.IsRunning || diagTimer.ElapsedMilliseconds >= 2000 ||
                                              coldStacks != lastColdStacks || isImmobilized != lastImmobilized;
                                if (logDue)
                                {
                                    if (!diagTimer.IsRunning)
                                        diagTimer.Start();
                                    else
                                        diagTimer.Restart();
                                    lastColdStacks = coldStacks;
                                    lastImmobilized = isImmobilized;
                                    Logging.WriteDebug(
                                        "[Nexus Keristrasza] char={0} angle={1:F0} dBoss={2:F1} cold={3} c94={4} c95={5} chains={6} rooted={7} rootSrc={8} moving={9} casting={10} bossCast={11} step={12:F1}",
                                        me.Name, angleDeg, boss.Distance, coldStacks, c48094, c48095, hasCrystalChains,
                                        isImmobilized, rootSource, me.IsMoving, me.IsCasting || me.IsChanneling, bossCast, activeStepDist);
                                }

                                if (coldStacks >= 3 && !me.IsMoving && !isImmobilized &&
                                    (!debuffDiagTimer.IsRunning || debuffDiagTimer.ElapsedMilliseconds >= 5000))
                                {
                                    debuffDiagTimer.Restart();
                                    string debuffs = string.Join(",", me.GetAllAuras()
                                        .Where(a => a != null && a.IsHarmful)
                                        .Select(a => string.Format("{0}:{1}:{2}:{3}", a.Name, a.SpellId, a.Spell != null ? a.Spell.Mechanic.ToString() : "-", (int)a.Flags)));
                                    Logging.WriteDebug("[Nexus Keristrasza Debuffs] char={0} cold={1} moveFlags={2} debuffs={3}",
                                        me.Name, coldStacks, me.MovementFlags, debuffs);
                                }

                                if (isImmobilized)
                                {
                                    if (activeMoveTarget != WoWPoint.Zero)
                                    {
                                        activeMoveTarget = WoWPoint.Zero;
                                        stepTimer.Reset();
                                    }
                                    return RunStatus.Failure;
                                }

                                bool isRouteSafe(WoWPoint pt) =>
                                    !Navigator.IsNavigatorLoaded ||
                                    (Navigator.FindDistanceToWall(pt, 5f) > 1.25f &&
                                     Navigator.CanNavigateFully(me.Location, pt));

                                bool inFrontalCone = !isMeTank && me.IsFollower() && angleDeg >= 0f && angleDeg <= 50f && boss.Distance <= 32.0;
                                bool coldStepNeeded = CopilotBuddy.Bots.PartyGrind.Logic.SquadFormationService.ShouldAttemptColdDodge(
                                    coldStacks,
                                    isImmobilized,
                                    jumpGraceTimer.ElapsedMilliseconds,
                                    jumpGraceTimer.IsRunning);
                                bool criticalDodge = (inFrontalCone && castingBreath) || coldStepNeeded;

                                if (criticalDodge)
                                {
                                    bool keepExistingTarget = activeMoveTarget != WoWPoint.Zero &&
                                                              stepTimer.IsRunning &&
                                                              stepTimer.ElapsedMilliseconds < 1800 &&
                                                              me.Location.DistanceSqr(activeMoveTarget) > 1.5f * 1.5f;
                                    if (!keepExistingTarget)
                                    {
                                        float desiredRadius = isMeTank
                                            ? (float)Math.Max(4.0, Math.Min(boss.Distance, 6.0))
                                            : (float)Math.Max(16.0, Math.Min(boss.Distance, 23.0));
                                        float arcStepDist = isMeTank ? 5.5f : 7.5f;
                                        WoWPoint stepTarget = CopilotBuddy.Bots.PartyGrind.Logic.SquadFormationService.ComputeTangentialOrbitStep(
                                            me.Location,
                                            boss.Location,
                                            refFacing,
                                            desiredRadius,
                                            arcStepDist,
                                            preferClockwise,
                                            isMeTank,
                                            isRouteSafe);
                                        preferClockwise = !preferClockwise;
                                        activeMoveTarget = stepTarget;
                                        stepTimer.Restart();
                                    }

                                    if (activeMoveTarget != WoWPoint.Zero)
                                    {
                                        if (!isMeTank && (me.IsCasting || me.IsChanneling))
                                            SpellManager.StopCasting();
                                        MoveResult moveResult = Navigator.MoveTo(activeMoveTarget, "Moving to reset Intense Cold");
                                        if (moveResult != MoveResult.Failed &&
                                            moveResult != MoveResult.PathGenerationFailed)
                                            return RunStatus.Success;
                                        activeMoveTarget = WoWPoint.Zero;
                                    }
                                    return RunStatus.Failure;
                                }

                                if (activeMoveTarget != WoWPoint.Zero)
                                {
                                    activeMoveTarget = WoWPoint.Zero;
                                    stepTimer.Reset();
                                }

                                if (inFrontalCone)
                                {
                                    float clampedDist = (float)Math.Max(16.0, Math.Min(boss.Distance, 24.0));
                                    float bossToMe = WoWMathHelper.CalculateNeededFacing(boss.Location, me.Location);
                                    bool preferRight = WoWMathHelper.NormalizeRadian(bossToMe - refFacing) > Math.PI;
                                    WoWPoint primary = WoWMathHelper.CalculatePointAtSide(boss.Location, refFacing, clampedDist, preferRight);
                                    WoWPoint alternate = WoWMathHelper.CalculatePointAtSide(boss.Location, refFacing, clampedDist, !preferRight);
                                    WoWPoint moveTo = WoWPoint.Zero;
                                    if (isRouteSafe(primary))
                                        moveTo = primary;
                                    else if (isRouteSafe(alternate))
                                        moveTo = alternate;

                                    if (moveTo != WoWPoint.Zero && me.Location.DistanceSqr(moveTo) > 4f * 4f)
                                        Navigator.MoveTo(moveTo, "Moving to Keristrasza flank");
                                }
                                return RunStatus.Failure;
                            })
                        ))
                );
        }
    }
}