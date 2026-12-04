using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CommonBehaviors.Actions;

using Styx;
using Styx.Logic;
using Styx.Logic.Combat;
using Styx.Logic.Pathing;
using Styx.WoWInternals;
using Styx.WoWInternals.WoWObjects;

using TreeSharp;

using Action = TreeSharp.Action;

namespace Singular.Helpers
{
    public delegate WoWUnit UnitSelectionDelegate(object context);

    public delegate bool SimpleBooleanDelegate(object context);

    internal static class Spell
    {
        private static readonly StunnedCastThrottle StunnedCastThrottle = new StunnedCastThrottle();

        public static TimeSpan GetSpellCooldown(string spell)
        {
            if (SpellManager.HasSpell(spell))
                return SpellManager.Spells[spell].CooldownTimeLeft();
            return TimeSpan.MaxValue;
        }

        // Temp wrapper for upcoming HB API
        // WotLK 3.3.5a: GetSpellCooldown() requires the localized spell name.
        // On non-English clients (Russian, German...) passing the English name returns 0.
        // Fix: GetSpellInfo(id) returns the localized name — works on ALL clients.
        public static TimeSpan CooldownTimeLeft(this WoWSpell spell)
        {
            var luaTime = Lua.GetReturnVal<double>(
                string.Format("local n=GetSpellInfo({0}); if not n then return 0 end; local x,y=GetSpellCooldown(n); if not x then return 0 end; return x+y-GetTime()", spell.Id), 0);
            if (luaTime <= 0)
                return TimeSpan.Zero;
            return TimeSpan.FromSeconds(luaTime);
        }

        #region Properties

        internal static string LastSpellCast { get; set; }

        #endregion

        private static WoWSpell GetSpellByName(string spellName)
        {
            WoWSpell spell;
            if (!SpellManager.Spells.TryGetValue(spellName, out spell))
                spell = SpellManager.RawSpells.Values.FirstOrDefault(s => s.Name == spellName);

            return spell;
        }

        #region Wait

        /// <summary>
        ///   Creates a composite that will return a success, so long as you are currently casting. (Use this to prevent the CC from
        ///   going down to lower branches in the tree, while casting.)
        /// </summary>
        /// <returns></returns>
        public static Composite WaitForCast()
        {
            return WaitForCast(false, true);
        }

        // Ported from Singular 5.4.8 (Helpers/Spell.cs:512). The 5.4.8 source reads
        // Spell.FixGlobalCooldown (a WoWSpell property from HB 6.2.3 Navigator that
        // 3.3.5a CopilotBuddy does not expose). SpellManager.GlobalCooldown is the
        // same value read via the WoW client cooldown list — equivalent semantics for
        // "is the GCD currently active".
        public static bool IsGlobalCooldown()
        {
            return SpellManager.GlobalCooldown;
        }

        // Ported from Singular 5.4.8 (Helpers/Spell.cs:622). Wraps WaitForCast +
        // WaitForChannel so the priority selector doesn't tick the damage-spell
        // sub-tree while a cast or channel is still in flight — the primary fix
        // for the Heroic Throw spam that the 4.3.4 port inherited.
        public static Composite WaitForCastOrChannel()
        {
            return new PrioritySelector(
                WaitForCast(),
                new Decorator(ret => StyxWoW.Me.ChanneledCastingSpellId > 0,
                    new ActionAlwaysSucceed()));
        }

        /// <summary>
        ///   Creates a composite that will return a success, so long as you are currently casting. (Use this to prevent the CC from
        ///   going down to lower branches in the tree, while casting.)
        /// </summary>
        /// <remarks>
        ///   Created 13/5/2011.
        /// </remarks>
        /// <param name = "faceDuring">Whether or not to face during casting</param>-
        /// <returns></returns>
        public static Composite WaitForCast(bool faceDuring)
        {
            return WaitForCast(faceDuring, true);
        }

        /// <summary>
        ///   Creates a composite that will return a success, so long as you are currently casting. (Use this to prevent the CC from
        ///   going down to lower branches in the tree, while casting.)
        /// </summary>
        /// <remarks>
        ///   Created 13/5/2011.
        /// </remarks>
        /// <param name = "faceDuring">Whether or not to face during casting</param>
        /// <param name = "allowLagTollerance">Whether or not to allow lag tollerance for spell queueing</param>
        /// <returns></returns>
        public static Composite WaitForCast(bool faceDuring, bool allowLagTollerance)
        {
            return
                new Action(ret =>
                            {
                                if (!StyxWoW.Me.IsCasting)
                                    return RunStatus.Failure;

                                if (StyxWoW.Me.IsWanding())
                                    return RunStatus.Failure;

                                if (StyxWoW.Me.ChannelObjectGuid > 0) 
                                    return RunStatus.Failure;

                                var latency = StyxWoW.WoWClient.Latency * 2;
                                var castTimeLeft = StyxWoW.Me.CurrentCastTimeLeft;
                                if (allowLagTollerance && castTimeLeft != TimeSpan.Zero && StyxWoW.Me.CurrentCastTimeLeft.TotalMilliseconds < latency)
                                    return RunStatus.Failure;

                                if (faceDuring && StyxWoW.Me.ChanneledCastingSpellId == 0)
                                    Movement.CreateFaceTargetBehavior();

                                return RunStatus.Success; 
                            });
        }

        #endregion

        #region PreventDoubleCast

        /// <summary>
        /// Creates a composite to avoid double casting spells on current target. Mostly usable for spells like Immolate, Devouring Plague etc.
        /// </summary>
        /// <remarks>
        /// Created 19/12/2011 raphus
        /// </remarks>
        /// <param name="spellNames"> Spell names to check </param>
        /// <returns></returns>
        public static Composite PreventDoubleCast(params string[] spellNames)
        {
            return PreventDoubleCast(ret => StyxWoW.Me?.CurrentTarget, spellNames);
        }

        /// <summary>
        /// Creates a composite to avoid double casting spells on specified unit. Mostly usable for spells like Immolate, Devouring Plague etc.
        /// </summary>
        /// <remarks>
        /// Created 19/12/2011 raphus
        /// </remarks>
        /// <param name="unit"> Unit to check </param>
        /// <param name="spellNames"> Spell names to check </param>
        /// <returns></returns>
        public static Composite PreventDoubleCast(UnitSelectionDelegate unit, params string[] spellNames)
        {
            return
                new PrioritySelector(
                    new Decorator(
                        ret =>
                        {
                            var me = StyxWoW.Me;
                            if (me == null || !me.IsCasting || unit == null || spellNames == null)
                                return false;
                            var spell = me.CastingSpell;
                            if (spell == null || !spellNames.Contains(spell.Name))
                                return false;
                            var target = unit(ret);
                            if (target == null || !target.IsValid)
                                return false;
                            int spellId = spell.Id;
                            ulong casterGuid = me.Guid;
                            return target.Auras.Any(a => a.Value != null && a.Value.SpellId == spellId &&
                                                         a.Value.CreatorGuid == casterGuid);
                        },
                        new Action(ret => SpellManager.StopCasting())));
        }

        #endregion

        #region Cast - by name

        /// <summary>
        ///   Creates a behavior to cast a spell by name. Returns RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "name">The name.</param>
        /// <returns>.</returns>
        public static Composite Cast(string name)
        {
            return Cast(name, ret => true);
        }

        /// <summary>
        ///   Creates a behavior to cast a spell by name, with special requirements. Returns RunStatus.Success if successful,
        ///   RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "name">The name.</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns>.</returns>
        public static Composite Cast(string name, SimpleBooleanDelegate requirements)
        {
            return Cast(name, ret => true, ret => StyxWoW.Me.CurrentTarget, requirements);
        }

        /// <summary>
        ///   Creates a behavior to cast a spell by name, on a specific unit. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "name">The name.</param>
        /// <param name = "onUnit">The on unit.</param>
        /// <returns>.</returns>
        public static Composite Cast(string name, UnitSelectionDelegate onUnit)
        {
            return Cast(name, ret => true, onUnit, ret => true);
        }
        /// <summary>
        ///   Creates a behavior to cast a spell by name, on a specific unit. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "name">The name.</param>
        /// <param name = "onUnit">The on unit.</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns>.</returns>
        public static Composite Cast(string name, UnitSelectionDelegate onUnit, SimpleBooleanDelegate requirements)
        {
            return Cast(name, ret => true, onUnit, requirements);
        }

        /// <summary>
        ///   Creates a behavior to cast a spell by name, with special requirements, on a specific unit. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "name">The name.</param>
        /// <param name="checkMovement"></param>
        /// <param name = "onUnit">The on unit.</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns>.</returns>
        internal static bool CanCastOnUnit(string name, WoWUnit target, bool checkMovement = true)
        {
            if (name == null || target == null || !target.IsValid)
                return false;

            if (!SpellManager.CanCast(name, target, false, checkMovement))
                return false;

            if (target.IsMe)
                return true;

            WoWSpell spell;
            if (!SpellManager.Spells.TryGetValue(name, out spell))
                return false;

            var rangeId = spell.SpellRangeId;
            var minRange = spell.MinRange;
            var maxRange = spell.MaxRange;
            var targetDistance = target.Distance;
            // RangeId 2 or melee range spell (or any 0-range ability on hostile target)
            if (rangeId == 2 || spell.IsMeleeSpell || (maxRange == 0 && (target.IsHostile || !target.IsFriendly)))
                return targetDistance <= GetMeleeRange(target);
            // RangeId 1 is "Self Only".
            if (rangeId == 1)
                return true;

            // LOS check only for true ranged spells.
            if (!target.InLineOfSpellSight)
                return false;

            return targetDistance < maxRange &&
                   targetDistance > (minRange == 0 ? minRange : minRange + 3);
        }

        public static Composite Cast(string name, SimpleBooleanDelegate checkMovement, UnitSelectionDelegate onUnit, SimpleBooleanDelegate requirements)
        {
            return new Decorator(
                ret =>
                {
                    var target = onUnit != null ? onUnit(ret) : null;
                    return requirements != null && target != null && target.IsValid && requirements(ret) &&
                           (name != "Shadowfiend" || CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.AllowTemporarySummon(name, target, target.Location)) &&
                           CanCastOnUnit(name, target, checkMovement(ret));
                },
                new Sequence( 
                    new DecoratorContinue(ret => StyxWoW.Me.Mounted && !name.Contains("Aura") && !name.Contains("Presence") && !name.Contains("Stance"),
                        Common.CreateDismount("Casting spell")),
                    // Off-target hostile casts only (multi-dot, Seed of Corruption) — skips heals and CurrentTarget casts
                    new DecoratorContinue(
                        ret => Movement.NeedsOffTargetCastSetup(onUnit(ret)),
                        Movement.CreateEnsureTargetAndFaceBehavior(onUnit)),
                    new Action(
                        ret =>
                        {
                            var unit = onUnit(ret);
                            if (unit == null || (name == "Shadowfiend" &&
                                !CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.AllowTemporarySummon(name, unit, unit.Location)))
                                return RunStatus.Failure;

                            var spell = GetSpellByName(name);
                            bool stunned = StyxWoW.Me != null && StyxWoW.Me.Stunned;
                            bool usableWhileStunned = spell != null &&
                                (spell.InternalInfo.AttributesEx5 & (uint)SpellAttributesEx5.UsableWhileStunned) != 0;
                            if (!StunnedCastThrottle.ShouldAttempt(name, stunned, usableWhileStunned, Environment.TickCount64))
                                return RunStatus.Failure;

                            Logger.Write("Casting " + name + " on " + unit.SafeName());
                            SpellManager.Cast(name, unit);

                            //WoWSpell spell;
                            //if (SpellManager.Spells.TryGetValue(name, out spell))
                            //{
                            //    // This is here to prevent cancelling funneled and channeled spells right after the cast. /raphus
                            //    if (spell.IsFunnel || spell.IsChanneled)
                            //    {
                            //        Thread.Sleep(500);
                            //    }
                            //}
                            return RunStatus.Success;
                        }),
                        // changed to WaitContinue to avoid using Thread.Sleep as it freezes Wow momentarily because behaviors are now wrapped in framelock. /highvoltz
                    new WaitContinue(TimeSpan.FromMilliseconds(500), ret => 
                    {
                        WoWSpell spell;
                        if (SpellManager.Spells.TryGetValue(name, out spell))
                        {
                            // This is here to prevent cancelling funneled and channeled spells right after the cast. /raphus
                            if (spell.IsFunnel || spell.IsChanneled)
                                return false;
                        }
                        return true;
                    }, new ActionAlwaysSucceed()))
                );
        }

        #endregion

        #region Cast - by ID

        /// <summary>
        ///   Creates a behavior to cast a spell by ID. Returns RunStatus.Success if successful,
        ///   RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "spellId">Identifier for the spell.</param>
        /// <returns>.</returns>
        public static Composite Cast(int spellId)
        {
            return Cast(spellId, ret => true);
        }

        /// <summary>
        ///   Creates a behavior to cast a spell by ID, with special requirements. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "spellId">Identifier for the spell.</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns>.</returns>
        public static Composite Cast(int spellId, SimpleBooleanDelegate requirements)
        {
            return Cast(spellId, ret => StyxWoW.Me.CurrentTarget, requirements);
        }

        /// <summary>
        ///   Creates a behavior to cast a spell by ID, on a specific unit. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "spellId">Identifier for the spell.</param>
        /// <param name = "onUnit">The on unit.</param>
        /// <returns>.</returns>
        public static Composite Cast(int spellId, UnitSelectionDelegate onUnit)
        {
            return Cast(spellId, onUnit, ret => true);
        }

        /// <summary>
        ///   Creates a behavior to cast a spell by ID, with special requirements, on a specific unit.
        ///   Returns RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "spellId">Identifier for the spell.</param>
        /// <param name = "onUnit">The on unit.</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns>.</returns>
        public static Composite Cast(int spellId, UnitSelectionDelegate onUnit, SimpleBooleanDelegate requirements)
        {
            return new Decorator(
                ret =>
                {
                    var target = onUnit != null ? onUnit(ret) : null;
                    return requirements != null && target != null && target.IsValid && requirements(ret) && SpellManager.CanCast(spellId, target, true);
                },
                new Sequence(
                    new DecoratorContinue(
                        ret => Movement.NeedsOffTargetCastSetup(onUnit(ret)),
                        Movement.CreateEnsureTargetAndFaceBehavior(onUnit)),
                    new Action(
                        ret =>
                        {
                            var unit = onUnit(ret);
                            if (unit == null)
                                return RunStatus.Failure;

                            Logger.Write("Casting " + spellId + " on " + unit.SafeName());
                            SpellManager.Cast(spellId, unit);
                            return RunStatus.Success;
                        }))
                );
        }

        #endregion

        #region Buff - by name

        /// <summary>
        ///   Creates a behavior to cast a buff by name on current target. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "name">The name of the buff</param>
        /// <returns></returns>
        public static Composite Buff(string name)
        {
            return Buff(name, ret => true);
        }

        public static Composite Buff(string name, params string[] buffNames)
        {
            return Buff(name, ret => true, buffNames);
        }

        public static Composite Buff(string name, bool myBuff)
        {
            return Buff(name, myBuff, ret => true);
        }

        /// <summary>
        ///   Creates a behavior to cast a buff by name, with special requirements, on current target. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "name">The name of the buff</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns></returns>
        public static Composite Buff(string name, SimpleBooleanDelegate requirements)
        {
            return Buff(name, false, ret => StyxWoW.Me.CurrentTarget, requirements, name);
        }

        /// <summary>
        ///   Creates a behavior to cast a buff by name on a specific unit. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "name">The name of the buff</param>
        /// <param name = "onUnit">The on unit</param>
        /// <returns></returns>
        public static Composite Buff(string name, UnitSelectionDelegate onUnit)
        {
            return Buff(name, false, onUnit, ret => true, name);
        }

        public static Composite Buff(string name, bool myBuff, params string[] buffNames)
        {
            return Buff(name, myBuff, ret => true, buffNames);
        }

        public static Composite Buff(string name, UnitSelectionDelegate onUnit, params string[] buffNames)
        {
            return Buff(name, onUnit, ret => true, buffNames);
        }

        public static Composite Buff(string name, SimpleBooleanDelegate requirements, params string[] buffNames)
        {
            return Buff(name, ret => StyxWoW.Me.CurrentTarget, requirements, buffNames);
        }

        public static Composite Buff(string name, bool myBuff, UnitSelectionDelegate onUnit)
        {
            return Buff(name, myBuff, onUnit, ret => true);
        }

        public static Composite Buff(string name, bool myBuff, SimpleBooleanDelegate requirements)
        {
            return Buff(name, myBuff, ret => StyxWoW.Me.CurrentTarget, requirements);
        }

        public static Composite Buff(string name, UnitSelectionDelegate onUnit, SimpleBooleanDelegate requirements)
        {
            return Buff(name, false, onUnit, requirements);
        }

        public static Composite Buff(string name, bool myBuff, SimpleBooleanDelegate requirements, params string[] buffNames)
        {
            return Buff(name, myBuff, ret => StyxWoW.Me.CurrentTarget, requirements, buffNames);
        }

        public static Composite Buff(string name, bool myBuff, UnitSelectionDelegate onUnit, params string[] buffNames)
        {
            return Buff(name, myBuff, onUnit, ret => true, buffNames);
        }

        public static Composite Buff(string name, bool myBuff, UnitSelectionDelegate onUnit, SimpleBooleanDelegate requirements)
        {
            return Buff(name, myBuff, onUnit, requirements, name);
        }

        public static Composite Buff(string name, UnitSelectionDelegate onUnit, SimpleBooleanDelegate requirements, params string[] buffNames)
        {
            return Buff(name, false, onUnit, requirements, buffNames);
        }

        //private static string _lastBuffCast = string.Empty;
        //private static System.Diagnostics.Stopwatch _castTimer = new System.Diagnostics.Stopwatch();
        /// <summary>
        ///   Creates a behavior to cast a buff by name, with special requirements, on a specific unit. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "name">The name of the buff</param>
        /// <param name = "myBuff">Check for self debuffs or not</param>
        /// <param name = "onUnit">The on unit</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns></returns>
        public static Composite Buff(string name, bool myBuff, UnitSelectionDelegate onUnit, SimpleBooleanDelegate requirements, params string[] buffNames)
        {
            //if (name == _lastBuffCast && _castTimer.IsRunning && _castTimer.ElapsedMilliseconds < 250)
            //{
            //    return new Action(ret => RunStatus.Success);
            //}

            //if (name == _lastBuffCast && StyxWoW.Me.IsCasting)
            //{
            //    _castTimer.Reset();
            //    _castTimer.Start();
            //    return new Action(ret => RunStatus.Success);
            //}

            return
                new Decorator(
                    ret =>
                    {
                        var target = onUnit != null ? onUnit(ret) : null;
                        return target != null && target.IsValid && !DoubleCastPreventionDict.ContainsKey(name) &&
                               buffNames.All(b => myBuff ? !target.HasMyAura(b) : !target.HasAura(b));
                    },
                    new Sequence(
                // new Action(ctx => _lastBuffCast = name),
                        Cast(name, onUnit, requirements),
                        // WotLK QC fix: instant-cast buffs (Aspect of the Viper/Dragonhawk, etc.)
                        // skip the WaitContinue below and were never added to the dict, so the bot
                        // spammed CastSpellById every pulse (~5x/600ms in the wild). Mark the spell
                        // cast immediately so the next pulse skips the decorator.
                        // Ported from Singular 6.X.X Buff() which calls UpdateDoubleCast unconditionally.
                        new Action(ret => UpdateDoubleCastDict(name)),
                        new DecoratorContinue(
                            ret => SpellManager.Spells[name].CastTime > 0,
                            new Sequence(
                                new WaitContinue(
                                    1,
                                    ret => StyxWoW.Me.IsCasting,
                                    new Action(ret => UpdateDoubleCastDict(name))))
                                    ))
                        );
        }

        private static void UpdateDoubleCastDict(string spellName)
        {
            // WotLK QC fix: original code was `if (ContainsKey) Set else Add` but the Add ran
            // unconditionally and threw on duplicate keys when called twice for the same spell
            // (which now happens since instant-cast buffs call it before the CastTime>0 path).
            // Dictionary indexer assignment is a safe set-or-add.
            DoubleCastPreventionDict[spellName] = DateTime.UtcNow;
        }

        public static readonly Dictionary<string, DateTime> DoubleCastPreventionDict = new Dictionary<string, DateTime>();

        #endregion

        #region BuffSelf - by name

        /// <summary>
        ///   Creates a behavior to cast a buff by name on yourself. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/6/2011.
        /// </remarks>
        /// <param name = "name">The buff name.</param>
        /// <returns>.</returns>
        private static bool IsSafeTemporarySummon(string name)
        {
            return name != "Feral Spirit" && name != "Army of the Dead" && name != "Mirror Image" ||
                   CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.AllowTemporarySummon(name);
        }

        public static Composite BuffSelf(string name)
        {
            return Buff(name, ret => StyxWoW.Me, ret => IsSafeTemporarySummon(name));
        }

        /// <summary>
        ///   Creates a behavior to cast a buff by name on yourself with special requirements. Returns RunStatus.Success if
        ///   successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/6/2011.
        /// </remarks>
        /// <param name = "name">The buff name.</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns>.</returns>
        public static Composite BuffSelf(string name, SimpleBooleanDelegate requirements)
        {
            return Buff(name, ret => StyxWoW.Me, ret => IsSafeTemporarySummon(name) && requirements(ret));
        }

        #endregion

        #region Buff - by ID

        /// <summary>
        ///   Creates a behavior to cast a buff by name on current target. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "spellId">The ID of the buff</param>
        /// <returns></returns>
        public static Composite Buff(int spellId)
        {
            return Buff(spellId, ret => true);
        }

        /// <summary>
        ///   Creates a behavior to cast a buff by name, with special requirements, on current target. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "spellId">The ID of the buff</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns></returns>
        public static Composite Buff(int spellId, SimpleBooleanDelegate requirements)
        {
            return Buff(spellId, ret => StyxWoW.Me.CurrentTarget, requirements);
        }

        /// <summary>
        ///   Creates a behavior to cast a buff by name on a specific unit. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "spellId">The ID of the buff</param>
        /// <param name = "onUnit">The on unit</param>
        /// <returns></returns>
        public static Composite Buff(int spellId, UnitSelectionDelegate onUnit)
        {
            return Buff(spellId, onUnit, ret => true);
        }

        /// <summary>
        ///   Creates a behavior to cast a buff by name, with special requirements, on a specific unit. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "spellId">The ID of the buff</param>
        /// <param name = "onUnit">The on unit</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns></returns>
        public static Composite Buff(int spellId, UnitSelectionDelegate onUnit, SimpleBooleanDelegate requirements)
        {
            return
                new Decorator(
                    ret =>
                    {
                        var target = onUnit != null ? onUnit(ret) : null;
                        return target != null && target.IsValid && !target.Auras.Values.Any(a => a.SpellId == spellId);
                    },
                    Cast(spellId, onUnit, requirements));
        }

        #endregion

        #region BufSelf - by ID

        /// <summary>
        ///   Creates a behavior to cast a buff by ID on yourself. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/6/2011.
        /// </remarks>
        /// <param name = "spellId">The buff ID.</param>
        /// <returns>.</returns>
        public static Composite BuffSelf(int spellId)
        {
            return Buff(spellId, ret => true);
        }

        /// <summary>
        ///   Creates a behavior to cast a buff by ID on yourself with special requirements. Returns RunStatus.Success if
        ///   successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/6/2011.
        /// </remarks>
        /// <param name = "spellId">The buff ID.</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns>.</returns>
        public static Composite BuffSelf(int spellId, SimpleBooleanDelegate requirements)
        {
            return Buff(spellId, ret => StyxWoW.Me, requirements);
        }

        #endregion

        #region Heal - by name

        /// <summary>
        ///   Creates a behavior to cast a heal spell by name. Heal behaviors will make sure
        ///   we don't double cast. Returns RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "name">The name.</param>
        /// <returns>.</returns>
        public static Composite Heal(string name)
        {
            return Heal(name, ret => true);
        }

        /// <summary>
        ///   Creates a behavior to cast a heal spell by name, with special requirements. Heal behaviors will make sure
        ///   we don't double cast. Returns RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "name">The name.</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns>.</returns>
        public static Composite Heal(string name, SimpleBooleanDelegate requirements)
        {
            return Heal(name, ret => true, ret => StyxWoW.Me, requirements);
        }

        /// <summary>
        ///   Creates a behavior to cast a heal spell by name, on a specific unit. Heal behaviors will make sure
        ///   we don't double cast. Returns RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "name">The name.</param>
        /// <param name = "onUnit">The on unit.</param>
        /// <returns>.</returns>
        public static Composite Heal(string name, UnitSelectionDelegate onUnit)
        {
            return Heal(name, ret => true, onUnit, ret => true);
        }
        /// <summary>
        ///   Creates a behavior to cast a heal spell by name, on a specific unit. Heal behaviors will make sure
        ///   we don't double cast. Returns RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "name">The name.</param>
        /// <param name = "onUnit">The on unit.</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns>.</returns>
        public static Composite Heal(string name, UnitSelectionDelegate onUnit, SimpleBooleanDelegate requirements)
        {
            return Heal(name, ret => true, onUnit, requirements);
        }

        /// <summary>
        ///   Creates a behavior to cast a heal spell by name, with special requirements, on a specific unit. Heal behaviors will make sure
        ///   we don't double cast. Returns RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "name">The name.</param>
        /// <param name="checkMovement"></param>
        /// <param name = "onUnit">The on unit.</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns>.</returns>
        public static Composite Heal(string name, SimpleBooleanDelegate checkMovement, UnitSelectionDelegate onUnit, SimpleBooleanDelegate requirements)
        {
            return
                new Sequence(
                    Cast(name, checkMovement, onUnit, requirements),
                // Little bit wait here to catch casting
                    new WaitContinue(
                        1,
                        ret =>
                        {
                            WoWSpell spell;
                            if (SpellManager.Spells.TryGetValue(name, out spell))
                            {
                                if (spell.CastTime == 0)
                                    return true;

                                return StyxWoW.Me.IsCasting;
                            }

                            return true;
                        },
                        new ActionAlwaysSucceed()),
                    new WaitContinue(
                        10,
                        ret =>
                        {
                            // Let channeled heals been cast till end.
                            if (StyxWoW.Me.ChanneledCastingSpellId != 0)
                            {
                                return false;
                            }

                            // Interrupted or finished casting. Continue
                            if (!StyxWoW.Me.IsCasting)
                            {
                                return true;
                            }

                            // 500ms left till cast ends. Shall continue for next spell
                            //if (StyxWoW.Me.CurrentCastTimeLeft.TotalMilliseconds < 500)
                            //{
                            //    return true;
                            //}

                            // If requirements don't meet anymore, stop casting and let it continue
                            if (!requirements(ret))
                            {
                                SpellManager.StopCasting();
                                return true;
                            }
                            return false;
                        },
                        new ActionAlwaysSucceed()));
        }

        #endregion

        #region CastOnGround - placeable spell casting

        private static readonly GroundCastSafety _groundCastSafety = new GroundCastSafety();

        // Diagnostic only: this says whether *a* spell is targeting, not who owns it.
        private static string GroundTargetingState()
        {
            try
            {
                var state = Lua.GetReturnVal<string>(
                    "if type(SpellIsTargeting) ~= 'function' then return 'unknown' end; if SpellIsTargeting() then return 'on' else return 'off' end", 0);
                return state == "on" || state == "off" ? state : "unknown";
            }
            catch { return "unknown"; }
        }

        // TreeSharp may stop a running sequence when a higher-priority behavior takes over.
        // Only cancel a cursor that we dispatched and can still identify as this spell.
        private sealed class GroundCastSequence : Sequence
        {
            private readonly string _spell;
            public bool RequestDispatched;
            public int ExpectedSpellId;
            public GroundCursorLuaSnapshot LastCursorSnapshot;

            public GroundCastSequence(string spell, params Composite[] children) : base(children)
            {
                _spell = spell;
            }

            public override void Stop(object context)
            {
                base.Stop(context);
                if (!RequestDispatched)
                    return;
                RequestDispatched = false;
                _groundCastSafety.RecordFailure(_spell, Environment.TickCount64);
                if (!StyxWoW.IsInWorld)
                    return;

                // Only cancel after this behavior dispatched the spell and the active
                // Lua cursor resolves to that exact spell ID; do not trust raw offsets here.
                LastCursorSnapshot = GroundCursorLuaProbe.Read();
                if (LastCursorSnapshot.MatchesSpell(ExpectedSpellId))
                {
                    Lua.DoString("SpellStopTargeting()");
                    Logger.WriteDebug("[GroundCast] spell={0} outcome=cancel-owned-cursor expectedSpellId={1}", _spell, ExpectedSpellId);
                }
            }
        }

        /// <summary>
        ///   Creates a behavior to cast a spell by name, on the ground at the specified location. Returns
        ///   RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "spell">The spell.</param>
        /// <param name = "onLocation">The on location.</param>
        /// <returns>.</returns>
        public static Composite CastOnGround(string spell, LocationRetriever onLocation)
        {
            return CastOnGround(spell, onLocation, ret => true);
        }

        /// <summary>
        ///   Creates a behavior to cast a spell by name, on the ground at the specified location. Returns RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 5/2/2011.
        /// </remarks>
        /// <param name = "spell">The spell.</param>
        /// <param name = "onLocation">The on location.</param>
        /// <param name = "requirements">The requirements.</param>
        /// <returns>.</returns>
        public static Composite CastOnGround(string spell, LocationRetriever onLocation, SimpleBooleanDelegate requirements)
        {
            WoWPoint cachedLoc = WoWPoint.Zero;
            int cachedSpellId = 0;
            long nextCursorProbeAt = 0;
            long nextClearProbeAt = 0;
            GroundCastSequence sequence = null;
            sequence = new GroundCastSequence(spell,
                new Action(ret =>
                {
                    if (spell == "Force of Nature" && !CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.AllowGroundSummon(spell, cachedLoc))
                        return RunStatus.Failure;
                    // Recheck immediately before dispatch; an active or unreadable cursor
                    // is never overwritten because SpellIsTargeting has no owner identity.
                    var targetingBefore = GroundTargetingState();
                    Logger.WriteDebug("[GroundCast] spell={0} targeting-before={1}", spell, targetingBefore);
                    if (!GroundCastSafety.CanDispatchWithTargetingState(targetingBefore))
                    {
                        var cursorBefore = GroundCursorLuaProbe.Read();
                        _groundCastSafety.RecordFailure(spell, Environment.TickCount64);
                        Logger.WriteDebug("[GroundCast] spell={0} outcome=dispatch-blocked targeting={1} cursor={2}",
                            spell, targetingBefore, cursorBefore.ToDiagnosticString());
                        return RunStatus.Failure;
                    }
                    Logger.Write("Casting {0} at location {1}", spell, cachedLoc);
                    if (!SpellManager.Cast(spell))
                    {
                        _groundCastSafety.RecordFailure(spell, Environment.TickCount64);
                        Logger.WriteDebug("[GroundCast] spell={0} outcome=dispatch-failed", spell);
                        return RunStatus.Failure;
                    }
                    sequence.ExpectedSpellId = cachedSpellId;
                    sequence.RequestDispatched = true;
                    nextCursorProbeAt = 0;
                    sequence.LastCursorSnapshot = GroundCursorLuaProbe.Read();
                    nextCursorProbeAt = sequence.LastCursorSnapshot.Available ? 0 : long.MaxValue;
                    string targetingAfter = sequence.LastCursorSnapshot.Available
                        ? (sequence.LastCursorSnapshot.IsTargeting ? "on" : "off")
                        : GroundTargetingState();
                    Logger.WriteDebug("[GroundCast] spell={0} targeting-after-dispatch={1} cursor={2}",
                        spell, targetingAfter, sequence.LastCursorSnapshot.ToDiagnosticString());
                    return RunStatus.Success;
                }),
                new WaitContinue(TimeSpan.FromSeconds(1),
                    ret =>
                    {
                        if (!StyxWoW.IsInWorld)
                            return true;
                        long now = Environment.TickCount64;
                        if (now < nextCursorProbeAt)
                            return false;
                        nextCursorProbeAt = now + 100;
                        sequence.LastCursorSnapshot = GroundCursorLuaProbe.Read();
                        if (!sequence.LastCursorSnapshot.Available)
                        {
                            nextCursorProbeAt = long.MaxValue;
                            return false;
                        }
                        return sequence.LastCursorSnapshot.IsTargeting;
                    },
                    new ActionAlwaysSucceed()),
                new Action(ret =>
                {
                    var me = StyxWoW.Me;
                    if (!StyxWoW.IsInWorld || me == null)
                        return RunStatus.Failure;

                    var cursor = GroundCursorLuaProbe.Read();
                    sequence.LastCursorSnapshot = cursor;
                    // The previous absolute memory addresses are unverified for this client.
                    // GetCursorInfo + GetSpellBookItemInfo resolves the cursor's actual spell ID;
                    // require an exact match before any world click.
                    if (!cursor.MatchesSpell(sequence.ExpectedSpellId))
                    {
                        _groundCastSafety.RecordFailure(spell, Environment.TickCount64);
                        string outcome = !cursor.Available ? "cursor-identity-unavailable" :
                            !cursor.IsTargeting ? "cursor-timeout" :
                            cursor.SpellId > 0 ? "foreign-cursor" : "cursor-identity-unavailable";
                        Logger.WriteDebug("[GroundCast] spell={0} outcome={1} expectedSpellId={2} cursor={3}",
                            spell, outcome, sequence.ExpectedSpellId, cursor.ToDiagnosticString());
                        return RunStatus.Failure;
                    }
                    if (requirements == null || !requirements(ret) ||
                        (spell == "Force of Nature" && !CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.AllowGroundSummon(spell, cachedLoc)))
                    {
                        _groundCastSafety.RecordFailure(spell, Environment.TickCount64);
                        Logger.WriteDebug("[GroundCast] spell={0} outcome=conditions-changed cursor={1}",
                            spell, cursor.ToDiagnosticString());
                        return RunStatus.Failure;
                    }

                    bool clickResult = LegacySpellManager.ClickRemoteLocation(cachedLoc);
                    Logger.WriteDebug("[GroundCast] spell={0} outcome=click-dispatched owner=lua-spellbook result={1} location={2}",
                        spell, clickResult, cachedLoc);
                    if (!clickResult)
                    {
                        _groundCastSafety.RecordFailure(spell, Environment.TickCount64);
                        return RunStatus.Failure;
                    }
                    nextClearProbeAt = 0;
                    return RunStatus.Success;
                }),
                new WaitContinue(TimeSpan.FromSeconds(1),
                    ret =>
                    {
                        if (!StyxWoW.IsInWorld)
                            return true;
                        long now = Environment.TickCount64;
                        if (now < nextClearProbeAt)
                            return false;
                        nextClearProbeAt = now + 100;
                        sequence.LastCursorSnapshot = GroundCursorLuaProbe.Read();
                        if (!sequence.LastCursorSnapshot.Available)
                        {
                            nextClearProbeAt = long.MaxValue;
                            return false;
                        }
                        return !sequence.LastCursorSnapshot.IsTargeting;
                    },
                    new ActionAlwaysSucceed()),
                new Action(ret =>
                {
                    var me = StyxWoW.Me;
                    if (me == null || !StyxWoW.IsInWorld)
                        return RunStatus.Failure;

                    var cursor = GroundCursorLuaProbe.Read();
                    sequence.LastCursorSnapshot = cursor;
                    if (!cursor.Available || cursor.IsTargeting)
                    {
                        _groundCastSafety.RecordFailure(spell, Environment.TickCount64);
                        Logger.WriteDebug("[GroundCast] spell={0} outcome={1} cursor={2}", spell,
                            !cursor.Available ? "cursor-clear-unconfirmed" : "cursor-not-cleared", cursor.ToDiagnosticString());
                        return RunStatus.Failure;
                    }
                    // A cleared cursor acknowledges placement only; it does not prove the spell effect.
                    sequence.RequestDispatched = false;
                    _groundCastSafety.ClearFailure(spell);
                    Logger.WriteDebug("[GroundCast] spell={0} outcome=cursor-cleared cursor={1}", spell, cursor.ToDiagnosticString());
                    return RunStatus.Success;
                }));

            return new Decorator(
                ret =>
                {
                    var me = StyxWoW.Me;
                    if (me == null || !StyxWoW.IsInWorld || requirements == null || onLocation == null || !requirements(ret) ||
                        !_groundCastSafety.CanAttempt(spell, Environment.TickCount64) ||
                        !SpellManager.CanCast(spell) || !GroundCastSafety.CanDispatchWithTargetingState(GroundTargetingState()))
                        return false;
                    if (!SpellManager.Spells.TryGetValue(spell, out var sp))
                        return false;
                    cachedSpellId = sp.Id;
                    if (cachedSpellId <= 0)
                        return false;
                    cachedLoc = onLocation(ret);
                    if (spell == "Force of Nature" && !CopilotBuddy.Bots.PartyGrind.Logic.SquadPetGuard.AllowGroundSummon(spell, cachedLoc))
                        return false;
                    float safeRange = sp.MaxRange > 5f ? sp.MaxRange - 1.5f : sp.MaxRange;
                    return cachedLoc != WoWPoint.Zero &&
                           (me.Location.Distance(cachedLoc) <= safeRange || sp.MaxRange == 0);
                }, sequence);
        }

        #endregion

        #region Resurrect

        /// <summary>
        ///   Creates a behavior to resurrect dead players around. This behavior will res each player once in every 10 seconds.
        ///   Returns RunStatus.Success if successful, RunStatus.Failure otherwise.
        /// </summary>
        /// <remarks>
        ///   Created 16/12/2011.
        /// </remarks>
        /// <param name = "spellName">The name of resurrection spell.</param>
        /// <returns>.</returns>
        public static Composite Resurrect(string spellName)
        {
            return
                new PrioritySelector(
                    ctx => Unit.ResurrectablePlayers.FirstOrDefault(u => !Blacklist.Contains(u)),
                    new Decorator(
                        ctx => ctx != null && SingularRoutine.CurrentWoWContext != WoWContext.Battlegrounds,
                        new Sequence(
                            Cast(spellName, ctx => (WoWPlayer)ctx),
                            new Action(ctx => Blacklist.Add((WoWPlayer)ctx, TimeSpan.FromSeconds(30))))));
        }

        #endregion

        public static float MeleeRange
        {
            get
            {
                if (StyxWoW.Me.CurrentTargetGuid == 0)
                    return 0f;

                return GetMeleeRange(StyxWoW.Me.CurrentTarget);
            }
        }

        internal static float GetMeleeRange(WoWUnit target)
        {
            if (target == null)
                return 0f;

            if (target.IsPlayer)
                return 3.5f;

            return Math.Max(5f, StyxWoW.Me.CombatReach + 1.3333334f + target.CombatReach);
        }

        public static float SafeMeleeRange { get { return Math.Max(MeleeRange - 1f, 5f); } }

        public static float ActualMaxRange(this WoWSpell spell, WoWUnit unit)
        {
            if (spell.MaxRange == 0)
                return 0;
            if (unit == null)
                return spell.MaxRange;
            float reach = Math.Max(0f, StyxWoW.Me.CombatReach + unit.CombatReach - (unit.IsMoving ? 1.75f : 0.75f));
            return spell.MaxRange + reach;
        }

        public static float ActualMinRange(this WoWSpell spell, WoWUnit unit)
        {
            if (spell.MinRange == 0)
                return 0;
            return unit != null ? spell.MinRange + unit.CombatReach + 1.6666667f : spell.MinRange;
        }
    }
}