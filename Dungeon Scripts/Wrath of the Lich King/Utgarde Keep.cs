using System;
using System.Collections.Generic;
using System.Linq;
using Bots.DungeonBuddy.Avoidance;
using Styx;
using Styx.Combat.CombatRoutine;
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
using Bots.DungeonBuddyDll.Attributes;
using Bots.DungeonBuddyDll.Helpers;
namespace Bots.DungeonBuddyDll.Dungeon_Scripts.WotLK
#else
using Bots.DungeonBuddy.Attributes;
using Bots.DungeonBuddy.Helpers;
namespace Bots.DungeonBuddy.Dungeon_Scripts.WotLK
#endif
{
    public class UtgardeKeep : Dungeon
    {
        private const uint PrinceKelesethEntry = 23953U;
        private const uint SkarvaldEntry = 24200U;
        private const uint DalronnEntry = 24201U;
        private const uint IngvarEntry = 23954U;
        private const uint IngvarResurrectedEntry = 23980U;

        private const uint FrostTombEntry = 23965U;
        private const uint DalronnGhostEntry = 27389U;
        private const uint SkarvaldGhostEntry = 27390U;
        private const uint ShadowAxeEntry = 23997U;
        private const uint DragonflayerRunecasterEntry = 23960U;
        private const uint DragonflayerSpiritualistEntry = 24080U;
        private const uint EnslavedProtoDrakeEntry = 24085U;

        private static readonly int[] SmashSpellIds = { 42669, 59706 };
        private static readonly int[] DarkSmashSpellIds = { 42723, 59709 };
        private static readonly int[] FlameBreathSpellIds =
        {
            43140, 43215, 43294, 43407, 43582, 47250, 48619, 50653, 54282, 56908, 57801, 59469, 59692
        };
        private static readonly int[] DalronnInterruptSpellIds = { 43649, 43650, 59575, 59577 };
        private static readonly int[] TrashInterruptSpellIds =
        {
            42719, 42740, 42802, 42803, 42804, 43548, 43667, 48072, 48700,
            49272, 49273, 51586, 52868, 54194, 54206, 55597, 57785, 58980,
            59083, 59616, 59617, 59618, 59638, 59698, 59716
        };

        public override uint DungeonId => 202U;

        public override WoWPoint Entrance => new WoWPoint(1257.1f, -4854.5f, 41.2f);

        public override void OnEnter()
        {
            ClearAvoids();

            AddAvoid(new AvoidInfo(
                ctx => true,
                obj => obj != null && obj.IsValid && obj.Entry == ShadowAxeEntry,
                () => 8.0f));

            AddAvoid(new AvoidInfo(
                ctx => FindCastingUnit(IngvarEntries, null, DarkSmashSpellIds) != null,
                () => GetAliveUnitLocationOrZero(IngvarEntries),
                () => 14.0f));

            AddAvoid(new AvoidInfo(
                ctx => FindCastingUnit(IngvarEntries, null, SmashSpellIds) != null,
                () => GetFrontAvoidPointOrZero(IngvarEntries, 5.0f, null, SmashSpellIds),
                () => 9.0f));

            AddAvoid(new AvoidInfo(
                ctx => FindCastingUnit(EnslavedProtoDrakeEntry, "Flame Breath", FlameBreathSpellIds) != null,
                () => GetFrontAvoidPointOrZero(EnslavedProtoDrakeEntry, 6.0f, "Flame Breath", FlameBreathSpellIds),
                () => 8.5f));
        }

        public override void OnExit()
        {
            ClearAvoids();
        }

        public override void IncludeTargetsFilter(List<WoWObject> incomingunits, HashSet<WoWObject> outgoingunits)
        {
            foreach (var unit in incomingunits.Select(obj => obj.ToUnit()))
            {
                if (unit == null || !unit.IsValid || unit.Dead)
                    continue;
                if (unit.Entry == FrostTombEntry)
                    outgoingunits.Add(unit);
            }
        }

        public override void RemoveTargetsFilter(List<WoWObject> units)
        {
            bool brothersActive = ScriptHelpers.IsBossAlive(SkarvaldEntry) || ScriptHelpers.IsBossAlive(DalronnEntry);
            units.RemoveAll(obj =>
            {
                if (obj == null || !obj.IsValid)
                    return true;
                WoWUnit? unit = obj.ToUnit();
                if (unit == null)
                    return false;
                if (brothersActive && (unit.Entry == DalronnGhostEntry || unit.Entry == SkarvaldGhostEntry))
                    return true;
                return false;
            });
        }

        public override void WeighTargetsFilter(List<Styx.Logic.Targeting.TargetPriority> units)
        {
            foreach (var priority in units)
            {
                WoWUnit? unit = priority.Object.ToUnit();
                if (unit == null || !unit.IsValid)
                    continue;

                switch (unit.Entry)
                {
                    case FrostTombEntry:
                        priority.Score += 5000;
                        break;
                    case DragonflayerSpiritualistEntry:
                    case DragonflayerRunecasterEntry:
                        priority.Score += 250;
                        break;
                    case DalronnEntry:
                        priority.Score += 200;
                        break;
                }
            }
        }

        [EncounterHandler(0, "Utgarde Keep Trash")]
        public Composite TrashHandler()
        {
            return new PrioritySelector(
                CreateInRangeInterrupt(() => FindNearbyInterruptTarget(TrashInterruptSpellIds), TrashInterruptSpellIds),
                CreateSafeDispel(WoWDispelType.Curse, "Remove Curse", "Cleanse Spirit"),
                CreateSafeDispel(WoWDispelType.Poison, "Cleanse", "Purify", "Abolish Poison", "Cure Poison", "Cleanse Spirit", "Cure Toxins"),
                CreateSafeDispel(WoWDispelType.Disease, "Cleanse", "Purify", "Abolish Disease", "Cure Disease", "Cleanse Spirit", "Cure Toxins"),
                CreateSafeDispel(WoWDispelType.Magic, "Dispel Magic", "Cleanse"));
        }

        [EncounterHandler((int)PrinceKelesethEntry, "Prince Keleseth", BossRange = 100)]
        public Composite PrinceKelesethHandler()
        {
            return new PrioritySelector(
                CreateInRangeInterrupt(() => FindAliveUnit(PrinceKelesethEntry), 43667, 59575));
        }

        [EncounterHandler((int)SkarvaldEntry, "Skarvald and Dalronn", BossRange = 100)]
        public Composite SkarvaldAndDalronnHandler()
        {
            return new PrioritySelector(
                CreateInRangeInterrupt(() => FindAliveUnit(DalronnEntry), DalronnInterruptSpellIds),
                CreateSafeDispel(WoWDispelType.Magic, new[] { "Dispel Magic", "Cleanse" }, "Debilitate"));
        }

        [EncounterHandler((int)DalronnEntry, "Dalronn the Controller", BossRange = 100)]
        public Composite DalronnHandler() => SkarvaldAndDalronnHandler();

        private static readonly uint[] IngvarEntries = { IngvarEntry, IngvarResurrectedEntry };

        [EncounterHandler((int)IngvarEntry, "Ingvar the Plunderer", BossRange = 100)]
        public Composite IngvarHandler()
        {
            return new PrioritySelector(
                CreateSafeDispel(WoWDispelType.Curse, new[] { "Remove Curse", "Cleanse Spirit" }, "Woe Strike"));
        }

        [EncounterHandler((int)IngvarResurrectedEntry, "Ingvar the Plunderer (Resurrected)", BossRange = 100)]
        public Composite IngvarResurrectedHandler() => IngvarHandler();

        private static WoWUnit? FindAliveUnit(params uint[] entries)
        {
            return ObjectManager.GetObjectsOfType<WoWUnit>(false, false)
                .FirstOrDefault(u => u != null && u.IsValid && u.IsAlive && !u.Dead && Array.IndexOf(entries, u.Entry) >= 0);
        }

        private static WoWUnit? FindCastingUnit(uint entry, string? spellName, int[] spellIds) =>
            FindCastingUnit(new[] { entry }, spellName, spellIds);

        private static WoWUnit? FindCastingUnit(uint[] entries, string? spellName, int[] spellIds)
        {
            return ObjectManager.GetObjectsOfType<WoWUnit>(false, false)
                .FirstOrDefault(u =>
                    u != null && u.IsValid && u.IsAlive && !u.Dead && Array.IndexOf(entries, u.Entry) >= 0 && u.IsCasting &&
                    (Array.IndexOf(spellIds, u.CastingSpellId) >= 0 ||
                     (!string.IsNullOrEmpty(spellName) && string.Equals(u.CastingSpell?.Name, spellName, StringComparison.OrdinalIgnoreCase))));
        }

        private static WoWPoint GetAliveUnitLocationOrZero(params uint[] entries)
        {
            WoWUnit? unit = FindAliveUnit(entries);
            return unit != null ? unit.Location : WoWPoint.Zero;
        }

        private static WoWPoint GetFrontAvoidPointOrZero(uint entry, float forwardYards, string? spellName, int[] spellIds) =>
            GetFrontAvoidPointOrZero(new[] { entry }, forwardYards, spellName, spellIds);

        private static WoWPoint GetFrontAvoidPointOrZero(uint[] entries, float forwardYards, string? spellName, int[] spellIds)
        {
            WoWUnit? unit = FindCastingUnit(entries, spellName, spellIds);
            return unit != null ? unit.Location.RayCast(unit.Rotation, forwardYards) : WoWPoint.Zero;
        }

        private static WoWUnit? FindNearbyInterruptTarget(int[] spellIds)
        {
            var me = StyxWoW.Me;
            if (me == null)
                return null;

            return ObjectManager.GetObjectsOfType<WoWUnit>(false, false)
                .Where(u => u != null && u.IsValid && u.IsAlive && !u.Dead && u.Attackable && !u.IsFriendly &&
                            u.Combat && u.IsCasting && u.Distance <= 30f && u.InLineOfSpellSight &&
                            Array.IndexOf(spellIds, u.CastingSpellId) >= 0)
                .OrderBy(u => u.Distance)
                .FirstOrDefault();
        }

        private static WoWSpell? GetKnownInterruptSpell()
        {
            var me = StyxWoW.Me;
            if (me == null)
                return null;

            string[] candidates = me.Class switch
            {
                WoWClass.Warrior => new[] { "Shield Bash", "Pummel" },
                WoWClass.Rogue => new[] { "Kick" },
                WoWClass.Hunter => new[] { "Silencing Shot" },
                WoWClass.Priest => new[] { "Silence" },
                WoWClass.DeathKnight => new[] { "Mind Freeze" },
                WoWClass.Shaman => new[] { "Wind Shear" },
                WoWClass.Mage => new[] { "Counterspell" },
                WoWClass.Druid => new[] { "Bash" },
                _ => Array.Empty<string>()
            };

            WoWSpell? fallback = null;
            foreach (string spellName in candidates)
            {
                if (!SpellManager.HasSpell(spellName) || !SpellManager.Spells.TryGetValue(spellName, out var spell))
                    continue;
                fallback ??= spell;
                if (spell.CanCast)
                    return spell;
            }

            return fallback;
        }

        private static Composite CreateInRangeInterrupt(Func<WoWUnit?> targetSelector, params int[] spellIds)
        {
            WoWUnit? target = null;
            WoWSpell? interrupt = null;

            return new Decorator(
                ctx =>
                {
                    var me = StyxWoW.Me;
                    if (me == null || !me.Combat || me.IsCasting || me.ChanneledCastingSpellId != 0)
                        return false;

                    interrupt = GetKnownInterruptSpell();
                    if (interrupt == null || interrupt.Cooldown || !interrupt.CanCast)
                        return false;

                    target = targetSelector();
                    return target != null &&
                           target.IsValid &&
                           target.IsAlive &&
                           target.IsCasting &&
                           Array.IndexOf(spellIds, target.CastingSpellId) >= 0 &&
                           target.InLineOfSpellSight &&
                           target.Distance <= Math.Max(4.5f, interrupt.MaxRange > 0f ? interrupt.MaxRange : 5.0f);
                },
                new Action(ctx => SpellManager.Cast(interrupt!, target!) ? RunStatus.Success : RunStatus.Failure));
        }

        private static Composite CreateSafeDispel(WoWDispelType dispelType, params string[] spellCandidates)
        {
            return CreateSafeDispel(dispelType, spellCandidates, null);
        }

        private static Composite CreateSafeDispel(WoWDispelType dispelType, string[] spellCandidates, string? requiredAuraName)
        {
            WoWPlayer? afflicted = null;
            string? dispelSpellName = null;

            return new Decorator(
                ctx =>
                {
                    var me = StyxWoW.Me;
                    if (me == null || !me.IsAlive || !me.Combat || me.IsCasting || me.ChanneledCastingSpellId != 0 || SpellManager.GlobalCooldown)
                        return false;

                    if (me.IsTank() && me.HealthPercent < 65)
                        return false;

                    dispelSpellName = spellCandidates.FirstOrDefault(s =>
                        SpellManager.HasSpell(s) && SpellManager.Spells.TryGetValue(s, out var sp) && sp.CanCast);
                    if (string.IsNullOrEmpty(dispelSpellName))
                        return false;

                    afflicted = ScriptHelpers.PartyIncludingMe
                        .Where(p => p != null && p.IsValid && p.IsAlive && !p.Dead && !p.IsGhost &&
                                    p.Distance <= 30f && p.InLineOfSpellSight &&
                                    (dispelType != WoWDispelType.Disease || !p.HasAura("Abolish Disease")) &&
                                    (dispelType != WoWDispelType.Poison || !p.HasAura("Abolish Poison")) &&
                                    HasMatchingDebuff(p, dispelType, requiredAuraName))
                        .OrderByDescending(p => p.IsTank() || p.IsHealer())
                        .ThenBy(p => p.HealthPercent)
                        .FirstOrDefault();

                    return afflicted != null && SpellManager.CanCast(dispelSpellName, afflicted, true, false);
                },
                new Action(ctx => SpellManager.Cast(dispelSpellName!, afflicted!) ? RunStatus.Success : RunStatus.Failure));
        }

        private static bool HasMatchingDebuff(WoWPlayer player, WoWDispelType dispelType, string? requiredAuraName)
        {
            foreach (var aura in player.Debuffs.Values)
            {
                if (aura == null)
                    continue;
                if (!string.IsNullOrEmpty(requiredAuraName) &&
                    !string.Equals(aura.Name, requiredAuraName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (aura.Spell != null && aura.Spell.DispelType == dispelType)
                    return true;
            }
            return false;
        }
    }

    public class UtgardeKeepHeroic : UtgardeKeep
    {
        public override uint DungeonId => 242U;
    }
}
