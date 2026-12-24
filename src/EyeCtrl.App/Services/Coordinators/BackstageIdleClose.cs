namespace EyeCtrl.App.Services.Coordinators;

using System;

/// <summary>
/// One idle tick's verdict: whether the menu is due to close, and the whole second the countdown
/// pill should show (0 = no countdown).
/// </summary>
internal readonly record struct BackstageIdleTick(bool ShouldClose, int CountdownSeconds);

/// <summary>
/// Wave D's headless idle policy for the fullscreen Backstage menu. The deadline is
/// <see cref="IdleTimeout"/> (60 s) from the last dwell progress; the final
/// <see cref="CountdownWindow"/> (10 s) of that SAME 60 s is the warning, not an extra ten seconds.
/// A tick may only close the menu after <see cref="IdleTimeout"/> has elapsed.
///
/// <para>
/// The policy is deliberately not a timer: the coordinator owns a 1 s <c>DispatcherTimer</c> (the
/// window's clock rides the existing 2 s presence poll, but a countdown needs whole seconds), and
/// tests drive <see cref="Tick"/> against a fake clock. <see cref="NoteProgress"/> is called for
/// ANY positive dwell progress — the card bars, the modal choices and the Close disc — and restarts
/// the full deadline. <see cref="Suspend"/> is the two ruled suppression states (a modal is up, or
/// the menu is hidden for the uninstall hand-off); leaving a state grants a fresh 60 s rather than
/// resuming a part-spent one.
/// </para>
/// </summary>
internal sealed class BackstageIdleClose
{
    /// <summary>Sixty seconds from the last dwell progress, countdown included.</summary>
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The final ten seconds of <see cref="IdleTimeout"/> show the countdown.</summary>
    internal static readonly TimeSpan CountdownWindow = TimeSpan.FromSeconds(10);

    private readonly Func<DateTime> _now;
    private DateTime _deadline;
    private bool _suspended;

    /// <param name="now">The clock seam; production is <c>() =&gt; DateTime.UtcNow</c>.</param>
    internal BackstageIdleClose(Func<DateTime> now) =>
        _now = now ?? throw new ArgumentNullException(nameof(now));

    /// <summary>
    /// Starts a fresh 60 s deadline and clears any suppression. The clear is unconditional:
    /// suspension is otherwise written only on the coordinator's PropertyChanged edge, so a
    /// caller that restarts the policy while a confirmation is open must re-apply
    /// <see cref="Suspend"/> itself. <c>BackstageUiCoordinator.StartIdleClose</c> does exactly
    /// that, re-reading the live confirmation state right after this call returns.
    /// </summary>
    internal void Restart()
    {
        _suspended = false;
        _deadline = _now() + IdleTimeout;
    }

    /// <summary>
    /// Any partial dwell progress restarts the full deadline. Progress while a suppression state
    /// is up is ignored: the state has its own fresh deadline when it ends.
    /// </summary>
    internal void NoteProgress()
    {
        if (_suspended)
            return;

        _deadline = _now() + IdleTimeout;
    }

    /// <summary>Stops the deadline while a ruled suppression state owns the menu.</summary>
    internal void Suspend() => _suspended = true;

    /// <summary>Whether a suppression state currently holds the deadline.</summary>
    internal bool IsSuspended => _suspended;

    /// <summary>Leaves a suppression state with a fresh 60 s deadline.</summary>
    internal void Resume()
    {
        _suspended = false;
        _deadline = _now() + IdleTimeout;
    }

    /// <summary>
    /// The one decision point. Closed/0 while suppressed, due exactly at the deadline, and the
    /// countdown is the ceiling of the remaining whole seconds clamped to
    /// <see cref="CountdownWindow"/> so a fraction past the 10 s boundary cannot show 11.
    /// </summary>
    internal BackstageIdleTick Tick()
    {
        if (_suspended)
            return new BackstageIdleTick(ShouldClose: false, CountdownSeconds: 0);

        var remaining = _deadline - _now();
        if (remaining <= TimeSpan.Zero)
            return new BackstageIdleTick(ShouldClose: true, CountdownSeconds: 0);

        if (remaining > CountdownWindow)
            return new BackstageIdleTick(ShouldClose: false, CountdownSeconds: 0);

        var seconds = (int)Math.Ceiling(remaining.TotalSeconds);
        return new BackstageIdleTick(
            ShouldClose: false,
            CountdownSeconds: Math.Clamp(seconds, 1, (int)CountdownWindow.TotalSeconds));
    }
}
