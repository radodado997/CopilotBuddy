using Styx.Logic.Combat;
using Xunit;

namespace CopilotBuddy.PartyGrind.Tests
{
    public sealed class StunnedCastThrottleTests
    {
        [Fact]
        public void Stunned_UnflaggedSpellsRetryButNotEveryTick()
        {
            var throttle = new StunnedCastThrottle();
            Assert.True(throttle.ShouldAttempt("Hammer", true, false, 1000));
            Assert.False(throttle.ShouldAttempt("hammer", true, false, 1749));
            Assert.True(throttle.ShouldAttempt("Judgement", true, false, 1749));
            Assert.True(throttle.ShouldAttempt("Hammer", true, false, 1750));
        }

        [Fact]
        public void StunBreakersAndRecoveryAreNotBlocked()
        {
            var throttle = new StunnedCastThrottle();
            Assert.True(throttle.ShouldAttempt("Blink", true, true, 1000));
            Assert.True(throttle.ShouldAttempt("Blink", true, true, 1001));
            Assert.True(throttle.ShouldAttempt("Shield", true, false, 1000));
            Assert.False(throttle.ShouldAttempt("Shield", true, false, 1001));
            Assert.True(throttle.ShouldAttempt("Shield", false, false, 1002));
            Assert.True(throttle.ShouldAttempt("Shield", true, false, 1003));
        }

        [Fact]
        public void SpellCastRetryThrottle_BacksOffRapidRepeatsPerTargetAndRecoversAfterWindow()
        {
            var throttle = new SpellCastRetryThrottle();
            const ulong mainTarget = 1001UL;
            const ulong altTarget = 1002UL;

            Assert.True(throttle.CanAttempt("Avenger's Shield", mainTarget, 1000));
            Assert.True(throttle.TryRecordAttempt("Avenger's Shield", mainTarget, 1000));
            throttle.MarkDispatched("Avenger's Shield", mainTarget, 1000);

            Assert.False(throttle.TryRecordAttempt("Avenger's Shield", mainTarget, 1050));
            Assert.False(throttle.CanAttempt("Avenger's Shield", mainTarget, 1200));
            Assert.False(throttle.CanAttempt("Avenger's Shield", mainTarget, 2249));
            Assert.True(throttle.CanAttempt("Avenger's Shield", altTarget, 1200));
            Assert.True(throttle.CanAttempt("Avenger's Shield", mainTarget, 2250));
            Assert.True(throttle.TryRecordAttempt("Avenger's Shield", mainTarget, 2250));
        }

        [Fact]
        public void SpellCastRetryThrottle_UnrelatedSpellOrStaleGcdDoesNotEraseFailedRetryHistory()
        {
            var throttle = new SpellCastRetryThrottle();
            const ulong mainTarget = 1001UL;
            const ulong allyTarget = 2002UL;

            Assert.True(throttle.TryRecordAttempt("Flash Heal", mainTarget, 1000));
            throttle.MarkDispatched("Flash Heal", mainTarget, 1000);

            // Casting on a different target does not clear mainTarget's retry window.
            Assert.True(throttle.TryRecordAttempt("Flash Heal", allyTarget, 1100));
            throttle.MarkDispatched("Flash Heal", allyTarget, 1100);
            throttle.ObserveCastOrGcdTransition(isCastingOrChanneling: false, onGlobalCooldown: false, 1120);
            throttle.ObserveCastOrGcdTransition(isCastingOrChanneling: true, onGlobalCooldown: false, 1130, activeSpellName: "Flash Heal");
            Assert.False(throttle.TryRecordAttempt("Flash Heal", mainTarget, 1200));

            // Stale GCD confirmation after the window also does not erase an earlier failed dispatch.
            throttle.Reset();
            Assert.True(throttle.TryRecordAttempt("Avenger's Shield", mainTarget, 2000));
            throttle.MarkDispatched("Avenger's Shield", mainTarget, 2000);
            throttle.ObserveCastOrGcdTransition(isCastingOrChanneling: false, onGlobalCooldown: false, 2240);
            throttle.ObserveCastOrGcdTransition(isCastingOrChanneling: false, onGlobalCooldown: true, 2250);
            Assert.False(throttle.TryRecordAttempt("Avenger's Shield", mainTarget, 2260));
        }

        [Fact]
        public void SpellCastRetryThrottle_ClearsPendingOnMatchingCastAndExemptsNextSwing()
        {
            var throttle = new SpellCastRetryThrottle();
            const ulong mainTarget = 1001UL;

            Assert.True(throttle.TryRecordAttempt("Avenger's Shield", mainTarget, 1000));
            throttle.MarkDispatched("Avenger's Shield", mainTarget, 1000);
            throttle.ObserveCastOrGcdTransition(isCastingOrChanneling: true, onGlobalCooldown: false, 1050, activeSpellName: "Avenger's Shield");
            Assert.True(throttle.TryRecordAttempt("Avenger's Shield", mainTarget, 1100));

            Assert.True(throttle.TryRecordAttempt("Heroic Strike", mainTarget, 2000));
            Assert.True(throttle.TryRecordAttempt("Heroic Strike", mainTarget, 2010));
        }

        [Fact]
        public void SpellCastRetryThrottle_RejectedDispatchWithoutMarkDispatchedExpiresWithoutTransitions()
        {
            var throttle = new SpellCastRetryThrottle();
            const ulong target = 5001UL;

            Assert.True(throttle.CanAttempt("Flash Heal", target, 1000));
            Assert.True(throttle.TryRecordAttempt("Flash Heal", target, 1000));
            // Simulate SpellManager.Cast returning false (MarkDispatched omitted) and no cast/GCD transitions.
            throttle.ObserveCastOrGcdTransition(false, false, 1050);
            Assert.True(throttle.CanAttempt("Flash Heal", target, 1050));
            Assert.False(throttle.TryRecordAttempt("Flash Heal", target, 1050));
            Assert.False(throttle.CanAttempt("Flash Heal", target, 1500));

            throttle.ObserveCastOrGcdTransition(false, false, 2250);
            Assert.True(throttle.CanAttempt("Flash Heal", target, 2250));
            Assert.True(throttle.TryRecordAttempt("Flash Heal", target, 2250));
        }
    }
}
