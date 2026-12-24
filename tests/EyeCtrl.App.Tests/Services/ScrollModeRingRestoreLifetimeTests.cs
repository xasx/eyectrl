namespace EyeCtrl.App.Tests.Services;

using System;
using CommunityToolkit.Mvvm.Messaging;
using EyeCtrl.App.Overlays;
using EyeCtrl.App.Services;
using EyeCtrl.App.Tests.Fixtures;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Processing;
using EyeCtrl.Core.Settings;
using EyeCtrl.ViewModels;

/// <summary>
/// D7: <see cref="ScrollModeController.ExitScrollMode"/> closes the scroll overlay and then
/// restores the cursor ring, gated only on <c>CursorVM.IsVisible</c>. During an exit teardown the
/// ring window can already be closed while its view model still reports visible, and WPF throws
/// <see cref="InvalidOperationException"/> for <c>Show()</c> on a closed window (Backstage T08's
/// 2026-11-30 crash class). The scroll-site census (Backstage's sweep) is what found this one.
///
/// <para>
/// Every test FORCES the ordering: it closes the real <see cref="CursorCircleWindow"/> (prepared
/// invisible) before the exit runs, rather than trusting a race. The real window is what produces
/// the production exception on unfixed code; the probe's <c>Shows</c> makes a skipped restore
/// observable.
/// </para>
/// </summary>
[Collection("WpfApplication")]
public class ScrollModeRingRestoreLifetimeTests
{
    private sealed class RecordingScrollOverlay : IScrollOverlaySurface
    {
        public int ShowCount { get; private set; }
        public bool Closed { get; private set; }
        public void Show(ScrollOverlayViewModel vm) => ShowCount++;
        public void UpdateFeedback(double dotOffsetX, double dotOffsetY, double velMagnitude) { }
        public void Close() => Closed = true;
    }

    private sealed class World : IDisposable
    {
        public ScrollModeController Controller { get; }
        public InteractionManager Im { get; }
        public RecordingScrollOverlay Window { get; } = new();
        public EyeCtrlSettings Settings { get; } = new();

        public World(RingWindowProbe ring)
        {
            var messenger = new WeakReferenceMessenger();
            Im = new InteractionManager();
            var context = TestFakes.MakeContext(new TestFakes.FakeInputSimulator()) with
            {
                OverlayManager = TestFakes.MakeOverlayManager(
                    edgeButtonBar: new TestFakes.FakeEdgeButtonBar(),
                    cursorCircle: ring,
                    glassBackdrop: new TestFakes.FakeGlassBackdropOverlay()),
                InteractionManager = Im,
                Messenger = messenger,
                Dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher,
                Settings = Settings,
                CursorVM = new CursorCircleViewModel(Settings, messenger) { IsVisible = true },
            };
            Controller = new ScrollModeController(context, () => Window);
        }

        /// <summary>Drives the real entry path: fixation → activation → action menu → Scroll.</summary>
        public void EnterScrollMode()
        {
            Im.OnFixationStarted(new PhysicalPoint(400, 400));
            Im.OnActivationButtonDwelled();
            Im.OnActionSelected(InteractionAction.ScrollMode);
        }

        /// <summary>Tears down; a failed crash-test leaves the mode active, so the second exit is
        /// contained here (the test's own capture owns the first failure).</summary>
        public void Dispose()
        {
            try { Controller.Dispose(); }
            catch { /* the test's own capture owns the failure */ }
        }
    }

    private static CursorCircleWindow NewRing()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        return InvisibleTestWindow.PrepareRing(new CursorCircleWindow());
    }

    /// <summary>
    /// The scroll exit with the ring already closed by the teardown. On unfixed code the
    /// <c>Show()</c> on the closed window throws WPF's real "after a Window has been closed"
    /// InvalidOperationException out of the state-change handler — the same throw the App's
    /// dispatcher handler does not mark handled.
    /// </summary>
    [StaFact(Timeout = 30000)]
    public void ScrollExit_WhenTheTeardownClosedTheRingFirst_DoesNotShowTheClosedRing()
    {
        var ring = NewRing();
        var ringClosed = false;
        var world = (World?)null;
        try
        {
            ring.Show();
            var probe = new RingWindowProbe(ring);
            world = new World(probe);
            world.EnterScrollMode();
            Check.That(world.Controller.IsActive).IsTrue();
            Check.WithCustomMessage("scroll entry must hide the ring").That(ring.IsVisible).IsFalse();

            ring.Close();                                 // the teardown closes the overlays first
            ringClosed = true;

            Exception? escaped = null;
            try
            {
                world.Im.ExitScrollMode();
            }
            catch (Exception ex)
            {
                escaped = ex;
            }

            Check.WithCustomMessage(
                    escaped is null
                        ? "the scroll exit failed unexpectedly"
                        : $"the scroll exit threw {escaped.GetType().Name}: {escaped}")
                .That(escaped).IsNull();
            Check.WithCustomMessage(
                    "the scroll exit called Show() on the cursor ring the teardown had already closed")
                .That(probe.Shows).IsEqualTo(0);
        }
        finally
        {
            world?.Dispose();
            if (!ringClosed && !ring.IsClosed)
                ring.Close();
        }
    }

    /// <summary>
    /// The normal exit: the ring is alive, so the exit must still restore it (scroll mode hid it).
    /// Pins the guard's live branch with the real window.
    /// </summary>
    [StaFact(Timeout = 30000)]
    public void ScrollExit_WithALiveRingWindow_StillRestoresTheRing()
    {
        var ring = NewRing();
        try
        {
            ring.Show();
            var probe = new RingWindowProbe(ring);
            using var world = new World(probe);
            world.EnterScrollMode();
            Check.That(ring.IsVisible).IsFalse();

            world.Im.ExitScrollMode();

            Check.That(world.Controller.IsActive).IsFalse();
            Check.WithCustomMessage("a live ring window must still be restored when scroll mode exits")
                .That(probe.Shows).IsEqualTo(1);
            Check.That(ring.IsVisible).IsTrue();
        }
        finally
        {
            if (!ring.IsClosed)
                ring.Close();
        }
    }
}
