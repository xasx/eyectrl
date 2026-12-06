namespace EyeCtrl.App.Tests.Services.Coordinators;

using CommunityToolkit.Mvvm.Messaging;
using EyeCtrl.App.Services;
using EyeCtrl.App.Services.Coordinators;
using EyeCtrl.Core;
using EyeCtrl.Core.Calibration;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Settings;
using EyeCtrl.ViewModels;
using EyeCtrl.ViewModels.Messages;
using Xunit;

public class OverlayMessageCoordinatorTests
{
    // The ctor needs a ToolbarLifecycleCoordinator (calibration SetActive/ReassertVisibility seams)
    // and the VmBinding sibling (the HideBackdrop seam). None are touched by the lifecycle contract
    // tests below (they never call Initialize), so plain constructed instances suffice — the same
    // shape the sibling coordinator tests use.
    private static OverlayMessageCoordinator NewCoordinator()
    {
        var modal = new ModalInteractionState();
        var toolbar = new ToolbarLifecycleCoordinator(modal);
        var vmBinding = new OverlayVmBindingCoordinator(modal);
        return new OverlayMessageCoordinator(toolbar, vmBinding);
    }

    [Fact]
    public void Initialize_ThrowsArgumentNullException_WhenContextIsNull()
    {
        var c = NewCoordinator();
        Check.ThatCode(() => c.Initialize(null!)).Throws<ArgumentNullException>();
    }

    [Fact]
    public void Dispose_CanBeCalledBeforeInitialize_WithoutThrowing()
    {
        // Mirrors the EventCoordinator contract test: a constructed-but-uninitialized coordinator
        // must still dispose cleanly (no NullRef on _context).
        NewCoordinator().Dispose();
    }

    [Fact]
    public void Dispose_CanBeCalledMultipleTimes_WithoutThrowing()
    {
        var c = NewCoordinator();
        c.Dispose();
        c.Dispose();
    }

    [Fact]
    public void Ctor_RejectsNullCollaborators()
    {
        var modal = new ModalInteractionState();
        var toolbar = new ToolbarLifecycleCoordinator(modal);
        var vmBinding = new OverlayVmBindingCoordinator(modal);

        Check.ThatCode(() => new OverlayMessageCoordinator(null!, vmBinding)).Throws<ArgumentNullException>();
        Check.ThatCode(() => new OverlayMessageCoordinator(toolbar, null!)).Throws<ArgumentNullException>();
    }

    // ── D11: the two ring-restore sites this coordinator owns (OverlayMessageCoordinator.cs:322/
    // :332, the Active/default arms of the calibration switch) ──────────────────────────────────
    //
    // D7 review-02 (06.12, 8bb975d2) alias-traced these two past D7's own guarded set: both call
    // `cursorCircle.Show()` on a LOCAL alias of `Context.OverlayManager.CursorCircle`, reachable
    // only after the exit teardown may already have closed the ring window — Backstage's
    // 2026-11-30 crash (T08) shape. D11 routes both through `CursorRingRestore.ShowIfOpen`; this
    // drives the real calibration-ended handler end to end (real GazeEngine, real messenger, a
    // closed-aware fake ring) rather than relying on the census alone.

    /// <summary>A minimal ring fake carrying its own <see cref="IOverlayWindowLifetime.IsClosed"/>,
    /// settable from the test — the same shape BackstageUiCoordinatorTests' RingShowProbe gives a
    /// real window, without constructing one.</summary>
    private sealed class LifetimeCursorCircle : ICursorCircleOverlay, IOverlayWindowLifetime
    {
        public int ShowCalls { get; private set; }
        public int HideCalls { get; private set; }
        public bool IsClosed { get; set; }
        public void Show() => ShowCalls++;
        public void Hide() => HideCalls++;
        public void UpdatePosition(PhysicalPoint point) { }
        public void MoveTo(PhysicalPoint point, bool glide) { }
        public void UpdateAppearance(CursorSettings settings) { }
        public void SetPinned(bool pinned) { }
    }

    [StaFact]
    public void CalibrationEnds_WithTheRingAlreadyClosed_DoesNotShowOnTheClosedWindow()
    {
        // Mutation: revert either OverlayMessageCoordinator.cs:322/:332 ShowIfOpen call back to a
        // bare cursorCircle.Show() → ShowCalls goes non-zero, red.
        var settings = new EyeCtrlSettings();
        var messenger = new WeakReferenceMessenger();
        using var engine = new GazeEngine(
            new TestFakes.FakeGazeProvider(), new TestFakes.FakeInputSimulator(), settings);
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var cursorCircle = new LifetimeCursorCircle();
        var cursorVm = new CursorCircleViewModel(settings, messenger) { IsVisible = true };
        var ctx = TestFakes.MakeContext(new TestFakes.FakeInputSimulator()) with
        {
            Messenger = messenger,
            Dispatcher = dispatcher,
            Settings = settings,
            GazeEngine = engine,
            InteractionManager = engine.InteractionManager,
            CursorVM = cursorVm,
            OverlayManager = TestFakes.MakeOverlayManager(
                cursorCircle: cursorCircle,
                calibration: new TestFakes.FakeCalibrationOverlay(),
                manualSelection: new TestFakes.FakeManualSelectionOverlay(),
                manualSelectionIndicator: new TestFakes.FakeManualSelectionIndicatorOverlay()),
        };
        var modal = new ModalInteractionState();
        var coordinator = new OverlayMessageCoordinator(
            new ToolbarLifecycleCoordinator(modal), new OverlayVmBindingCoordinator(modal));
        coordinator.Initialize(ctx);

        void Send<T>(T message) where T : class
        {
            messenger.Send(message);
            dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        }

        Send(new CalibrationStateChangedMessage(CalibrationState.Collecting, 0));
        Check.That(cursorCircle.HideCalls).IsEqualTo(1);

        // The window closed between Collecting and the result: :322's branch (Active/Failed).
        cursorCircle.IsClosed = true;
        Send(new CalibrationStateChangedMessage(CalibrationState.Active, 100));
        Check.That(cursorCircle.ShowCalls).IsEqualTo(0);

        // :332's branch (the default arm — Idle/Cancelled) is the SECOND alias-traced site; same
        // closed window, same guard.
        Send(new CalibrationStateChangedMessage(CalibrationState.Idle, 100));
        Check.That(cursorCircle.ShowCalls).IsEqualTo(0);
    }
}
