namespace EyeCtrl.App.Services;

using System.Windows.Threading;
using EyeCtrl.App.Overlays;
using EyeCtrl.App.Views;
using EyeCtrl.Core.ActionMenu;
using EyeCtrl.Core.Adaptation;
using EyeCtrl.Core.Enums;
using EyeCtrl.Core.Interfaces;
using EyeCtrl.Core.Settings;
using EyeCtrl.Platform.Input;
using EyeCtrl.Platform.Icons;
using EyeCtrl.Platform.Thumbnails;
using EyeCtrl.ViewModels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// Manages the lifecycle of overlay windows in the application.
/// Extracted from App.xaml.cs to improve Single Responsibility Principle compliance.
/// </summary>
public class OverlayManager : IOverlayManager
{
    private readonly ILogger<OverlayManager> _logger;
    private readonly Dispatcher _dispatcher;
    private readonly IAppIconProvider _iconProvider;
    private readonly IWindowThumbnailService? _thumbnailService;
    private readonly IStruggleTelemetrySink? _sink;
    private readonly IDwellDetectorRegistry? _dwellRegistry;
    private readonly Func<IBannerSlot>? _bannerSlot;
    private readonly Func<BlockedInputBannerWindow>? _blockedInputBanner;
    private bool _initialized;

    private CursorCircleWindow _cursorCircle = null!;
    /// <inheritdoc />
    public ICursorCircleOverlay CursorCircle => _cursorCircle;
    private ActivationButtonWindow _activationButton = null!;
    /// <inheritdoc />
    public IActivationButtonOverlay ActivationButton => _activationButton;
    private ManualSelectionOverlayWindow _manualSelectionOverlay = null!;
    /// <inheritdoc />
    public IManualSelectionOverlay ManualSelectionOverlay => _manualSelectionOverlay;
    private ActionMenuWindow _actionMenu = null!;
    /// <inheritdoc />
    public IActionMenuOverlay ActionMenu => _actionMenu;
    private ToolbarWindow _toolbar = null!;
    /// <inheritdoc />
    public IToolbarOverlay Toolbar => _toolbar;
    private PauseIndicatorWindow _pauseIndicator = null!;
    /// <inheritdoc />
    public IPauseIndicatorOverlay PauseIndicator => _pauseIndicator;
    private SummonCueWindow? _summonCue;
    /// <inheritdoc />
    public ISummonCueOverlay SummonCue => (ISummonCueOverlay?)_summonCue ?? NullSummonCue.Instance;
    private KeyboardWindow _keyboard = null!;
    /// <inheritdoc />
    public KeyboardWindow Keyboard => _keyboard;
    private ManualSelectionGazeIndicatorWindow _manualSelectionIndicator = null!;
    /// <inheritdoc />
    public IManualSelectionIndicatorOverlay ManualSelectionIndicator => _manualSelectionIndicator;
    private GlassBackdropWindow _glassBackdrop = null!;
    /// <inheritdoc />
    public IGlassBackdropOverlay GlassBackdrop => _glassBackdrop;
    private CalibrationWindow _calibration = null!;
    /// <inheritdoc />
    public ICalibrationOverlay Calibration => _calibration;
    private TargetHighlightWindow _targetHighlight = null!;
    /// <inheritdoc />
    public ITargetHighlightOverlay TargetHighlight => _targetHighlight;
    /// <summary>
    /// The window itself. This class owns it, so it keeps the concrete type for the things only an
    /// owner does — binding a DataContext, calling <c>SyncButtons</c>, and driving
    /// <c>Window.Show</c>/<c>Window.Hide</c> from the view model's visibility. Consumers get
    /// <see cref="EdgeButtonBar"/> instead.
    /// </summary>
    private EdgeButtonBarWindow _edgeButtonBarWindow = null!;

    /// <inheritdoc />
    public IEdgeButtonBar EdgeButtonBar => _edgeButtonBarWindow;

    private EdgeButtonBarWindow _actionMenuModBarWindow = null!;

    /// <inheritdoc />
    public IEdgeButtonBar ActionMenuModBar => _actionMenuModBarWindow;
    private TrackStatusWindow _trackStatus = null!;
    /// <inheritdoc />
    public ITrackStatusOverlay TrackStatus => _trackStatus;
    private TaskSwitcherWindow _taskSwitcher = null!;
    /// <inheritdoc />
    public ITaskSwitcherOverlay TaskSwitcher => _taskSwitcher;
    private QuickActionsGridWindow _quickActionsGrid = null!;
    /// <inheritdoc />
    public IQuickActionsGridOverlay QuickActionsGrid => _quickActionsGrid;
    private ModesMenuWindow _modesMenu = null!;
    /// <inheritdoc />
    public IModesMenuOverlay ModesMenu => _modesMenu;
    private RepeatCursorWindow _repeatCursor = null!;
    /// <inheritdoc />
    public IRepeatCursorOverlay RepeatCursor => _repeatCursor;

    public OverlayManager(Dispatcher dispatcher, ILogger<OverlayManager> logger, IAppIconProvider iconProvider,
        IStruggleTelemetrySink? sink = null, IDwellDetectorRegistry? dwellRegistry = null,
        Func<IBannerSlot>? bannerSlot = null, Func<BlockedInputBannerWindow>? blockedInputBanner = null,
        IWindowThumbnailService? thumbnailService = null)
    {
        _dispatcher = dispatcher;
        _logger = logger;
        _iconProvider = iconProvider;
        _thumbnailService = thumbnailService;
        _sink = sink;
        _dwellRegistry = dwellRegistry;
        _bannerSlot = bannerSlot;
        _blockedInputBanner = blockedInputBanner;
    }

    /// <summary>
    /// Test seam (C9 F2 fixup-02): a manager over six already-prepared order-critical windows, so
    /// the real <see cref="ReassertOverlayOrder"/> walk is driveable headlessly. It only wires the
    /// fields the repair reads; the production constructor still creates its windows in
    /// <see cref="Initialize"/>.
    /// </summary>
    internal OverlayManager(
        ManualSelectionOverlayWindow manualSelectionOverlay,
        ActionMenuWindow actionMenu,
        EdgeButtonBarWindow actionMenuModBar,
        EdgeButtonBarWindow edgeButtonBar,
        ManualSelectionGazeIndicatorWindow manualSelectionIndicator,
        PauseIndicatorWindow pauseIndicator,
        Func<IBannerSlot>? bannerSlot = null,
        Func<BlockedInputBannerWindow>? blockedInputBanner = null,
        GlassBackdropWindow? glassBackdrop = null)
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _logger = NullLogger<OverlayManager>.Instance;
        _iconProvider = null!;
        _manualSelectionOverlay = manualSelectionOverlay;
        _actionMenu = actionMenu;
        _actionMenuModBarWindow = actionMenuModBar;
        _edgeButtonBarWindow = edgeButtonBar;
        _manualSelectionIndicator = manualSelectionIndicator;
        _pauseIndicator = pauseIndicator;
        _bannerSlot = bannerSlot;
        _blockedInputBanner = blockedInputBanner;
        _glassBackdrop = glassBackdrop!;
        _initialized = true;
    }

    /// <summary>
    /// Builds the calibration overlay with the LIVE dwell settings. Extracted so a test can pin the
    /// hand-off (review 01, MEDIUM 1): the Cancel target's <c>max(1000 ms, toolbar dwell)</c> is
    /// only right while the window holds the settings object the Settings tab edits — a copy, or the
    /// parameterless constructor's defaults, silently caps it at the 1000 ms floor.
    /// </summary>
    internal static CalibrationWindow CreateCalibrationWindow(EyeCtrlSettings settings) =>
        new(settings.Dwell);

    /// <summary>
    /// One bottom-to-top repair step, named so the production order is assertable without painting.
    /// </summary>
    internal readonly record struct OverlayRepairStep(string Name, Action Raise);

    /// <summary>
    /// The production bottom-to-top repair order (C9 F2 fixup-01, pinned by fixup-02): magnifier →
    /// action menu → modifier bar → edge bar → gaze dot → Resume strip → live banner-slot occupant
    /// → blocked-input banner. The backdrop and the ring are deliberately absent: the backdrop must
    /// stay at the bottom of the modal stack, and the ring is hidden whenever it could cover a
    /// surface. <see cref="ReassertOverlayOrder"/> iterates exactly this list.
    /// </summary>
    internal IReadOnlyList<OverlayRepairStep> RepairSteps =>
    [
        new("magnifier", () => RaiseIfVisible(_manualSelectionOverlay)),
        new("actionMenu", () => RaiseIfVisible(_actionMenu)),
        new("modifierBar", () => RaiseIfVisible(_actionMenuModBarWindow)),
        new("edgeBar", () => RaiseIfVisible(_edgeButtonBarWindow)),
        new("gazeDot", () => RaiseIfVisible(_manualSelectionIndicator)),
        new("resumeStrip", () => RaiseIfVisible(_pauseIndicator)),
        new("bannerSlot", () => _bannerSlot?.Invoke().ReassertForOrder()),
        new("blockedBanner", () =>
        {
            if (_blockedInputBanner?.Invoke() is { } banner)
                RaiseIfVisible(banner);
        }),
    ];

    /// <summary>
    /// Re-raises the VISIBLE order-critical overlays, bottom to top, after a band fallback in a
    /// non-ring window (C9 F2 fixup-01). A fallback inserts its window at the top of the band; if
    /// that window is the backdrop it now covers the magnifier/menu (shown after it), and if it is
    /// a note it covers the Resume strip. Raising only the visible windows in this fixed order
    /// restores the designed stacking; the backdrop is deliberately not raised (it must stay at
    /// the bottom of the modal stack).
    /// </summary>
    public void ReassertOverlayOrder()
    {
        if (!_initialized) return;

        foreach (var step in RepairSteps)
            step.Raise();
    }

    private static void RaiseIfVisible(OverlayWindow window)
    {
        if (window.IsVisible)
            window.RaiseToTop();
    }

    /// <summary>
    /// Initializes all overlay windows with their ViewModels and settings.
    /// </summary>
    public void Initialize(OverlayViewModels viewModels, EyeCtrlSettings settings, GazeProviderType providerType)
    {
        _logger.LogDebug("Initializing overlay windows");

        // Create overlay windows
        _cursorCircle = new CursorCircleWindow();
        _activationButton = new ActivationButtonWindow();
        _manualSelectionOverlay = new ManualSelectionOverlayWindow();
        _actionMenu = new ActionMenuWindow();
        _toolbar = new ToolbarWindow();
        _keyboard = new KeyboardWindow(_sink, _dwellRegistry);
        _manualSelectionIndicator = new ManualSelectionGazeIndicatorWindow();
        _glassBackdrop = new GlassBackdropWindow();
        _targetHighlight = new TargetHighlightWindow();
        _edgeButtonBarWindow = new EdgeButtonBarWindow();
        _actionMenuModBarWindow = new EdgeButtonBarWindow();
        _pauseIndicator = new PauseIndicatorWindow();
        _summonCue = new SummonCueWindow();
        _summonCue.SetEdge(settings.Toolbar.DockedEdge);
        // B2a: the strip's Resume target. REQUIRED on OverlayViewModels (B9 M2): a composition
        // root that forgets it no longer compiles, so the strip can never silently lose its disc.
        _pauseIndicator.SetViewModel(viewModels.ResumeStrip);

        // Configure ManualSelection indicator
        _manualSelectionIndicator.Configure(
            settings.ManualSelection.GazeIndicatorOuterDiameter,
            settings.ManualSelection.GazeIndicatorCenterDotDiameter,
            settings.ManualSelection.GazeIndicatorStrokeThickness,
            settings.ManualSelection.GazeIndicatorOpacity,
            settings.ManualSelection.HoldRadiusLogical);

        // Set DataContext for windows that use MVVM binding
        _cursorCircle.DataContext = viewModels.CursorCircle;
        _activationButton.DataContext = viewModels.ActivationButton;
        _manualSelectionOverlay.DataContext = viewModels.ManualSelectionOverlay;
        _actionMenu.DataContext = viewModels.ActionMenu;
        _toolbar.DataContext = viewModels.Toolbar;
        _keyboard.DataContext = viewModels.Keyboard;
        _keyboard.SetViewModel(viewModels.Keyboard);

        _calibration = CreateCalibrationWindow(settings);
        _calibration.SetViewModel(viewModels.Calibration);

        // Set DataContext for TargetHighlight
        _targetHighlight.DataContext = viewModels.TargetHighlight;

        _edgeButtonBarWindow.DataContext = viewModels.EdgeButtonBar;
        viewModels.EdgeButtonBar.ButtonSetChanged += () => _edgeButtonBarWindow.SyncButtons();
        viewModels.EdgeButtonBar.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(EdgeButtonBarViewModel.IsVisible))
            {
                if (viewModels.EdgeButtonBar.IsVisible)
                    _edgeButtonBarWindow.Show();
                else
                    // Window.Hide, NOT a view-model hide: the VM already went invisible and
                    // raised this notification. The window deliberately has no hide of its own
                    // any more — one that cleared the VM would erase the whole ownership claim
                    // stack, which is how a displaced keyboard pair would be stranded.
                    _edgeButtonBarWindow.Hide();
            }
        };

        // The LEFT-edge modifier bar, wired exactly like the right-edge bar above. Owned
        // exclusively by the action menu (OverlayMessageCoordinator's show/hide handlers), so
        // nothing here differs except which view model drives it.
        _actionMenuModBarWindow.DataContext = viewModels.ActionMenuModBar;
        viewModels.ActionMenuModBar.ButtonSetChanged += () => _actionMenuModBarWindow.SyncButtons();
        viewModels.ActionMenuModBar.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(EdgeButtonBarViewModel.IsVisible))
            {
                if (viewModels.ActionMenuModBar.IsVisible)
                    _actionMenuModBarWindow.Show();
                else
                    // Same REQUIRED cast as above: EdgeButtonBarWindow's `public new void Hide()`
                    // clears the view model, which is the change that raised this notification.
                    // Window.Hide is what "the VM went invisible" is supposed to do.
                    ((System.Windows.Window)_actionMenuModBarWindow).Hide();
            }
        };

        // Initialize overlays with their specific APIs
        _cursorCircle.UpdateAppearance(settings.Cursor);
        // includeReset: Adaptation.Enabled — Reset is offered only while adaptation can have
        // learned anything to reset (Task 7, D5/M5). Live Enabled flips re-build the band through
        // SettingsUiCoordinator's AdaptationSettings.PropertyChanged subscription (Task 9);
        // at startup the setting is read once, here.
        _toolbar.Initialize(settings.Toolbar.Size, settings.Dwell.ToolbarButtonDwellMs,
            settings.Adaptation.Enabled);

        // Track status overlay (click-through, top-right). Capability-gated inside the VM.
        _trackStatus = new TrackStatusWindow();
        _trackStatus.PositionTopRight();
        _trackStatus.Configure(viewModels.TrackStatus);

        // Task Switcher overlay (fullscreen, not click-through). Icons resolved by the View; the
        // S4-C live previews are DWM thumbnails registered by the View through Platform's seam.
        _taskSwitcher = new TaskSwitcherWindow();
        _taskSwitcher.Configure(viewModels.TaskSwitcher, _iconProvider, _thumbnailService);

        // Quick Actions grid overlay (fullscreen). Takes only the VM, no icon provider.
        _quickActionsGrid = new QuickActionsGridWindow();
        _quickActionsGrid.Configure(viewModels.QuickActionsGrid);

        // Modes menu panel (small, under the toolbar). Takes the VM + toolbar height for placement.
        // T08 (N2): its icon-only buttons publish the overlays-keyed action names (D11); the live
        // ring's own source is the same seam.
        _modesMenu = new ModesMenuWindow();
        _modesMenu.Labels = RingLabelSource.Overlays;
        _modesMenu.Configure(viewModels.ModesMenu, settings.Toolbar.Size);

        // Contracting locked-mode aiming cursor (bound by the VM coordinator); sized from the
        // user's cursor-circle preference (field round 2: "slightly bigger").
        _repeatCursor = new RepeatCursorWindow();
        _repeatCursor.Configure(settings.Cursor.CircleSize);
        _repeatCursor.DataContext = viewModels.RepeatCursor;

        _logger.LogInformation("Overlay windows initialized successfully");
        _initialized = true;
    }
}
