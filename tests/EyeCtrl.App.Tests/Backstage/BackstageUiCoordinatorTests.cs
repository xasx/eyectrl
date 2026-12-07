namespace EyeCtrl.App.Tests.Backstage;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
using EyeCtrl.Tests.TestSupport;
using EyeCtrl.ViewModels;
using EyeCtrl.ViewModels.Messages;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// The Backstage coordinator's screen ownership (Ticket 03): refusal while another screen-owning
/// surface is up, the open/close claim order, the deterministic unwind, and the Calibrate
/// close-before-send ordering. The window-level presentation lives in
/// <see cref="BackstageWindowTests"/>.
/// </summary>
[Collection("WpfApplication")]
public class BackstageUiCoordinatorTests
{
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

    /// <summary>
    /// A REAL ring window behind the overlay seam, counting the restores it is asked to perform and
    /// then delegating to the window. Ticket 08's regression needs the real WPF lifetime: after the
    /// window is closed, the delegated <c>Show()</c> is what throws the production
    /// <see cref="InvalidOperationException"/>, and a restore the unwind must not attempt shows up as
    /// a non-zero <see cref="Shows"/> even though the closed window's own IsVisible is false either way.
    /// The lifetime capability is delegated too, so the production condition sees the real window's
    /// state rather than being masked by this seam object.
    /// </summary>
    private sealed class RingShowProbe : ICursorCircleOverlay, IOverlayWindowLifetime
    {
        private readonly CursorCircleWindow _window;

        public RingShowProbe(CursorCircleWindow window) => _window = window;

        public int Shows { get; private set; }

        public bool IsClosed => _window.IsClosed;

        public void Show()
        {
            Shows++;
            ((ICursorCircleOverlay)_window).Show();
        }

        public void Hide() => ((ICursorCircleOverlay)_window).Hide();
        public void UpdatePosition(PhysicalPoint point) => ((ICursorCircleOverlay)_window).UpdatePosition(point);
        public void MoveTo(PhysicalPoint point, bool glide) => ((ICursorCircleOverlay)_window).MoveTo(point, glide);
        public void UpdateAppearance(CursorSettings settings) =>
            ((ICursorCircleOverlay)_window).UpdateAppearance(settings);
        public void SetPinned(bool pinned) => ((ICursorCircleOverlay)_window).SetPinned(pinned);
    }

    private sealed class Harness : IDisposable
    {
        public EyeCtrlSettings Settings { get; }
        public ModalInteractionState Modal { get; } = new();
        public WeakReferenceMessenger Messenger { get; } = new();
        public TestFakes.FakeEscapeHatch Escape { get; } = new();
        public RecordingCursorCircle Cursor { get; } = new();
        public TestFakes.FakeToolbarOverlay ToolbarOverlay { get; } = new() { OnScreen = true };
        public TestFakes.FakeGlassBackdropOverlay Backdrop { get; } = new();
        public CursorCircleViewModel CursorVm { get; }
        public ToolbarViewModel ToolbarVm { get; }
        public KeyboardViewModel KeyboardVm { get; }
        public ModesMenuViewModel ModesVm { get; }
        public TaskSwitcherViewModel TaskSwitcherVm { get; }
        public QuickActionsGridViewModel QuickActionsVm { get; }
        public ActionMenuViewModel ActionMenuVm { get; }
        public BackstageViewModel BackstageVm { get; }
        public BackstageUiCoordinator Coordinator { get; }
        public StrandingLedger Ledger { get; }
        public string LedgerDir { get; }
        public List<string> Lines { get; } = new();
        public DateTime Now { get; set; } = new(2026, 11, 28, 9, 0, 0);
        public List<string> Shutdowns { get; } = new();
        public bool ExerciseActive { get; set; }

        public Harness(ICursorCircleOverlay? cursorCircleOverride = null)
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
            LedgerDir = TempTestDirectory.Create("backstage-strand");
            Ledger = new StrandingLedger(
                StrandingLedger.SessionMarkerPath(LedgerDir),
                StrandingLedger.RefusedLaunchesPath(LedgerDir),
                Lines.Add,
                () => Now);

            var overlayManager = TestFakes.MakeOverlayManager(
                cursorCircle: cursorCircleOverride ?? Cursor,
                toolbar: ToolbarOverlay,
                glassBackdrop: Backdrop);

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
                GazeEngine = new GazeEngine(
                    new TestFakes.FakeGazeProvider(), new TestFakes.FakeInputSimulator(), Settings),
                InteractionManager = new InteractionManager(),
                Settings = Settings,
                Dispatcher = Dispatcher.CurrentDispatcher,
                EscapeHatch = Escape,
                Ledger = Ledger,
            };

            Coordinator = new BackstageUiCoordinator(
                Modal,
                new QuickActionsCoordinator(Modal),
                new ToolbarLifecycleCoordinator(Modal),
                () => ExerciseActive);
            Coordinator.CreateWindowForTest = static () =>
                InvisibleTestWindow.Prepare(new BackstageWindow());
            Coordinator.SetShutdown(() => Shutdowns.Add("shutdown"));
            Coordinator.Initialize(context);
        }

        public void Dispose()
        {
            Coordinator.Dispose();
            BackstageVm.Dispose();
            ToolbarVm.Dispose();
            KeyboardVm.Dispose();
            ActionMenuVm.Dispose();
            CursorVm.Dispose();
        }
    }

    [StaTheory]
    [InlineData("probe")]
    [InlineData("guide")]
    [InlineData("exercise")]
    public void Open_IsRefused_WhileAnotherScreenOwningSurfaceIsUp(string blocker)
    {
        using var h = new Harness();
        switch (blocker)
        {
            case "probe": h.Modal.ProbeOpen = true; break;
            case "guide": h.Modal.GuideOpen = true; break;
            default: h.ExerciseActive = true; break;
        }

        h.Coordinator.ShowBackstage();

        Check.That(h.Coordinator.IsOpen).IsFalse();
        Check.That(h.Modal.BackstageOpen).IsFalse();
        Check.That(h.Cursor.Hides).IsEqualTo(0);
    }

    [StaFact]
    public void Open_ClaimsTheScreen_AndDismissesTheTransientPeers()
    {
        using var h = new Harness();
        h.KeyboardVm.IsVisible = true;
        h.ModesVm.IsVisible = true;
        h.TaskSwitcherVm.IsVisible = true;
        h.QuickActionsVm.IsVisible = true;
        h.ActionMenuVm.IsVisible = true;
        h.Backdrop.Show();

        h.Coordinator.ShowBackstage();

        Check.That(h.Coordinator.IsOpen).IsTrue();
        Check.That(h.Modal.BackstageOpen).IsTrue();
        Check.That(h.Cursor.Hides).IsEqualTo(1);
        Check.That(h.KeyboardVm.IsVisible).IsFalse();
        Check.That(h.ModesVm.IsVisible).IsFalse();
        Check.That(h.TaskSwitcherVm.IsVisible).IsFalse();
        Check.That(h.QuickActionsVm.IsVisible).IsFalse();
        Check.That(h.ActionMenuVm.IsVisible).IsFalse();
        Check.That(h.Backdrop.Calls).Contains("Hide");
        Check.That(h.Backdrop.Calls).Contains("CompleteHideNow");
    }

    [StaFact]
    public void Close_ReleasesEveryClaim_IncludingTheBackstageOpenFlagAndTheRingGuard()
    {
        using var h = new Harness();
        h.Coordinator.ShowBackstage();
        Check.That(h.Modal.BackstageOpen).IsTrue();

        h.Modal.SettingsOpen = true;      // another modal still owns the screen
        h.Coordinator.CloseBackstage();

        Check.That(h.Coordinator.IsOpen).IsFalse();
        Check.That(h.Coordinator.IdleTimerRunningForTest).IsFalse();
        Check.That(h.Modal.BackstageOpen).IsFalse();
        Check.That(h.Cursor.Shows).IsEqualTo(0);   // the ring stays hidden under Settings

        h.Modal.SettingsOpen = false;
        h.Coordinator.ShowBackstage();
        h.Coordinator.CloseBackstage();
        Check.That(h.Cursor.Shows).IsEqualTo(1);
    }

    [StaFact]
    public void Calibrate_ClosesBackstageBeforeSendingTheRequest()
    {
        using var h = new Harness();
        h.Coordinator.ShowBackstage();

        var openAtSend = true;
        var backstageFlagAtSend = true;
        h.Messenger.Register<CalibrationRequestedMessage>(this, (_, _) =>
        {
            openAtSend = h.Coordinator.IsOpen;
            backstageFlagAtSend = h.Modal.BackstageOpen;
        });

        h.BackstageVm.ActivateForMouse(BackstageViewModel.CalibrateCardId);

        Check.That(openAtSend).IsFalse();
        Check.That(backstageFlagAtSend).IsFalse();
    }

    [StaFact]
    public void Escape_DismissesAnOpenModalFirst_ThenClosesTheMenu()
    {
        using var h = new Harness();
        h.Coordinator.ShowBackstage();
        h.BackstageVm.ActivateForMouse(BackstageViewModel.QuitCardId);
        Check.That(h.BackstageVm.IsModalOpen).IsTrue();

        h.Escape.Press();
        Check.That(StaTestPump.PumpUntil(() => !h.BackstageVm.IsModalOpen, TimeSpan.FromSeconds(2))).IsTrue();
        Check.That(h.Coordinator.IsOpen).IsTrue();

        h.Escape.Press();
        Check.That(StaTestPump.PumpUntil(() => !h.Coordinator.IsOpen, TimeSpan.FromSeconds(2))).IsTrue();
    }

    [StaFact]
    public void StrandingLedger_ShowAndEsc_NameTheOpenAndCloseSources()
    {
        using var h = new Harness();
        h.Coordinator.ShowBackstage();
        Check.That(h.Lines).Contains("STRAND-E1 backstage_open src=toolbar");

        h.Escape.Press();
        Check.That(StaTestPump.PumpUntil(() => !h.Coordinator.IsOpen, TimeSpan.FromSeconds(2))).IsTrue();
        Check.That(h.Lines).Contains("STRAND-E1 backstage_close src=esc open_ms=0");

        h.Ledger.EndSession();
        Check.That(h.Lines[^1]).Contains("bs_esc=1");
        Check.That(h.Lines[^1]).Contains("backstage_closes=1");
    }

    [StaFact]
    public void StrandingLedger_MouseClickOnTheCloseDisc_NamesTheMouseSource()
    {
        using var h = new Harness();
        h.Coordinator.ShowBackstage();

        h.BackstageVm.ActivateForMouse(BackstageViewModel.CloseTargetId);

        Check.That(h.Coordinator.IsOpen).IsFalse();
        Check.That(h.Lines).Contains("STRAND-E1 backstage_close src=mouse open_ms=0");
    }

    [StaFact]
    public void StrandingLedger_CalibrateCard_NamesTheCardSource()
    {
        using var h = new Harness();
        h.Coordinator.ShowBackstage();

        h.BackstageVm.ActivateForMouse(BackstageViewModel.CalibrateCardId);

        Check.That(h.Lines).Contains("STRAND-E1 backstage_close src=card_calibrate open_ms=0");
    }

    [StaFact]
    public void StrandingLedger_QuitCard_CarriesCardQuitToOnDispose()
    {
        using var h = new Harness();
        // The confirm modal invokes the shutdown action with the menu still open; Quit's close
        // therefore arrives through OnDispose and must carry the card's source.
        h.Coordinator.SetShutdown(h.Coordinator.Dispose);
        h.Coordinator.ShowBackstage();
        h.BackstageVm.ActivateForMouse(BackstageViewModel.QuitCardId);
        Check.That(h.BackstageVm.IsModalOpen).IsTrue();

        h.BackstageVm.ActivateForMouse(BackstageWindow.QuitConfirmChoiceId);

        Check.That(h.Coordinator.IsOpen).IsFalse();
        Check.That(h.Lines).Contains("STRAND-E1 backstage_close src=card_quit open_ms=0");
    }

    [StaFact]
    public void StrandingLedger_RestartCard_CarriesCardRestartToOnDispose()
    {
        using var h = new Harness();
        h.Coordinator.ShowBackstage();
        h.BackstageVm.ActivateForMouse(BackstageViewModel.RestartCardId);
        Check.That(h.BackstageVm.IsModalOpen).IsTrue();

        // No restart coordinator in this harness, so the confirm is a no-op after the carry; the
        // teardown that follows stands in for the successful restart's shutdown.
        h.BackstageVm.ActivateForMouse(BackstageWindow.RestartChoiceId);
        h.Coordinator.Dispose();

        Check.That(h.Lines).Contains("STRAND-E1 backstage_close src=card_restart open_ms=0");
    }

    [StaFact]
    public void StrandingLedger_RestartRefusal_ClearsTheCarriedSource()
    {
        using var h = new Harness();
        h.Coordinator.ShowBackstage();
        h.BackstageVm.ActivateForMouse(BackstageViewModel.RestartCardId);
        h.BackstageVm.ActivateForMouse(BackstageWindow.RestartChoiceId);

        h.Messenger.Send(new RestartUnavailableMessage("refused"));
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
            static () => { }, System.Windows.Threading.DispatcherPriority.Background);

        h.Coordinator.Dispose();
        Check.That(h.Lines).Contains("STRAND-E1 backstage_close src=shutdown open_ms=0");
    }

    [StaFact]
    public void StrandingLedger_AMenuClosedWhileRunning_ClearsTheCarriedExitSource()
    {
        // Backstage review-02 F4: a carried exit source must not survive the menu closing while
        // the App keeps running (the silent in-flight restart drop, a hung handshake, Quit).
        using var h = new Harness();
        h.Coordinator.ShowBackstage();
        h.BackstageVm.ActivateForMouse(BackstageViewModel.RestartCardId);
        h.BackstageVm.ActivateForMouse(BackstageWindow.RestartChoiceId);   // carries card_restart

        // Close the menu by its Close disc (the same target a gaze dwell fires) while running.
        h.BackstageVm.ActivateForMouse(BackstageViewModel.CloseTargetId);
        Check.That(h.Coordinator.IsOpen).IsFalse();

        // Reopen for a later visit, then tear down with the menu on screen: the stale carry from
        // the earlier Restart choice must not label this visit's teardown.
        h.Coordinator.ShowBackstage();
        h.Coordinator.Dispose();

        Check.That(h.Lines).Contains("STRAND-E1 backstage_close src=shutdown open_ms=0");
        Check.That(h.Lines.Any(line =>
            line.Contains("src=card_restart", StringComparison.Ordinal))).IsFalse();
    }

    [StaFact]
    public void StrandingLedger_AutoClose_NamesItsSourceAndSummaryKey()
    {
        // Wave D's Backstage auto-close branch passes this id; a cancelled countdown is not a close
        // and never reaches CloseBackstage, so no line is written for it.
        using var h = new Harness();
        h.Coordinator.ShowBackstage();

        h.Coordinator.CloseBackstage(StrandingLedger.BackstageSources.AutoClose);

        Check.That(h.Lines).Contains("STRAND-E1 backstage_close src=auto_close open_ms=0");
        h.Ledger.EndSession();
        Check.That(h.Lines[^1]).Contains("bs_auto_close=1");
    }

    [StaFact]
    public void StrandingLedger_CompletedUninstall_WritesExactlyOneClose()
    {
        // Backstage review F1: the menu is HIDDEN for the hand-off, so _open stays true; the
        // teardown that follows must not add a second close. Drive the real hide and dispose.
        using var h = new Harness();
        h.Coordinator.ShowBackstage();
        Check.That(h.Coordinator.HideBackstageForUninstallHandoff()).IsTrue();

        h.Coordinator.Dispose();

        Check.That(h.Lines.Count(line =>
            line.StartsWith("STRAND-E1 backstage_open", StringComparison.Ordinal))).IsEqualTo(1);
        Check.That(h.Lines.Count(line =>
            line.StartsWith("STRAND-E1 backstage_close", StringComparison.Ordinal))).IsEqualTo(1);
        Check.That(h.Lines.Single(line =>
            line.StartsWith("STRAND-E1 backstage_close", StringComparison.Ordinal)))
            .Contains("src=handoff");
    }

    [StaFact]
    public void StrandingLedger_AltF4_NamesTheWindowCloseSource()
    {
        using var h = new Harness();
        h.Coordinator.ShowBackstage();

        h.Coordinator.WindowForTest!.Close();

        Check.That(h.Coordinator.IsOpen).IsFalse();
        Check.That(h.Lines).Contains("STRAND-E1 backstage_close src=altf4 open_ms=0");
    }

    [StaFact]
    public void StrandingLedger_Shutdown_NamesTheShutdownSource()
    {
        using var h = new Harness();
        h.Coordinator.ShowBackstage();

        h.Coordinator.Dispose();

        Check.That(h.Lines).Contains("STRAND-E1 backstage_close src=shutdown open_ms=0");
    }

    [StaFact]
    public void StrandingLedger_UninstallHandoff_ClosesAndReopensWithHandoffSources()
    {
        using var h = new Harness();
        h.Coordinator.ShowBackstage();

        Check.That(h.Coordinator.HideBackstageForUninstallHandoff()).IsTrue();
        Check.That(h.Lines).Contains("STRAND-E1 backstage_close src=handoff open_ms=0");

        h.Coordinator.RestoreBackstageAfterUninstallHandoff(UninstallHandoffEnd.NotUninstalled);
        Check.That(h.Lines).Contains("STRAND-E1 backstage_open src=handoff_restore");
    }

    [StaFact]
    public void SetupGateways_AreFreshPerOpen()
    {
        using var h = new Harness();
        var created = 0;
        h.Coordinator.SetSetupGateways(() =>
        {
            created++;
            return new FakeGateways();
        });

        h.Coordinator.ShowBackstage();
        Check.That(created).IsEqualTo(1);
        h.Coordinator.CloseBackstage();

        h.Coordinator.ShowBackstage();
        Check.That(created).IsEqualTo(2);
    }

    private sealed class FakeGateways : ISetupGateways
    {
        public bool Installed => false;
        public bool PreviousAvailable => false;
        public string? PreviousVersion => null;
        public bool PolicyBlocks => false;
        public SetupUpdateOffer? UpdateOffer => null;
        public bool UpdateOfferPending => false;
        public void BeginUpdateOfferProbe(Action whenDone) => whenDone();
        public SetupHandoffStart StartUpdateHandoff(SetupUpdateOffer offer) => SetupHandoffStart.Failed;
        public SetupHandoffStart StartRollbackHandoff() => SetupHandoffStart.Failed;
        public SetupHandoffStart StartUninstallHandoff() => SetupHandoffStart.Failed;
    }

    [StaFact]
    public void PresencePoll_RefreshesTheClock_AndTheOneRefresherStopsOnClose()
    {
        using var h = new Harness();
        h.Coordinator.ShowBackstage();
        Check.That(h.Coordinator.PresenceRefresherRunningForTest).IsTrue();

        var window = h.Coordinator.WindowForTest!;
        var fixedTime = new DateTime(2026, 11, 25, 14, 32, 0);
        window.ClockNow = () => fixedTime;
        h.Coordinator.TickPresenceForTest();
        Check.That(window.ClockTimeForTest).IsEqualTo("14:32");

        h.Coordinator.CloseBackstage();
        Check.That(h.Coordinator.PresenceRefresherRunningForTest).IsFalse();
        var afterClose = window.ClockTimeForTest;
        window.ClockNow = () => fixedTime.AddMinutes(5);
        h.Coordinator.TickPresenceForTest();
        Check.That(window.ClockTimeForTest).IsEqualTo(afterClose);
    }

    [StaFact]
    public void BackstageRequestedMessage_OpensTheMenu_AndCloseMessage_ClosesIt()
    {
        using var h = new Harness();

        h.Messenger.Send(new BackstageRequestedMessage());
        Check.WithCustomMessage("BackstageRequestedMessage no longer reaches the coordinator's open path.")
            .That(StaTestPump.PumpUntil(() => h.Coordinator.IsOpen, TimeSpan.FromSeconds(2))).IsTrue();

        h.Messenger.Send(new CloseBackstageMessage());
        Check.WithCustomMessage("CloseBackstageMessage no longer reaches the coordinator's close path.")
            .That(StaTestPump.PumpUntil(() => !h.Coordinator.IsOpen, TimeSpan.FromSeconds(2))).IsTrue();
    }

    [StaFact]
    public void QuitConfirm_InvokesTheInjectedShutdown()
    {
        using var h = new Harness();
        h.Coordinator.ShowBackstage();

        h.BackstageVm.ActivateForMouse(BackstageViewModel.QuitCardId);
        h.BackstageVm.ActivateForMouse(BackstageWindow.QuitConfirmChoiceId);

        Check.That(h.Shutdowns).ContainsExactly("shutdown");
    }

    [StaFact]
    public void Quit_ShutdownSeesSupervisorRelaunchRequestedFalse()
    {
        // The ticket's acceptance criterion: Quit must leave the supervisor on standby. The real
        // AppRestartCoordinator's flag is read at the shutdown callback; Quit must never have set
        // it (only a restart does).
        using var h = new Harness();
        var restart = new AppRestartCoordinator(
            h.Messenger,
            h.Settings,
            tryReachSupervisor: () => false,
            selfRestart: () => RestartOutcome.Started,
            shutdown: () => { },
            reportInProgress: () => { },
            reportUnavailable: _ => { },
            runInBackground: work => work(),
            postToUi: work => work(),
            supervisorInstalled: () => false,
            bringUp: NoBringUp(h.Settings));
        h.Coordinator.SetRestartCoordinator(restart);

        bool? atShutdown = null;
        h.Coordinator.SetShutdown(() => atShutdown = restart.SupervisorRelaunchRequested);
        h.Coordinator.ShowBackstage();
        h.BackstageVm.ActivateForMouse(BackstageViewModel.QuitCardId);
        h.BackstageVm.ActivateForMouse(BackstageWindow.QuitConfirmChoiceId);

        Check.That(atShutdown).IsNotNull();
        Check.That(atShutdown!.Value).IsFalse();
    }

    private static SupervisorBringUp NoBringUp(EyeCtrlSettings settings) =>
        new(settings,
            enablePublishing: () => { },
            launchSupervisor: () => false,
            persistEnabled: _ => { },
            reconcileRunKey: () => { },
            tryReachSupervisor: () => false);

    [StaFact]
    public void AnUnexpectedWindowClose_ReleasesTheClaims()
    {
        // Alt+F4 / an OS close: the window has already run its own OnClosed, so the coordinator
        // must release the screen claims without touching the closed window again.
        using var h = new Harness();
        h.Coordinator.ShowBackstage();
        Check.That(h.Coordinator.IsOpen).IsTrue();

        h.Coordinator.WindowForTest!.Close();

        Check.That(StaTestPump.PumpUntil(() => !h.Coordinator.IsOpen, TimeSpan.FromSeconds(2))).IsTrue();
        Check.That(h.Modal.BackstageOpen).IsFalse();
        Check.That(h.Cursor.Shows).IsEqualTo(1);
        Check.That(h.Coordinator.IdleTimerRunningForTest).IsFalse();
    }

    [StaFact]
    public void AnOpenThatThrows_UnwindsEveryClaim()
    {
        using var h = new Harness();
        h.Coordinator.CreateWindowForTest = static () => throw new InvalidOperationException("window construction failed");

        h.Coordinator.ShowBackstage();

        Check.That(h.Coordinator.IsOpen).IsFalse();
        Check.That(h.Modal.BackstageOpen).IsFalse();
        Check.That(h.Cursor.Shows).IsEqualTo(1);
    }

    // ── Ticket 08: the exit teardown's window destruction ───────────────────────────────────

    /// <summary>
    /// Regression for the real race, forced deterministically: <c>Application.Shutdown</c> destroys
    /// the overlays and the Backstage window in an order WPF does not promise, and in four of the
    /// owner's five observed exits the cursor ring closed BEFORE
    /// <see cref="BackstageUiCoordinator.OnWindowClosed"/> ran the unwind (30.11 21:50 restart,
    /// 01.12 18:05/18:24/18:25 quits). The one clean exit (30.11 22:12) had the ring still alive.
    /// This test does NOT rely on that timing: it closes the ring first, by construction, then
    /// destroys the menu, for both deliberate exits the owner reaches from the cards.
    /// <para>
    /// The old ring restore called <c>Show()</c> on the closed window; WPF threw
    /// <see cref="InvalidOperationException"/> ("Visibility … after a Window has been closed"), the
    /// dispatcher handler did not mark it handled, and the app terminated silently — taking the
    /// owner's only input device with it. The condition must name the closed window, never catch.
    /// The probe's <see cref="RingShowProbe.Shows"/> is the observable guard firing: 0 means the
    /// restore was skipped, not that a throw happened to be invisible.
    /// </para>
    /// </summary>
    [StaTheory(Timeout = 30000)]
    [InlineData(BackstageViewModel.QuitCardId, BackstageWindow.QuitConfirmChoiceId, "card_quit")]
    [InlineData(BackstageViewModel.RestartCardId, BackstageWindow.RestartChoiceId, "card_restart")]
    public void ExitTeardown_ClosingTheRingBeforeTheMenu_DoesNotShowTheClosedRing(
        string cardId, string choiceId, string expectedSource)
    {
        var ring = InvisibleTestWindow.PrepareRing(new CursorCircleWindow());
        var ringClosed = false;
        var ringShown = false;
        RingShowProbe probe;
        try
        {
            ring.Show();                         // the app-lifetime ring exists
            ringShown = true;
            probe = new RingShowProbe(ring);

            using var h = new Harness(probe);
            h.Coordinator.ShowBackstage();       // hides the ring, as production's open does
            Check.That(ring.IsVisible).IsFalse();

            // The owner's real gesture first: the card carries the exit source and (for Quit)
            // invokes the shutdown. Then the teardown, in the order this test FORCES.
            h.BackstageVm.ActivateForMouse(cardId);
            Check.That(h.BackstageVm.IsModalOpen).IsTrue();
            h.BackstageVm.ActivateForMouse(choiceId);

            ring.Close();                        // the teardown closes the overlay first
            ringClosed = true;

            // ...then BackstageWindow is destroyed. A WPF teardown failure reaches the dispatcher
            // rather than this call, and an unhandled one kills the test host (exactly what it did
            // to the App); capture it here and make it an ordinary bounded test failure.
            var escaped = RunTeardownBounded(
                () => h.Coordinator.WindowForTest!.Close(),
                () => !h.Coordinator.IsOpen);

            Check.WithCustomMessage(
                    escaped is null
                        ? "the exit teardown failed unexpectedly"
                        : $"the exit teardown threw {escaped.GetType().Name}: {escaped}")
                .That(escaped).IsNull();
            Check.That(h.Coordinator.IsOpen).IsFalse();
            Check.That(h.Modal.BackstageOpen).IsFalse();
            Check.WithCustomMessage(
                    "the unwind called Show() on the cursor ring the teardown had already closed")
                .That(probe.Shows).IsEqualTo(0);
            Check.That(h.Lines).Contains($"STRAND-E1 backstage_close src={expectedSource} open_ms=0");
        }
        finally
        {
            if (ringShown && !ringClosed)
                ring.Close();
        }
    }

    /// <summary>
    /// The other interleaving: the ring is still alive when the menu closes (the clean 30.11 22:12
    /// quit). The guard must NOT skip the restore unconditionally — a guard that always skips would
    /// pass the crash test above and silently leave the owner without their cursor ring on every
    /// normal close. This pins the live branch with the real window, not a fake.
    /// </summary>
    [StaFact(Timeout = 30000)]
    public void NormalClose_WithALiveRingWindow_StillRestoresTheRing()
    {
        var ring = InvisibleTestWindow.PrepareRing(new CursorCircleWindow());
        try
        {
            ring.Show();
            var probe = new RingShowProbe(ring);

            using var h = new Harness(probe);
            h.Coordinator.ShowBackstage();
            Check.That(ring.IsVisible).IsFalse();

            var escaped = RunTeardownBounded(
                () => h.Coordinator.WindowForTest!.Close(),
                () => !h.Coordinator.IsOpen && probe.Shows > 0);

            Check.WithCustomMessage(
                    escaped is null
                        ? "the normal close failed unexpectedly"
                        : $"the normal close threw {escaped.GetType().Name}: {escaped}")
                .That(escaped).IsNull();
            Check.That(h.Coordinator.IsOpen).IsFalse();
            Check.WithCustomMessage("a live ring window must still be restored on a normal close")
                .That(probe.Shows).IsEqualTo(1);
            Check.That(ring.IsVisible).IsTrue();
        }
        finally
        {
            if (!ring.IsClosed)
                ring.Close();
        }
    }

    /// <summary>
    /// Runs a window teardown and returns the first exception it produced, whether it surfaced
    /// synchronously or as a dispatcher-unhandled exception (WPF delivers a Closed-handler throw
    /// that way when the close runs inside a dispatcher operation). The handler marks it handled so
    /// an unfixed build fails THIS test instead of killing the shared test host; the pump is bounded
    /// so a wedged teardown fails in seconds instead of holding the machine's test gate.
    /// </summary>
    private static Exception? RunTeardownBounded(Action teardown, Func<bool> completed)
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

    /// <summary>
    /// The other half of Ticket 08: a deliberate Quit or Restart reaches this handler too (the
    /// shutdown destroys the window), and the carried source must label the close. Hardcoding
    /// <c>altf4</c> recorded the owner's 21:50:46 Restart and the 22:12:26 Quit as external closes —
    /// false data in the gaze-UX team's stranding instrument. The end-of-session assertion also
    /// pins the day-summary counter and the session marker, so the instrument's END state is
    /// checked rather than inferred.
    /// </summary>
    [StaTheory(Timeout = 30000)]
    [InlineData(BackstageViewModel.QuitCardId, BackstageWindow.QuitConfirmChoiceId, "card_quit", "bs_card_quit")]
    [InlineData(BackstageViewModel.RestartCardId, BackstageWindow.RestartChoiceId, "card_restart", "bs_card_restart")]
    public void ExitTeardown_ClosingTheMenuRecordsTheCarriedSource_AndTheSummaryCountsIt(
        string cardId, string choiceId, string expectedSource, string summaryKey)
    {
        using var h = new Harness();
        h.Ledger.StartSession();                         // writes the session marker
        var marker = StrandingLedger.SessionMarkerPath(h.LedgerDir);
        Check.That(File.Exists(marker)).IsTrue();

        h.Coordinator.ShowBackstage();
        h.BackstageVm.ActivateForMouse(cardId);
        Check.That(h.BackstageVm.IsModalOpen).IsTrue();
        h.BackstageVm.ActivateForMouse(choiceId);        // carries the source; no coordinator => no exit

        h.Coordinator.WindowForTest!.Close();            // the exit's window destruction

        Check.That(h.Coordinator.IsOpen).IsFalse();
        Check.That(h.Lines).Contains($"STRAND-E1 backstage_close src={expectedSource} open_ms=0");
        Check.WithCustomMessage("a deliberate exit was recorded as an external Alt+F4 close")
            .That(h.Lines.Any(line => line.Contains("src=altf4", StringComparison.Ordinal)))
            .IsFalse();

        h.Ledger.EndSession();                           // the plan's "write stranding summary" step
        Check.That(File.Exists(marker)).IsFalse();
        var summary = h.Lines[^1];
        Check.That(summary).Contains("reason=shutdown");
        Check.That(summary).Contains($"{summaryKey}=1");
        Check.That(summary).Contains("bs_altf4=0");
    }

    /// <summary>
    /// The end state a Backstage quit must leave behind. The crash pre-empted OnExit entirely (the
    /// 01.12 log has `[FTL]` with no `Shutdown` line), so this drives the production exit plan's
    /// two load-bearing steps after the window destruction and asserts their OUTPUT:
    /// <list type="bullet">
    /// <item>`signal shutting down` — the real <see cref="HeartbeatPublisher"/> stamps the final
    /// authenticated payload; with the real (quit-state) <see cref="AppRestartCoordinator"/> the
    /// restart flag must be clear, which is what stands the Supervisor down instead of relaunching
    /// (the supervisor's clean-exit tests cover the receiving side);</item>
    /// <item>`write stranding summary` — the session marker is deleted and the day summary counts
    /// the quit under <c>bs_card_quit</c>, not <c>bs_altf4</c>.</item>
    /// </list>
    /// The window destruction happens BEFORE the signal step, exactly as
    /// <c>Application.Shutdown</c> orders it; that is the ordering the crash interrupted.
    /// </summary>
    [StaFact(Timeout = 30000)]
    public void QuitTeardown_ReachesTheCleanShutdownSignal_AndClearsTheSessionMarker()
    {
        using var h = new Harness();
        using var publisher = new HeartbeatPublisher(
            supervised: false, pipeName: "eyectrl_watch_test_" + Guid.NewGuid().ToString("N"));
        var restart = new AppRestartCoordinator(
            h.Messenger,
            h.Settings,
            tryReachSupervisor: () => false,
            selfRestart: () => RestartOutcome.Started,
            shutdown: () => { },
            reportInProgress: () => { },
            reportUnavailable: _ => { },
            runInBackground: work => work(),
            postToUi: work => work(),
            supervisorInstalled: () => false,
            bringUp: NoBringUp(h.Settings));
        h.Coordinator.SetRestartCoordinator(restart);

        // The summary step lives inside the service-provider branch of the real plan; an empty
        // container is enough — only the two steps named below are run.
        using var services = new ServiceCollection().BuildServiceProvider();
        ShutdownSequence exitPlan = ExitSequencePlan.Create(
            new ShutdownDependencies
            {
                HeartbeatPublisher = publisher,
                RestartCoordinator = restart,
                StrandingLedger = h.Ledger,
                ServiceProvider = services,
            },
            _ => { });
        var signal = exitPlan.Steps.Single(step => step.Name == "signal shutting down");
        var summary = exitPlan.Steps.Single(step => step.Name == "write stranding summary");

        h.Ledger.StartSession();
        var marker = StrandingLedger.SessionMarkerPath(h.LedgerDir);
        Check.That(File.Exists(marker)).IsTrue();

        h.Coordinator.ShowBackstage();
        // The production order: Application.Shutdown destroys the window first, then OnExit runs.
        h.Coordinator.SetShutdown(h.Coordinator.WindowForTest!.Close);

        h.BackstageVm.ActivateForMouse(BackstageViewModel.QuitCardId);
        h.BackstageVm.ActivateForMouse(BackstageWindow.QuitConfirmChoiceId);

        Check.That(StaTestPump.PumpUntil(() => !h.Coordinator.IsOpen, TimeSpan.FromSeconds(2))).IsTrue();
        Check.That(h.Lines).Contains("STRAND-E1 backstage_close src=card_quit open_ms=0");

        signal.Run();
        summary.Run();

        Check.That(File.Exists(marker)).IsFalse();
        var daySummary = h.Lines[^1];
        Check.That(daySummary).Contains("reason=shutdown");
        Check.That(daySummary).Contains("bs_card_quit=1");
        Check.That(daySummary).Contains("bs_altf4=0");

        Check.That(publisher.CurrentPayload).IsNotNull();
        Check.That(publisher.CurrentPayload!.ShuttingDown).IsTrue();
        Check.WithCustomMessage(
                "a Backstage quit must not ask the Supervisor to relaunch; a set restart flag is the crash-relaunch")
            .That(publisher.CurrentPayload.RestartRequested).IsFalse();
    }
}
