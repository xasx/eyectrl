namespace EyeCtrl.App.Tests.Services.Coordinators;

using System;
using System.Reflection;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Messaging;
using EyeCtrl.App.Overlays;
using EyeCtrl.App.Services;
using EyeCtrl.App.Services.Coordinators;
using EyeCtrl.App.Tests.Fixtures;
using EyeCtrl.App.Tests.Services;
using EyeCtrl.Core;
using EyeCtrl.Core.Diagnostics;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Processing;
using EyeCtrl.Core.Services;
using EyeCtrl.Core.Settings;
using EyeCtrl.ViewModels;
using Xunit;

/// <summary>
/// D7: Settings and the guide restore the cursor ring from lifetime paths, and the exit teardown
/// closes every overlay BEFORE those paths run. <c>CursorVM.IsVisible</c> tracks the view model,
/// not the window, so it is still true while the ring window is already closed — and WPF throws
/// <see cref="InvalidOperationException"/> for any <c>Show()</c> on a closed window. Backstage's
/// 2026-11-30 restart crashed exactly that way (T08); these are the same latent shape in Settings
/// and the guide, neither yet seen in a log.
///
/// <para>
/// It is a RACE, so every test here FORCES the bad ordering: it closes the real ring window first,
/// by construction, then drives the production close/unwind path. The ring is a REAL
/// <see cref="CursorCircleWindow"/> (prepared invisible), not a fake: the delegated <c>Show()</c>
/// is what throws the production exception on unfixed code, and a restore the guard must skip is
/// visible as a non-zero <see cref="RingWindowProbe.Shows"/>. The window's own <c>IsClosed</c> is
/// what the production guard reads.
/// </para>
/// </summary>
[Collection("WpfApplication")]
public class SettingsAndGuideRingRestoreLifetimeTests
{
    private sealed class NoopPauseIndicator : IPauseIndicatorOverlay
    {
        public void Show() { }
        public void Hide() { }
        public void SetEdge(string edge) { }
        public void RaiseToTop() { }
        public void SetBandVisible(bool visible) { }
        public void SetBandBounds(PhysicalRect bounds) { }
        public void SetPaused(bool paused) { }
        public void SetControlState(EyeCtrl.Core.Enums.ControlState state) { }
        public bool TryGetVisibleBounds(out PhysicalRect bounds) { bounds = default; return false; }
    }

    /// <summary>
    /// A SettingsUiCoordinator initialized over the shared fakes, with the real ring window behind
    /// the overlay seam and a factory that prepares the guide's fullscreen window invisible before
    /// the raise can show it (the owner controls the PC by eye-tracking).
    /// </summary>
    private sealed class Harness : IDisposable
    {
        public EyeCtrlSettings Settings { get; } = new();
        public ModalInteractionState Modal { get; } = new();
        public WeakReferenceMessenger Messenger { get; } = new();
        public CursorCircleViewModel CursorVm { get; }
        public ToolbarViewModel ToolbarVm { get; }
        public SettingsUiCoordinator Coordinator { get; }

        public Harness(RingWindowProbe ring)
        {
            WpfApplicationGate.EnsureApplicationWithTokens();
            CursorVm = new CursorCircleViewModel(Settings, Messenger) { IsVisible = true };
            ToolbarVm = new ToolbarViewModel(Settings, Messenger);
            var context = TestFakes.MakeContext(new TestFakes.FakeInputSimulator()) with
            {
                Messenger = Messenger,
                CursorVM = CursorVm,
                ToolbarVM = ToolbarVm,
                Settings = Settings,
                Dispatcher = Dispatcher.CurrentDispatcher,
                GazeEngine = new GazeEngine(
                    new TestFakes.FakeGazeProvider(), new TestFakes.FakeInputSimulator(), Settings),
                OverlayManager = TestFakes.MakeOverlayManager(
                    cursorCircle: ring,
                    toolbar: new TestFakes.FakeToolbarOverlay(),
                    pauseIndicator: new NoopPauseIndicator(),
                    trackStatus: new TestFakes.FakeTrackStatusOverlay()),
            };

            var modal = Modal;
            Coordinator = new SettingsUiCoordinator(
                modal,
                new QuickActionsCoordinator(modal),
                new ToolbarLifecycleCoordinator(modal),
                new KeyboardCoordinator(modal,
                    new QuickActionsCoordinator(modal),
                    new ToolbarLifecycleCoordinator(modal)));
            // The guide's raise shows a real fullscreen window; prepare it before Show, never after.
            Coordinator.CreateGuideWindowForTest =
                vm => InvisibleTestWindow.Prepare(new FirstRunGuideWindow(vm));
            Coordinator.Initialize(context);
        }

        public FirstRunGuideFlow? GuideFlow =>
            (FirstRunGuideFlow?)typeof(SettingsUiCoordinator)
                .GetField("_guideFlow", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(Coordinator);

        /// <summary>Drives the real raise path (persisted through the message handler in production).</summary>
        public void StartGuide() =>
            typeof(SettingsUiCoordinator)
                .GetMethod("StartFirstRunGuide", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Coordinator, null);

        public void Dispose()
        {
            // A failed crash-test leaves the flow latched open with the ring closed; its own Restore
            // is the thing under test, so cleanup may not run it again into an unbounded throw.
            try { GuideFlow?.Close(); }
            catch { /* the test's bounded capture owns the failure */ }
            Coordinator.Dispose();
            ToolbarVm.Dispose();
            CursorVm.Dispose();
        }
    }

    private static CursorCircleWindow NewRing()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        return InvisibleTestWindow.PrepareRing(new CursorCircleWindow());
    }

    /// <summary>Runs the dispatcher queue at/above Background, the priority the lifetime paths post at.</summary>
    private static void Pump() =>
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

    /// <summary>
    /// Runs a lifetime teardown and returns the first exception it produced, whether it surfaced
    /// synchronously or as a dispatcher-unhandled exception (the guide's Restore is posted). The
    /// handler marks it handled so an unfixed build fails THIS test instead of killing the shared
    /// test host; the pump is bounded so a wedged teardown fails in seconds instead of holding the
    /// machine's test gate. Backstage T08's bounded-teardown shape.
    /// </summary>
    private static Exception? RunBounded(Action teardown, Func<bool> completed)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        Exception? captured = null;
        DispatcherUnhandledExceptionEventHandler handler = (_, e) =>
        {
            captured ??= e.Exception;
            e.Handled = true;
        };
        dispatcher.UnhandledException += handler;
        try
        {
            try
            {
                teardown();
            }
            catch (Exception ex)
            {
                captured ??= ex;
            }

            StaTestPump.PumpUntil(() => completed() || captured is not null, TimeSpan.FromSeconds(10));
        }
        finally
        {
            dispatcher.UnhandledException -= handler;
        }

        return captured;
    }

    // ── Settings' Closed handler (:815) ─────────────────────────────────────────────────────────

    /// <summary>
    /// The 12th-sitting shape, translated to Settings: a shutdown with Settings open destroys the
    /// overlays first, and the SettingsWindow's Closed handler then restores the ring. On unfixed
    /// code this throws WPF's real "after a Window has been closed" InvalidOperationException —
    /// the class of crash that took the app down on 2026-11-30, except here it is latent.
    /// </summary>
    [StaFact(Timeout = 30000)]
    public void SettingsClose_WhenTheTeardownClosedTheRingFirst_DoesNotShowTheClosedRing()
    {
        var ring = NewRing();
        var ringClosed = false;
        try
        {
            ring.Show();                                  // the app-lifetime ring exists
            var probe = new RingWindowProbe(ring);

            using var h = new Harness(probe);
            h.Modal.SettingsOpen = true;                  // the surface this shutdown is closing
            Check.That(ring.IsVisible).IsTrue();

            ring.Close();                                 // the teardown closes the overlays first
            ringClosed = true;

            var escaped = RunBounded(
                () => h.Coordinator.OnSettingsWindowClosed(null, EventArgs.Empty),
                () => !h.Modal.SettingsOpen);

            Check.WithCustomMessage(
                    escaped is null
                        ? "the Settings close path failed unexpectedly"
                        : $"the Settings close path threw {escaped.GetType().Name}: {escaped}")
                .That(escaped).IsNull();
            Check.That(h.Modal.SettingsOpen).IsFalse();
            Check.WithCustomMessage(
                    "the Settings close path called Show() on the cursor ring the teardown had already closed")
                .That(probe.Shows).IsEqualTo(0);
        }
        finally
        {
            if (!ringClosed && !ring.IsClosed)
                ring.Close();
        }
    }

    /// <summary>
    /// The other interleaving: the ring is still alive when Settings closes. The guard must NOT
    /// skip the restore unconditionally — that would pass the crash test and silently leave the
    /// owner without their cursor ring after every normal Settings close.
    /// </summary>
    [StaFact(Timeout = 30000)]
    public void SettingsClose_WithALiveRingWindow_StillRestoresTheRing()
    {
        var ring = NewRing();
        try
        {
            ring.Show();
            var probe = new RingWindowProbe(ring);

            using var h = new Harness(probe);
            h.Modal.SettingsOpen = true;

            var escaped = RunBounded(
                () => h.Coordinator.OnSettingsWindowClosed(null, EventArgs.Empty),
                () => !h.Modal.SettingsOpen);

            Check.That(escaped).IsNull();
            Check.WithCustomMessage("a live ring window must still be restored on a normal Settings close")
                .That(probe.Shows).IsEqualTo(1);
            Check.That(ring.IsVisible).IsTrue();
        }
        finally
        {
            if (!ring.IsClosed)
                ring.Close();
        }
    }

    // ── the guide's Restore (:340) ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The guide's shutdown shape: the raise hid the ring and owns the screen; the teardown closes
    /// every overlay (the ring included), and the flow's deferred Restore then tries to bring the
    /// ring back. Forced deterministically — the ring is closed BEFORE the flow ends, so the
    /// posted Restore runs against a closed window every time, not in four of five lucky runs.
    /// </summary>
    [StaFact(Timeout = 30000)]
    public void GuideClose_WhenTheTeardownClosedTheRingFirst_DoesNotShowTheClosedRing()
    {
        var ring = NewRing();
        var ringClosed = false;
        try
        {
            ring.Show();
            var probe = new RingWindowProbe(ring);

            using var h = new Harness(probe);
            h.StartGuide();
            Check.That(h.Modal.GuideOpen).IsTrue();
            Check.WithCustomMessage("the guide's raise must hide the ring").That(ring.IsVisible).IsFalse();
            Pump();                                       // the Welcome step's posted ring hide

            var flow = h.GuideFlow;
            Check.That(flow).IsNotNull();

            ring.Close();                                 // the teardown closes the overlays first
            ringClosed = true;

            var escaped = RunBounded(() => flow!.Close(), () => !h.Modal.GuideOpen);

            Check.WithCustomMessage(
                    escaped is null
                        ? "the guide close path failed unexpectedly"
                        : $"the guide close path threw {escaped.GetType().Name}: {escaped}")
                .That(escaped).IsNull();
            Check.That(h.Modal.GuideOpen).IsFalse();
            Check.WithCustomMessage(
                    "the guide's Restore called Show() on the cursor ring the teardown had already closed")
                .That(probe.Shows).IsEqualTo(0);
        }
        finally
        {
            if (!ringClosed && !ring.IsClosed)
                ring.Close();
        }
    }

    /// <summary>
    /// The normal guide close: the ring is alive, so Reaching Exit must restore it (the raise hid
    /// it). Pins the guard's live branch with the real window, like T08's normal-close test.
    /// </summary>
    [StaFact(Timeout = 30000)]
    public void GuideClose_WithALiveRingWindow_StillRestoresTheRing()
    {
        var ring = NewRing();
        try
        {
            ring.Show();
            var probe = new RingWindowProbe(ring);

            using var h = new Harness(probe);
            h.StartGuide();
            Pump();
            Check.That(ring.IsVisible).IsFalse();

            var flow = h.GuideFlow;
            Check.That(flow).IsNotNull();

            var escaped = RunBounded(() => flow!.Close(), () => !h.Modal.GuideOpen);

            Check.That(escaped).IsNull();
            Check.WithCustomMessage("a live ring window must still be restored when the guide closes")
                .That(probe.Shows).IsEqualTo(1);
            Check.That(ring.IsVisible).IsTrue();
        }
        finally
        {
            if (!ring.IsClosed)
                ring.Close();
        }
    }

    // ── the Settings Closed path's other subscriber: LagMarkWindow (review-01 F1) ───────────────

    /// <summary>
    /// Wires the lag-mark host exactly as App.xaml.cs:680-706 does: the live instrument gate is on,
    /// and <c>postToUi</c> is <c>Dispatcher.Invoke</c>, so the Settings close runs the host inline.
    /// </summary>
    private static LagMarkHost NewLagMarkHost(Harness h, LagMarkWindow lagWindow) =>
        new(h.Messenger,
            lagWindow,
            new DispatchLatencyProbe(),
            isInstrumentOn: () => true,
            isSettingsOpen: () => h.Modal.SettingsOpen,
            isProbeOpen: () => h.Modal.ProbeOpen,
            now: () => DateTime.Now,
            postToUi: work => Dispatcher.CurrentDispatcher.Invoke(work),   // App.xaml.cs:691
            log: _ => { },
            isGuideOpen: () => h.Modal.GuideOpen,
            isBackstageOpen: () => h.Modal.BackstageOpen);

    /// <summary>
    /// Review-01 F1, RV-P1's shape: <c>OnSettingsWindowClosed</c> raises <c>SettingsOpenChanged</c>
    /// BARE, and production subscribes <see cref="LagMarkHost"/> with <c>postToUi = Dispatcher.Invoke</c>
    /// (runs inline). With the lag-mark window already closed by the teardown, the host's re-show
    /// ran <c>LagMarkWindow.ShowButton → ShowWindow → Show()</c> on the closed window and threw the
    /// same <see cref="InvalidOperationException"/> BEFORE D7's ring guard. The lag-mark button is a
    /// session fixture with no post-close re-show: the fix names <c>IsClosed</c> at the leaf.
    /// </summary>
    [StaFact(Timeout = 30000)]
    public void SettingsClose_WithTheLagMarkWindowClosedFirst_DoesNotShowTheClosedLagMark()
    {
        var ring = NewRing();
        // Prepared and closed before it is ever shown: nothing can paint.
        var lagWindow = InvisibleTestWindow.Prepare(new LagMarkWindow(dwellMs: 700));
        lagWindow.Close();                                    // the teardown closes the instruments too
        try
        {
            ring.Show();
            var probe = new RingWindowProbe(ring);
            using var h = new Harness(probe);
            var host = NewLagMarkHost(h, lagWindow);
            h.Modal.SettingsOpenChanged += host.OnSettingsOpenChanged;   // App.xaml.cs:706
            h.Modal.SettingsOpen = true;

            ring.Close();                                     // the teardown closes the overlays first

            var escaped = RunBounded(
                () => h.Coordinator.OnSettingsWindowClosed(null, EventArgs.Empty),
                () => !h.Modal.SettingsOpen);

            Check.WithCustomMessage(
                    escaped is null
                        ? "the Settings close path failed unexpectedly"
                        : $"the Settings close path threw {escaped.GetType().Name}: {escaped}")
                .That(escaped).IsNull();
            Check.That(h.Modal.SettingsOpen).IsFalse();
            Check.WithCustomMessage(
                    "the Settings close path showed the lag-mark window the teardown had already closed")
                .That(lagWindow.IsVisible).IsFalse();
        }
        finally
        {
            if (!ring.IsClosed) ring.Close();
            if (!lagWindow.IsClosed) lagWindow.Close();
        }
    }

    /// <summary>
    /// The live branch: an open lag-mark window must still be shown when Settings closes (the host
    /// hides it while Settings is up). A guard that always skips must fail this.
    /// </summary>
    [StaFact(Timeout = 30000)]
    public void SettingsClose_WithALiveLagMarkWindow_StillShowsTheButton()
    {
        var ring = NewRing();
        var lagWindow = InvisibleTestWindow.Prepare(new LagMarkWindow(dwellMs: 700));
        try
        {
            ring.Show();
            var probe = new RingWindowProbe(ring);
            using var h = new Harness(probe);
            var host = NewLagMarkHost(h, lagWindow);
            h.Modal.SettingsOpenChanged += host.OnSettingsOpenChanged;
            h.Modal.SettingsOpen = true;
            host.OnSettingsOpenChanged(true);                  // Settings was open: the button is down
            Check.That(lagWindow.IsShowing).IsFalse();

            var escaped = RunBounded(
                () => h.Coordinator.OnSettingsWindowClosed(null, EventArgs.Empty),
                () => !h.Modal.SettingsOpen);

            Check.That(escaped).IsNull();
            Check.WithCustomMessage("an open lag-mark window must still be shown when Settings closes")
                .That(lagWindow.IsShowing).IsTrue();
            Check.That(lagWindow.IsVisible).IsTrue();
        }
        finally
        {
            if (!ring.IsClosed) ring.Close();
            if (!lagWindow.IsClosed) lagWindow.Close();
        }
    }

    // ── the guide toolbar-task StepEntered restore (:292) ───────────────────────────────────────

    /// <summary>
    /// Step 5 wants the ring back and raises it from the posted StepEntered handler. A shutdown on
    /// that step closes the ring before the handler runs, so the same show-on-closed-window throw
    /// is reachable from a second guide path, not only Restore.
    /// </summary>
    [StaFact(Timeout = 30000)]
    public void GuideToolbarTask_WhenTheTeardownClosedTheRingFirst_DoesNotShowTheClosedRing()
    {
        var ring = NewRing();
        var ringClosed = false;
        try
        {
            ring.Show();
            var probe = new RingWindowProbe(ring);

            using var h = new Harness(probe);
            h.Settings.Toolbar.IsDocked = true;           // spec §7 step 5 needs a docked toolbar
            h.StartGuide();
            Pump();

            var flow = h.GuideFlow;
            Check.That(flow).IsNotNull();
            flow!.Advance();                              // Welcome → MeetDwell
            Pump();
            flow.Skip();                                  // → DwellTime
            Pump();
            flow.Advance();                               // → Calibrate
            Pump();

            ring.Close();                                 // the teardown closes the overlays first
            ringClosed = true;

            flow.Skip();                                  // → ToolbarTask: the ring restore is POSTED
            Check.That(flow.IsOnStep(FirstRunGuideStep.ToolbarTask)).IsTrue();

            // The step's ring restore is posted; the pump runs it against the closed window.
            var escaped = RunBounded(() => { }, () => h.Modal.GuideRingWanted);

            Check.WithCustomMessage(
                    escaped is null
                        ? "the guide toolbar-task path failed unexpectedly"
                        : $"the guide toolbar-task path threw {escaped.GetType().Name}: {escaped}")
                .That(escaped).IsNull();
            Check.WithCustomMessage(
                    "the guide toolbar-task step called Show() on the cursor ring the teardown had already closed")
                .That(probe.Shows).IsEqualTo(0);
        }
        finally
        {
            if (!ringClosed && !ring.IsClosed)
                ring.Close();
        }
    }
}
