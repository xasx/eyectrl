namespace EyeCtrl.App;

using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Messaging;
using EyeCtrl.Core.Adaptation;
using EyeCtrl.Core.Calibration;
using EyeCtrl.Core.Diagnostics;
using EyeCtrl.Core.Localization;
using EyeCtrl.Core.Services;
using EyeCtrl.App.Overlays;
using EyeCtrl.App.Services;
using EyeCtrl.App.Startup;
using EyeCtrl.App.Views;
using EyeCtrl.Core;
using EyeCtrl.Core.Enums;
using EyeCtrl.Core.Interfaces;
using EyeCtrl.Core.Input;
using EyeCtrl.Core.Keyboard;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Prediction;
using EyeCtrl.Core.Processing;
using EyeCtrl.Core.Settings;
using EyeCtrl.EyeCare;
using EyeCtrl.Platform.Gaze;
using EyeCtrl.Platform.Input;
using EyeCtrl.ViewModels;
using EyeCtrl.ViewModels.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Microsoft.Extensions.Logging;
using Serilog;

public partial class App : Application
{
    // UI Layout Constants
    private const long MicrosecondsPerMillisecond = MathConstants.MicrosecondsPerMillisecond; // Time conversion factor
    private const int DpiStandardScale = 96; // Standard Windows DPI (100% scaling)

    private ServiceProvider _serviceProvider = null!;
    private TrayIconManager _trayIconManager = null!;
    private EventCoordinator _eventCoordinator = null!;
    private BlockedInputCoordinator? _blockedInput;
    private RestartNoticeHost? _restartNoticeHost;
    // C9 S6f (review 01 M2): the bounded post-startup watch for a late setup-last.json.
    private SetupNoticeWatch? _setupNoticeWatch;
    private LagMarkHost? _lagMarkHost;
    private RingArmLog? _ringArmLog;
    private SingleInstanceGuard? _singleInstance;
    private HeartbeatPublisher? _heartbeatPublisher;
    private SupervisorRequestService? _supervisorRequests;
    private AppRestartCoordinator? _restartCoordinator;
    private DisplayGeometryWatcher? _displayGeometryWatcher;
    private string _appDataDir = null!;
    // Wave D D1: the log-only stranding ledger, resolved right after the container so its session
    // marker exists before the startup pause and the first gaze sample.
    private StrandingLedger? _strandingLedger;
    private DispatcherTimer? _heartbeatTimer;
    // The startup splash's marshalled handle (SplashThreadLauncher.Start), stashed for OnExit's
    // best-effort dispose — the splash thread may outlive a failed startup's catch path.
    private SplashThreadHandle? _splashHandle;

    // Dispatcher-fault budget for the standalone crash policy (see InitializeApp's
    // DispatcherUnhandledException registration). Touched only on the UI thread.
    private readonly RollingFaultBudget _dispatcherFaultBudget = new(10, TimeSpan.FromSeconds(60));

    // Ticket 07: the composition-built presence predicate (delivered-heartbeat freshness). The
    // crash handler calls only this; forcing presence true/false is a composition mutation covered
    // by tests, not untestable glue here. Initialised safe: false means the standalone budget,
    // which is the right regime before the composition has run.
    private Func<bool> _isSupervisorPresent = () => false;

    // WER's no-UI outcome, taken in the constructor before App.xaml's resources load; reported once
    // Serilog is up (InitializeSettingsAndLogging).
    private readonly CrashDialogOutcome _crashDialog;

    /// <summary>
    /// WER's crash dialog off before anything else. The generated <c>Main</c> runs <c>new App()</c>,
    /// then <c>InitializeComponent()</c> (App.xaml, which merges EyeCtrl.Controls'
    /// OverlayStyles.xaml), then <c>Run()</c> — so a missing/broken Controls dll or a XAML parse
    /// error would otherwise throw to the OS fault path before <c>OnStartup</c> could set the flag.
    /// Only the base constructor and the trivial field initializers above run earlier.
    /// </summary>
    public App()
    {
        _crashDialog = CrashDialogPolicy.Disable();
    }

    /// <summary>
    /// When true, the app uses MouseGazeProvider and skips the splash delay.
    /// Activated by launching with --test-mode CLI argument.
    /// </summary>
    public static bool IsTestMode { get; private set; }

    /// <summary>
    /// When true, the app starts in a paused state regardless of the persisted
    /// <c>StartPaused</c> setting. Activated by launching with the --paused CLI
    /// argument — used by the supervisor's paused-retry handoff so a retried
    /// instance is inert without mutating the user's setting.
    /// <para>
    /// <b>One deliberate exception to "inert": C3's startup release.</b> A --paused launch still
    /// sends the single startup button-up when a previous instance left the held-button marker
    /// (that is exactly the launch most likely to follow a kill mid-drag). It runs before the
    /// state machine can enter Paused and before any note window exists, so the sticky
    /// no-synthesized-input-while-paused contract holds — the release is never issued while paused.
    /// </para>
    /// </summary>
    public static bool IsPausedLaunch { get; private set; }

    /// <summary>
    /// The resolved gaze provider type for this run (Auto resolves to the concrete type at startup).
    /// Used to gate eye-tracker-only features (e.g. toolbar auto-hide). Set in OnStartup.
    /// </summary>
    public static GazeProviderType ActiveProviderType { get; private set; }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        IsTestMode = e.Args.Contains("--test-mode", StringComparer.OrdinalIgnoreCase);
        IsPausedLaunch = e.Args.Contains("--paused", StringComparer.OrdinalIgnoreCase);
        var ringArmLaunch = RingArmArgument.Parse(e.Args);
        var isRestartHandoff = e.Args.Contains(RestartHandoff.Argument, StringComparer.OrdinalIgnoreCase);

        // A restart replacement announces itself BEFORE queueing for the mutex: the
        // outgoing instance is waiting for exactly this before it exits, and it still
        // holds the mutex while it waits. Reversing the order deadlocks.
        if (isRestartHandoff)
        {
            RestartHandoff.SignalReady();
        }

        // Single-instance guard: a second instance exits fast. The supervisor's respawn
        // is legitimate, but a stray double-click/race must not launch two instances
        // fighting over the same gaze device, settings file, and dwell pipe.
        // Local\ (not Global\): multi-user/RDP is a non-goal; avoids cross-session collisions.
        //
        // A restart replacement is the one case that must WAIT rather than fail fast: the
        // instance it replaces holds the mutex until the very end of its own OnExit.
        //
        // The mutex is owned by the guard's keeper thread, not this one: CloseHandle does not
        // release ownership, so a hung UI thread could never let a restart child in.
        _singleInstance = new SingleInstanceGuard(LogUnexpectedMutexFailure);
        if (!_singleInstance.TryAcquire(isRestartHandoff ? RestartHandoff.MutexWait : TimeSpan.Zero))
        {
            // Another instance is already running (likely the supervisor's legitimate one),
            // or — for a handoff — the outgoing instance never let go. Either way, exit:
            // one working instance beats two fighting over the gaze device.
            //
            // The documented "already running / no access" outcome is deliberately unlogged:
            // InitializeSettingsAndLogging() has not run yet, so Serilog's static Log is still a
            // SilentLogger. An UNEXPECTED acquisition failure is not silent: the guard hands it to
            // LogUnexpectedMutexFailure, which writes one WRN line straight to the day's log file
            // (the same route the stuck-exit report uses), so there is always a trace.
            //
            // Wave D D1: the refusal itself IS recorded now, without IPC and without changing the
            // exit — one line in a tiny append-only side file. The running instance reports the
            // day's count in its next daily summary.
            StrandingLedger.RecordRefusedSecondLaunch(
                AppBootstrapper.DefaultAppDataDir, DateTime.Now,
                isRestartHandoff ? "restart" : "duplicate");
            // D8: a distinct exit code, so the Supervisor can tell "refused" from "crashed".
            Environment.ExitCode = AppExitCodes.SingleInstanceRefused;
            Shutdown(AppExitCodes.SingleInstanceRefused);
            return;
        }

        SplashThreadHandle? splash = null;
        try
        {
            var (settings, settingsFilePath) = InitializeSettingsAndLogging(e.Args, _crashDialog);

            // ── String table ──
            // After logging exists (the load path logs, never fails) and before the theme and the
            // splash, because everything downstream reads StringTable.Current the moment it is
            // constructed. English is compiled into Core; this activates the persisted selection,
            // with System resolved against the Windows UI culture the process already runs under.
            StringTable.Activate(StartupStringTable.Load(
                settings,
                message => Log.Warning("String table: {Message}", message)));

            // ── Theme ──
            // Before the DI container, because everything downstream — overlays, dwell
            // controls, the settings window — reads Tokens the moment it is constructed.
            // Applies at startup only: a theme change recreates windows rather than
            // re-resolving live (spec §10.6), so the picker is labelled "restart to apply".
            //
            // Theme must be active before ANY window is constructed: OverlayWindow's constructor
            // reads Tokens.FontStandard, and a window built earlier would silently keep the
            // default theme's values. The splash used to be built first — see spec §16.
            ThemeStartup.Apply(settings, Resources);

            // ── Splash screen ──
            // Own STA thread + dispatcher (spec §8): the main thread blocks from here to the end of
            // startup, and only a second dispatcher can animate through that. The handle's methods
            // marshal; a failed or timed-out thread start degrades to a splash-less, logged start
            // (spec §7) — and cancels the splash before it can show.
            if (!IsTestMode)
                splash = SplashThreadLauncher.Start();

            _splashHandle = splash;

            InitializeDpi(splash);

            // ── Build DI container ──
            _serviceProvider = AppBootstrapper.BuildServiceProvider(
                settings, settingsFilePath, Dispatcher, IsTestMode, AppBootstrapper.DefaultAppDataDir);

            // Wave D D1: start the stranding ledger before anything can pause or open Backstage.
            // Its first line reports an unclean previous session (the marker survived a crash).
            _strandingLedger = _serviceProvider.GetRequiredService<StrandingLedger>();
            _strandingLedger.StartSession();

            // ── Resolve services ──
            var settingsService = _serviceProvider.GetRequiredService<SettingsService>();
            var gazeEngine = _serviceProvider.GetRequiredService<GazeEngine>();
            var messenger = _serviceProvider.GetRequiredService<IMessenger>();
            var inputSimulator = _serviceProvider.GetRequiredService<IInputSimulator>();
            var gazeProvider = _serviceProvider.GetRequiredService<IGazeProvider>();

            // C10's one startup token line: what EyeCtrl's own token is, in the same vocabulary R1
            // compares against. A sitting log then answers "why could I not click" at a glance.
            // The template is a contract with Setup's pass rule (AppStartupTokenLog): Serilog
            // renders the bool as lowercase "true" through {Message:lj}, so the reader parses it.
            var selfToken = _serviceProvider.GetRequiredService<IInputIntegrityProbe>().ReadSelf();
            Log.Information(
                AppStartupTokenLog.TokenLineTemplate,
                InputIntegrityRules.IntegrityName(selfToken.IntegrityLevel), selfToken.HasUIAccess,
                selfToken.Elevated, Environment.ProcessPath ?? "unknown");

            // ── Held-button backstop (C3) ──
            // A hard kill mid-drag (the Supervisor's hang-kill, Task Manager, a native crash) runs
            // none of DragCoordinator's release paths and leaves the OS left button down: every
            // later "click" then drags. The drag writes a marker on press and clears it on release;
            // a marker here belongs to a previous instance that never got to. Release it now, and
            // ONLY now: after the single-instance guard (a duplicate that exits immediately must
            // not release the running primary's drag button) and BEFORE the gaze engine starts,
            // before the state machine can enter Paused and before any overlay or note window
            // exists — NoteInputPolicy forbids synthesized input while paused, and this is the one
            // startup SendInput. The same marker instance goes to the drag below, so press/release
            // and this backstop read one file.
            var heldButtonMarker = new FileHeldButtonMarker();
            StartupHeldButtonRelease.Run(
                heldButtonMarker,
                inputSimulator,
                LeftButtonProbe.IsLeftButtonDown,
                line => Log.Information("{HeldButton}", line));

            // Reconcile auto-launch registration with the persisted setting.
            // In supervised mode the supervisor is MEANT to own launch-at-logon via a Scheduled
            // Task, and self-registering as well would double-launch at next logon. But the task
            // does not exist yet (no installer), so handing over unconditionally deleted the Run
            // key and left nothing at all starting the app — see SupervisorLaunchRegistration.
            // Until something demonstrably owns launch, the app keeps its own registration and
            // the single-instance mutex arbitrates any transient double-launch.
            // The reconciler reads supervision.enabled and the registration probe LIVE, so a row
            // toggle later in the session is honoured by a subsequent StartOnBoot change; the
            // policy computation is shared with the supervision composition (see the factory).
            var startupRegistrar = _serviceProvider.GetRequiredService<IStartupRegistrar>();
            var reconcileRunKey = SupervisionComposition.CreateProductionRunKeyReconciler(
                settings, startupRegistrar);

            // D13 fixup #G: skip just the immediate reconcile when settings were unreadable at
            // startup — see SupervisionComposition.ReconcileRunKeyAtStartupUnlessUnreadable.
            SupervisionComposition.ReconcileRunKeyAtStartupUnlessUnreadable(
                settings, reconcileRunKey, line => Log.Error("{RunKeyReconcile}", line));

            // Live-toggle: if StartOnBoot changes (Settings row or Supervisor request), apply immediately.
            SupervisionComposition.ReconcileRunKeyOnStartOnBootChange(settings, reconcileRunKey);

            var activeProviderType = GazeProviderFactory.GetProviderType(gazeProvider);
            ActiveProviderType = activeProviderType;
            // B5: one sentence on the splash when the provider FELL BACK to the mouse (never when
            // the mouse was chosen, never in test mode — where there is no splash anyway).
            if (splash is not null
                && SplashWindow.ShowsNoTrackerSentence(settings.General.GazeProviderType, activeProviderType, IsTestMode))
                splash.ShowNoTrackerSentence();
            var version = System.Reflection.Assembly.GetExecutingAssembly()
                .GetName().Version?.ToString() ?? "unknown";
            Log.Information("Startup: EyeCtrl v{Version}, provider={Provider}, settings={SettingsPath}",
                version, activeProviderType, settingsFilePath);
            var im = gazeEngine.InteractionManager;

            // ── Resolve ViewModels ──
            var (cursorVm, activationVm, manualSelectionVm, actionMenuVm, toolbarVm, keyboardVm,
                 manualSelectionIndicatorVm, backdropVm, calibrationVm, targetHighlightVm, edgeButtonBarVm, actionMenuModBarVm, trackStatusVm, taskSwitcherVm,
                 quickActionsGridVm, modesMenuVm, repeatCursorVm) = ResolveViewModels(settings);

            // ── Ring arm (the ring-arm look build) ──
            // Parsed beside --paused above. NOT a setting: nothing persists, and an ordinary launch —
            // the supervisor's relaunch included, which passes only --paused — runs the hybrid, the
            // owner's pick from the look. Both policies are set here, once, from the launch (the
            // class defaults stay as they are: the App is the composition root); the startup line is
            // ALWAYS written so every log names its arm, and the per-event lines the session scripts
            // parse exist only when --ring-arm was given or the settings file sets
            // diagnostics.logRingEvents (F2: Setup never passes --ring-arm, so a sitting needs the key).
            im.RingPinPolicy = ringArmLaunch.PinPolicy;
            cursorVm.RingHoldPolicy = ringArmLaunch.HoldPolicy;
            if (ringArmLaunch.UnknownValue is { } unknownRingArm)
                Log.Warning("{RingArm}", RingArmLog.UnknownArmLine(unknownRingArm));
            Log.Information("{RingArm}", RingArmLog.StartupLine(ringArmLaunch,
                RingArmLog.LogsEvents(ringArmLaunch, settings.Diagnostics)));
            _ringArmLog = RingArmLog.Create(ringArmLaunch, settings.Diagnostics, im, cursorVm,
                line => Log.Information("{RingEvent}", line));

            // Resolve adapter (triggers Core event subscriptions)
            _ = _serviceProvider.GetRequiredService<GazeEngineAdapter>();

            // Resolve the ctor-subscribing singletons nothing else depends on
            // (ManualSelectionDwellService, DwellTimeRouter, GeometryRouter, DwellCueService):
            // DI singletons are lazy, so they must be eagerly resolved here to subscribe.
            AppBootstrapper.ResolveEagerServices(_serviceProvider);

            // ── Initialize overlay windows via OverlayManager ──
            var overlayManager = _serviceProvider.GetRequiredService<IOverlayManager>();
            // C9 F2: the show-time band verification is meaningless without UIAccess (a topmost
            // insert cannot reach ZBID_UIACCESS), so the cached token bit gates it for the process;
            // the same wire points a non-ring fallback at the manager's order repair. Extracted so
            // both assignments are unit-tested, with the call itself pinned by a source scan.
            OverlayBandStartup.WireOverlayBand(selfToken, overlayManager);
            var viewModels = new OverlayViewModels(cursorVm, activationVm, manualSelectionVm, actionMenuVm, toolbarVm, keyboardVm, manualSelectionIndicatorVm, calibrationVm, targetHighlightVm, edgeButtonBarVm, actionMenuModBarVm, trackStatusVm, taskSwitcherVm,
                quickActionsGridVm, modesMenuVm, repeatCursorVm,
                _serviceProvider.GetRequiredService<ResumeStripViewModel>());
            // Ticket 03: the Backstage menu's VM is app-lifetime (registered with the telemetry sink
            // and dwell registry) and is handed to EventCoordinator through its context.
            var backstageVm = _serviceProvider.GetRequiredService<BackstageViewModel>();
            var (cursorCircle, toolbar) = InitializeOverlays(overlayManager, viewModels, settings, activeProviderType);

            // Stage-2 UI instrument 2, attached only for a measurement session. Without the attach the
            // ring's position path is exactly what it was; with it, the window reads back where it
            // actually landed and reports — it still positions itself the same way.
            // The capability query is the seam: ICursorCircleOverlay deliberately does not carry the
            // instrument, so an overlay that cannot be instrumented is simply not instrumented.
            if (_serviceProvider.GetService<RingQuantizationProbe>() is { } ringProbe
                && cursorCircle is IRingQuantizationInstrument instrumentable)
            {
                instrumentable.AttachQuantizationProbe(ringProbe, settings.Diagnostics);
                Log.Information("UI instruments are ON for this session (opt-in): dispatch latency + ring quantization");
            }

            // Calibration is loaded by CalibrationService's own DI factory, not here. It used to be
            // loaded at this line — some eighty lines after the gaze provider was resolved — and the
            // raw-gaze recorder builds its header from the calibration state when the provider is
            // constructed. So every recording made on a calibrated machine was stamped
            // calibrationActive:false with a null transform, and since replay applies that transform
            // such a recording cannot be replayed as the calibrated session it actually was.
            //
            // Moving the load into the factory removes the ordering question instead of re-answering
            // it in a new place: whoever resolves the service first triggers the load, so no consumer
            // can see it unloaded however this method is later rearranged.

            // ── Event Coordination ──
            // All PropertyChanged and message handlers are now managed by EventCoordinator
            _eventCoordinator = new EventCoordinator();
            var noteManager = _serviceProvider.GetRequiredService<INoteManager>();
            var dragTrailVm = _serviceProvider.GetRequiredService<DragTrailViewModel>();
            var coordinationContext = new EventCoordinationContext(
                cursorVm, activationVm, manualSelectionVm, manualSelectionIndicatorVm, actionMenuVm, toolbarVm, keyboardVm, backdropVm, dragTrailVm,
                overlayManager, gazeEngine, im, messenger, Dispatcher, settingsService, settings, targetHighlightVm, inputSimulator,
                _serviceProvider.GetRequiredService<CalibrationService>(),
                noteManager,
                trackStatusVm,
                taskSwitcherVm,
                _serviceProvider.GetRequiredService<IWindowManager>(),
                quickActionsGridVm,
                _serviceProvider.GetRequiredService<IQuickActionsStore>(),
                _serviceProvider.GetRequiredService<IWindowsAppLauncher>(),
                _serviceProvider.GetRequiredService<IInstalledAppProvider>(),
                modesMenuVm,
                repeatCursorVm,
                _serviceProvider.GetRequiredService<IGlobalEscapeHatch>(),
                _serviceProvider.GetRequiredService<UserDictionaryService>(),
                HeldButtonMarker: heldButtonMarker,
                CursorPositionProbe: _serviceProvider.GetRequiredService<ICursorPositionProbe>(),
                InputIntegrityProbe: _serviceProvider.GetRequiredService<IInputIntegrityProbe>(),
                BackstageVM: backstageVm,
                Ledger: _strandingLedger);
            _eventCoordinator.Initialize(coordinationContext);
            _eventCoordinator.SetSplashHandle(_splashHandle);
            // The Backstage Quit card must shut the App down exactly like the tray's Quit: the
            // injected action is Application.Current.Shutdown, never a second exit path.
            _eventCoordinator.SetShutdownAction(Shutdown);

            // The note gate's occluder sources (P2 D3) — the four production delegates live in
            // NoteOccluderWiring.Wire, so the real wiring is executable from a container test
            // (T2 fixup 02, review-02 B1: the inlined version resolved a service the container
            // does not register, and every gaze sample threw while a note existed).
            NoteOccluderWiring.Wire(noteManager, _serviceProvider, coordinationContext);

            // Hand the toolbar lifecycle coordinator to the preview suspension bridge (Task 10, P8):
            // the preview service suspends auto-hide through it while its panel is up, but the
            // coordinator is EventCoordinator-owned and never in DI, while the preview service must
            // stay lazily resolved (P9). This attach runs strictly before AdaptationActivation can
            // first fire (its Start is below, at gaze-engine start), so the bridge is never empty
            // in production.
            _serviceProvider.GetRequiredService<ToolbarLifecycleBridge>()
                .Attach(_eventCoordinator.ToolbarLifecycle!);

            // Surface a degraded hatch at startup (review PR #142): a failed or policy-blocked
            // hook is otherwise silent, and ESC is the caregiver's gaze-independent exit.
            if (!_serviceProvider.GetRequiredService<IGlobalEscapeHatch>().IsActive)
                Log.Warning("Global escape hatch is NOT active — ESC will not end drag/repeat; the gaze exits remain.");

            // Warm the installed-app cache off the UI thread (the provider walks Shell AppsFolder
            // on its own STA worker; this just triggers the one-time enumeration early).
            System.Threading.Tasks.Task.Run(
                () => _serviceProvider.GetRequiredService<IInstalledAppProvider>().GetInstalledApps());

            var modelRegistry = _serviceProvider.GetRequiredService<ModelRegistryService>();
            var modelDownload = _serviceProvider.GetRequiredService<ModelDownloadService>();
            var modelManagement = _serviceProvider.GetRequiredService<ModelManagementService>();
            _eventCoordinator.SetModelServices(modelRegistry, modelDownload, modelManagement);

            // Load keyboard using EventCoordinator
            _eventCoordinator.LoadKeyboard(overlayManager.Keyboard, settings, inputSimulator, settingsService);

            // ── System tray ──
            bool autoHideActive = ActiveProviderType != Core.Enums.GazeProviderType.Mouse && settings.Toolbar.IsDocked;
            // isAdaptationEnabled: the LOCAL settings — the app mutates that instance in place on
            // every apply, so the delegate reads the live Enabled for the tray item's gate (Task 9).
            _trayIconManager = new TrayIconManager(
                im, Dispatcher, messenger,
                shutdownCallback: () => Shutdown(),
                isAdaptationEnabled: () => settings.Adaptation.Enabled,
                showToolbarCallback: autoHideActive
                    ? () => _eventCoordinator?.ForceShowToolbar()
                    : null);

            // ── Close splash and show persistent overlays (last, after all wiring) ──
            ShowOverlays(splash, cursorCircle, toolbar, settings);

            // C10: the blocked-input surfaces. Constructed here, after the overlays exist and
            // before the gaze engine can produce the first sampler window. The banner is a hidden
            // singleton until a block shows it.
            _blockedInput = new BlockedInputCoordinator(
                _serviceProvider.GetRequiredService<BlockedInputDetector>(),
                _serviceProvider.GetRequiredService<IBlockedInputBanner>(),
                _serviceProvider.GetRequiredService<IEscapeWindowService>(),
                cursorCircle,
                Dispatcher,
                messenger,
                _serviceProvider.GetRequiredService<BlockedInputGate>(),
                _serviceProvider.GetRequiredService<IEyeCareHooks>());

            // ORDER LOAD-BEARING (spec O4): this pause push must stay AFTER ShowOverlays — the
            // startup band show bypasses ToolbarVisibilityAdapter, so on --paused/startPaused
            // launches the strip's show+raise lands here, on top of the already-shown band.
            // Moving this above ShowOverlays hides the strip under the band until the next
            // band transition. The same call also emits the startup provenance line (which
            // source — --paused, general.startPaused, neither — caused the state).
            //
            // Wave D D1: name the ENTRY source before the toggle. The adapter's own Paused
            // observation arrives inside Apply and sees a pause already open, so the ledger keeps
            // this one (startup) instead of recording an unknown.
            if (PauseLaunchProvenance.StartsPaused(IsPausedLaunch, settings.General.StartPaused))
                _strandingLedger.OnPauseEntered(StrandingLedger.PauseSources.Startup);
            PauseLaunchProvenance.Apply(IsPausedLaunch, settings.General.StartPaused, im,
                line => Log.Information("{PauseState}", line));

            gazeEngine.Start();

            // ── Control status (Wave B B1) ──
            // Started AFTER the stream: the model's 3 s lost-gaze clock is seeded here, so a slow
            // splash/boot cannot report tracking lost before the tracker had a chance to deliver.
            // Its changes are posted to this dispatcher and published as
            // ControlStatusChangedMessage; the strip (B2b) and the chime (B3) are separate tickets.
            _serviceProvider.GetRequiredService<ControlStatusService>().Start();

            // ── Display / resolution / DPI change ──
            // Started AFTER ShowOverlays, so the toolbar exists and can be re-measured when the
            // first notification arrives, and after gazeEngine.Start() because the provider is what
            // the new bounds are handed to.
            //
            // Nothing used to listen for this at all: the DPI scale, the provider's screen bounds
            // and the toolbar's screen size + summon rect were captured once here at startup and
            // never refreshed. A dock, undock, resolution change or RDP reconnect then left gaze
            // addressing the wrong pixel space with dwell targets displaced from where they were
            // drawn — and the supervisor could not see it, because a stale-geometry app still
            // delivers frames, so the heartbeat stayed fresh.
            _displayGeometryWatcher = new DisplayGeometryWatcher(
                gazeProvider,
                messenger,
                read: ReadDisplayGeometry,
                postToUi: work => Dispatcher.BeginInvoke(work),
                initial: ReadDisplayGeometry(),
                subscribe: h => SystemEvents.DisplaySettingsChanged += h,
                unsubscribe: h => SystemEvents.DisplaySettingsChanged -= h);
            _displayGeometryWatcher.Start();

            // ── Heartbeat liveness (supervisor watchdog) ──
            // A DispatcherTimer stamps a HeartbeatPayload on the UI thread every ~3s. A bounded
            // async writer sends it over the `eyectrl_watch` named pipe to the supervisor. The
            // Dispatcher NEVER blocks on IPC — Stamp() only refreshes an in-memory slot.
            // lastFrameUtc is fed by every raw gaze sample (valid or invalid), so a wedged poll
            // loop that stops delivering frames is detectable.
            //
            // The TIMER now runs unconditionally; the WRITER is what standalone mode omits
            // (HeartbeatPublisher.EnablePublishing). Stamping with no writer costs one field
            // assignment every 3s — Stamp skips the semaphore Release when not publishing,
            // see below — and it means that if the user starts a supervisor mid-session,
            // heartbeats begin flowing the moment publishing is enabled, with no window in
            // which the supervisor has adopted an app that is not yet stamping.
            _heartbeatPublisher = new HeartbeatPublisher(supervised: settings.Supervision.Enabled);
            gazeEngine.GazeSampled += _ => _heartbeatPublisher.OnGazeSample();
            _heartbeatTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _heartbeatTimer.Tick += (_, _) =>
                _heartbeatPublisher.Stamp(gazeProvider.IsConnected, im.CurrentState == InteractionState.Paused);
            _heartbeatTimer.Start();

            // ── Restart coordination ──
            // After the publisher, because the supervised strategy probes the same pipe.
            // The coordinator refuses to shut down unless a successor has been proven, so
            // a failed restart leaves a running app rather than a dark screen.
            //
            // The whole supervision graph is composed by ONE testable factory
            // (SupervisionComposition): the shared bring-up and the Settings-row toggle, both
            // persisting through the sanctioned App exception (a Supervisor-writer
            // SettingsService, never the App writer — an App-writer Save overlays the on-disk
            // Supervision section and would silently discard the flip), both reconciling the
            // Run key through the same live predicate built above. CreateForProduction binds the
            // static probes (the launcher and the launch-registration question) itself, so this
            // call site cannot pass a wrong answer for them.
            var (bringUp, supervisionToggle, _, isSupervisorPresent) = SupervisionComposition.CreateForProduction(
                settings,
                settingsFilePath,
                startupRegistrar,
                publisher: () => _heartbeatPublisher,
                runInBackground: work => System.Threading.Tasks.Task.Run(work),
                postToUi: work => Dispatcher.Invoke(work));
            // Ticket 07 review F1: the crash handler's presence predicate is the composition's,
            // built from the same publisher as publishing, the probe and the row's connected read.
            _isSupervisorPresent = isSupervisorPresent;

            _restartCoordinator = new AppRestartCoordinator(
                messenger,
                settings,
                tryReachSupervisor: () => _heartbeatPublisher?.TryReachSupervisor() ?? false,
                selfRestart: SelfRestartStrategy.CreateDefault().Begin,
                shutdown: () => Shutdown(),
                reportInProgress: () =>
                {
                    Log.Information("Restart accepted; waiting for a successor.");
                    messenger.Send(new RestartInProgressMessage());
                },
                reportUnavailable: reason =>
                {
                    Log.Warning("Restart refused: {Reason}", reason);
                    messenger.Send(new RestartUnavailableMessage(reason));
                },
                runInBackground: work => System.Threading.Tasks.Task.Run(work),
                postToUi: work => Dispatcher.Invoke(work),
                supervisorInstalled: () => SupervisorLauncher.IsExecutablePresent,
                bringUp: bringUp);

            // The restart notices when no Settings window is open (a Supervisor-initiated language
            // restart): the same text and keys the Settings window shows, in the same target
            // language. The open window shows its own modal, so the notice never appears twice.
            // B4: the card keeps clear of the bottom-centre banner slot's live occupant as well.
            // B6: the card reads the live DwellSettings at every show, so RestartNoticeDwellMs
            // (0 = follow ActivationButtonDwellMs) needs no restart.
            var bannerSlot = _serviceProvider.GetRequiredService<BannerSlot>();
            _restartNoticeHost = new RestartNoticeHost(
                messenger,
                new RestartNoticeWindow(
                    messenger: messenger,
                    // The chrome the activation offer already keeps clear of: the keyboard, a docked
                    // toolbar, an open menu — PLUS the live banner (B4). The card has a dwell button,
                    // so it must never cover a bottom-centre banner either.
                    keepClear: () => RestartNoticePlacement.ToDip(
                        EyeCtrl.App.Services.Coordinators.ActivationChromeZones.CollectFromProduction(coordinationContext)
                            .Concat(bannerSlot.LiveBoundsOrEmpty())),
                    dwellSettings: settings.Dwell),
                isSettingsOpen: () => _eventCoordinator.IsSettingsOpen,
                isProbeOpen: () => _eventCoordinator.IsProbeOpen,
                isGuideOpen: () => _eventCoordinator.IsGuideOpen,
                isBackstageOpen: () => _eventCoordinator.IsBackstageOpen,
                targetLanguage: () => RestartNotices.TargetLanguage(settings.General.UiLanguage),
                postToUi: work => Dispatcher.Invoke(work));
            // D17 (T15 merge): the card is a gaze consumer (its own close-button dwell target), so
            // the preview panel's collision inventory must see it while it shows. The card is
            // App-owned (never in DI), so it reaches the lazily-resolved inventory through the
            // bridge — the ToolbarLifecycleBridge pattern. Attached here, strictly before the first
            // adaptation enable can resolve the inventory; the cast is safe because the window is
            // constructed inside the host statement above. The local resolver (named for the type
            // it returns, so the attach reads exactly like the toolbar bridge's above) still hands
            // over the CONTAINER's singleton — the instance the inventory's rect source resolves;
            // a fresh "new RestartNoticeBridge()" here would attach a bridge nothing ever reads.
            RestartNoticeBridge RestartNoticeBridge() =>
                _serviceProvider.GetRequiredService<RestartNoticeBridge>();
            RestartNoticeBridge()
                .Attach((RestartNoticeWindow)_restartNoticeHost.Presenter);
            // Settings opening over a card that is up takes the card down (its button would otherwise
            // stay live, unseen, underneath).
            _eventCoordinator.SettingsOpenChanged += _restartNoticeHost.OnSettingsOpenChanged;
            // The sub-pixel probe is the second screen-owning surface (SP-8 review 01 F1): its Start
            // hit area overlaps the card's button, so one dwell would close the card AND start the
            // trials. The probe opening takes a card that is up down too.
            _eventCoordinator.ProbeOpenChanged += _restartNoticeHost.OnProbeOpenChanged;
            // The first-run guide is the third: a show during the guide is deferred and replayed
            // once when it closes (the newest wins — Task 11).
            _eventCoordinator.GuideOpenChanged += _restartNoticeHost.OnGuideOpenChanged;
            // The fullscreen Backstage menu is the fourth: it owns the screen, so a card that is up
            // is taken down and no new one shows while it holds — no replay on close, because the
            // Backstage surface shows its own restart notices (tickets 2-3).
            _eventCoordinator.BackstageOpenChanged += _restartNoticeHost.OnBackstageOpenChanged;

            // N2 (fixup-01): a resumed sub-pixel start that fails AFTER the resume — the
            // resume-landing timeout, or a gate that refuses once the queued start runs — used to
            // leave the owner resumed, Settings closed, no probe and only a log line. The card is
            // the App's existing transient notice (the restart/setup card): dismissible by its
            // dwell button, gone by itself after the host's short StartFailedHold, taken down when
            // Settings or a probe opens, and fed gaze only while neither is up. The show goes
            // through the host's ShowProbeStartFailed, so the card is subject to the host's
            // Settings/probe guard like every other notice. A re-pause shows nothing: the owner
            // chose it, the pause strip is the answer. The strings resolve in the RUNNING language
            // (the probe's other strings do too), not the restart flow's target language.
            _eventCoordinator.AttachProbeStartFailedNoticeSink(_restartNoticeHost.ShowProbeStartFailed);

            // C9 S6f: the one-time setup-last notice (rolled back / degraded / failed). It rides
            // the same card as the restart notices — the host's presenter already forwards gaze
            // and takes the card down when Settings or the probe opens — in the same target
            // language, and never twice for the same record time (setup-notice-shown.json, the
            // coordinator's ruling: setup-last.json itself is never touched).
            //
            // Review 01 M2: Setup writes the record at least 20 s AFTER it starts this App, so a
            // single startup read would always miss the session it is for. The watch keeps looking
            // for ~90 s (poll plus file-change acceleration) and shows a newer record exactly once.
            var noticeFiles = SetupNoticeFiles.CreateForProduction();
            _setupNoticeWatch = new SetupNoticeWatch(
                new SetupLastNoticeService(
                    noticeFiles,
                    (key, args) => StringTable.Current.T(
                        RestartNotices.TargetLanguage(settings.General.UiLanguage), key, args),
                    () => RestartNotices.RefusedChoices(
                        RestartNotices.TargetLanguage(settings.General.UiLanguage))[0].Label,
                    (text, closeLabel) => _restartNoticeHost.Presenter.ShowNotice(
                        text, closeLabel, RestartNoticeHost.RefusedHold)),
                TimeSpan.FromSeconds(90),
                TimeSpan.FromSeconds(2),
                schedule: (delay, tick) =>
                {
                    var timer = new DispatcherTimer { Interval = delay };
                    timer.Tick += (_, _) => { timer.Stop(); tick(); };
                    timer.Start();
                },
                now: () => DateTimeOffset.Now,
                fileChange: onChange => WatchSetupLastRecord(noticeFiles.RecordPath, onChange),
                isGuideOpen: () => _eventCoordinator.IsGuideOpen,
                // The watch shows through the presenter directly, so it is the one proactive
                // surface that must gate itself: a setup card pixels-over Backstage would be
                // invisible to dwell for up to 90 s and the owner could not dismiss it by gaze.
                isBackstageOpen: () => _eventCoordinator.IsBackstageOpen);
            // S2-1: when the startup guide is pending, the watch must NOT run its immediate check
            // here. GuideOpen is still false at construction (the guide opens only after the splash
            // exits), so an unseen failed-update record would burn its setup-notice-shown.json
            // marker NOW, and the guide opening seconds later would take the notice down behind
            // its window — shown-then-lost, deterministically on every first run. The start is
            // deferred into the guide-closed handler (OnGuideClosedForStatusCards below, which the
            // raise-failure fallback StatusCardsFallback also runs); the watch's close-time poke
            // then shows the notice. ShouldPrompt embeds the IsTestMode/paused checks, so test-mode
            // and no-guide sessions start here exactly as before.
            if (!SafetySetupStartup.ShouldPrompt(
                    settings.General.SafetySetupDone, IsPausedLaunch, IsTestMode,
                    SettingsService.WasUnreadableAtLoad(settings)))
                _setupNoticeWatch.Start();
            // While the guide or the fullscreen Backstage menu holds the screen the watch neither
            // checks nor expires; its close pokes once (Task 11 / Ticket 03).
            _eventCoordinator.GuideOpenChanged += _setupNoticeWatch.OnGuideOpenChanged;
            _eventCoordinator.BackstageOpenChanged += _setupNoticeWatch.OnBackstageOpenChanged;

            // T0(a) lag mark (spec plans/t0a-lag-mark-button): the temporary dwellable "Lag" button
            // and its LAG MARK line, constructed ONLY when the dispatch probe exists — an ordinary
            // session constructs nothing. No pause condition: the launcher starts the app --paused,
            // and the button must be shown and logged then (the launcher requires the line within
            // 60 s of the instruments-ON line), so the owner can see it before resuming.
            if (_serviceProvider.GetService<DispatchLatencyProbe>() is { } dispatchProbe)
            {
                _lagMarkHost = new LagMarkHost(
                    messenger,
                    new LagMarkWindow(settings.Dwell.ToolbarButtonDwellMs, messenger,
                        keepClear: () => LagMarkChrome.CollectFromProduction(coordinationContext)),
                    dispatchProbe,
                    isInstrumentOn: () => settings.Diagnostics.MeasureUiInstruments,
                    isSettingsOpen: () => _eventCoordinator.IsSettingsOpen,
                    isProbeOpen: () => _eventCoordinator.IsProbeOpen,
                    isGuideOpen: () => _eventCoordinator.IsGuideOpen,
                    isBackstageOpen: () => _eventCoordinator.IsBackstageOpen,
                    now: () => DateTime.Now,
                    postToUi: work => Dispatcher.Invoke(work),
                    log: line => Log.Information("{LagMark}", line));
                // D17 (second merge): the button is a gaze consumer (its own dwell target on the
                // grown hit area, click-through and non-modal over the desktop — the restart
                // card's shape), so the preview panel's collision inventory must see it while it
                // shows. Like the card it is App-owned (never in DI), so it reaches the
                // lazily-resolved inventory through the bridge — attached here, strictly before
                // the first adaptation enable can resolve the inventory. The local resolver
                // (named for the type it returns, the card's exact pattern) hands over the
                // CONTAINER's singleton — the instance the inventory's rect source resolves; the
                // cast is safe because the window is constructed inside the host statement above.
                LagMarkBridge LagMarkBridge() =>
                    _serviceProvider.GetRequiredService<LagMarkBridge>();
                LagMarkBridge()
                    .Attach((LagMarkWindow)_lagMarkHost.Presenter);
                _eventCoordinator.SettingsOpenChanged += _lagMarkHost.OnSettingsOpenChanged;
                // The probe owns the screen while it is up (Task 6, the restart card's seam).
                _eventCoordinator.ProbeOpenChanged += _lagMarkHost.OnProbeOpenChanged;
                // The guide hides the button and brings it back on close (Task 11).
                _eventCoordinator.GuideOpenChanged += _lagMarkHost.OnGuideOpenChanged;
                // The fullscreen Backstage menu hides the button and brings it back on close.
                _eventCoordinator.BackstageOpenChanged += _lagMarkHost.OnBackstageOpenChanged;
                _lagMarkHost.Start();
            }

            // The guide's banner hold (claim 4): live banner hides + re-queues; dequeue pauses.
            // Preempt still bypasses it (caregiver alerts — Task 11's pinned behaviour).
            // BannerSlot's hold is one bool shared by its fullscreen-surface owners, so each close
            // only releases when the OTHER surface is not still up.
            _eventCoordinator.GuideOpenChanged += open =>
            {
                if (open) bannerSlot.Hold();
                else if (!_eventCoordinator.IsBackstageOpen) bannerSlot.Release();
            };

            // Ticket 03's explicit precedence decision: the fullscreen Backstage menu holds the
            // banner slot exactly like the guide, so a queued drift/status banner cannot paint over
            // it. Caregiver alerts are the deliberate exception — BannerSlot.Preempt bypasses the
            // hold, because a safety alert is allowed to interrupt anything.
            _eventCoordinator.BackstageOpenChanged += open =>
            {
                if (open) bannerSlot.Hold();
                else if (!_eventCoordinator.IsGuideOpen) bannerSlot.Release();
            };

            if (!IsTestMode)
            {
                if (SafetySetupStartup.ShouldPrompt(
                        settings.General.SafetySetupDone, IsPausedLaunch, IsTestMode,
                        SettingsService.WasUnreadableAtLoad(settings)))
                {
                    // The status cards start on guide close; the coordinator's raise-failure
                    // unwind invokes the fallback (r3 F6 / r2 F14).
                    void OnGuideClosedForStatusCards(bool open)
                    {
                        if (open) return;
                        _eventCoordinator.GuideOpenChanged -= OnGuideClosedForStatusCards;
                        // The deferred setup-notice watch (S2-1) starts on this same guide-closed
                        // edge — and the raise-failure fallback arrives through this very handler,
                        // so a failed guide raise still starts the watch.
                        _setupNoticeWatch?.Start();
                        _serviceProvider.GetRequiredService<StatusCardPresenter>().Start();
                    }
                    _eventCoordinator.GuideOpenChanged += OnGuideClosedForStatusCards;
                    _eventCoordinator.StatusCardsFallback = () => OnGuideClosedForStatusCards(false);
                }
                else
                {
                    _serviceProvider.GetRequiredService<StatusCardPresenter>().Start();
                }
            }

            // Hand the coordinator to the settings window's owner so the restart button
            // can ask whether to offer the supervisor (Task 13 Step 6), and the supervision
            // toggle so the General tab can drive it.
            _eventCoordinator.SetRestartCoordinator(_restartCoordinator);
            _eventCoordinator.SetSupervisionToggle(supervisionToggle);

            // C9 S6f, retargeted by Ticket 04: the Backstage install row's update/rollback/uninstall
            // gateways. A FACTORY yields a fresh instance per Backstage visit, so the offer and the
            // policy are re-probed on every visit (review 01 M1). The exit flow signals the clean
            // shutdown EXPLICITLY with restartRequested: false and then shuts the App — the
            // Supervisor must go idle (never relaunch: Setup's own windows take over), and a dormant
            // RestartCoordinator keeps OnExit's final stamp false too.
            var setupExitFlow = new SetupExitFlow(
                restartRequested => _heartbeatPublisher?.SignalShuttingDown(restartRequested),
                Shutdown);
            _eventCoordinator.SetSetupGateways(() => SetupGateways.CreateForProduction(
                setupExitFlow,
                warn: line => Log.Warning("{SetupGateways}", line)));

            // Ticket 07: after a reboot nothing else starts the Supervisor (no installer task
            // exists), yet enabled=true arms the kill-for-respawn crash policy. Run the write-free
            // ensure now — non-blocking, and through the toggle's latch so the row shows progress
            // and a concurrent retry dwell cannot start a second launch. No persist, no Run-key.
            supervisionToggle.RequestEnsure();

            // One-time safety setup, answered by gaze: opens Settings on the first-run chain while
            // it has never been answered to the end. Skipped on a Supervisor recovery relaunch
            // (--paused) and in --test-mode; the decision and the send are SafetySetupStartup's.
            // Sent only now, after the supervision toggle has been handed to the settings window's
            // owner and the startup ensure is queued, so opening the window cannot depend on the
            // dispatcher's BeginInvoke ordering (A2 review L2).
            SafetySetupStartup.MaybeRequest(
                settings.General.SafetySetupDone, IsPausedLaunch, IsTestMode, messenger,
                SettingsService.WasUnreadableAtLoad(settings));

            // External dwell pipe server (cooperating-app control activation).
            _serviceProvider.GetRequiredService<ExternalDwellService>().Start();

            // Supervisor → App request channel: the Supervisor asks, the App saves (single writer).
            _supervisorRequests = new SupervisorRequestService(
                new SupervisorRequestHandler(
                    settings, settingsService.Save,
                    _serviceProvider.GetRequiredService<ILogger<SupervisorRequestHandler>>(),
                    // A live SetUiLanguage restarts through the same coordinator as the App's own
                    // language row, after its acknowledgement is out (hook (b)).
                    isRestartInProgress: () => _restartCoordinator?.IsRestartInProgress ?? false,
                    requestRestart: () => _restartCoordinator?.HandleRestart(startSupervisor: false)).Handle,
                runOnUi: work => Dispatcher.InvokeAsync(work).Task,
                _serviceProvider.GetRequiredService<ILogger<SupervisorRequestService>>());
            _supervisorRequests.Start();

            // Eye-care break reminder: subscribe to raw gaze samples for scheduler + fatigue monitor.
            // Resolving IEyeCareService constructs the singleton and its EyeCareHooks,
            // which registers for GazeCursorMovedMessage to feed gaze into overlays.
            // Subscription lives for the process lifetime (eyeCare + gazeEngine are app-lifetime
            // singletons), so no explicit unsubscribe is needed.
            //
            // ORDERING: this subscription must stay AHEAD of the GazeQualityBridge one at the end of
            // this method. Handlers run in registration order, and the bridge asks eye care whether
            // its fatigue score is fresh *for the sample being handled* — an answer that is only yes
            // once this handler has stamped it. Registered the other way round, every reading is
            // stale and adaptation silently sees a fatigue score of 0 forever.
            var eyeCare = _serviceProvider.GetRequiredService<IEyeCareService>();
            gazeEngine.GazeSampled += sample =>
            {
                // canInterrupt only in FreeLook — never surface a break over the action menu,
                // keyboard, manual-selection overlay, first-run guide or the fullscreen Backstage
                // menu (the break is held until FreeLook and no screen-owning surface is up).
                eyeCare.OnGazeSample(
                    sample,
                    isPaused: im.CurrentState == InteractionState.Paused,
                    canInterrupt: im.CurrentState == InteractionState.FreeLook
                                  && !_eventCoordinator.IsGuideOpen
                                  && !_eventCoordinator.IsBackstageOpen);
            };

            // The password-field detector (system-wide UIA focus hook) runs for the whole session, NOT with
            // adaptation: the keyboard's E1 log mutes per-key lines through it in every app's password
            // field. It used to start only with the adaptation runtime, so with adaptation off (the
            // default, and the owner's setting) no password typing was ever muted (owner decision 12.11).
            // Stopped by the explicit exit step in OnExit.
            _serviceProvider.GetRequiredService<ISensitiveContextDetector>().Start();

            // Struggle-detection adaptation. AdaptationActivation starts and stops the whole runtime —
            // coordinator tick timer, the cue / drift-notice / log / caregiver-alert subscribers (resolving the cue service is
            // what constructs its overlay HWND) — on the AdaptationSettings.Enabled edge. Since the setting is
            // off by default, none of that exists until the user opts in, and it is torn back down when they
            // opt out.
            // §7.4 persisted learned offsets — only read when the feature is on (§9.1 disabled = current
            // cost); a mid-session first enable then starts learned at zero, conservatively.
            if (settings.Adaptation.Enabled)
                _serviceProvider.GetRequiredService<AdaptationLearner>().Load();
            _serviceProvider.GetRequiredService<AdaptationActivation>().Start(gazeEngine);

            // The manual escape (§8.6) is NOT gated on Enabled: it is one messenger registration with no
            // runtime cost, and the reset path should be reachable rather than conditional.
            _serviceProvider.GetRequiredService<AdaptationResetHandler>().Start();

            // Gaze-quality telemetry. The bridge substitutes 0 for a stale fatigue score, so a
            // faulting eye-care handler degrades to the documented "disabled" value rather than
            // freezing its last reading into adaptation.
            //
            // ORDERING: must stay AFTER the eye-care subscription above, which is what makes the
            // score fresh for this sample. Moving this line earlier does not fail loudly — it just
            // reports 0 fatigue for the rest of the process. See the note at that subscription.
            var gazeQuality = _serviceProvider.GetRequiredService<GazeQualityBridge>();
            gazeEngine.GazeSampled += gazeQuality.OnGazeSample;
        }
        catch (Exception ex)
        {
            splash?.Close();
            Log.Fatal(ex, "Failed to start EyeCtrl");
            // Shutdown BEFORE showing any dialog: OnExit releases the single-instance mutex, and a
            // blocking MessageBox shown first held the mutex for as long as nobody clicked OK —
            // for a gaze-only user that turned one failed boot into "no relaunch can succeed
            // until a caregiver arrives". The dispatcher drains while the box's native message
            // pump runs, so OnExit completes under the dialog. OnExit also flushes the log.
            Shutdown();
            // The box itself auto-dismisses: nobody present may be able to click OK, and an
            // unattended retry loop (Run key, caregiver script) must be able to make progress.
            // Title and message are resolved once (T06): the title is the auto-dismiss's exact
            // lookup key, and a second resolution could hand FindWindowW a different string.
            var startupError = StartupErrorText.Resolve(ex.Message);
            DismissMessageBoxAfter(startupError.Title, TimeSpan.FromSeconds(20));
            MessageBox.Show(
                startupError.Message,
                startupError.Title,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// A SendInput drag button-down is OS-global state that outlives the process: dying with the
    /// button held leaves the successor in FreeLook, where the user's gaze becomes a drag they
    /// cannot stop. Best-effort and exception-free — callers are fatal-exception paths with
    /// nothing left to protect.
    /// </summary>
    private void ReleaseHeldDragButtonForFatalExit()
    {
        try { _eventCoordinator?.ReleaseHeldDragButtonForFatalExit(); }
        catch { /* the process is dying anyway */ }
    }

    /// <summary>Finds a top-level window by exact title and posts WM_CLOSE to it after
    /// <paramref name="delay"/> — the auto-dismiss for the startup-error box. Best-effort: a box
    /// that stays up no longer holds anything (shutdown already ran).</summary>
    private static async void DismissMessageBoxAfter(string title, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay).ConfigureAwait(false);
            var hwnd = FindWindowW(null, title);
            if (hwnd != IntPtr.Zero)
                PostMessageW(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // Ignore: worst case the box stays until clicked.
        }
    }

    /// <summary>C9 S6f (review 01 M2): a FileSystemWatcher over setup-last.json accelerates the
    /// notice watch's poll, marshalled to the dispatcher; a watcher that cannot start leaves the
    /// poll alone. Returns null when no watcher was created.</summary>
    private IDisposable? WatchSetupLastRecord(string recordPath, Action onChange)
    {
        try
        {
            var watcher = new FileSystemWatcher(
                Path.GetDirectoryName(recordPath)!, Path.GetFileName(recordPath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName
                    | NotifyFilters.CreationTime,
            };
            void Raise(object? sender, FileSystemEventArgs e) =>
                Dispatcher.BeginInvoke(new Action(onChange));
            watcher.Changed += Raise;
            watcher.Created += Raise;
            watcher.Renamed += (sender, e) => Dispatcher.BeginInvoke(new Action(onChange));
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "setup-last watch could not start; the poll alone covers the notice window");
            return null;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr FindWindowW(string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // C3: a Windows logoff/shutdown is an INTENTIONAL exit, not a crash. Signal the supervisor's
        // authenticated clean-shutdown (shuttingDown:true) BEFORE the session ends so it does not
        // treat the logoff as a crash and fight it with a relaunch. Do NOT cancel the session.
        // (Spec lines 128, 235, 426: OnSessionEnding also sends shuttingDown:true.)
        Log.Information("Session ending (reason={Reason}); signalling clean shutdown to supervisor.", e.ReasonSessionEnding);
        _heartbeatPublisher?.SignalShuttingDown();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Information("Shutdown");

        // F1/F2 (18.11 exit hang): every step is named in the log and the first step starts a 15 s
        // watchdog, so a step that never returns is reported and the process ends instead of holding
        // the single-instance mutex for hours. The step order is unchanged (mutex release last).
        var sequence = ExitSequencePlan.Create(
            new ShutdownDependencies
            {
                SplashHandle = _splashHandle,
                HeartbeatPublisher = _heartbeatPublisher,
                RestartCoordinator = _restartCoordinator,
                HeartbeatTimer = _heartbeatTimer,
                SetupNoticeWatch = _setupNoticeWatch,
                SupervisorRequests = _supervisorRequests,
                DisplayGeometryWatcher = _displayGeometryWatcher,
                TrayIconManager = _trayIconManager,
                LagMarkHost = _lagMarkHost,
                RingArmLog = _ringArmLog,
                BlockedInput = _blockedInput,
                EventCoordinator = _eventCoordinator,
                ServiceProvider = _serviceProvider,
                SingleInstance = _singleInstance,
                StrandingLedger = _strandingLedger,
            },
            terminate: step => ExitStuckReport.Terminate(
                LogsDirectory,
                step,
                // The keeper owns the mutex, so this releases it even while this (UI) thread is
                // the one stuck; bounded by ReleaseWait inside the guard, and the FailFast still
                // runs whatever the outcome.
                _singleInstance is { } singleInstance
                    ? () => singleInstance.Release(SingleInstanceGuard.ReleaseWait)
                    : null));

        try
        {
            sequence.Run();
        }
        finally
        {
            Log.CloseAndFlush();
            base.OnExit(e);
        }
    }

    /// <summary>
    /// The directory <see cref="LoggingInitializer"/> writes to. Read by the stuck-exit report, which
    /// cannot use Serilog (it may already be closed); recomputed rather than stored because the
    /// duplicate-instance path exits before <see cref="_appDataDir"/> is set.
    /// </summary>
    private string LogsDirectory
    {
        get
        {
            string appDataDir = string.IsNullOrEmpty(_appDataDir)
                ? AppBootstrapper.DefaultAppDataDir
                : _appDataDir;
            return Path.Combine(appDataDir, "logs");
        }
    }

    /// <summary>
    /// The guard's unexpected-acquisition-failure sink: one WRN line straight into the day's log
    /// file. It cannot use Serilog — this runs before <see cref="InitializeSettingsAndLogging"/>,
    /// so the static logger is a SilentLogger — and the duplicate-instance exit must leave a trace.
    /// Never throws: a broken disk must not change the exit.
    /// </summary>
    private void LogUnexpectedMutexFailure(Exception exception)
    {
        try
        {
            ExitStuckReport.AppendStartupFailure(LogsDirectory, exception);
        }
        catch
        {
            // Best effort: the silent duplicate-instance exit is still the safe outcome.
        }
    }

    private (CursorCircleViewModel CursorVm,
             ActivationButtonViewModel ActivationVm,
             ManualSelectionOverlayViewModel ManualSelectionVm,
             ActionMenuViewModel ActionMenuVm,
             ToolbarViewModel ToolbarVm,
             KeyboardViewModel KeyboardVm,
             ManualSelectionGazeIndicatorViewModel ManualSelectionIndicatorVm,
             GlassBackdropViewModel BackdropVm,
             CalibrationViewModel CalibrationVm,
             TargetHighlightOverlayViewModel TargetHighlightVm,
             EdgeButtonBarViewModel EdgeButtonBarVm,
             EdgeButtonBarViewModel ActionMenuModBarVm,
             TrackStatusViewModel TrackStatusVm,
             TaskSwitcherViewModel TaskSwitcherVm,
             QuickActionsGridViewModel QuickActionsGridVm,
             ModesMenuViewModel ModesMenuVm,
             RepeatCursorViewModel RepeatCursorVm) ResolveViewModels(EyeCtrlSettings settings)
    {
        var vms = AppBootstrapper.ResolveViewModels(_serviceProvider, settings);
        var backdropVm = _serviceProvider.GetRequiredService<GlassBackdropViewModel>();
        return (vms.CursorCircle, vms.ActivationButton, vms.ManualSelectionOverlay, vms.ActionMenu,
                vms.Toolbar, vms.Keyboard, vms.ManualSelectionIndicator, backdropVm,
                vms.Calibration, vms.TargetHighlight, vms.EdgeButtonBar, vms.ActionMenuModBar, vms.TrackStatus, vms.TaskSwitcher,
                vms.QuickActionsGrid, vms.ModesMenu, vms.RepeatCursor);
    }

    private (ICursorCircleOverlay CursorCircle, IToolbarOverlay Toolbar) InitializeOverlays(
        IOverlayManager overlayManager,
        OverlayViewModels viewModels,
        EyeCtrlSettings settings,
        GazeProviderType providerType)
    {
        overlayManager.Initialize(viewModels, settings, providerType);
        return (overlayManager.CursorCircle, overlayManager.Toolbar);
    }

    private static void ShowOverlays(
        SplashThreadHandle? splash,
        ICursorCircleOverlay cursorCircle,
        IToolbarOverlay toolbar,
        EyeCtrlSettings settings)
    {
        splash?.BeginExit();      // the exit choreography runs on the splash thread (spec §7)
        cursorCircle.Show();
        toolbar.Show();
        toolbar.SetMode(settings.Toolbar.IsDocked, settings.Toolbar.DockedEdge);
        toolbar.SetSelectionModeState(settings.SelectionMode);
        toolbar.BindToViewModel();
    }

    /// <summary>
    /// Reads the display's current addressable space: primary screen bounds in physical pixels and
    /// the logical-to-physical scale.
    /// </summary>
    /// <remarks>
    /// Uses the Win32 system DPI rather than a window's composition target, because this is called
    /// after a display change when no splash exists and the toolbar's own source may be mid-move.
    /// <c>SystemParameters</c> reports logical (DIP) units and WPF invalidates its cache on the
    /// display-change message, so multiplying by the freshly-read scale yields physical pixels —
    /// the same derivation <c>AppBootstrapper</c> uses to size the provider at startup.
    /// </remarks>
    private static DisplayGeometry ReadDisplayGeometry()
    {
        var scale = GetDpiForSystem() / (double)DpiStandardScale;
        return new DisplayGeometry(
            SystemParameters.PrimaryScreenWidth * scale,
            SystemParameters.PrimaryScreenHeight * scale,
            scale,
            scale);
    }

    /// <summary>
    /// Initializes <see cref="DpiHelper"/> from the splash thread's reported composition target,
    /// waiting at most 500 ms; on timeout (or without a splash) it falls back to the Win32 system
    /// DPI — the same values the test-mode path used. ONLY this main-thread method writes
    /// DpiHelper; a splash report arriving after the timeout is discarded (r3 #2).
    /// </summary>
    private static void InitializeDpi(SplashThreadHandle? splash)
    {
        if (splash is not null && splash.TryGetDpiScale(500, out var scaleX, out var scaleY))
        {
            DpiHelper.Initialize(scaleX, scaleY);
        }
        else
        {
            var dpi = GetDpiForSystem();
            var scale = dpi / (double)DpiStandardScale;
            DpiHelper.Initialize(scale, scale);
        }
    }

    /// <summary>
    /// Resolves the app data directory (stored in <see cref="_appDataDir"/>), loads settings
    /// while migrating newly-introduced defaults, applies the <c>--ui-language</c> flag,
    /// initializes Serilog, and registers the global (AppDomain + dispatcher) exception handlers.
    /// </summary>
    /// <param name="args">The process arguments; <c>--ui-language</c> is read from them.</param>
    /// <param name="crashDialog">
    /// The WER outcome taken in the App constructor, before App.xaml loads; it is logged here
    /// because the static Serilog logger is a SilentLogger until the line below.
    /// </param>
    private (EyeCtrlSettings Settings, string SettingsFilePath) InitializeSettingsAndLogging(
        string[] args, CrashDialogOutcome crashDialog)
    {
        // The one profile resolver — never a raw OS folder here. A dev build (Debug, or an exe
        // outside the installed location) gets %APPDATA%\EyeCtrl.Dev; only the installed build,
        // or a build explicitly started with --real-profile, touches the real profile.
        var profile = ProfileLocation.Current;
        _appDataDir = profile.Directory;
        var settingsFilePath = Path.Combine(_appDataDir, "settings.json");
        var tempSettingsService = new SettingsService(settingsFilePath, SettingsWriter.App);

        var logsDir = Path.Combine(_appDataDir, "logs");
        LoggingInitializer.Initialize(logsDir);

        // The WER line, now that the logger is up (the flag was set in OnStartup, before the guard).
        crashDialog.Report(
            line => Log.Information("{CrashDialog}", line),
            line => Log.Warning("{CrashDialog}", line));

        // The profile line comes before anything reads or writes the profile (the settings load
        // below is the first read): the mode decision is on record before any data access. It is
        // also why this block sits above the load — a dev run must be identifiable in the log
        // even if the load then crashes.
        Log.Information(
            "Profile: {Mode} dir={Dir} reason={Reason}",
            profile.ModeToken, _appDataDir, profile.Reason);

        var settings = tempSettingsService.Load();

        // D13 fixup #C: tempSettingsService has no ILogger<SettingsService> (it is constructed
        // above, before LoggingInitializer.Initialize runs), so Load()'s own LogError call was a
        // no-op whenever this actually happened — the one line install support greps for after
        // the first start of the next install. Logging is up by now; do it here instead.
        if (SettingsService.WasUnreadableAtLoad(settings))
        {
            Log.Error(SettingsService.UnreadableAtLoadCause(settings),
                "Settings unreadable at start ({FilePath}); loading defaults that will NOT be persisted.",
                settingsFilePath);
        }

        // Migrate settings for newly-introduced features. Once-only: the action list is
        // user-editable in Settings since 2026-08-17, so re-adding defaults every startup
        // would undo a removal the user made there.
        settings.ActionMenu.EnsureDefaultsOnce();
        // Same once-only pattern, same reason: the primary four are user-editable in Settings, so
        // a per-startup migration would re-promote an action the user demoted on every launch.
        settings.ActionMenu.MigratePrimaryOnce();
        settings.ActionMenu.EnsureKeyboardActionOnce();
        // Same once-only pattern: a persisted old-default toolbar size (80) would override the
        // new 120 (mis-dwell fix) forever without this bump.
        settings.Toolbar.MigrateSizeOnce();
        // Same once-only pattern: any persisted radius (the user's file holds 90, from a paused session)
        // would override the ticket-3 default of 75 forever without this bump. Runs after the settings
        // file has been validated, so the 10–200 guard is untouched and legal legacy values load first.
        settings.Dwell.MigrateFixationRadiusOnce();

        // ── --ui-language ──
        // A persisting setter: the choice is saved through this method's App writer, then the
        // string table below loads from the mutated settings, so the launch the flag arrives on
        // already shows the requested language. Deliberately HERE, inside the method OnStartup
        // calls only after the single-instance guard: a duplicate that loses the mutex exits
        // before this point and therefore never writes (T04). Logging must already exist, or an
        // ignored value's warning would be discarded. Never throws; a failed save is a log line.
        if (UiLanguageArgument.Apply(
                args, settings, () => tempSettingsService.Save(settings)) is { } uiLanguageOutcome)
        {
            Log.Information("--ui-language: {Outcome}", uiLanguageOutcome);
        }

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            ReleaseHeldDragButtonForFatalExit();
            Log.Fatal(args.ExceptionObject as Exception, "Unhandled exception (terminating={IsTerminating})",
                args.IsTerminating);
            Log.CloseAndFlush();
        };

        // Crash policy, two regimes:
        // - Supervision enabled AND a Supervisor is actually present (recently DELIVERED
        //   heartbeats, ticket 07): a UI-thread fault deliberately kills the process so the
        //   supervisor's respawn owns recovery, rather than the app limping on in a corrupt state.
        // - Standalone (supervision off, or enabled with nobody answering after a reboot/Supervisor
        //   exit): nothing respawns this process. A crash strands a gaze-only user until a caregiver
        //   arrives, so the policy is log-and-continue under a budget (RollingFaultBudget: 10
        //   faults / 60s) — a hard-looping UI, and dying (relaunchable) beats an app that wedges
        //   input invisibly. The presence predicate is built by the composition (F1) and assigned
        //   there; until then the field's safe default (false) keeps the standalone budget. This
        //   handler only calls it.
        // In BOTH death cases the held drag button is released first — a SendInput button-down
        // outlives the process.
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception, "Unhandled dispatcher exception");
            if (!DispatcherCrashPolicy.ShouldKeepRunning(
                    settings.Supervision.Enabled, _isSupervisorPresent(), _dispatcherFaultBudget))
            {
                ReleaseHeldDragButtonForFatalExit();
                return; // deliberately unhandled: the process dies
            }
            args.Handled = true;
        };

        // Safety net for fire-and-forget async work (notably the heartbeat writer
        // added by the supervisor integration): an unobserved task fault must not
        // crash the process. Log it, then mark observed to suppress the
        // UnobservedTaskException-to-process-crash escalation.
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Unobserved task exception (observed set to true to prevent crash)");
            args.SetObserved();
        };

        return (settings, settingsFilePath);
    }
}
