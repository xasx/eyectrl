namespace EyeCtrl.App.Tests.Backstage;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Messaging;
using EyeCtrl.App.Overlays;
using EyeCtrl.App.Services;
using EyeCtrl.App.Services.Coordinators;
using EyeCtrl.App.Tests.Fixtures;
using EyeCtrl.App.Tests.Services;
using EyeCtrl.Core;
using EyeCtrl.Core.Diagnostics;
using EyeCtrl.Core.Enums;
using EyeCtrl.Core.Interfaces;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Processing;
using EyeCtrl.Core.Services;
using EyeCtrl.Core.Settings;
using EyeCtrl.Setup;
using EyeCtrl.Tests.TestSupport;
using EyeCtrl.ViewModels;
using EyeCtrl.ViewModels.Messages;

/// <summary>
/// Wave D's auto-close at the coordinator (the real window is prepared invisible through
/// <see cref="InvisibleTestWindow"/>). The audit's three load-bearing facts are pinned here:
/// the deadline is 60 s TOTAL (the countdown is the last 10 s of it, not an extra ten), any
/// partial dwell resets it, and a firing closes through the SAME unwind the Close disc uses —
/// toolbar re-armed, ring back, every claim released. The two suppression states are driven
/// through their REAL paths: an actual confirmation modal, and the actual uninstall hand-off.
/// </summary>
[Collection("WpfApplication")]
public class BackstageAutoCloseTests
{
    private sealed class FakeGateways : ISetupGateways
    {
        public bool Installed => true;
        public bool PreviousAvailable => false;
        public string? PreviousVersion => null;
        public bool PolicyBlocks => false;
        public SetupUpdateOffer? UpdateOffer => Offer;
        public bool UpdateOfferPending => false;

        public void BeginUpdateOfferProbe(Action whenDone) { }
        public SetupHandoffStart StartUpdateHandoff(SetupUpdateOffer offer) => SetupHandoffStart.Failed;
        public SetupHandoffStart StartRollbackHandoff() => SetupHandoffStart.Failed;
        public SetupHandoffStart StartUninstallHandoff() => SetupHandoffStart.Started;

        // The Update card exists so the confirmation -> failure-notice replacement path is real.
        private static readonly SetupUpdateOffer Offer =
            new(@"C:\inbox\2.0.0", @"C:\inbox\2.0.0\EyeCtrl.Setup.exe", "2.0.0", "1.0.0");
    }

    private sealed class FakeWatch : IUninstallHandoffWatch
    {
        public bool Disposed { get; private set; }
        public Action<UninstallHandoffEnd, SetupOutcome?>? Ended { get; private set; }

        public void Start(DateTimeOffset handoffStartedAt, Action<UninstallHandoffEnd, SetupOutcome?> ended) =>
            Ended = ended;

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeWatchFactory : IUninstallHandoffWatchFactory
    {
        public FakeWatch Watch { get; } = new();
        public IUninstallHandoffWatch Create() => Watch;
    }

    private sealed class FakeWindowManager : IWindowManager
    {
        public IReadOnlyList<AppWindow> EnumerateOpenWindows() => Array.Empty<AppWindow>();
        public void BringToFront(IntPtr hwnd) { }
        public IntPtr? TryGetEligibleForegroundWindow() => null;
        public void Minimize(IntPtr hwnd) { }
        public void MinimizeNonBlocking(IntPtr hwnd) { }
        public void MaximizeOrRestore(IntPtr hwnd) { }
        public bool CloseWindow(IntPtr hwnd) => false;
    }

    private sealed class FakeQuickActionsStore : IQuickActionsStore
    {
        public IReadOnlyList<QuickAction> LoadAll() => Array.Empty<QuickAction>();
        public void Save(IReadOnlyList<QuickAction> actions) { }
        public QuickAction? FindById(string id) => null;
    }

    private sealed class RecordingCursorCircle : ICursorCircleOverlay
    {
        public int Shows { get; private set; }
        public int Hides { get; private set; }
        public void Show() => Shows++;
        public void Hide() => Hides++;
        public void UpdatePosition(PhysicalPoint point) { }
        public void MoveTo(PhysicalPoint point, bool glide) { }
        public void UpdateAppearance(CursorSettings settings) { }
        public void SetPinned(bool pinned) { }
    }

    private sealed class Harness : IDisposable
    {
        public EyeCtrlSettings Settings { get; }
        public ModalInteractionState Modal { get; } = new();
        public WeakReferenceMessenger Messenger { get; } = new();
        public TestFakes.FakeEscapeHatch Escape { get; } = new();
        public RecordingCursorCircle Cursor { get; } = new();
        public TestFakes.FakeToolbarOverlay ToolbarOverlay { get; } = new() { OnScreen = true };
        public GazeEngine Gaze { get; }
        public FakeGateways Gateways { get; } = new();
        public FakeWatchFactory Watches { get; } = new();
        public CursorCircleViewModel CursorVm { get; }
        public ToolbarViewModel ToolbarVm { get; }
        public KeyboardViewModel KeyboardVm { get; }
        public ModesMenuViewModel ModesVm { get; }
        public TaskSwitcherViewModel TaskSwitcherVm { get; }
        public QuickActionsGridViewModel QuickActionsVm { get; }
        public ActionMenuViewModel ActionMenuVm { get; }
        public BackstageViewModel BackstageVm { get; }
        public BackstageUiCoordinator Coordinator { get; }
        public QuickActionsCoordinator QuickActions { get; }
        public ToolbarLifecycleCoordinator Toolbar { get; }
        public StrandingLedger Ledger { get; }
        public List<string> Lines { get; } = new();

        /// <summary>The fake wall clock the idle policy reads (the timer itself is driven by ticks).</summary>
        public DateTime Now { get; set; } = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

        /// <summary>The window this open created, kept after the coordinator drops its reference so
        /// the countdown pill's last second is still readable.</summary>
        public BackstageWindow? LastWindow { get; private set; }

        public Harness()
        {
            WpfApplicationGate.EnsureApplicationWithTokens();
            Settings = new EyeCtrlSettings();
            CursorVm = new CursorCircleViewModel(Settings, Messenger) { IsVisible = true };
            ToolbarVm = new ToolbarViewModel(Settings, Messenger);
            KeyboardVm = new KeyboardViewModel(Settings, Messenger);
            ModesVm = new ModesMenuViewModel(Settings, Messenger);
            TaskSwitcherVm = new TaskSwitcherViewModel(new FakeWindowManager(), Settings, Messenger);
            QuickActionsVm = new QuickActionsGridViewModel(new FakeQuickActionsStore(), Settings, Messenger);
            ActionMenuVm = new ActionMenuViewModel(Settings, Messenger);
            BackstageVm = new BackstageViewModel(Messenger, Settings);
            Gaze = new GazeEngine(
                new TestFakes.FakeGazeProvider(), new TestFakes.FakeInputSimulator(), Settings);

            var ledgerDir = TempTestDirectory.Create("backstage-auto-close-strand");
            Ledger = new StrandingLedger(
                StrandingLedger.SessionMarkerPath(ledgerDir),
                StrandingLedger.RefusedLaunchesPath(ledgerDir),
                Lines.Add,
                () => Now);

            var overlayManager = TestFakes.MakeOverlayManager(
                cursorCircle: Cursor,
                toolbar: ToolbarOverlay,
                glassBackdrop: new TestFakes.FakeGlassBackdropOverlay());

            var context = TestFakes.MakeContext(new TestFakes.FakeInputSimulator()) with
            {
                Messenger = Messenger,
                CursorVM = CursorVm,
                ToolbarVM = ToolbarVm,
                ActionMenuVM = ActionMenuVm,
                ModesMenuVM = ModesVm,
                TaskSwitcherVM = TaskSwitcherVm,
                QuickActionsGridVM = QuickActionsVm,
                BackstageVM = BackstageVm,
                OverlayManager = overlayManager,
                GazeEngine = Gaze,
                InteractionManager = new InteractionManager(),
                Settings = Settings,
                Dispatcher = Dispatcher.CurrentDispatcher,
                EscapeHatch = Escape,
                Ledger = Ledger,
            };

            QuickActions = new QuickActionsCoordinator(Modal);
            QuickActions.InjectSummonForTesting(
                new QuickActionsSummonController("left", 1920, 1080, 400, 5000));
            Toolbar = new ToolbarLifecycleCoordinator(Modal);
            Toolbar.InjectAutoHideForTesting(new ToolbarAutoHideController(
                enabled: true, edge: "Top", screenW: 1920, screenH: 1080,
                toolbarRect: new PhysicalRect(0, 0, 1920, 48),
                hideDelayMs: 5000, summonDelayMs: 400, offScreenMarginPx: 50));

            Coordinator = new BackstageUiCoordinator(Modal, QuickActions, Toolbar, () => false);
            Coordinator.CreateWindowForTest = static () =>
                InvisibleTestWindow.Prepare(new BackstageWindow());
            Coordinator.IdleClockForTest = () => Now;
            Coordinator.SetShutdown(() => { });
            Coordinator.SetSetupGateways(() => Gateways);
            Coordinator.SetUninstallHandoffWatches(Watches);
            Coordinator.Initialize(context);
            QuickActions.Initialize(context);
        }

        public void Show()
        {
            Coordinator.ShowBackstage();
            Pump();
            LastWindow = Coordinator.WindowForTest;
        }

        public void Advance(TimeSpan by) => Now += by;

        public void TickIdle() => Coordinator.TickIdleForTest();

        public void Pump() =>
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

        /// <summary>Drives the real uninstall cards and confirmation, so the hide is the
        /// production hand-off path (not the presence-refresh neighbour).</summary>
        public void StartUninstall()
        {
            BackstageVm.ActivateForMouse(BackstageViewModel.UninstallCardId);
            BackstageVm.ActivateForMouse(BackstageWindow.UninstallConfirmChoiceId);
        }

        public void Dispose()
        {
            Coordinator.Dispose();
            QuickActions.Dispose();
            BackstageVm.Dispose();
            ToolbarVm.Dispose();
            KeyboardVm.Dispose();
            ActionMenuVm.Dispose();
            CursorVm.Dispose();
            Ledger.Dispose();
        }
    }

    private static void AssertAllClaimsReleased(Harness h, string because)
    {
        Check.WithCustomMessage($"{because}: the coordinator still reports the menu open")
            .That(h.Coordinator.IsOpen).IsFalse();
        Check.WithCustomMessage($"{because}: ModalInteractionState.BackstageOpen")
            .That(h.Modal.BackstageOpen).IsFalse();
        Check.WithCustomMessage($"{because}: the fixation claim (SuppressFixation blocks all activation)")
            .That(h.Gaze.SuppressFixation).IsFalse();
        Check.WithCustomMessage($"{because}: the toolbar auto-hide suspension")
            .That(h.Toolbar.IsAutoHideSuspended).IsFalse();
        Check.WithCustomMessage($"{because}: the quick-actions summon claim")
            .That(h.QuickActions.IsSummonSuspended).IsFalse();
        Check.WithCustomMessage($"{because}: the toolbar was not re-armed for a fresh entry")
            .That(h.ToolbarVm.IsActive).IsTrue();
        Check.WithCustomMessage($"{because}: the cursor ring did not return")
            .That(h.Cursor.Shows).IsEqualTo(1);
        Check.WithCustomMessage($"{because}: the view model still believes it is visible")
            .That(h.BackstageVm.IsVisible).IsFalse();
        Check.WithCustomMessage($"{because}: the window was not closed")
            .That(h.Coordinator.WindowForTest).IsNull();
        Check.WithCustomMessage($"{because}: the idle timer is still ticking")
            .That(h.Coordinator.IdleTimerRunningForTest).IsFalse();
        Check.WithCustomMessage($"{because}: the presence poll is still ticking")
            .That(h.Coordinator.PresenceRefresherRunningForTest).IsFalse();
    }

    /// <summary>Sends the one sample outside every target that arms leave-before-arm.</summary>
    private static void Arm(Harness h) =>
        h.Messenger.Send(new GazeCursorMovedMessage(new PhysicalPoint(10, 10), 0));

    /// <summary>
    /// A genuine partial dwell: real samples at 30 ms after the arm sample, stopping well short of
    /// the shortest shipped dwell (700 ms). The detector raises positive progress after the first
    /// step, so the bar has begun to fill and nothing has completed.
    /// </summary>
    private static void PartialDwell(Harness h, PhysicalPoint at, long fromUs = 30_000)
    {
        for (var t = fromUs; t <= fromUs + 90_000; t += 30_000)
            h.Messenger.Send(new GazeCursorMovedMessage(at, t));
    }

    private static PhysicalPoint CentreOf(Harness h, string targetId) =>
        h.BackstageVm.DetectorForTest.Targets.Single(t => t.Id == targetId).Center;

    [StaFact]
    public void AutoClose_ClosesAtSixtySecondsTotal_ThroughTheCloseDiscTeardown()
    {
        using var h = new Harness();
        h.Show();
        Check.That(h.Coordinator.IsOpen).IsTrue();

        h.Advance(TimeSpan.FromSeconds(59));
        h.TickIdle();

        Check.WithCustomMessage("the menu closed before its 60 s deadline")
            .That(h.Coordinator.IsOpen).IsTrue();
        Check.That(h.Modal.BackstageOpen).IsTrue();
        Check.That(h.Gaze.SuppressFixation).IsTrue();

        h.Advance(TimeSpan.FromSeconds(1));
        h.TickIdle();

        AssertAllClaimsReleased(h, "the auto-close at 60 s");
    }

    /// <summary>
    /// The FIRE path must name its source, not fall through to Unknown: a close recorded as
    /// `unknown` is the silent miscount the ledger exists to prevent. D1's source test calls
    /// CloseBackstage directly; this one fires the real 60 s deadline through OnIdleTick.
    /// </summary>
    [StaFact]
    public void AutoClose_RecordsItsOwnSourceInTheStrandingLedger()
    {
        using var h = new Harness();
        h.Show();

        h.Advance(TimeSpan.FromSeconds(60));
        h.TickIdle();

        Check.WithCustomMessage("the deadline did not close the menu")
            .That(h.Coordinator.IsOpen).IsFalse();
        Check.WithCustomMessage("the auto-close did not reach the ledger as auto_close")
            .That(h.Lines).HasElementThatMatches(line =>
                line.Contains("backstage_close src=auto_close", StringComparison.Ordinal));

        h.Ledger.EndSession();
        Check.WithCustomMessage("the auto-close summary key is not bs_auto_close")
            .That(h.Lines[^1]).Contains("bs_auto_close=1");
    }

    [StaFact]
    public void AutoClose_CountdownShowsTenToOne_OnlyInsideTheFinalTenSeconds()
    {
        using var h = new Harness();
        h.Show();
        var window = h.LastWindow!;

        h.Advance(TimeSpan.FromSeconds(49));
        h.TickIdle();
        Check.WithCustomMessage("the countdown appeared with 11 s still to run")
            .That(window.AutoCloseCountdownSecondsForTest).IsEqualTo(0);

        h.Advance(TimeSpan.FromSeconds(1));
        h.TickIdle();
        Check.WithCustomMessage("the countdown did not start at 10 s remaining")
            .That(window.AutoCloseCountdownSecondsForTest).IsEqualTo(10);

        h.Advance(TimeSpan.FromSeconds(9));
        h.TickIdle();
        Check.WithCustomMessage("the countdown did not reach 1 s remaining")
            .That(window.AutoCloseCountdownSecondsForTest).IsEqualTo(1);

        h.Advance(TimeSpan.FromSeconds(1));
        h.TickIdle();
        Check.That(h.Coordinator.IsOpen).IsFalse();
    }

    [StaTheory]
    [InlineData(BackstageViewModel.QuitCardId)]
    [InlineData(BackstageViewModel.CloseTargetId)]
    public void AnyPartialDwell_ResetsTheWholeSixtySeconds_AndCancelsTheCountdown(string targetId)
    {
        using var h = new Harness();
        h.Show();
        var window = h.LastWindow!;

        h.Advance(TimeSpan.FromSeconds(55));
        h.TickIdle();
        Check.WithCustomMessage("the countdown is not running before the partial dwell, so its cancellation cannot be observed")
            .That(window.AutoCloseCountdownSecondsForTest).IsEqualTo(5);

        Arm(h);
        var centre = CentreOf(h, targetId);
        var target = h.BackstageVm.DetectorForTest.Targets.Single(t => t.Id == targetId);
        Check.WithCustomMessage("the target was not laid out by the real window; a zero-size target would let the partial dwell miss silently")
            .That(target.Bounds is { Width: > 0, Height: > 0 } || target.Radius > 0).IsTrue();
        Check.WithCustomMessage("the sampled point is not inside the target")
            .That(target.HitTest(centre)).IsTrue();
        PartialDwell(h, centre);

        Check.WithCustomMessage("a partial dwell left the countdown running")
            .That(window.AutoCloseCountdownSecondsForTest).IsEqualTo(0);

        // The dwell did not complete: the menu is still up, and the deadline now runs from the
        // partial progress, so 60 s from the reset is still open and one more second closes.
        h.Advance(TimeSpan.FromSeconds(59));
        h.TickIdle();
        Check.WithCustomMessage("a partial dwell did not restart the 60 s deadline")
            .That(h.Coordinator.IsOpen).IsTrue();

        h.Advance(TimeSpan.FromSeconds(1));
        h.TickIdle();
        Check.That(h.Coordinator.IsOpen).IsFalse();
    }

    [StaFact]
    public void GazeOnEmptySpace_DoesNotResetTheTimer_BecauseItIsNotDwellProgress()
    {
        using var h = new Harness();
        h.Show();
        var window = h.LastWindow!;

        h.Advance(TimeSpan.FromSeconds(59));
        h.TickIdle();
        Check.That(window.AutoCloseCountdownSecondsForTest).IsEqualTo(1);

        // Load-bearing: the empty-space samples below are what let this test kill a
        // "reset on any gaze sample" mutant. Without them the mutant passes untouched, because
        // the deadline simply runs out as it should. The point must hit no target at all, or the
        // presence would be real dwell progress.
        var empty = new PhysicalPoint(10, 10);
        Check.WithCustomMessage("the 'empty space' sample point is inside a Backstage target")
            .That(h.BackstageVm.DetectorForTest.Targets.Any(t => t.HitTest(empty))).IsFalse();

        // Mere presence — a gaze sample that hits no target — is the rejected option. It must not
        // buy another 60 s, and it must not hide the countdown either.
        for (var t = 0L; t <= 120_000; t += 30_000)
            h.Messenger.Send(new GazeCursorMovedMessage(empty, t));

        Check.WithCustomMessage("gaze on empty space hid the countdown")
            .That(window.AutoCloseCountdownSecondsForTest).IsEqualTo(1);

        h.Advance(TimeSpan.FromSeconds(1));
        h.TickIdle();
        Check.WithCustomMessage("gaze on empty space restarted the idle deadline")
            .That(h.Coordinator.IsOpen).IsFalse();
    }

    [StaFact]
    public void AutoClose_IsSuppressedWhileAConfirmationModalIsUp_AndGetsAFreshSixtyAfterIt()
    {
        using var h = new Harness();
        h.Show();
        var window = h.LastWindow!;

        // The real confirmation, through the card the owner dwells.
        h.BackstageVm.ActivateForMouse(BackstageViewModel.QuitCardId);
        Check.That(h.BackstageVm.IsModalOpen).IsTrue();

        h.Advance(TimeSpan.FromSeconds(300));
        h.TickIdle();

        Check.WithCustomMessage("the menu auto-closed under an open confirmation")
            .That(h.Coordinator.IsOpen).IsTrue();
        Check.That(h.Modal.BackstageOpen).IsTrue();
        Check.WithCustomMessage("a countdown ran while the confirmation covered the menu")
            .That(window.AutoCloseCountdownSecondsForTest).IsEqualTo(0);

        // The real cancel choice closes the confirmation, not a poke at the VM flag.
        h.BackstageVm.ActivateForMouse(BackstageWindow.CancelChoiceId);
        Check.That(h.BackstageVm.IsModalOpen).IsFalse();

        h.Advance(TimeSpan.FromSeconds(59));
        h.TickIdle();
        Check.WithCustomMessage("dismissing the confirmation did not grant a fresh 60 s")
            .That(h.Coordinator.IsOpen).IsTrue();

        h.Advance(TimeSpan.FromSeconds(1));
        h.TickIdle();
        Check.That(h.Coordinator.IsOpen).IsFalse();
    }

    /// <summary>
    /// F2: a one-button notice is not a decision and must not suspend the deadline. The owner who
    /// walks away with a restart-in-progress acknowledgement up must not be left under a
    /// fullscreen Topmost menu for ever. The real notice is opened by its own message.
    /// </summary>
    [StaFact]
    public void AOneButtonNotice_DoesNotSuspendTheDeadline()
    {
        using var h = new Harness();
        h.Show();

        h.Messenger.Send(new RestartInProgressMessage());
        Check.WithCustomMessage("the restart notice did not open its modal")
            .That(h.BackstageVm.IsModalOpen).IsTrue();
        Check.WithCustomMessage("the open notice is not the restart-in-progress notice")
            .That(h.BackstageVm.ModalId).IsEqualTo(BackstageWindow.RestartInProgressModalId);

        h.Advance(TimeSpan.FromSeconds(59));
        h.TickIdle();
        Check.WithCustomMessage("a one-button notice suspended the deadline")
            .That(h.Coordinator.IsOpen).IsTrue();

        h.Advance(TimeSpan.FromSeconds(1));
        h.TickIdle();
        Check.WithCustomMessage("a one-button notice kept the menu open past 60 s")
            .That(h.Coordinator.IsOpen).IsFalse();
    }

    /// <summary>
    /// F2: dismissing a notice is not leaving a suppression state; the deadline has been running
    /// throughout and must not be reset by the acknowledgement.
    /// </summary>
    [StaFact]
    public void DismissingANotice_DoesNotResetTheRunningDeadline()
    {
        using var h = new Harness();
        h.Show();
        h.Messenger.Send(new RestartInProgressMessage());
        Check.That(h.BackstageVm.IsModalOpen).IsTrue();

        h.Advance(TimeSpan.FromSeconds(40));
        h.TickIdle();
        Check.That(h.Coordinator.IsOpen).IsTrue();   // 20 s remain

        // The notice's single acknowledgement, through the real modal choice.
        h.BackstageVm.ActivateForMouse("restart_progress_hide");
        Check.That(h.BackstageVm.IsModalOpen).IsFalse();

        h.Advance(TimeSpan.FromSeconds(19));
        h.TickIdle();
        Check.WithCustomMessage("dismissing a one-button notice reset the running deadline")
            .That(h.Coordinator.IsOpen).IsTrue();

        h.Advance(TimeSpan.FromSeconds(1));
        h.TickIdle();
        Check.WithCustomMessage("dismissing a one-button notice reset the running deadline (still open at the original 60 s)")
            .That(h.Coordinator.IsOpen).IsFalse();
    }

    /// <summary>
    /// F2 replacement path: an Update confirmation can become the one-button install-failure
    /// notice. The modal id changes while IsModalOpen stays true; leaving the old confirmation's
    /// suspension behind would leave the notice up for ever. The deadline must resume on that
    /// edge (the real Update card, the real failed handoff, the real failed-launch notice).
    /// </summary>
    [StaFact]
    public void AConfirmationReplacedByAFailureNotice_LeavesTheDeadlineRunning()
    {
        using var h = new Harness();
        h.Show();

        h.BackstageVm.ActivateForMouse(BackstageViewModel.UpdateCardId);
        Check.That(h.BackstageVm.IsModalOpen).IsTrue();
        Check.That(h.BackstageVm.ModalId).IsEqualTo(BackstageWindow.UpdateModalId);

        // The confirmation suspends; spend 30 s of it. The replacement must grant a fresh 60 s from
        // the replacement, not resume the stale deadline and not stay suspended.
        h.Advance(TimeSpan.FromSeconds(30));
        h.TickIdle();
        Check.That(h.Coordinator.IsOpen).IsTrue();

        // The handoff fails; RunUpdate replaces the confirmation with the one-button notice.
        h.BackstageVm.ActivateForMouse(BackstageWindow.UpdateInstallChoiceId);
        Check.That(h.BackstageVm.IsModalOpen).IsTrue();
        Check.WithCustomMessage("the failed launch did not replace the confirmation with its notice")
            .That(h.BackstageVm.ModalId).IsEqualTo(BackstageWindow.InstallFailedModalId);

        h.Advance(TimeSpan.FromSeconds(59));   // t = 89: a fresh 60 from t = 30 is still open
        h.TickIdle();
        Check.WithCustomMessage("a failure notice replacing a confirmation left the deadline suspended")
            .That(h.Coordinator.IsOpen).IsTrue();

        h.Advance(TimeSpan.FromSeconds(1));    // t = 90: the fresh 60 ends
        h.TickIdle();
        Check.WithCustomMessage("a failure notice replaced a confirmation but did not grant a fresh 60 s")
            .That(h.Coordinator.IsOpen).IsFalse();
    }

    /// <summary>
    /// F2 classification pin over the typed enum: every confirmation suspends, every one-button
    /// notice (restart-in-progress, restart-refused, install-failed) does not. The ratchet below
    /// guarantees every enum member is in one of the two production lists.
    /// </summary>
    [Theory]
    [InlineData("QuitConfirm", true)]
    [InlineData("RestartConfirm", true)]
    [InlineData("UpdateConfirm", true)]
    [InlineData("RollbackConfirm", true)]
    [InlineData("UninstallConfirm", true)]
    [InlineData("RestartInProgress", false)]
    [InlineData("RestartRefused", false)]
    [InlineData("InstallFailed", false)]
    [InlineData("None", false)]
    public void OnlyConfirmationModals_SuspendTheDeadline(string modalName, bool isConfirmation)
    {
        var modal = Enum.Parse<BackstageWindow.BackstageModal>(modalName);
        Check.That(BackstageWindow.IsConfirmationModal(modal)).IsEqualTo(isConfirmation);
    }

    /// <summary>
    /// The classification ratchet. The two production lists are hand-written and independent:
    /// deriving the notice list from <c>Enum.GetValues().Except(confirmations)</c> would make the
    /// union pass by construction for ever. A new enum member added and left unclassified must go
    /// RED here; <c>None</c> is excluded by name, never by a wildcard arm.
    /// </summary>
    [Fact]
    public void EveryBackstageModalKind_IsInExactlyOneClassificationList()
    {
        var all = Enum.GetValues<BackstageWindow.BackstageModal>()
            .Where(m => m != BackstageWindow.BackstageModal.None)
            .ToList();
        var confirmations = BackstageWindow.ConfirmationModalKinds;
        var notices = BackstageWindow.NoticeModalKinds;

        Check.WithCustomMessage("a modal kind is in both classification lists")
            .That(confirmations.Intersect(notices)).IsEmpty();
        Check.WithCustomMessage("None is in the confirmation list")
            .That(confirmations.Contains(BackstageWindow.BackstageModal.None)).IsFalse();
        Check.WithCustomMessage("None is in the notice list")
            .That(notices.Contains(BackstageWindow.BackstageModal.None)).IsFalse();

        // LOAD-BEARING — do not replace with Enum.GetValues().Except(confirmations), and do not
        // delete this check. It is what fails when a new enum member is added and left in NEITHER
        // hand-written production list; the intersection/None checks above stay green because an
        // unlisted member is in neither. Deriving the notice list would make this pass by
        // construction for ever, which is the vacuous shape this ratchet exists to prevent.
        Check.WithCustomMessage(
                "a modal kind is in neither classification list; add it to ConfirmationModalKinds or NoticeModalKinds")
            .That(confirmations.Concat(notices).ToHashSet().SetEquals(all)).IsTrue();
    }

    /// <summary>
    /// Residual from the ruling: BackstageViewModel's string ShowModal is internal, but
    /// InternalsVisibleTo exposes it to the whole App — where a future Backstage modal would live —
    /// so a call from any other App file could bypass the BackstageModal classification. This scans
    /// every App source outside Views/Settings (whose ShowModal is a different view model) and
    /// requires exactly one `.ShowModal(` call. It cannot prove semantic identity, but it closes the
    /// file-local hole; the one call is the window's enum-derived OpenModal path.
    /// </summary>
    [Fact]
    public void TheOnlyProductionShowModalCallOutsideSettings_IsTheEnumDerivedBackstagePath()
    {
        var appRoot = Path.Combine(SourceScanner.RepoRoot().FullName, "src", "EyeCtrl.App");
        var settingsPrefix = Path.Combine("Views", "Settings");
        var calls = Directory.EnumerateFiles(appRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
                !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => !Path.GetRelativePath(appRoot, path)
                .StartsWith(settingsPrefix, StringComparison.OrdinalIgnoreCase))
            .SelectMany(path => Regex.Matches(
                    SourceScanner.StripComments(File.ReadAllText(path)), @"\.ShowModal\s*\(")
                .Cast<Match>()
                .Select(_ => Path.GetRelativePath(appRoot, path)))
            .ToList();

        Check.WithCustomMessage(
                $"a second production ShowModal call outside Views/Settings: {string.Join(", ", calls)}")
            .That(calls).HasSize(1);
    }

    [StaFact]
    public void AutoClose_IsSuppressedWhileHiddenForTheUninstallHandoff_AndTheWindowSurvives()
    {
        using var h = new Harness();
        h.Show();

        // The real uninstall card + confirmation, then the presenter's real hide.
        h.StartUninstall();
        Check.That(h.Coordinator.HandoffHiddenForTest).IsTrue();
        var hidden = h.Coordinator.WindowForTest!;
        Check.That(hidden.IsVisible).IsFalse();

        h.Advance(TimeSpan.FromSeconds(300));
        h.TickIdle();

        Check.WithCustomMessage("the idle timer closed the menu during the uninstall hand-off")
            .That(h.Coordinator.IsOpen).IsTrue();
        Check.WithCustomMessage("the hidden phase left the idle timer running")
            .That(h.Coordinator.IdleTimerRunningForTest).IsFalse();
        Check.WithCustomMessage("the hand-off no longer owns the hidden window")
            .That(h.Coordinator.HandoffHiddenForTest).IsTrue();
        Check.WithCustomMessage("the hidden window was replaced")
            .That(h.Coordinator.WindowForTest).IsSameReferenceAs(hidden);
        Check.That(hidden.IsVisible).IsFalse();
        Check.That(h.Watches.Watch.Disposed).IsFalse();

        // The watch's real end restores the same window and re-takes the claims; the idle timer
        // then runs again from a fresh 60 s.
        h.Watches.Watch.Ended!.Invoke(UninstallHandoffEnd.NotUninstalled, SetupOutcome.Cancelled);
        h.Pump();
        Check.That(h.Coordinator.HandoffHiddenForTest).IsFalse();
        Check.That(h.Coordinator.WindowForTest).IsSameReferenceAs(hidden);
        Check.That(hidden.IsVisible).IsTrue();

        h.Advance(TimeSpan.FromSeconds(59));
        h.TickIdle();
        Check.WithCustomMessage("the restored menu did not get a fresh 60 s")
            .That(h.Coordinator.IsOpen).IsTrue();

        h.Advance(TimeSpan.FromSeconds(1));
        h.TickIdle();
        Check.That(h.Coordinator.IsOpen).IsFalse();
    }

    /// <summary>
    /// Ticket 07 item 2: <see cref="BackstageIdleClose.Restart"/> clears suspension
    /// unconditionally, and <c>StartIdleClose</c> now re-reads the live confirmation state right
    /// after the restart so it comes back suspended. Driven via reflection on the private
    /// <c>StartIdleClose</c>: no production path reaches it with a confirmation open today — a
    /// fresh <c>ShowBackstage</c> always builds a brand new window, and the uninstall hand-off's
    /// hide clears the modal (<c>BackstageWindow.HideForUninstallHandoff</c>) before the window
    /// is ever hidden, so the later restore always restarts clean. The reflection seam is the only
    /// way to drive the state this item exists to cover; the IsNotNull guard fails loudly instead
    /// of silently passing if <c>StartIdleClose</c> is ever renamed.
    /// </summary>
    [StaFact]
    public void AutoClose_RestartedWithAConfirmationOpen_ComesBackSuspended()
    {
        using var h = new Harness();
        h.Show();

        // The real confirmation, through the card the owner dwells.
        h.BackstageVm.ActivateForMouse(BackstageViewModel.QuitCardId);
        Check.That(h.BackstageVm.IsModalOpen).IsTrue();

        var startIdleClose = typeof(BackstageUiCoordinator).GetMethod(
            "StartIdleClose", BindingFlags.Instance | BindingFlags.NonPublic);
        Check.WithCustomMessage("StartIdleClose is no longer where this test drives the restart")
            .That(startIdleClose).IsNotNull();
        startIdleClose!.Invoke(h.Coordinator, null);

        h.Advance(TimeSpan.FromSeconds(300));
        h.TickIdle();

        Check.WithCustomMessage("a restart dropped the open confirmation's suspension")
            .That(h.Coordinator.IsOpen).IsTrue();
        Check.WithCustomMessage("a countdown ran while the confirmation covered the restarted menu")
            .That(h.LastWindow!.AutoCloseCountdownSecondsForTest).IsEqualTo(0);
    }
}
