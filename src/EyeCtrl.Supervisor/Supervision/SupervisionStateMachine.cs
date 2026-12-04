namespace EyeCtrl.Supervisor.Supervision;

using System;
using System.Collections.Generic;

public sealed class SupervisionStateMachine
{
    private readonly CrashWindow _crash;
    private readonly BackoffPolicy _backoff = new();
    private readonly Func<bool> _isSupervisionEnabled;
    private readonly List<SupervisorCommand> _commands = new();
    private DateTime? _supervisingSince;
    private DateTime? _launchingSince;
    /// <summary>
    /// Set when the pending clean exit is a user-requested restart, so ProcessExited
    /// relaunches instead of going idle. Per-request: cleared as soon as it is consumed,
    /// and cleared on a plain clean exit, so it can never leak into a later genuine quit.
    /// </summary>
    private bool _restartAfterExit;
    private DateTime? _crashWaitSince;

    public SupervisorState State { get; private set; } = SupervisorState.IdleWatch; // spec entry state
    public IReadOnlyList<SupervisorCommand> Commands => _commands;
    public DateTime? LastHeartbeatUtc { get; private set; }
    public int ConsecutiveFailures { get; private set; }
    public TimeSpan NextBackoffDelay => _backoff.DelayFor(ConsecutiveFailures);
    /// <summary>When the current Supervising stretch began (drives the SurvivedWindow clock). Null when not Supervising.</summary>
    public DateTime? SupervisingSince => _supervisingSince;
    /// <summary>When the current Launching stretch began (drives the startup-grace clock). Null when not Launching.</summary>
    public DateTime? LaunchingSince => _launchingSince;
    /// <summary>D8: since when the current recovery has known that the instance it replaces crashed.
    /// Null otherwise. Bounds the wait for that instance to end
    /// (<see cref="SupervisionClock.PreviousInstanceWaitSeconds"/>).</summary>
    public DateTime? CrashWaitSince => _crashWaitSince;

    /// <param name="maxRetries">Max restart attempts within the crash window (escalate on the next).</param>
    /// <param name="windowSeconds">The sliding crash-window length (seconds) over which strikes are counted.</param>
    /// <param name="isSupervisionEnabled">
    /// Ticket 06-B: consulted at every recovery decision (<see cref="GoRecovering"/>). false means
    /// the on-disk <c>supervision.enabled</c> was re-read as off (or its last known value says so);
    /// the machine stands down to IdleWatch instead of killing or relaunching. Defaults to true so
    /// every pre-existing caller and test keeps the old behaviour.
    /// </param>
    /// <remarks>
    /// hangThresholdSeconds, startupGraceSeconds, and the windowReset interval are NOT machine state — the
    /// orchestrator enforces them directly via its clock tick (<see cref="SupervisionClock"/>'s
    /// HeartbeatStale / StartupGraceElapsed / SurvivedCrashWindow) reading SettingsService. They were removed
    /// from this constructor to avoid implying the machine enforces them.
    /// </remarks>
    public SupervisionStateMachine(int maxRetries, int windowSeconds, Func<bool>? isSupervisionEnabled = null)
    {
        _crash = new CrashWindow(maxRetries, windowSeconds);
        _isSupervisionEnabled = isSupervisionEnabled ?? (() => true);
    }

    /// <summary>
    /// Applies a live change to the crash-window policy (e.g. after the user edits MaxRetries /
    /// CrashWindowSeconds in the supervisor setup window). Does not reset accumulated strikes — only
    /// the escalation limits going forward. Called on the same (UI) thread as <see cref="Handle"/>.
    /// </summary>
    public void UpdatePolicy(int maxRetries, int windowSeconds) => _crash.UpdateLimits(maxRetries, windowSeconds);

    public void Handle(SupervisionInput input)
    {
        _commands.Clear();
        switch (input)
        {
            case LaunchRequest when State == SupervisorState.IdleWatch:
                State = SupervisorState.Launching;
                _launchingSince = DateTime.UtcNow;
                _commands.Add(SupervisorCommand.LaunchApp);
                break;

            case AdoptRequest when State == SupervisorState.IdleWatch && _isSupervisionEnabled():
                // Ticket 06-F2: the enabled gate lives here, in the tested machine, so a disabled
                // supervisor cannot adopt a running app. The orchestrator binds the process only
                // after the state actually became Supervising.
                State = SupervisorState.Supervising;
                _supervisingSince = input.At;
                break;

            // NOTE: isPaused in the heartbeat is intentionally NOT consulted by this state machine.
            // Pause gates the app's SendInput (cursor movement), not its gaze stream — a paused app
            // still delivers frames and heartbeats. Liveness is driven by HeartbeatFreshnessEvaluator
            // (on lastFrameUtc), not by isPaused. See spec "Paused-retry handoff" + "Gaze-stream-death".

            // First heartbeat after a launch (Launching) OR after a recovery relaunch
            // (Recovering — GoRecovering already commanded LaunchApp; the relaunched
            // process's first heartbeat means it is alive -> Supervising).
            case HeartbeatReceived when State is SupervisorState.Launching or SupervisorState.Recovering:
                LastHeartbeatUtc = input.At;
                State = SupervisorState.Supervising;
                _supervisingSince = input.At;
                _crashWaitSince = null;
                break;

            case HeartbeatReceived when State is SupervisorState.Supervising or SupervisorState.CleanExitPending:
                LastHeartbeatUtc = input.At;
                break;

            case SurvivedWindow when State == SupervisorState.Supervising:
                // Spec reset rule: surviving a full crash window resets BOTH counters.
                _crash.Reset();
                ConsecutiveFailures = 0;
                _supervisingSince = input.At;
                break;

            case HeartbeatStale when State == SupervisorState.Supervising:
            case GazeStreamDead when State == SupervisorState.Supervising:
                GoRecovering(input.At, forceKill: true);
                break;

            case CleanExitRequested ce when State == SupervisorState.Supervising:
                // Spec: the shuttingDown signal "must come from the verified supervised
                // process, not an untrusted sender." An unverified request is IGNORED —
                // it must not suppress crash recovery. That applies to the restart flag
                // too: an untrusted sender must not be able to cycle the app.
                if (ce.ClientVerified)
                {
                    State = SupervisorState.CleanExitPending;
                    _restartAfterExit = ce.RestartRequested;
                    _commands.Add(SupervisorCommand.NotifyCleanExit);
                }
                break;

            // D8: a refused instance beside one that is heartbeating is not a crash of anything.
            case ProcessExited { Refused: true } when State == SupervisorState.Supervising:
                break;

            // D8: refused while the crashed instance is still ending (Windows Error Reporting holds it,
            // and its mutex, while writing dumps). No strike; try again, until the wait is used up.
            // Without a recorded crash a refusal falls through to the ordinary exit arm below.
            case ProcessExited { Refused: true } when _crashWaitSince is { } since
                && State is SupervisorState.Launching or SupervisorState.Recovering:
                _launchingSince = null;
                if (!_isSupervisionEnabled())
                    StandDown();
                else if ((input.At - since).TotalSeconds >= SupervisionClock.PreviousInstanceWaitSeconds)
                    GiveUp();
                else
                    _commands.Add(SupervisorCommand.RetryRefusedLaunch);
                break;

            case PreviousInstanceCrashed when State is SupervisorState.Launching or SupervisorState.Recovering:
                _crashWaitSince ??= input.At;
                _launchingSince = null;   // nothing is starting yet: the startup grace must not run
                break;

            case ProcessExited when State == SupervisorState.CleanExitPending:
                _supervisingSince = null;
                if (_restartAfterExit)
                {
                    // User-requested restart: relaunch, and book NO strike. This is not a
                    // crash, so it must not consume crash budget or step toward the
                    // fallback-AT escalation. Consumed here so the intent cannot leak
                    // into a later genuine quit.
                    _restartAfterExit = false;
                    State = SupervisorState.Launching;
                    _launchingSince = DateTime.UtcNow;   // same source as the LaunchRequest case
                    _commands.Add(SupervisorCommand.LaunchApp);
                }
                else
                {
                    State = SupervisorState.IdleWatch; // authenticated clean exit within deadline
                }
                break;

            case ProcessExited when State is SupervisorState.Supervising or SupervisorState.Recovering or SupervisorState.Launching:
                GoRecovering(input.At, forceKill: false); // unannounced exit / startup crash
                break;

            case StartupGraceElapsed when State is SupervisorState.Launching or SupervisorState.Recovering:
                // Spec failure mode #2: app launched but never sent a heartbeat within the 60s
                // startup grace (e.g. UI thread deadlocked during DI/Tobii init, process still
                // alive). Force-kill + recover. Counts as one strike. Ticket 06-C extends this to
                // Recovery: a relaunch that never heartbeats must not leave the supervisor stuck in
                // Recovering forever.
                GoRecovering(input.At, forceKill: true);
                break;

            case ProcessExited when State == SupervisorState.FallenBack:
                // "Retry EyeCtrl (once)" re-showed the dialog but the retried app crashed again.
                // Spec line 350: "If it crashes again, the dialog reappears." Re-escalate so
                // OnFallenBack fires again. Since A7 fixup-01/S1 the retry itself leaves LAUNCHING,
                // so its startup death takes that arm instead; this arm still covers an exit that
                // arrives while the machine is already back in FallenBack (one that raced the
                // retry's transition).
                ConsecutiveFailures++;
                _crash.RecordStrike(input.At);
                _commands.Add(SupervisorCommand.LaunchFallbackAt);
                break;

            case FallenBackRetry when State == SupervisorState.FallenBack:
                // The dialog's "Retry EyeCtrl once", or the A3 countdown. RetryNow has ALREADY
                // launched the retried process (paused) and bound it in ProcessController, so the
                // machine enters LAUNCHING, not IdleWatch (A7 fixup-01/S1). That puts the retried
                // app's whole startup under the existing arms:
                //   - first heartbeat -> Supervising (the process is already bound; no adopt needed);
                //   - exit before the heartbeat -> GoRecovering -> strike -> FallenBack +
                //     LaunchFallbackAt -> the dialog reappears (no countdown: the A3 latch is spent);
                //   - hang -> StartupGraceElapsed -> ForceKill -> FallenBack.
                // In IdleWatch none of those existed: ProcessExited has no IdleWatch arm and the
                // grace only runs in Launching/Recovering, so a retried app that died or hung during
                // startup stranded the owner with no app, no dialog and no relaunch.
                // ClearPendingLaunch: a deferred recovery relaunch left over from the escalation
                // must not fire a SECOND process behind this one (the tick treats Launching as
                // launch-expected; see SupervisorCommand.ClearPendingLaunch).
                // Ticket 07 review F2: reopen the pipe the escalation closed, before the retried
                // app's first heartbeat.
                State = SupervisorState.Launching;
                _supervisingSince = null;
                _launchingSince = input.At;
                _crashWaitSince = null;
                _commands.Add(SupervisorCommand.ClearPendingLaunch);
                _commands.Add(SupervisorCommand.StartListening);
                break;

            case DeadlineElapsed when State == SupervisorState.CleanExitPending:
                GoRecovering(input.At, forceKill: true); // claimed shutdown but didn't exit
                break;

            // Ticket 06-C: a launch attempt actually started a process — start the startup-grace
            // clock now, not when GoRecovering decided to recover (the backoff can be up to 60 s).
            case LaunchExecuted le when State is SupervisorState.Launching or SupervisorState.Recovering:
                _launchingSince = le.At;
                break;

            // Ticket 06-C: Process.Start threw. Book the failure instead of leaving the machine
            // waiting for a grace that can never elapse (no process ever started). C9 fixup-01:
            // 8235/740 are marked unrecoverable and escalate on this first failure.
            case LaunchFailed lf when State is SupervisorState.Launching or SupervisorState.Recovering:
                GoRecovering(lf.At, forceKill: false, escalateNow: lf.Unrecoverable);
                break;

            // Ticket 06-B: supervision was switched off. Stand down without a kill or a relaunch.
            case SupervisionDisabled when State is SupervisorState.Launching or SupervisorState.Recovering
                or SupervisorState.Supervising or SupervisorState.CleanExitPending:
                StandDown();
                break;
        }
    }

    /// <summary>
    /// Ticket 06-B: supervision is off. Go idle without killing, relaunching, or booking a strike;
    /// the <see cref="SupervisorCommand.StandDown"/> command tells the orchestrator to clear its
    /// pending launch and release the process. Deliberately does not reset the crash counters — no
    /// recovery happened, but the failure history survives for a later re-enable.
    /// </summary>
    private void StandDown()
    {
        State = SupervisorState.IdleWatch;
        _supervisingSince = null;
        _launchingSince = null;
        _restartAfterExit = false;
        _crashWaitSince = null;
        _commands.Add(SupervisorCommand.StandDown);
    }

    /// <summary>
    /// Books a strike and chooses the recovery: a retry with backoff, or FallenBack once the crash
    /// policy is out of patience — or immediately for an unrecoverable launch failure.
    /// </summary>
    /// <param name="at">When the triggering input arrived.</param>
    /// <param name="forceKill">Kill the still-running app before handing over to the fallback AT.</param>
    /// <param name="escalateNow">
    /// C9 fixup-01: the failure cannot heal on a retry (Win32 8235/740), so escalate on this first
    /// one instead of waiting for the crash budget. The supervision-disabled stand-down above is
    /// still checked first: a disabled Supervisor never escalates.
    /// </param>
    private void GoRecovering(DateTime at, bool forceKill, bool escalateNow = false)
    {
        // Ticket 06-B: the on-disk enabled flag is the source of truth at every recovery decision.
        if (!_isSupervisionEnabled())
        {
            StandDown();
            return;
        }

        _restartAfterExit = false;
        _crashWaitSince = null;   // a new crash: its own wait
        ConsecutiveFailures++;
        _crash.RecordStrike(at);
        if (escalateNow || _crash.ShouldEscalate(at, ConsecutiveFailures))
        {
            State = SupervisorState.FallenBack;
            // Ticket 06 review F1: a hang/gaze-death/grace escalation must kill the still-running
            // app before handing over to the fallback AT. Otherwise the hung process keeps holding
            // the app's single-instance mutex, and the dialog's one-shot Retry launches an
            // instance that dies on it. KillInitiated keeps the kill's Exited from re-escalating.
            if (forceKill) _commands.Add(SupervisorCommand.ForceKill);
            _commands.Add(SupervisorCommand.LaunchFallbackAt);
            // Ticket 07 review F2: FallenBack has given up — stop accepting heartbeats, or the
            // app's presence gate would stay armed for a respawn this Supervisor will never do.
            _commands.Add(SupervisorCommand.StopListening);
        }
        else
        {
            State = SupervisorState.Recovering;
            if (forceKill) _commands.Add(SupervisorCommand.ForceKill);
            _commands.Add(SupervisorCommand.LaunchApp);
        }
        _supervisingSince = null;
        _launchingSince = null;
    }

    /// <summary>D8: the crashed instance outlived the wait and the launch was still refused. Hand over
    /// to the fallback AT so the user is not left without input. Books no strike.</summary>
    private void GiveUp()
    {
        State = SupervisorState.FallenBack;
        _supervisingSince = null;
        _commands.Add(SupervisorCommand.LaunchFallbackAt);
        _commands.Add(SupervisorCommand.StopListening);
    }
}
