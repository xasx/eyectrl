namespace EyeCtrl.Supervisor.Tests.Supervision;

using EyeCtrl.Core.Settings;
using EyeCtrl.Supervisor.Supervision;
using NFluent;
using Xunit;

/// <summary>
/// Ticket 06 scenario tests on the REAL <see cref="SupervisionStateMachine"/> +
/// <see cref="SupervisionClock"/>, with the pending-launch loop, the kill-initiated suppression,
/// the IdleWatch adoption gate and the stand-down modelled exactly as <c>SupervisorApp</c> drives
/// them (the shape of the reviewer's ticket-04 probe). Scenarios 5 and 6 run with the production
/// defaults (grace 60, hang 20, window 120, MaxRetries 3, real backoff curve).
/// </summary>
public class SupervisionLifecycleScenarioTests
{
    private sealed class Harness : ISupervisionClockHost
    {
        public SupervisionSettings Settings { get; } = new();   // spec defaults
        public SupervisionStateMachine Machine { get; }
        public DateTime Now { get; private set; } = DateTime.UtcNow;
        public DateTime? CleanExitRequestedAt { get; private set; }
        public DateTime? PendingLaunchAt { get; set; }
        public bool Enabled { get; set; } = true;
        public bool LaunchThrows { get; set; }
        public bool Bound { get; private set; }
        public bool KillInitiated { get; private set; }
        /// <summary>Ticket 07 review F2: the Supervisor's heartbeat pipe. Closed on FallenBack,
        /// reopened on the dialog's Retry.</summary>
        public bool Listening { get; private set; } = true;
        public int Launches { get; private set; }
        public int Kills { get; private set; }
        public int Fallbacks { get; private set; }
        public int Strikes => Machine.ConsecutiveFailures;
        public SupervisorState State => Machine.State;
        public int TickCount { get; private set; }
        public int? FallenBackAtTick { get; private set; }
        public List<string> Actions { get; } = new();

        private bool _exitPending;
        private bool _fallbackLaunched;
        private bool _refusalPending;

        /// <summary>D8: until this instant a previous App instance (crashed, held alive by WER while
        /// it writes its dumps) keeps the single-instance mutex, so every launch is refused: the new
        /// process starts and exits again at once.</summary>
        public DateTime? LockHeldUntil { get; set; }
        private bool LockHeld => LockHeldUntil is { } until && Now < until;
        /// <summary>False = the relaunch gate does not see the holder (the probe misses it).</summary>
        public bool LockVisible { get; set; } = true;
        /// <summary>Windows recorded a crash of the previous instance (Application Error 1000).</summary>
        public bool CrashRecorded { get; set; }
        /// <summary>The probe reports a holder although a launch would succeed.</summary>
        public bool ProbeStuck { get; set; }
        bool ISupervisionClockHost.PreviousInstanceStillRunning => ProbeStuck || (LockVisible && LockHeld);
        /// <summary>When set, crash records are looked up by pid through the production
        /// <see cref="CrashEvidence"/>, as <c>SupervisorApp</c> does, instead of the flag.</summary>
        public CrashEvidence? Evidence { get; init; }
        /// <summary>The pid of the bound process; null when none is bound (a failed Adopt).</summary>
        public int? BoundPid { get; private set; }
        public int? LastHeartbeatPid { get; private set; }
        public int NextLaunchPid { get; set; } = 5000;
        bool ISupervisionClockHost.PreviousInstanceCrashRecorded =>
            Evidence?.ReplacedInstanceCrashed(BoundPid, LastHeartbeatPid) ?? CrashRecorded;
        public int RefusedLaunches { get; private set; }
        public int SuccessfulLaunches { get; private set; }

        public Harness()
        {
            Machine = new SupervisionStateMachine(
                Settings.MaxRetries, Settings.CrashWindowSeconds, () => Enabled);
        }

        bool ISupervisionClockHost.SupervisionEnabled => Enabled;

        /// <summary>SupervisorApp.Initialize's startup decision (shared production policy).</summary>
        public void Startup(bool startOnBoot = true, bool appAlreadyRunning = false)
        {
            if (StartupLaunchPolicy.ShouldLaunchAtStartup(Enabled, startOnBoot, appAlreadyRunning))
                Handle(new LaunchRequest(Now));
        }

        /// <summary>SupervisorApp.OnHeartbeatReceived: offer adoption (the MACHINE gates it on
        /// enabled, ticket 06-F2), bind only when accepted, then feed the heartbeat.</summary>
        public void Heartbeat(int? fromPid = null)
        {
            LastHeartbeatPid = fromPid ?? BoundPid ?? LastHeartbeatPid;
            if (Machine.State == SupervisorState.IdleWatch)
            {
                Handle(new AdoptRequest(Now));
                if (Machine.State != SupervisorState.Supervising) return;   // refused: supervision is off
                Bound = true;
                KillInitiated = false;
            }
            Handle(new HeartbeatReceived(Now));
        }

        /// <summary>The FallenBack dialog's "Retry EyeCtrl once": launch paused (RetryNow binds the
        /// new instance), then FallenBackRetry -> Launching (A7 fixup-01/S1).</summary>
        public void Retry()
        {
            KillInitiated = false;
            Bound = true;
            Handle(new FallenBackRetry(Now));
        }

        /// <summary>An unannounced exit (crash). Not a supervisor kill.</summary>
        public void Crash() => Handle(new ProcessExited(Now));

        public void Handle(SupervisionInput input)
        {
            var prev = Machine.State;
            Machine.Handle(input);
            Actions.Add(input.GetType().Name);
            Drain(prev);
            if (Machine.State == SupervisorState.CleanExitPending && prev != SupervisorState.CleanExitPending)
                CleanExitRequestedAt = input.At;
            else if (Machine.State != SupervisorState.CleanExitPending)
                CleanExitRequestedAt = null;
            PumpExit();
        }

        private void Drain(SupervisorState prev)
        {
            foreach (var cmd in Machine.Commands)
            {
                switch (cmd)
                {
                    case SupervisorCommand.LaunchApp:
                        // Production stamps DateTime.UtcNow at drain time, strictly after the tick's
                        // captured now, so a delay-0 relaunch waits for the NEXT tick. The +1 ms
                        // models that gap faithfully.
                        var delay = RelaunchDelayPolicy.For(prev, Machine.State, Machine.NextBackoffDelay);
                        PendingLaunchAt = Now.AddMilliseconds(1) + delay;
                        break;
                    case SupervisorCommand.RetryRefusedLaunch:
                        PendingLaunchAt = Now.AddMilliseconds(1) + SupervisionClock.RefusedLaunchRetryDelay;
                        break;
                    case SupervisorCommand.ForceKill:
                        Kills++;
                        KillInitiated = true;
                        _exitPending = true;               // the kill terminates the process
                        break;
                    case SupervisorCommand.StandDown:
                        PendingLaunchAt = null;
                        Bound = false;
                        break;
                    case SupervisorCommand.LaunchFallbackAt:
                        if (!_fallbackLaunched) { _fallbackLaunched = true; Fallbacks++; }
                        break;
                    case SupervisorCommand.StopListening:
                        Listening = false;                  // ticket 07 review F2
                        break;
                    case SupervisorCommand.StartListening:
                        Listening = true;                   // ticket 07 review F2
                        break;
                    case SupervisorCommand.ClearPendingLaunch:
                        // A7 fixup-01/S1: the retry launched the app itself; a deferred recovery
                        // relaunch left from the escalation must not launch a second instance.
                        PendingLaunchAt = null;
                        break;
                }
            }
        }

        /// <summary>The dispatcher pump: a queued Exited callback (Normal priority) runs before the
        /// next tick (Background). A kill-initiated exit is suppressed (F1).</summary>
        private void PumpExit()
        {
            if (_refusalPending)
            {
                // The refused instance exits on its own a fraction of a second after its start.
                _refusalPending = false;
                Handle(new ProcessExited(Now, Refused: true));
            }
            if (!_exitPending) return;
            _exitPending = false;
            if (KillInitiated) return;
            Handle(new ProcessExited(Now));
        }

        void ISupervisionClockHost.Handle(SupervisionInput input) => Handle(input);

        void ISupervisionClockHost.ClearPendingLaunch() => PendingLaunchAt = null;

        LaunchAttemptResult ISupervisionClockHost.TryLaunchPendingNow()
        {
            // Models DoLaunchApp's try/catch; Tick feeds LaunchExecuted/LaunchFailed from the
            // result (ticket 06-F2), so this decision is covered by clock tests. The scenarios
            // only model ordinary failures; C9's unrecoverable 8235/740 path is pinned by
            // UiAccessLaunchPathTests.
            Launches++;
            KillInitiated = false;
            if (LaunchThrows) return LaunchAttemptResult.Failed;
            Bound = true;
            BoundPid = NextLaunchPid++;
            if (LockHeld) { RefusedLaunches++; _refusalPending = true; }
            else SuccessfulLaunches++;
            return LaunchAttemptResult.Started;
        }

        void ISupervisionClockHost.WireLaunchedProcess()
        {
            // The wire-time race guard (F4). The scenario's processes never exit at wire time.
        }

        void ISupervisionClockHost.TickFallenBackAutoRetry(DateTime now)
        {
            // A3: the scenarios drive the machine, never the FallenBack dialog's countdown (which
            // SupervisionClockTests pins through the real FallenBackAutoRetry).
        }

        public void Tick()
        {
            var now = Now;
            SupervisionClock.Tick(now, this);
            Now = Now.AddSeconds(1);
            TickCount++;
            if (Machine.State == SupervisorState.FallenBack && FallenBackAtTick is null)
                FallenBackAtTick = TickCount;
            PumpExit();
        }

        public void Run(int seconds)
        {
            for (var i = 0; i < seconds; i++) Tick();
        }
    }

    [Fact]
    public void Scenario1_SwitchOnWithTheAppAlreadyRunning_AdoptsWithZeroStrikes()
    {
        var h = new Harness();

        // The row's flow: StartOnBoot on, EyeCtrl already running (mutex held). The startup policy
        // must skip the launch; heartbeats every 3 s adopt it.
        h.Startup(startOnBoot: true, appAlreadyRunning: true);
        Check.That(h.State).IsEqualTo(SupervisorState.IdleWatch);
        Check.That(h.Launches).IsEqualTo(0);

        for (var i = 0; i < 120; i++)
        {
            if (i % 3 == 0) h.Heartbeat();
            h.Tick();
        }

        Check.That(h.State).IsEqualTo(SupervisorState.Supervising);
        Check.That(h.Launches).IsEqualTo(0);      // no duplicate ever launched (F1)
        Check.That(h.Kills).IsEqualTo(0);
        Check.That(h.Strikes).IsEqualTo(0);
        Check.That(h.Bound).IsTrue();
    }

    [Fact]
    public void Scenario2_DisabledThenCrash_StandsDown_NoRelaunchNoKill()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);
        Check.That(h.State).IsEqualTo(SupervisorState.Supervising);
        var launchesBefore = h.Launches;

        h.Enabled = false;
        h.Crash();
        h.Run(3);

        Check.That(h.State).IsEqualTo(SupervisorState.IdleWatch);
        Check.That(h.Kills).IsEqualTo(0);
        Check.That(h.Launches).IsEqualTo(launchesBefore);   // no relaunch
        Check.That(h.Strikes).IsEqualTo(0);
        Check.That(h.PendingLaunchAt).IsNull();
        Check.That(h.Bound).IsFalse();                       // unbound (the handler is detached)

        // A later exit of the released process books nothing (ProcessControllerTests pins the detach).
        h.Crash();
        h.Run(2);
        Check.That(h.State).IsEqualTo(SupervisorState.IdleWatch);
        Check.That(h.Strikes).IsEqualTo(0);
    }

    [Fact]
    public void Scenario3_DisabledThenHang_StandsDownWithoutKilling()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);

        h.Enabled = false;
        h.Run(25);                                           // hang threshold 20 -> stale

        Check.That(h.State).IsEqualTo(SupervisorState.IdleWatch);
        Check.That(h.Kills).IsEqualTo(0);                    // Off means the hang is left alone
        Check.That(h.Strikes).IsEqualTo(0);
    }

    [Fact]
    public void Scenario4_DisabledDuringTheBackoff_DoesNotLaunch()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);
        var launchesBefore = h.Launches;

        h.Crash();                                           // strike 1 -> Recovering, pending relaunch
        Check.That(h.State).IsEqualTo(SupervisorState.Recovering);
        h.Enabled = false;
        h.Run(3);

        Check.That(h.Launches).IsEqualTo(launchesBefore);    // the deferred launch never ran
        Check.That(h.Kills).IsEqualTo(0);
        Check.That(h.State).IsEqualTo(SupervisorState.IdleWatch);
        Check.That(h.PendingLaunchAt).IsNull();
    }

    [Fact]
    public void Scenario5_RecoveringHangLoop_EscalatesInBoundedTime_WithDefaults()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);

        h.Run(240);                                          // no heartbeats: the relaunch hangs every time

        Check.That(h.State).IsEqualTo(SupervisorState.FallenBack);
        Check.That(h.Fallbacks).IsEqualTo(1);
        Check.That(h.Strikes).IsEqualTo(4);
        Check.That(h.Kills).IsEqualTo(4);                    // F1: every hang strike kills the hung app
        Check.That(h.Listening).IsFalse();                   // F2: a FallenBack supervisor stops listening
        Check.That(h.FallenBackAtTick).IsNotNull();
        // Measured: tick 230 (~230 s), each stuck relaunch costs one 60 s grace + its backoff.
        Check.That(h.FallenBackAtTick!.Value).IsStrictlyGreaterThan(200);
        Check.That(h.FallenBackAtTick!.Value).IsStrictlyLessThan(240);
    }

    [Fact]
    public void Scenario6_ThrowingRelaunch_EscalatesInBoundedTime_WithDefaults()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);
        h.LaunchThrows = true;                               // the exe is gone: Process.Start throws

        h.Crash();
        h.Run(80);

        Check.That(h.State).IsEqualTo(SupervisorState.FallenBack);
        Check.That(h.Fallbacks).IsEqualTo(1);
        Check.That(h.FallenBackAtTick).IsNotNull();
        // Measured: tick 28 (~28 s): each throw strikes immediately and retries on the 0/5/15 backoff.
        Check.That(h.FallenBackAtTick!.Value).IsStrictlyGreaterThan(20);
        Check.That(h.FallenBackAtTick!.Value).IsStrictlyLessThan(60);
    }

    [Fact]
    public void Scenario7_SupervisorMediatedRestart_StillLaunchesAfterTheOldAppExits()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);
        var launchesBefore = h.Launches;

        h.Handle(new CleanExitRequested(h.Now, ClientVerified: true, RestartRequested: true));
        Check.That(h.State).IsEqualTo(SupervisorState.CleanExitPending);
        h.Crash();                                           // the old app exits
        Check.That(h.State).IsEqualTo(SupervisorState.Launching);

        h.Run(3);
        Check.That(h.Launches).IsEqualTo(launchesBefore + 1); // the successor was launched
        Check.That(h.State).IsEqualTo(SupervisorState.Launching);

        h.Heartbeat();
        Check.That(h.State).IsEqualTo(SupervisorState.Supervising);
    }

    [Fact]
    public void Scenario8_AdoptedWithADuePendingLaunch_DropsTheLaunch()
    {
        var h = new Harness();

        h.Handle(new LaunchRequest(h.Now));                  // a launch is scheduled (logon/tray race)
        h.Heartbeat();                                       // but the app is already up and beats
        Check.That(h.State).IsEqualTo(SupervisorState.Supervising);

        h.Run(3);

        Check.That(h.Launches).IsEqualTo(0);                 // obsolete pending consumed, not launched
        Check.That(h.PendingLaunchAt).IsNull();
        Check.That(h.State).IsEqualTo(SupervisorState.Supervising);
    }

    [Fact]
    public void Scenario9_TrayLaunchWhileDisabled_LaunchesThenStandsDownWithoutKilling()
    {
        var h = new Harness { Enabled = false };

        h.Handle(new LaunchRequest(h.Now));                  // tray "Launch EyeCtrl now"
        h.Run(70);                                           // the disabled app never publishes; grace fires

        Check.That(h.Launches).IsEqualTo(1);                 // the button is not dead
        Check.That(h.Kills).IsEqualTo(0);                    // standing down never kills
        Check.That(h.Strikes).IsEqualTo(0);
        Check.That(h.State).IsEqualTo(SupervisorState.IdleWatch);
        Check.That(h.Bound).IsFalse();
    }

    [Fact]
    public void Scenario10_TurnOn_EnabledLandsAfterStartup_AdoptsOnTheFirstHeartbeat()
    {
        // Ticket 04's turn-on flow: the App starts the Supervisor and persists enabled=true a few
        // ms later, while the app is already running. The enabled predicate is evaluated at the
        // adoption heartbeat, not cached at startup, so the running app is adopted on its first
        // heartbeat after the persist: Supervising, zero strikes, no launch.
        var h = new Harness { Enabled = false };
        h.Startup(startOnBoot: true, appAlreadyRunning: true);
        Check.That(h.Launches).IsEqualTo(0);

        h.Enabled = true;                                    // the App's persist lands

        for (var i = 0; i < 120; i++)
        {
            if (i % 3 == 0) h.Heartbeat();
            h.Tick();
        }

        Check.That(h.State).IsEqualTo(SupervisorState.Supervising);
        Check.That(h.Launches).IsEqualTo(0);                 // no duplicate (F1)
        Check.That(h.Kills).IsEqualTo(0);
        Check.That(h.Strikes).IsEqualTo(0);
    }

    [Fact]
    public void Scenario11_TurnOnRollbackToFalseWhileStartingUp_NeverAdoptsLaunchesOrKills()
    {
        // Ticket 04's StartedNotReachable rollback: the Supervisor read enabled=true while the app
        // runs, then the App rolls the flag back to false before the first heartbeat. The late
        // Supervisor must not adopt the running app, launch a duplicate, or kill anything.
        var h = new Harness { Enabled = true };
        h.Startup(startOnBoot: true, appAlreadyRunning: true);   // app running: the startup policy skips the launch
        Check.That(h.Launches).IsEqualTo(0);

        h.Enabled = false;                                    // the rollback lands while still coming up

        for (var i = 0; i < 70; i++)
        {
            h.Heartbeat();                                    // the app keeps publishing
            h.Tick();
        }

        Check.That(h.State).IsEqualTo(SupervisorState.IdleWatch); // never adopts
        Check.That(h.Launches).IsEqualTo(0);                      // never launches
        Check.That(h.Kills).IsEqualTo(0);                         // never kills
        Check.That(h.Strikes).IsEqualTo(0);
        Check.That(h.Bound).IsFalse();
    }

    [Fact]
    public void Scenario12_RetryThenGazeDeath_EscalatesWithAKill()
    {
        // Review 06 F1: after the dialog's Retry the failure count stays at 4, so the retried
        // app's next hang/gaze-death escalates immediately — and that escalation must kill the
        // app, not leave it holding the mutex with the one-shot Retry spent.
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);
        h.Run(240);                                          // hang loop -> FallenBack
        Check.That(h.State).IsEqualTo(SupervisorState.FallenBack);
        Check.That(h.Listening).IsFalse();                   // F2: the pipe closed
        var killsBefore = h.Kills;

        h.Retry();
        Check.That(h.State).IsEqualTo(SupervisorState.Launching); // A7 fixup-01/S1
        Check.That(h.Listening).IsTrue();                    // F2: the pipe reopened before the first heartbeat
        h.Heartbeat();
        Check.That(h.State).IsEqualTo(SupervisorState.Supervising);
        Check.That(h.Strikes).IsEqualTo(4);                  // the budget does NOT reset on retry

        h.Handle(new GazeStreamDead(h.Now));

        Check.That(h.State).IsEqualTo(SupervisorState.FallenBack);
        Check.That(h.Kills).IsEqualTo(killsBefore + 1);      // F1: the retried app is killed
        Check.That(h.Strikes).IsEqualTo(5);
    }

    [Fact]
    public void Scenario13_RetryWithAStaleDeferredRelaunch_LaunchesOnlyTheRetry()
    {
        // A7 fixup-01/S1: the retry leaves Launching, a state the tick treats as launch-expected.
        // A deferred recovery relaunch that was still queued when the escalation landed must be
        // dropped (ClearPendingLaunch), or the next tick would start a SECOND instance behind the
        // retry — the two race the app's single-instance mutex, and the loser's exit books a
        // strike against the survivor.
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);
        h.Run(240);                                          // hang loop -> FallenBack
        Check.That(h.State).IsEqualTo(SupervisorState.FallenBack);
        h.PendingLaunchAt = h.Now.AddSeconds(-1);            // left over from the escalation
        var launchesBefore = h.Launches;

        h.Retry();                                           // the retry launched the process itself
        Check.That(h.Launches).IsEqualTo(launchesBefore);
        h.Run(3);                                            // due, and Launching expects a launch

        Check.WithCustomMessage("a second instance must not be launched behind the retry")
            .That(h.Launches).IsEqualTo(launchesBefore);
        Check.That(h.PendingLaunchAt).IsNull();
        Check.That(h.State).IsEqualTo(SupervisorState.Launching); // no heartbeat yet; grace not due
    }

    /// <summary>D8, the 01.12 incident: the supervised app crashes and WER keeps the dead process (and
    /// the single-instance mutex) alive for ~76 s while it writes dumps. No heartbeats arrive, so the
    /// hang check recovers; every relaunch before the release is refused.</summary>
    [Fact]
    public void Scenario14_CrashedAppStillHoldsTheMutex_NoFallback_LaunchesOnceItIsGone()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);
        var launchesBefore = h.SuccessfulLaunches;

        h.LockHeldUntil = h.Now.AddSeconds(76);
        h.CrashRecorded = true;
        h.Run(100);

        Check.WithCustomMessage("a slow WER dump must not send the owner to the fallback AT")
            .That(h.Fallbacks).IsEqualTo(0);
        Check.That(h.State).IsNotEqualTo(SupervisorState.FallenBack);
        Check.That(h.SuccessfulLaunches).IsEqualTo(launchesBefore + 1);
        Check.That(h.RefusedLaunches).IsEqualTo(0);          // it waited instead of launching into the lock
        Check.That(h.Strikes).IsEqualTo(1);                  // the crash itself, nothing else
        h.Heartbeat();
        Check.That(h.State).IsEqualTo(SupervisorState.Supervising);
    }

    /// <summary>D8, the second layer: the gate does not see the holder, so launches are refused. With
    /// the crash on record they are not crashes: retried every 5 s, never the fallback AT.</summary>
    [Fact]
    public void Scenario15_RefusedLaunchesAfterARecordedCrash_AreNotCrashes()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);
        var launchesBefore = h.SuccessfulLaunches;

        h.LockHeldUntil = h.Now.AddSeconds(45);
        h.LockVisible = false;
        h.CrashRecorded = true;
        h.Run(60);

        Check.That(h.RefusedLaunches).IsStrictlyGreaterThan(2);
        // Spaced by the retry delay, not a tight loop: 45 s minus the 20 s detection, every 5-7 s.
        Check.That(h.RefusedLaunches).IsStrictlyLessThan(7);
        Check.That(h.Fallbacks).IsEqualTo(0);
        Check.That(h.Strikes).IsEqualTo(1);
        Check.That(h.SuccessfulLaunches).IsEqualTo(launchesBefore + 1);
        h.Heartbeat();
        Check.That(h.State).IsEqualTo(SupervisorState.Supervising);
    }

    /// <summary>D8 safety net: a crashed instance that never ends. After the 120 s wait one more
    /// launch is tried; refused again, the fallback AT takes over.</summary>
    [Fact]
    public void Scenario18_CrashedInstanceThatNeverEnds_FallsBackAfterTheWait()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);
        var crashedAt = h.TickCount;

        h.LockHeldUntil = DateTime.MaxValue;
        h.CrashRecorded = true;
        h.Run(400);

        Check.That(h.State).IsEqualTo(SupervisorState.FallenBack);
        Check.That(h.Fallbacks).IsEqualTo(1);
        Check.That(h.Listening).IsFalse();
        Check.That(h.RefusedLaunches).IsEqualTo(1);
        Check.That(h.Strikes).IsEqualTo(1);
        // 20 s to detect the hang, then the 120 s wait.
        Check.That(h.FallenBackAtTick!.Value - crashedAt).IsStrictlyGreaterThan(135);
        Check.That(h.FallenBackAtTick!.Value - crashedAt).IsStrictlyLessThan(150);
    }

    /// <summary>D8: the same safety net when the gate never saw the holder: retries stop at 120 s.</summary>
    [Fact]
    public void Scenario19_UnseenHolderThatNeverEnds_StopsRetryingAfterTheWait()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);
        var crashedAt = h.TickCount;

        h.LockHeldUntil = DateTime.MaxValue;
        h.LockVisible = false;
        h.CrashRecorded = true;
        h.Run(400);

        Check.That(h.State).IsEqualTo(SupervisorState.FallenBack);
        Check.That(h.Fallbacks).IsEqualTo(1);
        Check.That(h.FallenBackAtTick!.Value - crashedAt).IsStrictlyGreaterThan(135);
        Check.That(h.FallenBackAtTick!.Value - crashedAt).IsStrictlyLessThan(155);
    }

    /// <summary>D8: the mutex probe says "held" but a launch would succeed (something else keeps a
    /// handle). The wait ends in a launch, not in the fallback AT.</summary>
    [Fact]
    public void Scenario20_TheWaitEndsInOneLaunch_WhichMaySucceed()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);
        var launchesBefore = h.SuccessfulLaunches;
        h.ProbeStuck = true;
        h.CrashRecorded = true;

        h.Run(150);

        Check.That(h.Fallbacks).IsEqualTo(0);
        Check.That(h.SuccessfulLaunches).IsEqualTo(launchesBefore + 1);
        h.Heartbeat();
        Check.That(h.State).IsEqualTo(SupervisorState.Supervising);
    }

    /// <summary>D8: each crash gets its own full wait; the first one's is not carried over.</summary>
    [Fact]
    public void Scenario21_ASecondCrashGetsItsOwnWait()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);
        h.CrashRecorded = true;

        for (var crash = 0; crash < 2; crash++)
        {
            h.LockHeldUntil = h.Now.AddSeconds(100);
            h.Run(105);
            h.Heartbeat();
            Check.That(h.State).IsEqualTo(SupervisorState.Supervising);
            h.Run(2);
        }

        Check.That(h.Fallbacks).IsEqualTo(0);
        Check.That(h.RefusedLaunches).IsEqualTo(0);
        Check.That(h.Strikes).IsEqualTo(2);
    }

    /// <summary>D8: the tray's "Launch EyeCtrl now" while a crashed instance is still there. Waiting
    /// must not run the startup grace: nothing is starting yet.</summary>
    [Fact]
    public void Scenario22_TrayLaunchWaitingForACrashedInstance_IsNotStruckByTheStartupGrace()
    {
        var h = new Harness { CrashRecorded = true };
        h.LockHeldUntil = h.Now.AddSeconds(90);              // longer than the 60 s grace

        h.Handle(new LaunchRequest(h.Now));
        h.Run(95);

        Check.That(h.Strikes).IsEqualTo(0);
        Check.That(h.Kills).IsEqualTo(0);
        Check.That(h.SuccessfulLaunches).IsEqualTo(1);
        Check.That(h.State).IsEqualTo(SupervisorState.Launching);
    }

    /// <summary>D8 review-01 F1: the crashed instance's record must not count for its successor. The
    /// relaunched instance hangs before its first heartbeat (no crash of its own) and cannot be
    /// killed: that is a hang, and the owner must not wait 120 s for it.</summary>
    [Fact]
    public void Scenario25_RelaunchedInstanceHangsBeforeItsFirstHeartbeat_IsNotWaitedFor()
    {
        const int crashedPid = 23764;
        var records = new[] { new object?[] { "EyeCtrl.App.exe", 0, 0, 0, 0, 0, 0, 0, crashedPid } };
        var h = new Harness { Evidence = new CrashEvidence(@"C:\EyeCtrl\EyeCtrl.App.exe", () => records) };
        h.Heartbeat(fromPid: crashedPid);                    // manually started; Adopt failed
        h.Run(2);

        h.LockHeldUntil = h.Now.AddSeconds(40);              // WER holds the crashed instance
        h.Run(45);
        Check.That(h.SuccessfulLaunches).IsEqualTo(1);       // waited, then launched the successor
        Check.That(h.RefusedLaunches).IsEqualTo(0);

        var successorStarted = h.TickCount;
        h.LockHeldUntil = DateTime.MaxValue;                 // it hangs holding the lock
        h.Run(300);

        Check.That(h.State).IsEqualTo(SupervisorState.FallenBack);
        // The 60 s startup grace, then the ordinary backoff: no 120 s wait on top.
        Check.WithCustomMessage($"fell back {h.FallenBackAtTick - successorStarted} ticks later")
            .That(h.FallenBackAtTick!.Value - successorStarted).IsStrictlyLessThan(90);
    }

    /// <summary>D8: a refused instance beside one that is heartbeating is not a crash.</summary>
    [Fact]
    public void Scenario23_RefusedExitWhileSupervising_BooksNothing()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();

        h.Handle(new ProcessExited(h.Now, Refused: true));

        Check.That(h.State).IsEqualTo(SupervisorState.Supervising);
        Check.That(h.Strikes).IsEqualTo(0);
        Check.That(h.PendingLaunchAt).IsNull();
    }

    /// <summary>D8: a refusal during the wait while supervision was switched off stands down.</summary>
    [Fact]
    public void Scenario24_RefusedDuringTheWaitWithSupervisionOff_StandsDown()
    {
        var h = new Harness();
        h.Handle(new LaunchRequest(h.Now));
        h.Handle(new PreviousInstanceCrashed(h.Now));
        h.Enabled = false;

        h.Handle(new ProcessExited(h.Now, Refused: true));

        Check.That(h.State).IsEqualTo(SupervisorState.IdleWatch);
        Check.That(h.Strikes).IsEqualTo(0);
        Check.That(h.PendingLaunchAt).IsNull();
    }

    /// <summary>D8: a stand-down or a FallenBack retry ends the wait; neither may leave an old start
    /// time behind to shorten the next one.</summary>
    [Fact]
    public void TheCrashWait_EndsOnStandDownHeartbeatAndRetry()
    {
        var h = new Harness();
        h.Handle(new LaunchRequest(h.Now));
        h.Handle(new PreviousInstanceCrashed(h.Now));
        Check.That(h.Machine.CrashWaitSince).IsNotNull();
        var since = h.Machine.CrashWaitSince;
        h.Handle(new PreviousInstanceCrashed(h.Now.AddSeconds(30)));
        Check.WithCustomMessage("a second record must not restart the wait")
            .That(h.Machine.CrashWaitSince).IsEqualTo(since);
        h.Handle(new SupervisionDisabled(h.Now));
        Check.That(h.Machine.CrashWaitSince).IsNull();

        h.Handle(new LaunchRequest(h.Now));
        h.Handle(new PreviousInstanceCrashed(h.Now));
        h.Handle(new HeartbeatReceived(h.Now));
        Check.That(h.Machine.CrashWaitSince).IsNull();

        // The relaunched instance crashes before its first heartbeat: a new crash, a new wait.
        var crashedAgain = new Harness();
        crashedAgain.Handle(new LaunchRequest(crashedAgain.Now));
        crashedAgain.Handle(new PreviousInstanceCrashed(crashedAgain.Now));
        crashedAgain.Crash();
        Check.That(crashedAgain.State).IsEqualTo(SupervisorState.Recovering);
        Check.That(crashedAgain.Machine.CrashWaitSince).IsNull();

        var retried = new Harness();
        retried.Handle(new LaunchRequest(retried.Now));
        retried.Handle(new PreviousInstanceCrashed(retried.Now));
        retried.Handle(new ProcessExited(retried.Now.AddSeconds(121), Refused: true));
        Check.That(retried.State).IsEqualTo(SupervisorState.FallenBack);
        retried.Retry();
        Check.That(retried.Machine.CrashWaitSince).IsNull();
    }

    /// <summary>D8 control: real repeated crashes keep their safety net — MaxRetries (3) attempts,
    /// then the fallback AT.</summary>
    [Fact]
    public void Scenario16_RepeatedRealCrashes_StillFallBack()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);

        for (var crash = 0; crash < 4; crash++)
        {
            Check.That(h.State).IsNotEqualTo(SupervisorState.FallenBack);
            h.Crash();
            h.Run(20);                                       // past the 0/5/15 s backoff
        }

        Check.That(h.State).IsEqualTo(SupervisorState.FallenBack);
        Check.That(h.Fallbacks).IsEqualTo(1);
        Check.That(h.Strikes).IsEqualTo(4);
    }

    /// <summary>D8 control: a truly HUNG app (no crash, so Windows records none) that cannot be
    /// killed keeps its mutex. The owner has no input meanwhile, so this must reach the fallback AT
    /// as fast as before D8.</summary>
    [Fact]
    public void Scenario17_HungAppThatNeverCrashed_FallsBackAsFastAsBefore()
    {
        var h = new Harness();
        h.Startup();
        h.Run(2);
        h.Heartbeat();
        h.Run(2);
        var hungAt = h.TickCount;

        h.LockHeldUntil = DateTime.MaxValue;                 // no crash record
        h.Run(200);

        Check.That(h.State).IsEqualTo(SupervisorState.FallenBack);
        Check.That(h.RefusedLaunches).IsEqualTo(3);
        Check.That(h.Strikes).IsEqualTo(4);
        // Measured before D8: stale after 20 s, then refused launches on the 0/5/15 s backoff.
        Check.WithCustomMessage($"fell back {h.FallenBackAtTick - hungAt} ticks after the hang")
            .That(h.FallenBackAtTick!.Value - hungAt).IsStrictlyLessThan(46);
    }
}
