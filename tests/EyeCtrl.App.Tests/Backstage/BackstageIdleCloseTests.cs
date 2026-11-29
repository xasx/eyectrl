namespace EyeCtrl.App.Tests.Backstage;

using EyeCtrl.App.Services.Coordinators;

/// <summary>
/// The headless idle policy behind Wave D's Backstage auto-close: the deadline is 60 s from the
/// last dwell progress, and the final 10 s of that same 60 s is the countdown — not 60 s plus a
/// 10 s warning. Written before the implementation so the 59/60 boundary is the test's decision,
/// never the code's.
/// </summary>
public class BackstageIdleCloseTests
{
    private static readonly DateTime Start = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

    private sealed class Clock
    {
        public DateTime Now { get; set; } = Start;
        public void Advance(TimeSpan by) => Now += by;
    }

    private static (BackstageIdleClose Policy, Clock Clock) NewPolicy()
    {
        var clock = new Clock();
        var policy = new BackstageIdleClose(() => clock.Now);
        policy.Restart();
        return (policy, clock);
    }

    /// <summary>The ruled shape: 60 s TOTAL, with the countdown occupying the last 10 s of it.</summary>
    [Fact]
    public void TheDeadlineIsSixtySecondsTotal_AndTheCountdownOccupiesTheFinalTen()
    {
        Check.That(BackstageIdleClose.IdleTimeout).IsEqualTo(TimeSpan.FromSeconds(60));
        Check.That(BackstageIdleClose.CountdownWindow).IsEqualTo(TimeSpan.FromSeconds(10));
        Check.That(BackstageIdleClose.IdleTimeout - BackstageIdleClose.CountdownWindow)
            .IsEqualTo(TimeSpan.FromSeconds(50));
    }

    /// <summary>The coordinator's 59/60 pin at the policy level: one second before the deadline
    /// the menu is open; at the deadline it closes.</summary>
    [Fact]
    public void BecomesDueAtSixtySeconds_NotAtSeventy()
    {
        var (policy, clock) = NewPolicy();

        clock.Advance(TimeSpan.FromSeconds(59));
        Check.That(policy.Tick().ShouldClose).IsFalse();

        clock.Advance(TimeSpan.FromSeconds(1));
        Check.That(policy.Tick().ShouldClose).IsTrue();
    }

    /// <summary>The countdown appears only inside the final 10 s, counts 10 down to 1, and never
    /// shows 11 (the "60 plus 10" drift's first symptom).</summary>
    [Fact]
    public void CountdownShowsTenToOne_OnlyInsideTheFinalTenSeconds()
    {
        var (policy, clock) = NewPolicy();

        clock.Advance(TimeSpan.FromSeconds(48));
        Check.That(policy.Tick().CountdownSeconds).IsEqualTo(0);   // 12 s remain

        clock.Advance(TimeSpan.FromSeconds(1));
        Check.That(policy.Tick().CountdownSeconds).IsEqualTo(0);   // 11 s remain

        clock.Advance(TimeSpan.FromSeconds(1));                    // 10 s remain
        Check.That(policy.Tick().CountdownSeconds).IsEqualTo(10);

        clock.Advance(TimeSpan.FromSeconds(1));                    // 9 s remain
        Check.That(policy.Tick().CountdownSeconds).IsEqualTo(9);

        clock.Advance(TimeSpan.FromSeconds(8));                    // 1 s remains
        Check.That(policy.Tick().CountdownSeconds).IsEqualTo(1);

        clock.Advance(TimeSpan.FromSeconds(1));
        Check.That(policy.Tick().ShouldClose).IsTrue();
    }

    /// <summary>Any partial progress restarts the full 60 s and drops the countdown at once — the
    /// ruled behaviour, not a completed-only reset.</summary>
    [Fact]
    public void AnyProgressRestartsTheWholeSixtySeconds_AndHidesTheCountdown()
    {
        var (policy, clock) = NewPolicy();

        clock.Advance(TimeSpan.FromSeconds(55));
        Check.That(policy.Tick().CountdownSeconds).IsEqualTo(5);

        policy.NoteProgress();
        Check.That(policy.Tick().CountdownSeconds).IsEqualTo(0);

        clock.Advance(TimeSpan.FromSeconds(59));
        Check.That(policy.Tick().ShouldClose).IsFalse();

        clock.Advance(TimeSpan.FromSeconds(1));
        Check.That(policy.Tick().ShouldClose).IsTrue();
    }

    /// <summary>A suppression state stops the deadline entirely; leaving it grants a fresh 60 s,
    /// not the remainder of a part-spent timer.</summary>
    [Fact]
    public void SuspendStopsTheDeadline_AndResumeGrantsAFreshSixty()
    {
        var (policy, clock) = NewPolicy();

        clock.Advance(TimeSpan.FromSeconds(55));
        policy.Suspend();

        clock.Advance(TimeSpan.FromSeconds(300));
        var suspended = policy.Tick();
        Check.That(suspended.ShouldClose).IsFalse();
        Check.That(suspended.CountdownSeconds).IsEqualTo(0);

        policy.Resume();
        Check.That(policy.Tick().CountdownSeconds).IsEqualTo(0);

        clock.Advance(TimeSpan.FromSeconds(59));
        Check.That(policy.Tick().ShouldClose).IsFalse();

        clock.Advance(TimeSpan.FromSeconds(1));
        Check.That(policy.Tick().ShouldClose).IsTrue();
    }

    /// <summary>A progress sample while a suppression state is up neither fires nor spends the
    /// fresh 60 s that leaving the state will grant.</summary>
    [Fact]
    public void ProgressWhileSuspended_DoesNotSpendTheResumeWindow()
    {
        var (policy, clock) = NewPolicy();

        clock.Advance(TimeSpan.FromSeconds(30));
        policy.Suspend();
        policy.NoteProgress();
        clock.Advance(TimeSpan.FromSeconds(120));
        Check.That(policy.Tick().ShouldClose).IsFalse();

        policy.Resume();
        clock.Advance(TimeSpan.FromSeconds(59));
        Check.That(policy.Tick().ShouldClose).IsFalse();
        clock.Advance(TimeSpan.FromSeconds(1));
        Check.That(policy.Tick().ShouldClose).IsTrue();
    }
}
