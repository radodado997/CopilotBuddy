using System;
using System.CodeDom.Compiler;
using System.IO;
using System.Linq;
using Styx.Combat.CombatRoutine;
using Styx.Helpers;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class SingularRoutineCompileTests
    {
        [Fact]
        public void BotRoutines_CompilesCleanlyAtRuntime_AndExposesWarlockDestruction()
        {
            string? dir = AppContext.BaseDirectory;
            string? repoRoot = null;
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(Path.Combine(dir, "BotRoutines")) &&
                    File.Exists(Path.Combine(dir, "CopilotBuddy.csproj")))
                {
                    repoRoot = dir;
                    break;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }

            Assert.NotNull(repoRoot);
            string routinesPath = Path.Combine(repoRoot!, "BotRoutines");

            var collection = new ClassCollection<CombatRoutine>();
            collection.CompileAndLoadFrom(routinesPath, out CompilerResults results);

            Assert.NotNull(results);
            string errors = string.Join(Environment.NewLine,
                results.Errors.Cast<CompilerError>()
                    .Where(e => !e.IsWarning)
                    .Select(e => $"{e.FileName}:{e.Line}: {e.ErrorText}"));
            Assert.True(string.IsNullOrEmpty(errors), errors);

            Assert.NotEmpty(collection);

            var compiledAssembly = collection[0].GetType().Assembly;
            Type? commonHelpers = compiledAssembly.GetType("Singular.Helpers.Common");
            Assert.NotNull(commonHelpers);
            Assert.NotNull(commonHelpers!.GetMethod("CreatePetAttack"));

            Type? paladinCommon = compiledAssembly.GetType("Singular.ClassSpecific.Paladin.Common");
            Assert.NotNull(paladinCommon);
            Assert.NotNull(paladinCommon!.GetMethod(
                "CreatePaladinCleanseBehavior",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public));
            Assert.NotNull(paladinCommon.GetMethod(
                "HasForbearanceLockout",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public));
            Assert.NotNull(paladinCommon.GetMethod(
                "HasDefensiveCooldownLockout",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public));

            Type? paladinProt = compiledAssembly.GetType("Singular.ClassSpecific.Paladin.Protection");
            Assert.NotNull(paladinProt);
            Assert.NotNull(paladinProt!.GetMethod("CreateProtectionPaladinCombat"));
            Assert.NotNull(paladinProt.GetMethod("CreateProtectionPaladinPull"));

            Type? druidBalance = compiledAssembly.GetType("Singular.ClassSpecific.Druid.Balance");
            Assert.NotNull(druidBalance);
            Assert.NotNull(druidBalance!.GetMethod(
                "GetPartyPoisonTarget",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public));

            Type? destrType = compiledAssembly.GetType("Singular.ClassSpecific.Warlock.Destruction");
            Assert.NotNull(destrType);
            Assert.NotNull(destrType!.GetMethod("CreateDestructionWarlockNormalPull"));
            Assert.NotNull(destrType.GetMethod("CreateDestructionWarlockNormalCombat"));
            Assert.NotNull(destrType.GetMethod("CreateDestructionWarlockPvPPullAndCombat"));
            Assert.NotNull(destrType.GetMethod("CreateDestructionWarlockInstancePullAndCombat"));

            Assert.NotNull(compiledAssembly.GetType("Singular.ClassSpecific.Warlock.Affliction"));
            Assert.NotNull(compiledAssembly.GetType("Singular.ClassSpecific.Warlock.Demonology"));
            Assert.NotNull(compiledAssembly.GetType("Singular.ClassSpecific.Warlock.Lowbie"));

            Type? demoType = compiledAssembly.GetType("Singular.ClassSpecific.Warlock.Demonology");
            Assert.NotNull(demoType!.GetMethod(
                "ShouldCastFelguardCleave",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public));

            Type? petManagerType = compiledAssembly.GetType("Singular.Managers.PetManager");
            Assert.NotNull(petManagerType);
            Assert.NotNull(petManagerType!.GetMethod(
                "IsPetSpellOnCooldown",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic));

            Type? spellType = compiledAssembly.GetType("Singular.Helpers.Spell");
            Assert.NotNull(spellType);
            Assert.NotNull(spellType!.GetMethod(
                "GetMeleeApproachRange",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public));

            var doubleCastField = spellType.GetField("DoubleCastPreventionDict",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
            var isDoubleCastBlocked = spellType.GetMethod("IsDoubleCastBlocked",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            var expiryConst = spellType.GetField("DoubleCastPreventionExpiryMs",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            Assert.NotNull(doubleCastField);
            Assert.NotNull(isDoubleCastBlocked);
            Assert.NotNull(expiryConst);
            var dict = (System.Collections.Generic.Dictionary<string, DateTime>)doubleCastField!.GetValue(null)!;
            double expiryMs = (double)expiryConst!.GetValue(null)!;
            dict.Clear();
            try
            {
                DateTime castAt = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);
                Assert.Equal(false, isDoubleCastBlocked!.Invoke(null, new object[] { "Fade", castAt }));
                dict["Fade"] = castAt;
                Assert.Equal(true, isDoubleCastBlocked.Invoke(null, new object[] { "Fade", castAt.AddMilliseconds(500) }));
                Assert.Equal(false, isDoubleCastBlocked.Invoke(null, new object[] { "Fade", castAt.AddMilliseconds(expiryMs + 10.0) }));
                Assert.False(dict.ContainsKey("Fade"));
            }
            finally
            {
                dict.Clear();
            }

            Type? groupType = compiledAssembly.GetType("Singular.Helpers.Group");
            Assert.NotNull(groupType);
            var isHealerCandidate = groupType!.GetMethod(
                "IsEligibleNonRaidHealer",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            Assert.NotNull(isHealerCandidate);
            Assert.Equal(false, isHealerCandidate!.Invoke(null, new object[] { Styx.Combat.CombatRoutine.WoWClass.Paladin, true }));
            Assert.Equal(false, isHealerCandidate.Invoke(null, new object[] { Styx.Combat.CombatRoutine.WoWClass.Druid, true }));
            Assert.Equal(true, isHealerCandidate.Invoke(null, new object[] { Styx.Combat.CombatRoutine.WoWClass.Priest, false }));

            Type? unitHelperType = compiledAssembly.GetType("Singular.Helpers.Unit");
            Assert.NotNull(unitHelperType);
            Assert.NotNull(unitHelperType!.GetMethod(
                "GetEngagedInstanceUnits",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public));
            Assert.NotNull(unitHelperType.GetMethod(
                "CanOffTargetDotUnit",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public));

            Type? eventHandlersType = compiledAssembly.GetType("Singular.Utilities.EventHandlers");
            Assert.NotNull(eventHandlersType);
            var shouldRecordImmunity = eventHandlersType!.GetMethod(
                "ShouldRecordSpellSchoolImmunity",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            Assert.NotNull(shouldRecordImmunity);
            Assert.False((bool)shouldRecordImmunity!.Invoke(null, new object[] { 44572, "Deep Freeze" })!);
            Assert.False((bool)shouldRecordImmunity.Invoke(null, new object[] { 0, "Hammer of Justice" })!);
            Assert.False((bool)shouldRecordImmunity.Invoke(null, new object[] { 42917, "Frost Nova" })!);
            Assert.False((bool)shouldRecordImmunity.Invoke(null, new object[] { 47860, "Death Coil" })!);
            Assert.True((bool)shouldRecordImmunity.Invoke(null, new object[] { 47541, "Death Coil" })!);
            Assert.True((bool)shouldRecordImmunity.Invoke(null, new object[] { 42842, "Frostbolt" })!);
            Assert.True((bool)shouldRecordImmunity.Invoke(null, new object[] { 42833, "Fireball" })!);

            Type? warlockCommonType = compiledAssembly.GetType("Singular.ClassSpecific.Warlock.Common");
            Assert.NotNull(warlockCommonType);
            var healthstoneEntries = (uint[])warlockCommonType!.GetField(
                "HealthstoneEntries",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            var soulstoneEntries = (uint[])warlockCommonType.GetField(
                "SoulstoneEntries",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
            Assert.DoesNotContain(36895U, healthstoneEntries);
            Assert.Contains(36895U, soulstoneEntries);
        }

        [Fact]
        public void DungeonScripts_CompilesCleanlyAtRuntime_AndExposesUldaman()
        {
            string? dir = AppContext.BaseDirectory;
            string? repoRoot = null;
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(Path.Combine(dir, "Dungeon Scripts")) &&
                    File.Exists(Path.Combine(dir, "CopilotBuddy.csproj")))
                {
                    repoRoot = dir;
                    break;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }

            Assert.NotNull(repoRoot);
            string classicDir = Path.Combine(repoRoot!, "Dungeon Scripts", "Classic");
            Assert.True(File.Exists(Path.Combine(classicDir, "Uldaman.cs")));
            string deployedClassicDir = Path.Combine(AppContext.BaseDirectory, "Dungeon Scripts", "Classic");
            Assert.True(File.Exists(Path.Combine(deployedClassicDir, "Uldaman.cs")));

            _ = typeof(global::Bots.DungeonBuddy.Dungeon).Assembly;

            var loader = new Styx.Loaders.DynamicLoader<global::Bots.DungeonBuddy.Dungeon>(deployedClassicDir, compileSource: true);
            Assert.NotNull(loader.CompilerResults);
            string errors = string.Join(Environment.NewLine,
                loader.CompilerResults!.Errors.Cast<CompilerError>()
                    .Where(e => !e.IsWarning)
                    .Select(e => $"{e.FileName}:{e.Line}: {e.ErrorText}"));
            Assert.True(string.IsNullOrEmpty(errors), errors);

            var uldaman = loader.FirstOrDefault(d => d.DungeonId == 22U);
            Assert.NotNull(uldaman);

            Type uldamanType = uldaman!.GetType();
            Assert.NotNull(uldamanType.GetMethod("BaelogsChest"));
            Assert.NotNull(uldamanType.GetMethod("KeystoneObject"));
            Assert.NotNull(uldamanType.GetMethod("AltarofTheKeepers"));
            Assert.NotNull(uldamanType.GetMethod("AltarofTheArchaedas"));
            Assert.NotNull(uldamanType.GetMethod("AncientTreasure"));
        }

        [Fact]
        public void HolyPriestAndWarlockRestGuards_EnforceTankSafetyAndDungeonDrinkPriority()
        {
            string? dir = AppContext.BaseDirectory;
            string? repoRoot = null;
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(Path.Combine(dir, "BotRoutines")) &&
                    File.Exists(Path.Combine(dir, "CopilotBuddy.csproj")))
                {
                    repoRoot = dir;
                    break;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }

            Assert.NotNull(repoRoot);
            var collection = new ClassCollection<CombatRoutine>();
            collection.CompileAndLoadFrom(Path.Combine(repoRoot!, "BotRoutines"), out CompilerResults results);
            Assert.NotNull(results);
            string errors = string.Join(Environment.NewLine,
                results.Errors.Cast<CompilerError>()
                    .Where(e => !e.IsWarning)
                    .Select(e => $"{e.FileName}:{e.Line}: {e.ErrorText}"));
            Assert.True(string.IsNullOrEmpty(errors), errors);

            var asm = collection[0].GetType().Assembly;
            var holyType = asm.GetType("Singular.ClassSpecific.Priest.Holy");
            Assert.NotNull(holyType);
            var manaRecoveryMethod = holyType!.GetMethod(
                "HasSafeGroupHealthForManaRecovery",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                null,
                new[] { typeof(bool), typeof(double), typeof(double), typeof(double), typeof(double) },
                null);
            Assert.NotNull(manaRecoveryMethod);

            Assert.False((bool)manaRecoveryMethod!.Invoke(null, new object[] { true, 12.0, 90.0, 35.0, 90.0 })!);
            Assert.False((bool)manaRecoveryMethod.Invoke(null, new object[] { true, 12.0, 90.0, 60.0, 90.0 })!);
            Assert.True((bool)manaRecoveryMethod.Invoke(null, new object[] { true, 12.0, 90.0, 70.0, 70.0 })!);
            Assert.True((bool)manaRecoveryMethod.Invoke(null, new object[] { false, 12.0, 90.0, 35.0, 35.0 })!);

            var warlockCommon = asm.GetType("Singular.ClassSpecific.Warlock.Common");
            Assert.NotNull(warlockCommon);
            var restTapMethod = warlockCommon!.GetMethod(
                "ShouldRestLifeTap",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(restTapMethod);

            Assert.False((bool)restTapMethod!.Invoke(null, new object[] { true, 38.0, 90.0, false, true })!);
            Assert.True((bool)restTapMethod.Invoke(null, new object[] { true, 38.0, 90.0, false, false })!);
            Assert.False((bool)restTapMethod.Invoke(null, new object[] { true, 38.0, 90.0, true, false })!);
            Assert.True((bool)restTapMethod.Invoke(null, new object[] { false, 38.0, 90.0, false, true })!);
        }

        [Fact]
        public void RoundTwoRoutineGuards_CompileAndEnforceManaInterruptAndSafetyRules()
        {
            string? dir = AppContext.BaseDirectory;
            string? repoRoot = null;
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(Path.Combine(dir, "BotRoutines")) &&
                    File.Exists(Path.Combine(dir, "CopilotBuddy.csproj")))
                {
                    repoRoot = dir;
                    break;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }

            Assert.NotNull(repoRoot);
            var collection = new ClassCollection<CombatRoutine>();
            collection.CompileAndLoadFrom(Path.Combine(repoRoot!, "BotRoutines"), out CompilerResults results);
            Assert.NotNull(results);
            string errors = string.Join(Environment.NewLine,
                results.Errors.Cast<CompilerError>()
                    .Where(e => !e.IsWarning)
                    .Select(e => $"{e.FileName}:{e.Line}: {e.ErrorText}"));
            Assert.True(string.IsNullOrEmpty(errors), errors);

            var asm = collection[0].GetType().Assembly;
            var holyType = asm.GetType("Singular.ClassSpecific.Priest.Holy");
            Assert.NotNull(holyType);
            var manaRecoveryMethod = holyType!.GetMethod(
                "HasSafeGroupHealthForManaRecovery",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                null,
                new[] { typeof(bool), typeof(double), typeof(double), typeof(double), typeof(double) },
                null);
            Assert.NotNull(manaRecoveryMethod);
            Assert.False((bool)manaRecoveryMethod!.Invoke(null, new object[] { true, 33.0, 86.0, -1.0, 100.0 })!);
            Assert.True((bool)manaRecoveryMethod.Invoke(null, new object[] { false, 12.0, 90.0, -1.0, 90.0 })!);

            var warlockCommon = asm.GetType("Singular.ClassSpecific.Warlock.Common");
            Assert.NotNull(warlockCommon);
            var combatTapMethod = warlockCommon!.GetMethod(
                "ShouldCombatLifeTap",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(combatTapMethod);
            Assert.False((bool)combatTapMethod!.Invoke(null, new object[] { true, false, 30.0, 90.0, false })!);
            Assert.False((bool)combatTapMethod.Invoke(null, new object[] { true, false, 30.0, 60.0, true })!);
            Assert.False((bool)combatTapMethod.Invoke(null, new object[] { true, true, 50.0, 78.0, true })!);
            Assert.True((bool)combatTapMethod.Invoke(null, new object[] { true, false, 30.0, 70.0, true })!);
            Assert.True((bool)combatTapMethod.Invoke(null, new object[] { false, false, 30.0, 55.0, false })!);

            string frostSource = File.ReadAllText(Path.Combine(repoRoot!, "BotRoutines", "ClassSpecific", "Mage", "Frost.cs"));
            int frostStart = frostSource.IndexOf("CreateFrostMageInstancePullAndCombat()", StringComparison.Ordinal);
            Assert.True(frostStart >= 0);
            int frostEnd = frostSource.IndexOf("#endregion", frostStart, StringComparison.Ordinal);
            string frostMethod = frostEnd > frostStart
                ? frostSource.Substring(frostStart, frostEnd - frostStart)
                : frostSource.Substring(frostStart);
            int csIdx = frostMethod.IndexOf("Spell.Cast(\"Counterspell\", ret => GetDungeonCounterspellTarget()", StringComparison.Ordinal);
            int waitIdx = frostMethod.IndexOf("Spell.WaitForCastOrChannel(),", StringComparison.Ordinal);
            Assert.True(csIdx >= 0 && waitIdx > csIdx);

            string protSource = File.ReadAllText(Path.Combine(repoRoot!, "BotRoutines", "ClassSpecific", "Paladin", "Protection.cs"));
            int buffsStart = protSource.IndexOf("CreateProtectionPaladinCombatBuffs()", StringComparison.Ordinal);
            int buffsEnd = protSource.IndexOf("CreateProtectionPaladinPullBuffs()", buffsStart, StringComparison.Ordinal);
            Assert.True(buffsStart >= 0 && buffsEnd > buffsStart);
            Assert.DoesNotContain("\"Lay on Hands\"", protSource.Substring(buffsStart, buffsEnd - buffsStart), StringComparison.Ordinal);

            string balanceSource = File.ReadAllText(Path.Combine(repoRoot!, "BotRoutines", "ClassSpecific", "Druid", "Balance.cs"));
            Assert.Contains("StyxWoW.Me.HealthPercent >= 55", balanceSource, StringComparison.Ordinal);
            Assert.Contains("\"Whirlwind\"", balanceSource, StringComparison.Ordinal);
            Assert.Contains("IsImmune(WoWSpellSchool.Arcane)", balanceSource, StringComparison.Ordinal);

            string itemHelperSource = File.ReadAllText(Path.Combine(repoRoot!, "BotRoutines", "Helpers", "Item.cs"));
            Assert.Contains("TrinketUseBackoffMs", itemHelperSource, StringComparison.Ordinal);
            Assert.Contains("LastEntryUseUtcMs[item.Entry] = Environment.TickCount64;", itemHelperSource, StringComparison.Ordinal);

            int stopCastIdx = frostMethod.IndexOf("SpellManager.StopCasting();", StringComparison.Ordinal);
            int healCastIdx = frostMethod.IndexOf("IsEnemyCastingHealSpell", StringComparison.Ordinal);
            Assert.True(stopCastIdx >= 0 && healCastIdx >= 0 && waitIdx > stopCastIdx);

            string demoSource = File.ReadAllText(Path.Combine(repoRoot!, "BotRoutines", "ClassSpecific", "Warlock", "Demonology.cs"));
            Assert.Contains("IsPriorityEnemyHealerAddUnit", demoSource, StringComparison.Ordinal);

            string holySource = File.ReadAllText(Path.Combine(repoRoot!, "BotRoutines", "ClassSpecific", "Priest", "Holy.cs"));
            Assert.Contains("CountEnemiesTargetingTank", holySource, StringComparison.Ordinal);
            Assert.Contains("95 : 85", holySource, StringComparison.Ordinal);
            Assert.Contains("98 : 96", holySource, StringComparison.Ordinal);
            Assert.Contains("StyxWoW.Me.HealthPercent <= 60", holySource, StringComparison.Ordinal);
            Assert.Contains("((WoWUnit)ret).HealthPercent >= 35", holySource, StringComparison.Ordinal);
            Assert.Contains("GetAuraStackCount", holySource, StringComparison.Ordinal);
            Assert.Contains("HasActiveSurgeOfLightProc", holySource, StringComparison.Ordinal);
            Assert.Contains("33151", holySource, StringComparison.Ordinal);
            Assert.Contains("LogTankHealDecisionDiagnostic", holySource, StringComparison.Ordinal);
            int holyCritFlash = holySource.IndexOf("((WoWUnit)ret).HealthPercent < 35", StringComparison.Ordinal);
            int holyPws = holySource.IndexOf("\"Power Word: Shield\"", holyCritFlash >= 0 ? holyCritFlash : 0, StringComparison.Ordinal);
            int holyTankRenew = holySource.IndexOf("\"Renew\"", holyPws >= 0 ? holyPws : 0, StringComparison.Ordinal);
            int holySolFlash = holySource.IndexOf("HasActiveSurgeOfLightProc(StyxWoW.Me, out _)", holyTankRenew >= 0 ? holyTankRenew : 0, StringComparison.Ordinal);
            int holyGh = holySource.IndexOf("\"Greater Heal\"", holySolFlash >= 0 ? holySolFlash : 0, StringComparison.Ordinal);
            int holyFallbackFlash = holySource.IndexOf("((WoWUnit)ret).HealthPercent < SingularSettings.Instance.Priest.HolyFlashHeal", holyGh >= 0 ? holyGh : 0, StringComparison.Ordinal);
            Assert.True(holyCritFlash >= 0 && holyPws > holyCritFlash && holyTankRenew > holyPws && holySolFlash > holyTankRenew && holyGh > holySolFlash && holyFallbackFlash > holyGh);
            Assert.Contains("HasActiveProcAura", frostMethod, StringComparison.Ordinal);
            Assert.DoesNotContain("\"Brain Freeze\"", frostMethod, StringComparison.Ordinal);
            Assert.Contains("LogFrostDiag", frostMethod, StringComparison.Ordinal);
            Assert.Contains("bfId=", frostSource, StringComparison.Ordinal);
            Assert.Contains("LogTankDefensiveDiagnostic", protSource, StringComparison.Ordinal);
            Assert.Contains("awLockout=", protSource, StringComparison.Ordinal);
            Assert.Contains("!(StyxWoW.Me.IsInInstance && Styx.PartyGrind.SquadContext.IsDungeonModeActive)", protSource, StringComparison.Ordinal);
            Assert.Contains("ShouldDeferDivineProtectionForLayOnHands", protSource, StringComparison.Ordinal);
            Assert.Contains("csSpell.PowerCost <= StyxWoW.Me.CurrentMana", frostMethod, StringComparison.Ordinal);
            Assert.Contains("Spell.Cast(\"Lightwell\", ret => StyxWoW.Me", holySource, StringComparison.Ordinal);
            Assert.Contains("GetCriticalRootDispelTarget", holySource, StringComparison.Ordinal);
            Assert.Contains("HasArcaneBuffetAura", holySource, StringComparison.Ordinal);
            string paladinCommonSource = File.ReadAllText(Path.Combine(repoRoot!, "BotRoutines", "ClassSpecific", "Paladin", "Common.cs"));
            Assert.Contains("CanTankCleanseNow", paladinCommonSource, StringComparison.Ordinal);
            Assert.Contains("HasArcaneBuffetAura", paladinCommonSource, StringComparison.Ordinal);

            string nexusHeroicSource = File.ReadAllText(Path.Combine(repoRoot!, "Dungeon Scripts", "Wrath of the Lich King", "The Nexus Heroic.cs"));
            Assert.DoesNotContain("faceTimer", nexusHeroicSource, StringComparison.Ordinal);
            Assert.Contains("Crystalfire Breath", nexusHeroicSource, StringComparison.Ordinal);
            Assert.Contains("IsPlayerImmobilized", nexusHeroicSource, StringComparison.Ordinal);
            Assert.Contains("ShouldAttemptColdDodge", nexusHeroicSource, StringComparison.Ordinal);
            Assert.Contains("rootSrc=", nexusHeroicSource, StringComparison.Ordinal);
            Assert.Contains("GetIntenseColdStacks", nexusHeroicSource, StringComparison.Ordinal);
            Assert.DoesNotContain("TryGetValue(\"Intense Cold\"", nexusHeroicSource, StringComparison.Ordinal);
            Assert.Contains("c94=", nexusHeroicSource, StringComparison.Ordinal);
            Assert.Contains("c95=", nexusHeroicSource, StringComparison.Ordinal);
            Assert.Contains("[Nexus Keristrasza Debuffs]", nexusHeroicSource, StringComparison.Ordinal);
            Assert.Contains("ComputeTangentialOrbitStep", nexusHeroicSource, StringComparison.Ordinal);
            Assert.Contains("tankAxisFacing", nexusHeroicSource, StringComparison.Ordinal);
            Assert.Contains("[Nexus Keristrasza]", nexusHeroicSource, StringComparison.Ordinal);

            string partyGrindSource = File.ReadAllText(Path.Combine(repoRoot!, "Bots", "PartyGrind", "PartyGrindBot.cs"));
            Assert.Contains("GetIntenseColdStacks", partyGrindSource, StringComparison.Ordinal);
            Assert.DoesNotContain("TryGetValue(\"Intense Cold\"", partyGrindSource, StringComparison.Ordinal);

            string dungeonServiceSource = File.ReadAllText(Path.Combine(repoRoot!, "Bots", "PartyGrind", "Logic", "SquadDungeonService.cs"));
            Assert.Contains("ShouldRunTargetEncounterFallback", dungeonServiceSource, StringComparison.Ordinal);
        }
    }
}
