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
    }
}
