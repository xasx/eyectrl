namespace EyeCtrl.App.Overlays;

using EyeCtrl.App.Services;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using EyeCtrl.Controls;
using EyeCtrl.Core;
using EyeCtrl.Core.Adaptation;
using EyeCtrl.Core.Keyboard;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Prediction;
using EyeCtrl.Core.Processing;
using EyeCtrl.Core.Services;
using EyeCtrl.Core.Settings;
using EyeCtrl.Controls.Theme;
using EyeCtrl.ViewModels;
using Serilog;

public partial class KeyboardWindow : OverlayWindow
{
    private const double BaseKeySize = 70;
    // The window chrome around the key grid: Padding="8" and BorderThickness="3" per side
    // (KeyboardWindow.xaml:12-13). F21's fit cap subtracts it from the work area's width; the
    // fit theory in ShippedLayoutFilesTests restates the same 22 DIP.
    private const double WindowChromeWidthDip = 2 * (8 + 3);

    // F17 (owner's option A, 22.11): the bar shows at most FOUR suggestions instead of five,
    // each 1.6 key-heights tall with 1.6x the label size. The stored setting's ceiling stays 5
    // — the owner's settings.json holds maxSuggestions: 5, and narrowing that guard would make
    // the loader reject the file and revert EVERY setting to defaults. The renderer clamps
    // instead; the settings slider keeps its 1-5 range (see KeyboardPageSource).
    private const int MaxRenderedSuggestionSlots = 4;
    private const double SuggestionScale = 1.6;

    private static Color KeyColorNormal => Tokens.SurfaceKey;
    private static Color KeyColorSpecial => Tokens.SurfaceKeyModifier;
    private static Color KeyColorSwitch => Tokens.SurfaceKeySwitch;
    // Active modifier (e.g. held Shift) takes the 5th key-surface step (SurfaceKeyActive),
    // a brighter blue than the resting switch keys and distinct from every ramp step (gate 8)
    // and from the cyan Accent reserved for dwell-in-progress.
    private static Color KeyColorModifierActive => Tokens.SurfaceKeyActive;
    private static Color PredictionBarColor => Tokens.SurfacePrediction;

    // Cached frozen brushes for prediction foreground colors (performance optimization)
    private static Brush ForegroundExactPrefix => Tokens.BrushTextPrimary;
    private static Brush ForegroundFuzzyMatch => Tokens.BrushTextSecondary;
    private static Brush ForegroundNextWord => Tokens.BrushAccentSuccess;
    private static Brush ForegroundPhrase => Tokens.BrushAccentWarning;
    private static Brush ForegroundSentenceCompletion => Tokens.BrushAccent;
    private static Brush ForegroundLMSuggestion => Tokens.BrushTextPrimary;

    private readonly DwellDetector _predictionDwellDetector;
    // Per-slot leave-before-re-arm: a slot that just fired is held out of dwell (and so shows no
    // progress) until the gaze has been continuously outside its live cell for 120 ms. Without it
    // the after-pick re-render puts a new suggestion under the resting gaze and one long look
    // picks one word per cooldown cycle. Since F8 it also carries the slot's long look: a second
    // dwell of KeyboardLongLook.RepeatDwellUs on the latched slot re-picks whatever word it shows.
    private readonly PredictionBarRearmLatch _predictionRearm = new();
    // One delegate for every sample: excludes latched slots from the detector's nearest-target
    // selection, so they accumulate nothing while latched and start from 0 after the latch clears.
    // A latched slot's long-look fill is painted from the latch instead (OnPredictionProgress never
    // sees it).
    private readonly Func<DwellTarget, bool> _predictionTargetFilter;
    // Wave D F18: one fired-step helper per surface, because a bar re-render discards only the
    // slots' outlines and a grid rebuild discards only the keys'. Each steps at most one target
    // for FiredFlash.DurationMs, and the step is a thickness write on that target's existing
    // DwellOutlineOverlay — never a new visual.
    private readonly FiredStep _keyFiredStep;
    private readonly FiredStep _predictionFiredStep;
    private readonly Dictionary<string, (Border Container, TextBlock? Label)> _keyVisuals = new();
    // One mutable brush per key, installed as its Container.Background and mutated in place by
    // ResetKeyVisual/UpdateModifierVisuals on a STATE change (modifier active/inactive).
    // Dwell progress no longer touches it — that is _keyOutlines — so the surface a key's label
    // sits on holds still for the whole dwell.
    private readonly Dictionary<string, SolidColorBrush> _keyBrushes = new();
    // Dwell feedback is an accent outline thickening inward from each key's edge, NOT a wash
    // over the key's fill. The wash collapsed a normal key's label from 10.42:1 to 1.08:1 at
    // full dwell (Midnight; 1.18 Ember, 1.25 Contrast) — see DwellOutlineOverlay for why no
    // choice of wash target repairs that on a dark key with a light label.
    private readonly Dictionary<string, DwellOutlineOverlay> _keyOutlines = new();
    private readonly Dictionary<string, KeyDefinition> _keyDefinitions = new();
    private readonly Dictionary<string, PhysicalPoint> _keyScreenPositions = new();
    // Each key's visible box in physical pixels, beside its centre: box-first targeting
    // (KeyTargeting.PickKey). Filled and cleared together with _keyScreenPositions.
    private readonly Dictionary<string, PhysicalRect> _keyScreenBoxes = new();
    private readonly List<DwellOutlineOverlay?> _predictionOutlines = new();
    // The slot indices whose outline this sample loop painted a long-look fill into. A slot that
    // leaves the latch must be cleared even though the detector never reported it (review 01 F1).
    private readonly HashSet<int> _longLookPainted = new();
    // The list the bar RENDERED, one entry per slot. A null entry is an empty slot: the quiet
    // placeholder at the END of the bar, and — while a next-word answer is in flight — slot 0,
    // which is reserved for the language model. OnPredictionDwelled resolves its index against
    // this, never against a fresh GetSuggestionsWithContext() call: that call re-polls the LM
    // (TryGetResults consumes on read) and re-sorts on merge, so a re-fetch at activation both
    // risks inserting a word that was never on screen and consumes the LM output before the
    // render that follows can show it — the render call is what triggers the inference, so the
    // dwell window is exactly the race window. Do not "simplify" this back to a re-fetch.
    private List<PredictionResult?> _renderedPredictions = new();

    // Slot 0 is held for the LM's next word, and the answer has not landed yet. Filled only while
    // slot 0 is still empty, no slot has dwell progress in flight, and the boundary is the same
    // one the request was issued for (the VM answers all three). A render always re-decides it.
    private bool _nextWordReserved;

    private KeyboardViewModel? _viewModel;
    private EmojiGridManager? _emojiManager;
    private KeyboardSoundService? _soundService;
    private EyeCtrlSettings? _settings;
    private readonly IStruggleTelemetrySink? _sink;
    private readonly IDwellDetectorRegistry? _dwellRegistry;

    private KeyboardLayout? _layout;
    private double _keySize;
    // The widest key row, in DIP. The prediction bar is exactly this wide, divided into
    // MaxSuggestions equal slots, so no suggestion can ever resize the keyboard.
    private double _keyGridWidth;
    private int _predictionDwellMs;
    // F24: the completion look (DwellSettings.KeyboardCompletionDwellMs). 0 = no separate
    // completion time, so a completion uses _predictionDwellMs — the pre-F24 behaviour and what
    // a test that does not pass the new LoadLayout argument gets. The base actually used is
    // max(completion, prediction), so a completion is never quicker than a next-word suggestion;
    // see DwellSettings.KeyboardCompletionDwellMs for why. The value is read when a slot target
    // is (re)registered, and every render clears the targets, so the dwell follows the bar's
    // prefix state from the next geometry pass (the F24 state-switch rule).
    private int _completionDwellMs;
    private string _screenEdge = "bottom";
    // Toolbar occupancy for the yield (spec B3 #6): when the toolbar is on screen at this
    // keyboard's edge, RepositionOnScreen shifts the window by its extent toward center.
    private bool _toolbarOccupied;
    private string _toolbarEdge = "none";
    private double _toolbarExtentDip;
    // Which slots have a registered dwell target right now. Per-slot (not one all-or-nothing
    // latch) so a slot that was empty at render time - the reserved slot 0 - can gain its target
    // later without re-adding (and resetting) every other slot's geometry.
    private readonly HashSet<int> _registeredPredictionSlots = new();
    // The prediction loading hint's two halves: a full-bar Border (sized to the cells'
    // footprint in UpdatePredictions) and its centered text. NEVER a dwell target, never in
    // _renderedPredictions, never a pred_ target — the hint is chrome, not a suggestion, so
    // E1's empty= stays truthful while it shows.
    private readonly Border _predictionLoadingHint;
    private readonly TextBlock _predictionLoadingHintText;
    // Forwarded by KeyboardCoordinator from PredictionStackFactory.BuildInFlightChanged.
    private bool _predictionBuildInFlight;
    private string? _previousNearestKeyId;
    // C1: the window has been positioned for the CURRENT visibility session. Cleared by
    // PlaceForShow, so the show path's explicit placement is the session's first placement and
    // a re-show takes the un-yielded position. See Place.
    private bool _placed;
    // F1: the yield currently applied in this placement session. A resize re-anchors the docked
    // edge but must keep it; a Yield may only grow its magnitude while open. Only an UnYield
    // applies a SMALLER current yield — and only after the gaze-off gate below has opened.
    private double _appliedYieldDip;
    // C1's one opening (owner decision 24.10): the keyboard may return toward its docked edge
    // once the toolbar that forced the yield has gone, but only after the gaze has been off the
    // WHOLE window long enough. Fed per real sample by UpdateGaze.
    private readonly KeyboardUnYieldGate _unYieldGate = new();

    // E1 (content-free per-key logging) window-side facts. The recorder's clock, so the lines the
    // view-model writes and these share one timebase. None of it is read by behaviour.
    private long _lastMoveMs = long.MinValue;      // last time the window's position actually changed
    private long _barRenderedMs = long.MinValue;   // when the bar's current render happened
    private long _lastSampleTimestampUs;           // the gaze sample being processed (a pick's clock)
    private readonly long[] _slotDwellStartMs = new long[MaxRenderedSuggestionSlots];  // start of each slot's CURRENT dwell run
    private readonly long[] _slotLastRunStartMs = new long[MaxRenderedSuggestionSlots]; // start of each slot's most recent finished run
    private int _slotsVisitedMask;                 // slots whose dwell began at least once since render

    /// <summary>
    /// The geometry the gaze-off un-yield reads: the work area and size its placement runs with,
    /// the window's WHOLE on-screen rect in physical px, and the physical px per DIP the DIP yield
    /// converts with (2.0 at 200 % DPI).
    /// </summary>
    internal readonly record struct UnYieldGeometry(
        Rect WorkArea, double WidthDip, double HeightDip, PhysicalRect WindowRect, double PixelsPerDip);

    /// <summary>
    /// Test seam for the gaze-off un-yield's READS ONLY. A probe's Window is never shown: it has no
    /// presentation source (its own <c>PointToScreen</c> throws, so <see cref="TryGetScreenRect"/>
    /// returns false) and its <c>ActualWidth</c>/<c>ActualHeight</c> stay 0 (so the placement would
    /// bail). Production leaves this null and reads the live geometry; a wiring test supplies the
    /// arrangement it cannot give the unshown Window. The move itself is shared: both paths end in
    /// the same <see cref="Place"/> call, so the seam replaces no behaviour (review 01 F3).
    /// </summary>
    internal UnYieldGeometry? UnYieldProbeGeometry { get; set; }

    public KeyboardWindow(IStruggleTelemetrySink? sink = null, IDwellDetectorRegistry? dwellRegistry = null)
    {
        InitializeComponent();
        Array.Fill(_slotDwellStartMs, long.MinValue);
        Array.Fill(_slotLastRunStartMs, long.MinValue);
        _sink = sink;
        _dwellRegistry = dwellRegistry;
        _predictionDwellDetector = new DwellDetector(cooldownMs: 0,
            context: DwellContext.KeyboardPrediction, sink: sink);
        _predictionTargetFilter = target => !_predictionRearm.IsLatched(target.Id);
        // F18: the fired step is C1's DispatcherTimer at Render, created once on the UI thread.
        _keyFiredStep = new FiredStep(Dispatcher);
        _predictionFiredStep = new FiredStep(Dispatcher);
        // F1: a resize re-anchors the docked edge (a grown function layout must not run off the
        // work area). See Place/Keep.
        SizeChanged += (_, _) => RepositionOnScreen(KeyboardMove.Keep);
        // A DPI/display change moves the window (Windows applies a new suggested rect). There is
        // no non-moving response, so arm the same suppression: nothing dwells until the gaze
        // travels about half a key from where the move caught it.
        DpiChanged += (_, _) => _viewModel?.ArmDwellSuppressionForMove();
        _predictionDwellDetector.TargetActivated += OnPredictionDwelled;
        _predictionDwellDetector.TargetProgress += OnPredictionProgress;
        // Hiding or re-showing the keyboard is a session change: no slot may stay dead across it.
        IsVisibleChanged += (_, _) => ResetPredictionRearm();
        // F18: a hide ends the fired step at once, so the keyboard comes back at rest (the ring's
        // C1 rule). Nothing is queued for the re-show.
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) EndFiredSteps();
        };
        // Prediction dwell times come from KeyboardPredictionDwellMs, so the validated span is the
        // keyboard guard family.
        _dwellRegistry?.Register(this, DwellRoutingRegistration.ForDetector(
            _predictionDwellDetector, DwellContext.KeyboardPrediction,
            AdaptationDwellRanges.KeyboardMinDwellMs, AdaptationDwellRanges.KeyboardMaxDwellMs));

        // The loading hint, docked exactly where the prediction bar sits (the bar is collapsed
        // while the hint owns the row, so only one of the two is ever visible).
        _predictionLoadingHintText = new TextBlock
        {
            Foreground = Tokens.BrushTextSecondary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            // Safety only — the fit test proves the German fits the smallest bar; trimming
            // would engage only for an untested language or a future longer string.
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _predictionLoadingHint = new Border
        {
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            CornerRadius = Tokens.StandardCornerRadius,
            Background = new SolidColorBrush(PredictionBarColor),
            Child = _predictionLoadingHintText
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(
            _predictionLoadingHintText, "Keyboard_PredictionsLoadingHint");
        DockPanel.SetDock(_predictionLoadingHint, Dock.Top);
        RootDock.Children.Insert(0, _predictionLoadingHint);
    }

    // ── F18: the fired step, per surface (test seams) ──

    /// <summary>True while a fired key's outline is stepped.</summary>
    internal bool IsKeyFiredStepLit => _keyFiredStep.IsLit;

    /// <summary>The stepped key outline, or null at rest (identifies WHICH key took the step).</summary>
    internal DwellOutlineOverlay? KeyFiredStepOutline => _keyFiredStep.LitOutline;

    /// <summary>True while a picked suggestion slot's outline is stepped.</summary>
    internal bool IsPredictionFiredStepLit => _predictionFiredStep.IsLit;

    /// <summary>The stepped slot outline, or null at rest.</summary>
    internal DwellOutlineOverlay? PredictionFiredStepOutline => _predictionFiredStep.LitOutline;

    /// <summary>The key step's scheduled length (the interval pin).</summary>
    internal TimeSpan KeyFiredStepInterval => _keyFiredStep.Interval;

    /// <summary>The key step's end timer (tests read its priority).</summary>
    internal DispatcherTimer KeyFiredStepTimer => _keyFiredStep.Timer;

    /// <summary>Ends the key step now: what the timer's tick does (a pumpless test cannot tick it).</summary>
    internal void EndKeyFiredStep() => _keyFiredStep.End();

    /// <summary>Ends the slot step now: the same test seam for the bar's surface.</summary>
    internal void EndPredictionFiredStep() => _predictionFiredStep.End();

    /// <summary>
    /// Ends BOTH steps: the hide rule (a hidden keyboard comes back at rest). Also the one body a
    /// mode change can use where it hides a whole surface without rebuilding it.
    /// </summary>
    private void EndFiredSteps()
    {
        _keyFiredStep.End();
        _predictionFiredStep.End();
    }

    public event Action<int>? SkinToneChanged;

    /// <summary>
    /// The note-targeting state (P1 D6, owner decision on review-02 F3): an accent FRAME around
    /// the keyboard — the same colour as a note's Edit border — instead of a floating label. The
    /// frame border is always present with a constant thickness and a transparent brush, so only
    /// the brush changes here and SizeToContent can never see a difference: no resize, no keys
    /// moving under a gaze about to type. The window's UIA HelpText says the same thing in plain
    /// text (coordinator-approved key), set and cleared alongside the brush.
    /// </summary>
    private void UpdateNoteTargetingFrame()
    {
        bool targeting = _viewModel?.IsTargetingNote == true;
        KeyboardChrome.BorderBrush = targeting ? Tokens.BrushAccent : Brushes.Transparent;
        System.Windows.Automation.AutomationProperties.SetHelpText(
            this,
            targeting
                ? EyeCtrl.Core.Localization.StringTable.Current.T("overlays.keyboard.noteTargetingHelpText")
                : string.Empty);
    }

    public void SetViewModel(KeyboardViewModel viewModel)
    {
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.KeyDwellCompleted -= OnKeyDwellCompleted;
        }

        _viewModel = viewModel;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.KeyDwellCompleted += OnKeyDwellCompleted;
        _viewModel.E1Geometry = GetE1Geometry;
        _viewModel.E1LetterBox = GetE1LetterBox;
        UpdateNoteTargetingFrame();

        // Re-entry replaces the emoji manager (see the _viewModel guard above): unregister the old
        // one first, or its registry entry would outlive it holding a strong reference to a dead
        // category-tab detector.
        if (_emojiManager != null)
            _dwellRegistry?.Unregister(_emojiManager);

        _emojiManager = new EmojiGridManager(
            KeyRows,
            CategoryBar,
            RegisterKeyVisual,
            () => _keySize,
            ClearKeyState,
            _sink,
            _dwellRegistry);
        // The flag reaction in OnViewModelPropertyChanged owns the exit, so the ABC key and a hide
        // (which resets the flag) flow through the same path. Calling ExitEmojiMode() here as well
        // would rebuild the text grid twice.
        _emojiManager.ExitRequested += () => _viewModel.IsEmojiMode = false;
        _emojiManager.SkinToneChanged += tone => SkinToneChanged?.Invoke(tone);
    }

    /// <summary>
    /// Clears every prediction-bar latch. The single body both the hide/re-show subscription and
    /// the layout reload go through, so the tested reload path covers the clear itself.
    /// </summary>
    private void ResetPredictionRearm()
    {
        _predictionRearm.Clear();
        // The cleared latches cannot repaint their outlines, so drop the fills they left behind
        // through the same loop that clears a slot leaving the latch (review 01 F1): a hide/re-show
        // or a layout reload must not keep a half-drawn long look on the bar.
        PaintLongLookProgress();
    }

    /// <summary>
    /// Loads a layout and rebuilds the key grid. F21: when <paramref name="workAreaWidthDip"/> is
    /// supplied, the effective key size is capped so the widest row of ANY page fits the work
    /// area minus the window chrome (see <see cref="KeyboardFitCap"/>).
    /// </summary>
    /// <param name="workAreaWidthDip">
    /// F21's runtime fit cap input: the work area's width in DIP (production passes
    /// <c>SystemParameters.WorkArea.Width</c>). When the requested key size makes any page wider
    /// than this minus the window chrome, the effective key size is reduced for the WHOLE layout
    /// (never per page — a page-dependent size would move the keys at a page switch, D13). Null
    /// leaves the requested size untouched; tests use that to measure fixed geometry.
    /// </param>
    /// <param name="completionDwellMs">
    /// F24: the completion look (<c>DwellSettings.KeyboardCompletionDwellMs</c>). 0 keeps the
    /// pre-F24 behaviour — a completion uses <paramref name="predictionDwellMs"/> — which is what
    /// the tests that predate the distinction pass by omitting it.
    /// </param>
    public void LoadLayout(KeyboardLayout layout, double keySizeMultiplier, int keyDwellMs, int predictionDwellMs, int cooldownMs,
        double? workAreaWidthDip = null, int completionDwellMs = 0)
    {
        _layout = layout;
        _keySize = BaseKeySize * keySizeMultiplier;
        if (workAreaWidthDip is { } availableWidth)
        {
            var fitted = KeyboardFitCap.EffectiveKeySizeDip(layout, _keySize, availableWidth - WindowChromeWidthDip);
            if (fitted < _keySize)
            {
                Log.Information(
                    "Keyboard fit cap: key size {RequestedDip:0.#} -> {EffectiveDip:0.#} DIP for a {WorkAreaDip:0.#} DIP work area",
                    _keySize, fitted, availableWidth);
                _keySize = fitted;
            }
        }
        _predictionDwellMs = predictionDwellMs;
        _completionDwellMs = completionDwellMs;
        ResetPredictionRearm();

        _predictionDwellDetector.SetCooldown(cooldownMs);

        _viewModel?.SetLayout(layout);
        _viewModel?.Configure(keyDwellMs, cooldownMs);

        _emojiManager?.SetKeyDwellMs(keyDwellMs);
        _emojiManager?.SetCooldown(cooldownMs);

        RebuildKeys();
    }

    public void SetOrchestrator(PredictionOrchestrator? orchestrator) => _viewModel?.SetOrchestrator(orchestrator);

    /// <summary>
    /// The prediction stack's build-in-flight state, forwarded by KeyboardCoordinator from
    /// <see cref="PredictionStackFactory.BuildInFlightChanged"/>. A transition re-renders the
    /// bar ONLY when the hint's visibility actually moves (review 01 F2): with a stack
    /// already serving — every later rebuild — the hint can neither show nor hide, and a
    /// re-render would clear the dwell targets, re-query the LM and reset E1's render clock
    /// for nothing. The first build's start and its swap's end are the only transitions that
    /// render.
    /// </summary>
    public void SetPredictionBuildInFlight(bool inFlight)
    {
        if (_predictionBuildInFlight == inFlight) return;
        var hintShown = _predictionLoadingHint.Visibility == Visibility.Visible;
        _predictionBuildInFlight = inFlight;
        if (hintShown != ShouldShowPredictionLoadingHint())
            UpdatePredictions();
    }

    public void SetScreenEdge(string edge)
    {
        // F3: a settings reload calls this with the unchanged edge. Treating that as a Flip
        // would move (and un-yield) an open keyboard, so only an actual edge change is a Flip;
        // otherwise this is an ordinary docked-edge re-anchor.
        var move = MoveForEdgeChange(_screenEdge, edge);
        _screenEdge = edge;
        RepositionOnScreen(move);
    }

    /// <summary>F3: only a real edge change is a Flip; a settings reload re-sends the same edge
    /// (canonically "Bottom"/"Top", so the comparison is case-insensitive).</summary>
    internal static KeyboardMove MoveForEdgeChange(string? current, string? next) =>
        string.Equals(current, next, StringComparison.OrdinalIgnoreCase)
            ? KeyboardMove.Keep
            : KeyboardMove.Flip;

    /// <summary>
    /// Sets the toolbar occupancy the yield consumes (spec B3 #6). Extent is the toolbar
    /// window's ActualHeight in DIP — both windows position in DIP via PlaceAtEdge; do NOT
    /// pass the coordinator's cached physical-px rect.
    /// <para>
    /// C1 (as amended 24.10): an appearing toolbar may move the keyboard away once; a hiding one
    /// does not move it back HERE — the gaze-off gate (<see cref="KeyboardMove.UnYield"/>) does
    /// that, and only after the gaze has been continuously off the window. On show this also
    /// performs the session's first placement (ApplyInitialToolbarOccupancy runs right after
    /// Show()).
    /// </para>
    /// </summary>
    public void SetToolbarOccupancy(bool occupied, string edge, double extentDip)
    {
        SetToolbarOccupancyState(occupied, edge, extentDip);
        // A yield is one-way on this path: only a non-zero offset moves the keyboard away from
        // the toolbar, so the auto-hide cannot jump it back under a resting gaze. The un-yield
        // runs from UpdateGaze's gaze-off gate instead.
        RepositionOnScreen(KeyboardMove.Yield);
    }

    /// <summary>
    /// The state half of <see cref="SetToolbarOccupancy"/>, without placing (R2-4): the show
    /// path refreshes the occupancy BEFORE its first placement, because a toolbar hide still
    /// queued at show time leaves a stale "occupied" that would yield the whole session.
    /// </summary>
    internal void SetToolbarOccupancyState(bool occupied, string edge, double extentDip)
    {
        _toolbarOccupied = occupied;
        _toolbarEdge = occupied ? edge : "none";
        _toolbarExtentDip = extentDip;
    }

    public void SetEmojiData(string emojiJsonPath, string recentEmojiPath)
    {
        _emojiManager?.SetEmojiData(emojiJsonPath, recentEmojiPath);
    }

    public void SetSoundService(KeyboardSoundService svc) => _soundService = svc;

    /// <summary>
    /// F5: the coordinator forwards the REAL show/hide transitions (the same transition decision
    /// E1's shown/hidden lines use) so the click counters' window and the audio-diagnostics
    /// baseline open and close with the keyboard. Pure state — no UI, safe headless.
    /// </summary>
    internal void NotifyClickSoundShown() => _soundService?.OnKeyboardShown();
    internal void NotifyClickSoundHidden() => _soundService?.OnKeyboardHidden();
    public void SetSettings(EyeCtrlSettings settings)
    {
        _settings = settings;
        // Visibility and the slot count are settings, so an applied change re-lays out the bar
        // (a deliberate action; typing never changes either).
        UpdatePredictions();
    }
    public void SetSkinTone(int skinTone) => _emojiManager?.SetSkinTone(skinTone);

    private void RepositionOnScreen(KeyboardMove move)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        // One read: the yield clamp and the placement must be measured against the SAME
        // work-area snapshot, not two reads of a property that can change mid-call.
        Place(SystemParameters.WorkArea, ActualWidth, ActualHeight, move);
    }

    /// <summary>
    /// The show path's placement (F2). <c>KeyboardCoordinator.SetKeyboardVisible(true)</c> calls
    /// it right after <c>Show()</c>, when the window has a real size. A show starts a new
    /// placement session: the window takes the docked position plus the CURRENT toolbar yield, so
    /// a re-show is always an un-yield (the other one is the gaze-off gate while open). The reset
    /// is load-bearing — without it a re-show would keep the previous session's (possibly yielded)
    /// position. The gate reset goes with it: the new session starts with no off-run.
    /// </summary>
    /// <param name="armLandingGuard">True only for a real hidden→visible transition: the gaze may
    /// already be resting where a key is about to appear, and that landing must not type it (the
    /// one look, one key fix). A repeated show request while the keyboard is up passes false — a
    /// re-arm would turn a dwell in progress into a dead key under the gaze.</param>
    internal void PlaceForShow(bool armLandingGuard)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        PlaceForShow(SystemParameters.WorkArea, ActualWidth, ActualHeight, armLandingGuard);
    }

    /// <summary>The testable core of <see cref="PlaceForShow(bool)"/>: same session reset, explicit
    /// geometry (no display needed).</summary>
    internal void PlaceForShow(Rect workArea, double widthDip, double heightDip,
        bool armLandingGuard = false)
    {
        _placed = false;
        _appliedYieldDip = 0;
        _unYieldGate.Reset();
        if (armLandingGuard)
            _viewModel?.ArmLandingSuppressionAfterShow();
        Place(workArea, widthDip, heightDip, KeyboardMove.Show);
    }

    /// <summary>
    /// C1's one placement rule. The first request after a show (or <see cref="PlaceForShow"/>)
    /// positions the window at the screen edge plus any current toolbar yield. Once placed:
    /// <list type="bullet">
    /// <item>a toolbar appearing on its edge (<see cref="KeyboardMove.Yield"/>, never a zero
    /// offset, so a hiding toolbar cannot pull it back) yields away and arms D13;</item>
    /// <item>the toolbar's departure, after the gaze has been off the window AND its landing area
    /// long enough (<see cref="KeyboardMove.UnYield"/>), moves back to the CURRENT yield — a full
    /// un-yield with no toolbar, a partial one with a smaller toolbar. A current yield of the same
    /// or a larger magnitude is not applied: this move never yields further. It arms the VM's
    /// one-shot LANDING anchor (see <see cref="MoveTo"/>), not D13: after the gate's 300 ms off
    /// there is no pre-move in-key point left to anchor;</item>
    /// <item>a deliberate Flip (<see cref="KeyboardMove.Flip"/>) moves to the other edge and
    /// arms D13;</item>
    /// <item>a resize, sub-layout switch or settings re-layout (<see cref="KeyboardMove.Keep"/>)
    /// re-anchors the DOCKED edge — bottom stays at the work area's bottom, top stays at its top
    /// — keeping the applied yield and re-centring horizontally, and arms D13 if it moved. It
    /// never un-yields.</item>
    /// </list>
    /// </summary>
    /// <param name="workArea">The work area to dock to; production passes
    /// <c>SystemParameters.WorkArea</c>, tests pass a fixed rectangle (no display needed).</param>
    /// <param name="widthDip">Window width in DIP (<c>ActualWidth</c> in production).</param>
    /// <param name="heightDip">Window height in DIP (<c>ActualHeight</c> in production).</param>
    /// <param name="gazeTimestampUs">The gaze sample's timestamp that requested this placement. Used
    /// only by <see cref="KeyboardMove.UnYield"/>: the landing guard expires
    /// <see cref="KeyboardViewModel.LandingGuardWindowUs"/> after the move.</param>
    internal void Place(Rect workArea, double widthDip, double heightDip, KeyboardMove move,
        long gazeTimestampUs = 0)
    {
        var edge = string.Equals(_screenEdge, "top", StringComparison.OrdinalIgnoreCase) ? "top" : "bottom";
        var (left, baseTop) = OverlayPositioning.PlaceAtEdge(workArea, edge, widthDip, heightDip);
        var currentYield = CurrentYieldDip(workArea, edge, baseTop, heightDip);

        // The first placement of the session. No suppression is armed — the gaze is not resting
        // on the keys yet (a hide clears the VM's in-grid anchor).
        if (!_placed)
        {
            _placed = true;
            _appliedYieldDip = currentYield;
            SetPosition(left, DockedTop(workArea, baseTop, heightDip, _appliedYieldDip));
            return;
        }

        switch (move)
        {
            case KeyboardMove.Flip:
                // A new edge: the previous yield is meaningless, follow the toolbar where the
                // keyboard now is.
                _appliedYieldDip = currentYield;
                MoveTo(left, DockedTop(workArea, baseTop, heightDip, _appliedYieldDip));
                break;

            // A yield is one-way on this path: only a non-zero offset is a move AWAY from the
            // toolbar. Zero is a toolbar that hid (or sits on another edge) — staying put is
            // the whole point; the gaze-off gate's UnYield takes it back once the gaze is away.
            case KeyboardMove.Yield when currentYield != 0:
                _appliedYieldDip = LargerMagnitude(_appliedYieldDip, currentYield);
                MoveTo(left, DockedTop(workArea, baseTop, heightDip, _appliedYieldDip));
                break;

            // C1's one opening while open (owner decision 24.10): give back part or all of the
            // applied yield to the CURRENT one. The strict comparison is the safety rule — a
            // toolbar that reappeared or grew must not make this move yield FURTHER; that is a
            // Yield's job, and the gaze is off the keyboard when this arrives.
            case KeyboardMove.UnYield when Math.Abs(currentYield) < Math.Abs(_appliedYieldDip):
                _appliedYieldDip = currentYield;
                // The landing anchor, not D13: see MoveTo.
                MoveTo(left, DockedTop(workArea, baseTop, heightDip, _appliedYieldDip),
                    armLandingAnchor: true, gazeTimestampUs);
                break;

            // F1: re-anchor the docked edge for the new size, keeping the applied yield. A grown
            // letters→function layout must not extend past the work area, and a yielded keyboard
            // must not move back.
            case KeyboardMove.Keep:
                MoveTo(left, DockedTop(workArea, baseTop, heightDip, _appliedYieldDip));
                break;

            // Show while already placed: PlaceForShow cleared the flag first; a stray show
            // request must not move the open window.
        }
    }

    /// <summary>
    /// The docked-edge Top for this size. <paramref name="baseTop"/> is the un-yielded
    /// <see cref="OverlayPositioning.PlaceAtEdge"/> position, so adding the yield keeps the
    /// docked edge where the yield put it; the clamp only guards a keyboard taller than the
    /// work area.
    /// </summary>
    private static double DockedTop(Rect workArea, double baseTop, double heightDip, double yieldDip)
    {
        var maxTop = Math.Max(workArea.Top, workArea.Bottom - heightDip);
        return Math.Clamp(baseTop + yieldDip, workArea.Top, maxTop);
    }

    /// <summary>Yield magnitudes only grow while open: a smaller offset (or a hide) is an
    /// un-yield and is ignored.</summary>
    private static double LargerMagnitude(double applied, double candidate) =>
        Math.Abs(candidate) > Math.Abs(applied) ? candidate : applied;

    /// <summary>The yield the CURRENT toolbar state asks for, against the given placement geometry,
    /// in DIP. One read of the occupancy for both the placement and the gate's keep-clear rect.</summary>
    private double CurrentYieldDip(Rect workArea, string edge, double baseTop, double heightDip) =>
        KeyboardYield.VerticalOffset(edge, _toolbarOccupied, _toolbarEdge, _toolbarExtentDip,
            baseTop, heightDip, workArea.Top, workArea.Bottom);

    /// <summary>
    /// Moves the window when either axis actually changed. Every move that catches a gaze which is
    /// still ON the keys arms D13 at it — the non-destructive arm (R2-1): a Keep runs mid-rebuild
    /// after a swap has already armed, and the key-position dictionary is empty then.
    /// <para>
    /// The gaze-off un-yield passes <paramref name="armLandingAnchor"/> instead. Its D13 arm would
    /// be vacuous: the gate required 300 ms outside the window, which already nulled the VM's
    /// in-key point, and after the move the grid is somewhere else. So the VM is told to arm a
    /// ONE-SHOT anchor at the FIRST sample that lands on the moved grid (review 01 F1b) — which
    /// also protects a gaze that returns right after the move and lands on a shifted grid.
    /// </para>
    /// </summary>
    private void MoveTo(double left, double top, bool armLandingAnchor = false, long gazeTimestampUs = 0)
    {
        bool moved = Math.Abs(Top - top) > 1e-9 || Math.Abs(Left - left) > 1e-9;
        SetPosition(left, top);
        if (!moved) return;
        if (armLandingAnchor)
        {
            // The owner's switch, read LIVE at the move (a settings apply reaches this object
            // immediately): off means the un-yield arms no landing anchor at all.
            if (_settings?.Keyboard.LandingGuardAfterUnYield ?? true)
                _viewModel?.ArmLandingSuppressionAfterUnYield(gazeTimestampUs);
        }
        else
            _viewModel?.ArmDwellSuppressionForMove();
    }

    private void SetPosition(double left, double top)
    {
        // E1: a position change (a Flip, the toolbar yield) silently re-maps a resting gaze onto
        // another key, so the key lines carry the time since the last one.
        var moved = !(Math.Abs(Left - left) <= 0.5 && Math.Abs(Top - top) <= 0.5);
        Left = left;
        Top = top;
        if (moved && _viewModel is not null)
            _lastMoveMs = _viewModel.E1.NowMs;
    }

    /// <summary>
    /// What E1's key and abandon lines need from the window: the dock edge, the physical rect and
    /// the time since the window last moved. Called per EVENT (an activation or an abandonment),
    /// never per gaze sample.
    /// </summary>
    private KeyboardE1Geometry GetE1Geometry()
    {
        var edge = string.Equals(_screenEdge, "top", StringComparison.OrdinalIgnoreCase) ? "top" : "bottom";
        var sinceMove = _lastMoveMs == long.MinValue || _viewModel is null
            ? -1 : _viewModel.E1.NowMs - _lastMoveMs;
        return TryGetScreenRect(this, out var rect)
            ? new KeyboardE1Geometry(edge, (int)Math.Round(rect.X), (int)Math.Round(rect.Y),
                (int)Math.Round(rect.Width), (int)Math.Round(rect.Height), sinceMove)
            : new KeyboardE1Geometry(edge, 0, 0, 0, 0, sinceMove);
    }

    /// <summary>
    /// The standard letter box in physical pixels (the narrowest plain key's box), for the keyboard's
    /// <c>shown</c> and <c>layout</c> lines. Logged once per layout, never per key: at fractional
    /// display scales the box differs by a pixel between odd and even columns, which would be a column
    /// fingerprint on every letter. (0, 0) when no layout has been measured yet.
    /// </summary>
    private (int Width, int Height) GetE1LetterBox()
    {
        double width = double.MaxValue, height = 0;
        foreach (var (id, box) in _keyScreenBoxes)
        {
            if (!id.StartsWith("key_", StringComparison.Ordinal) || box.Width >= width) continue;
            width = box.Width;
            height = box.Height;
        }
        return width == double.MaxValue ? (0, 0) : ((int)Math.Round(width), (int)Math.Round(height));
    }

    private void RebuildKeys()
    {
        if (_layout == null || _viewModel == null) return;
        if (!_layout.SubLayouts.TryGetValue(_viewModel.ActiveSubLayoutId, out var subLayout)) return;

        ClearKeyState();
        KeyRows.Children.Clear();

        // The prediction bar matches the widest row exactly: the key Border is boxWidth plus a
        // 2-DIP margin on each side. Computed from the layout so it is exact before the first
        // arrange; the bar never derives its size from a suggestion.
        // One arithmetic with the fit cap (KeyboardFitCap.RowWidthDip): a cap that measured rows
        // differently from the renderer would let the window overflow the size it fitted for.
        _keyGridWidth = KeyboardFitCap.PageWidthDip(subLayout, _keySize);

        for (int rowIdx = 0; rowIdx < subLayout.Rows.Count; rowIdx++)
        {
            var rowPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };

            for (int keyIdx = 0; keyIdx < subLayout.Rows[rowIdx].Count; keyIdx++)
            {
                var key = subLayout.Rows[rowIdx][keyIdx];
                // Special-action keys (backspace, enter, modifiers, etc.) get a STABLE id from their
                // SpecialAction, so they carry the same TargetId across layouts/sub-layouts (the backspace
                // key sits at different row/col per sub-layout, so key_{row}_{col} would be unstable).
                //
                // This convention is SAFETY-CRITICAL now, not telemetry: KeyboardSpecialActions.IsAppEscaping
                // classifies a key by this id, and KeyboardViewModel holds the escaping keys' dwell floor
                // under it. Collapsing the id to a positional form would un-class every escaping key and
                // silently evaporate that floor. The old justification — struggle-detection's Backspace
                // corroboration matching by id — is deliberately DISABLED (AppBootstrapper passes
                // backspaceTargetId: null), so do not read its absence as "nothing depends on the id".
                // Pinned by KeyboardGateProbeTests.SpecialActionKeys_RegisterUnderTheirSpecialActionId.
                // SpecialAction values are unique within a sub-layout (verified per layout), so the id stays
                // unique. Regular keys (no SpecialAction) keep the positional id.
                var id = !string.IsNullOrEmpty(key.SpecialAction) ? key.SpecialAction : $"key_{rowIdx}_{keyIdx}";

                // The box the label must fit: the same width the Border below takes. The
                // symbol-caption fit limit is stated against this number.
                var boxWidth = _keySize * key.Width + (key.Width > 1 ? (key.Width - 1) * 4 : 0);

                var label = new TextBlock
                {
                    Text = key.Label,
                    Foreground = Tokens.BrushTextPrimary,
                    // Sized from the key that bounds it, so raising KeySizeMultiplier now grows
                    // the letter with the key instead of leaving it at a fixed 16.
                    //
                    // Clamped at Legibility.MinimumGlyphFontSize because KeySizeMultiplier
                    // bottoms out at 0.5 (KeyboardSettings), which puts a 35px key's label at
                    // 8.05px — below the 12px accessibility floor design spec §8.4 established.
                    // The clamp keeps the glyph legible while proportional scaling still applies
                    // above roughly 0.75x.
                    //
                    // The floor is its own named constant rather than Tokens.FontSizeBody. Both
                    // are 12 today, but FontSizeBody is a step on the type ramp and the guards
                    // gate it >= 12, not == 12 — so raising body text to 14 would silently grow
                    // this glyph, and three others, at the bottom of the multiplier range. A
                    // minimum also has no business being theme-dependent.
                    //
                    // A symbol caption (⬆ ⇧ ⌫ ⌴ ↵ ⇥ ✂ ↶ ↷ ← ↑ → ↓ 😀) takes the T14 rule
                    // (user's pick, 2026-10-07): x1.4 in the theme's medium weight, fit-limited
                    // to the box. Resolve returns the base font untouched for every other key.
                    FontSize = SymbolCaptionFonts.Resolve(
                        key,
                        Math.Max(_keySize * ContainerRatio.Small, Legibility.MinimumGlyphFontSize),
                        boxWidth),
                    FontWeight = SymbolCaptionRule.IsSymbolCaption(key) ? Tokens.FontWeightMedium : FontWeights.Normal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };

                // A label frame (round 3: the word-delete erase arrow; round 6: the wide
                // Caps/Shift/Enter arrows) replaces the label's visuals: the label stays the UIA
                // anchor at Opacity 0 and the frame is drawn as geometry around it. Everything
                // that acts on the label still works.
                FrameworkElement captionContent = label;
                if (key.LabelFrame == EraseLabelFrame.EraseLeft)
                    captionContent = EraseLabelFrame.Build(label, _keySize, boxWidth);
                else if (ArrowLabelFrame.IsArrow(key.LabelFrame))
                    captionContent = ArrowLabelFrame.Build(key.LabelFrame!, label, _keySize);

                var keyBrush = new SolidColorBrush(GetKeyBaseColor(key));
                var container = new Border
                {
                    Width = boxWidth,
                    Height = _keySize,
                    Margin = new Thickness(2),
                    Background = keyBrush,
                    CornerRadius = Tokens.StandardCornerRadius
                };
                _keyBrushes[id] = keyBrush;

                System.Windows.Automation.AutomationProperties.SetAutomationId(label, $"Keyboard_Key_{id}");
                // A symbol caption is unpronounceable to a screen reader, so the layout supplies
                // its name ("⌫" -> "Rücktaste"). Set ONLY when supplied: an explicit name freezes
                // a shift-variant key at its resting label, while an unnamed label keeps the
                // peer's live text (ß announces ẞ under Caps).
                if (key.AccessibleName is not null)
                    System.Windows.Automation.AutomationProperties.SetName(label, key.AccessibleName);

                RegisterKeyVisual(id, key, container, label, captionContent);
                rowPanel.Children.Add(container);
            }

            KeyRows.Children.Add(rowPanel);
        }

        // RebuildKeys draws STATIC labels and default key colours (impl review r2 N1/N3):
        // every rebuild path must repaint modifier state afterwards, or a Caps/Shift-on user
        // sees stale visuals — an unlit Caps key they will dwell to "turn on" (toggling it
        // off), a ß that reads lowercase while typing ẞ. Covers LoadLayout (the VM's SetLayout
        // raise repaints, then this rebuild erases it), emoji exit, and sub-layout swaps.
        UpdateModifierVisuals();

        // The bar's width tracks the active sub-layout's grid; rebuild it here so a sub-layout
        // switch cannot leave the window sized for the previous row widths.
        UpdatePredictions();
    }

    public void UpdateGaze(PhysicalPoint screenPoint, long timestampMicroseconds)
    {
        if (_viewModel == null) return;

        // The sample that performs a bar pick is the timestamp its long look counts from: the
        // detector raises TargetActivated synchronously inside its own Update below, where no
        // timestamp is available to the handler.
        _lastSampleTimestampUs = timestampMicroseconds;

        RefreshBarOnSensitivityChange();

        // The reserved slot 0 of a boundary render: a late LM answer is applied here, on the same
        // sample that would otherwise only read the bar's geometry. It is a cheap no-op unless a
        // reservation is open, and it never re-renders the bar (see TryApplyNextWord).
        TryApplyNextWord();

        // C1's gaze-off un-yield runs BEFORE the key positions are re-read: when it moves the
        // window, this same sample's detection must see the position the keyboard is actually in.
        // The gate is the protection, not D13: this sample is outside the keep-clear area, so it
        // CANNOT be on the moved grid either (the move is toward that edge). A gaze that RETURNS
        // is the other case, and the move's landing anchor covers it (see MoveTo).
        UnYieldIfGazeHasLeft(screenPoint, timestampMicroseconds);

        UpdateKeyScreenPositions();

        // One predicate, three surfaces. The prediction bar's hit areas are circles of each cell's
        // half-diagonal, which bulge DOWN into the key grid (up to two key rows for a sentence
        // completion), so running both detectors on the same point let a reach for a key complete
        // a suggestion and insert a word the user never dwelled. The emoji category bar has the
        // same shape, one surface later: its tabs' hit areas are the same half-diagonal circles,
        // and the bar sits directly above the grid, so the top band of the first emoji row lies
        // inside the tab circles above it. Without the verdict a reach for a top-row emoji
        // completes the category tab, whose handler rebuilds the grid and empties the key
        // registry under the live dwell. Ticket 3 partitioned prediction from keys on this
        // predicate; the category bar is the surface it did not reach. The partition is the
        // key-area rect, not a per-key distance, and every side receives the same verdict.
        //
        // Both detectors run the same configured dwell from the same sample, so a category
        // activation from the grid is not a race that sometimes loses: the category update is the
        // earlier statement and takes every tie. That is why the shape here is exclusion — a
        // reset after the category fires cannot un-fire it, and deferring the rebuild would hand
        // the user both the category change and the emoji they were reaching for.
        //
        // Boundary dither — a gaze alternating across the rect edge — resets each surface in turn
        // and so types nothing: a narrow dead zone, safe-direction, deliberately not engineered
        // around.
        var gazeInsideKeyArea = TryGetScreenRect(KeyRows, out var keyArea)
            && keyArea.Contains(screenPoint.X, screenPoint.Y);

        // Every sample advances the prediction bar's leave clocks and, on a latched slot, the long
        // look's clock - including samples on the key grid: a gaze that moved to the keys is
        // outside the fired slot and must count as a leave. A completed long look fires here, on
        // this sample, and re-renders the bar like any pick.
        var repeatPicks = _predictionRearm.Update(screenPoint, timestampMicroseconds, _predictionDwellDetector);
        if (repeatPicks is not null)
            foreach (var slotId in repeatPicks)
                OnPredictionDwelled(slotId);

        if (_viewModel.IsEmojiMode)
        {
            if (!gazeInsideKeyArea)
                _emojiManager?.UpdateCategoryTargets(screenPoint, timestampMicroseconds);
            else
                // Reset, and only reset — same reasoning as the prediction branch below: skipping
                // the update without it would credit the on-grid interval to the tab on the next
                // off-grid sample while that excursion was under the detector's gap clamp.
                _emojiManager?.ResetCategoryState();
        }
        else if (!gazeInsideKeyArea)
        {
            UpdatePredictionTargetPositions();
            _predictionDwellDetector.Update(screenPoint, timestampMicroseconds, _predictionTargetFilter);
        }
        else
        {
            // Reset, and only reset. Position re-registration is deliberately NOT run here, so a
            // target cannot be re-added with a stale radius while the gaze is on the keys; the
            // first sample back outside refreshes positions (add or update-centre) before it
            // accumulates. That is the reset-then-add order: the reset always precedes any later
            // add. ResetAllState is quiet when repeated (it raises progress 0 only for a target
            // whose IsGazeInside is set), so running it per inside sample emits once, on entry,
            // and the target's outline clears instead of freezing mid-progress.
            _predictionDwellDetector.ResetAllState();
        }

        // The latched slot's long look paints after the detector pass: its fill is the latch's
        // clock, and OnPredictionProgress never reports a latched slot (the target filter excludes
        // it), so this is the only writer while the latch is live.
        PaintLongLookProgress();

        _viewModel.ProcessKeyGaze(_keyScreenPositions, screenPoint, gazeInsideKeyArea, timestampMicroseconds,
            _keyScreenBoxes);
    }

    /// <summary>
    /// Paints each latched suggestion slot's long-look fill through the same outline its normal
    /// dwell uses. An unlatched slot is left to <see cref="OnPredictionProgress"/> - UNLESS this
    /// loop painted it, in which case the fill must be cleared: the detector never reports a slot
    /// that was latched (the target filter kept it out), so a half-filled outline would otherwise
    /// freeze on a slot the gaze left (review 01 F1). Clearing only the slots this loop painted
    /// keeps a normal dwell on another slot intact.
    /// </summary>
    private void PaintLongLookProgress()
    {
        for (var i = 0; i < _predictionOutlines.Count; i++)
        {
            var id = $"pred_{i}";
            if (_predictionRearm.IsLatched(id))
            {
                _longLookPainted.Add(i);
                _predictionOutlines[i]?.SetProgress(_predictionRearm.LongLookProgress(id));
            }
            else if (_longLookPainted.Remove(i))
            {
                _predictionOutlines[i]?.SetProgress(0);
            }
        }
    }

    /// <summary>
    /// C1's gaze-off un-yield (owner decision 24.10): the keyboard may return toward its docked
    /// edge once the toolbar that forced the yield has gone or shrunk, but only after the gaze has
    /// been continuously OUTSIDE the keep-clear area for
    /// <see cref="KeyboardUnYieldGate.OffThresholdUs"/>. The keep-clear area is the window's
    /// current rect UNIONED with the band it would move into
    /// (<see cref="KeyboardUnYieldGate.KeepClearRect"/>) — the whole window, keys, prediction bar,
    /// emoji tabs and chrome, plus the strip the toolbar just vacated. A gaze resting in that
    /// strip used to pass a current-rect-only gate and be landed on (review 01 F1). A gaze kept
    /// on either area resets the run on every sample. A toolbar that reappears afterwards yields
    /// again on its own. <see cref="Place"/> applies only a SMALLER current yield, so this never
    /// yields further.
    /// <para>
    /// Fed by the coordinator's real, non-gap-held samples only (ShouldFeedKeyboardSample), so a
    /// gap-held sample or a paused keyboard never accumulates off-time here. The gate resets after
    /// it opens, so a placement happens once per off-run rather than on every sample. The move
    /// arms the VM's landing anchor (<see cref="MoveTo"/>), which covers the gaze RETURNING onto
    /// the moved grid.
    /// </para>
    /// </summary>
    private void UnYieldIfGazeHasLeft(PhysicalPoint screenPoint, long timestampMicroseconds)
    {
        if (!TryGetUnYieldGeometry(out var geometry))
        {
            // No on-screen geometry to judge against (not presented/laid out): an off-run must
            // not accumulate across this gap, or a later sample could complete it on no evidence.
            _unYieldGate.Reset();
            return;
        }

        var keepClear = KeepClearRectFor(geometry);
        if (!_unYieldGate.Update(!keepClear.Contains(screenPoint), timestampMicroseconds)) return;

        _unYieldGate.Reset();
        // The shared path: production and the headless probe both land HERE, in the real
        // placement rule — the seam replaced only the geometry reads above.
        Place(geometry.WorkArea, geometry.WidthDip, geometry.HeightDip, KeyboardMove.UnYield,
            timestampMicroseconds);
    }

    /// <summary>
    /// The gaze-off gate's geometry: the live reads in production, the probe's arrangement in the
    /// headless wiring tests. False when the window has no measurable on-screen presence.
    /// </summary>
    private bool TryGetUnYieldGeometry(out UnYieldGeometry geometry)
    {
        if (UnYieldProbeGeometry is { } probe)
        {
            geometry = probe;
            return true;
        }

        if (ActualWidth <= 0 || ActualHeight <= 0 || !TryGetScreenRect(this, out var windowRect))
        {
            geometry = default;
            return false;
        }

        // The rect came from PointToScreen on this window, so its own height ratio IS the transform
        // the DIP yield has to be converted by — including a layout transform, should one exist.
        geometry = new UnYieldGeometry(SystemParameters.WorkArea, ActualWidth, ActualHeight,
            windowRect, KeyboardUnYieldGate.PixelsPerDip(windowRect, ActualHeight));
        return true;
    }

    /// <summary>Where the gaze must be to let the keyboard move, from the live toolbar state.</summary>
    private PhysicalRect KeepClearRectFor(UnYieldGeometry geometry)
    {
        var edge = string.Equals(_screenEdge, "top", StringComparison.OrdinalIgnoreCase) ? "top" : "bottom";
        var (_, baseTop) = OverlayPositioning.PlaceAtEdge(
            geometry.WorkArea, edge, geometry.WidthDip, geometry.HeightDip);
        var currentYield = CurrentYieldDip(geometry.WorkArea, edge, baseTop, geometry.HeightDip);
        return KeyboardUnYieldGate.KeepClearRect(
            geometry.WindowRect, edge, _appliedYieldDip, currentYield, geometry.PixelsPerDip);
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(KeyboardViewModel.NearestKeyId):
                if (_previousNearestKeyId != null)
                    ResetKeyVisual(_previousNearestKeyId);
                _previousNearestKeyId = _viewModel?.NearestKeyId;
                break;
            case nameof(KeyboardViewModel.NearestKeyProgress):
                if (_viewModel?.NearestKeyId != null)
                    UpdateKeyVisual(_viewModel.NearestKeyId, _viewModel.NearestKeyProgress);
                break;
            case nameof(KeyboardViewModel.ActiveModifiers):
                UpdateModifierVisuals();
                break;
            case nameof(KeyboardViewModel.ActiveSubLayoutId):
                RebuildKeys();
                break;
            case nameof(KeyboardViewModel.IsEmojiMode):
                // The flag can change WITHOUT an activation: hiding resets it (T1b), and
                // ActiveSubLayoutId's own reset is frequently a no-op while emoji mode held the
                // underlying sublayout — so without this case nothing rebuilds the text grid and
                // the window sits on the emoji surface while the VM reports text mode. The window
                // owns the emoji surface, so it mirrors the flag. The CategoryBar check keeps this
                // a no-op in text mode, where ExitEmojiMode would rebuild an already-text grid.
                if (_viewModel?.IsEmojiMode == false && CategoryBar.Visibility == Visibility.Visible)
                    ExitEmojiMode();
                break;
            case nameof(KeyboardViewModel.IsTargetingNote):
                // P1 D6, owner decision on review-02 F3: the accent frame. The flag survives a
                // hide (a mid-Edit hide is the edge-bar Close, not the end of editing), so a
                // re-show brings the frame back with no extra wiring — the brush is window
                // state, and Hide/Show never clear it.
                UpdateNoteTargetingFrame();
                break;
        }
    }

    private void OnKeyDwellCompleted(string keyId)
    {
        _soundService?.PlayKeyClick();
        // F18: the fired key's OWN outline makes one brief weight step (the click can be late or
        // missing; a vanished outline alone looks like an abandoned dwell). Started BEFORE the
        // action: a page switch or emoji-mode entry rebuilds the grid in the call below, and that
        // rebuild ends the step, so nothing of the old grid can stay lit.
        _keyFiredStep.Start(_keyOutlines.GetValueOrDefault(keyId));
        if (!_keyDefinitions.TryGetValue(keyId, out var key) || _viewModel == null) return;

        if (string.IsNullOrEmpty(key.SpecialAction))
        {
            // Compute actual output before ActivateKey changes IsShifted
            var output = _viewModel.IsShifted && !string.IsNullOrEmpty(key.ShiftOutput)
                ? key.ShiftOutput
                : key.Output;

            _viewModel.ActivateKey(key.Output, key.ShiftOutput);

            if (_viewModel.IsEmojiMode)
                _emojiManager?.TrackEmojiInRecents(output);

            UpdatePredictions();
            return;
        }

        var action = key.SpecialAction;
        var lowerAction = action.ToLowerInvariant();

        // Mode switching
        if (lowerAction == "switchemoji")
        {
            _viewModel.IsEmojiMode = true;
            EnterEmojiMode();
            return;
        }

        // Modifier keys — use GetModifierFromAction to avoid duplicating the action→ModifierKey mapping
        var modifier = GetModifierFromAction(action);
        if (modifier != null)
        {
            _viewModel.ToggleModifier(modifier.Value);
            UpdateModifierVisuals();
            return;
        }

        if (lowerAction == "backspace")
        {
            _viewModel.HandleBackspace();
            UpdatePredictions();
            return;
        }

        if (lowerAction == "deleteword")
        {
            _viewModel.HandleDeleteWord();
            UpdatePredictions();
            return;
        }

        if (lowerAction == "addword")
        {
            // UpdatePredictions is the visible half of the contract: the learned word appears in
            // the bar immediately, so the key never dwells into silence (the TrackedEye lesson).
            _viewModel.HandleAddWord();
            UpdatePredictions();
            return;
        }

        if (lowerAction == "enter")
        {
            // E1 mirror check: snapshot and start BEFORE the keystroke goes out; it never waits.
            _viewModel.BeginMirrorCheck("enter");
            _viewModel.HandleEnter();
            UpdatePredictions();
            return;
        }

        if (lowerAction == "tab")
        {
            // Tab ends the editing session; the bar must stop offering completions of the old word.
            _viewModel.HandleTab();
            UpdatePredictions();
            return;
        }

        if (lowerAction == "space")
        {
            _viewModel.HandleSpace();
            UpdatePredictions();
            _viewModel.E1.RecordSpace(_viewModel.LastKeySeq, !HasRenderedWords);
            return;
        }

        if (lowerAction.StartsWith("switchsub:"))
        {
            _viewModel.SwitchSubLayout(action[10..]);
            return;
        }

        // "shortcut:<chord>" keys (the Fn clipboard row). The chord rides the original casing,
        // not lowerAction, so "Ctrl+C" parses with the modifier spelled as the presets spell it.
        if (lowerAction.StartsWith("shortcut:"))
        {
            _viewModel.HandleShortcut(action[9..]);
            UpdatePredictions();   // a paste/undo/cut ends the editing session: refresh the bar
            return;
        }

        // Handle "key:" special actions for function and navigation keys
        if (lowerAction.StartsWith("key:"))
        {
            var keyName = lowerAction[4..];  // Extract the normalized key name after "key:"
            _viewModel.HandleSpecialKey(keyName);
            UpdatePredictions();   // arrows/Home/End/Delete... end the editing session: refresh the bar
            return;
        }

        // Emoji-domain actions — delegate to manager
        _emojiManager?.HandleAction(action);
    }

    private void EnterEmojiMode()
    {
        _predictionDwellDetector.ResetAllState();
        // F18: the bar is hidden on this path without a re-render, so a live slot step ends here
        // (the key step ends with the grid rebuild inside EmojiGridManager.Enter → ClearKeyState).
        _predictionFiredStep.End();
        PredictionBar.Visibility = Visibility.Collapsed;
        // The hint claims the same row; emoji mode must collapse it too (UpdatePredictions is
        // not called on this path, so the render-time condition would never re-run).
        _predictionLoadingHint.Visibility = Visibility.Collapsed;
        _emojiManager?.Enter();
    }

    private void ExitEmojiMode()
    {
        _emojiManager?.Exit();
        _predictionDwellDetector.ResetAllState();
        RebuildKeys();
    }

    /// <summary>
    /// Each key's centre AND box, from the same <c>container</c> Border and the same
    /// <c>PointToScreen</c> transform, so both are physical pixels at the real DPI. The box is the
    /// two-corner <see cref="TryGetScreenRect"/>: the Border's own extent, i.e. the visible key
    /// without its Margin, so the 4 DIP gutters stay gaps and keep the nearest-centre rule.
    /// </summary>
    private void UpdateKeyScreenPositions()
    {
        foreach (var (id, (container, _)) in _keyVisuals)
        {
            if (OverlayPositioning.TryGetScreenCenter(container, out var pos))
                _keyScreenPositions[id] = pos;
            if (TryGetScreenRect(container, out var box))
                _keyScreenBoxes[id] = box;
        }
    }

    /// <summary>
    /// The element's on-screen rectangle in physical pixels, both corners through
    /// <see cref="UIElement.PointToScreen"/>. The DIP extents go IN as arguments to the second
    /// corner, never ADDED to a <c>PointToScreen</c> result: that mixed-unit rectangle was the
    /// key-grid defect — at the user's 200% scale it accepted only the grid's top-left quadrant,
    /// leaving 30 of the 40 shipped qwerty keys (and every sub-layout escape key) unreachable.
    /// <c>DpiHelper</c> does not drive <c>PointToScreen</c>; the visual tree's own transform does,
    /// so no manual scaling belongs here. Two-corner precedent in another project:
    /// <c>EyeCtrl.Sdk.Wpf/WpfElementAdapter.TryGetScreenRect</c>.
    ///
    /// <para>
    /// Serves the key-grid gate (see <see cref="UpdateGaze"/>, where it keeps the nearest-key
    /// algorithm from conflicting with prediction-bar and category-bar dwell targets, and
    /// withholds prediction samples while the gaze is on the keys) and the prediction cells'
    /// placement. False when the element is not laid out (zero size) or not in a live presentation
    /// source — the condition the original single-corner form swallowed via its catch, never a
    /// partial rect — and a placement pass must publish nothing from such an element and must not
    /// latch on a pass where any element failed.
    /// </para>
    /// </summary>
    /// <summary>
    /// The keyboard's on-screen bounds in physical pixels, INCLUDING the prediction bar, the category
    /// bar and the key grid — everything a gaze landing there would interact with. False before the
    /// window has been laid out, when there is no rect to publish. Ticket 8's offer chrome rule
    /// consumes this as plain data: no activation button is offered over EyeCtrl's own controls.
    /// </summary>
    public bool TryGetChromeBounds(out PhysicalRect bounds) => TryGetScreenRect(this, out bounds);

    private static bool TryGetScreenRect(FrameworkElement element, out PhysicalRect rect)
    {
        rect = default;
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
        try
        {
            var topLeft = element.PointToScreen(new Point(0, 0));
            var bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
            rect = new PhysicalRect(topLeft.X, topLeft.Y, bottomRight.X - topLeft.X, bottomRight.Y - topLeft.Y);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// F24's per-bar dwell state, read when a slot target is (re)registered: a bar showing at
    /// least one typed letter of the current word is a COMPLETION bar (E1's <c>prefixlen ≥ 1</c>)
    /// and its slots use the completion dwell; with nothing typed — at the start, after a Space,
    /// after a pick (the F7 chain) — they use the prediction dwell. <c>max</c> keeps a completion
    /// never quicker than a next-word suggestion whatever the two settings say.
    /// <para>
    /// The state-switch rule is deliberately the SIMPLE one: a render clears every slot target
    /// (UpdatePredictions), so the next geometry pass registers every slot with the dwell for the
    /// NEW prefix state. A look already in progress at the switch restarts with the new dwell; it
    /// cannot fire early, because its old target — and its elapsed clock — no longer exists. The
    /// F23 study is why that is acceptable: mid-word renders happen while the gaze is on a key,
    /// not on the slot, so the reset costs no measured look.
    /// </para>
    /// </summary>
    private int PredictionSlotDwellMs()
    {
        var typedLetters = _viewModel?.CurrentInput.Length ?? 0;
        if (typedLetters == 0) return _predictionDwellMs;
        return _completionDwellMs > 0 ? Math.Max(_completionDwellMs, _predictionDwellMs) : _predictionDwellMs;
    }

    private void UpdatePredictionTargetPositions()
    {
        // Only the FILLED slots are dwellable. Placeholder cells sit after them and register
        // nothing; iterating the rendered list (not the children) also means a pass can latch
        // with an empty bar instead of being blocked by a child that is not a Border.
        var cells = Math.Min(_renderedPredictions.Count, PredictionBar.Children.Count);
        if (cells == 0) return;

        // Ported from ToolbarWindow's FacesAreArranged/latch shape: guard BEFORE publishing. The
        // per-slot registry retries an unarranged cell on the next pass; the old all-or-nothing
        // latch fired on a pass that happened,
        // including one where every iteration bailed — the radius-0 targets from unarranged cells
        // and the five targets stacked at screen (0,0) from a source-less pass were permanent,
        // because the else-branch only rebases geometry it was given and can never repair it.
        //
        // F24: the dwell is chosen once per pass from the bar's CURRENT prefix state. Every
        // render has already cleared the targets, so a prefix change re-registers with the new
        // dwell and an in-progress look restarts instead of firing early (the pinned rule).
        var slotDwellMs = PredictionSlotDwellMs();
        for (int i = 0; i < cells; i++)
        {
            if (_renderedPredictions[i] is null)
            {
                // An empty slot (the quiet placeholder, or slot 0 awaiting the next word) has no
                // dwell target at all - that is what makes "reserved" mean "not pickable yet".
                continue;
            }

            var predId = $"pred_{i}";
            if (PredictionBar.Children[i] is not Border btn)
                continue;

            if (!TryGetScreenRect(btn, out var cellRect))
                continue;

            if (_registeredPredictionSlots.Add(i))
                // The cell's own rectangle. The circumscribed circle this replaces was ~4x the
                // cell's area and its overhang reached into the margins and the key grid.
                _predictionDwellDetector.AddTarget(new DwellTarget(predId, cellRect, slotDwellMs));
            else
                // RebaseTarget, NOT UpdateTargetCenter: the latter writes only Center, and
                // HitTest ignores Center once Bounds is set — a silent no-op here that would
                // freeze the hit area where the bar first rendered.
                //
                // RebaseTarget re-applies this registration's stored geometry map, and
                // GeometryRouter always applies one (MakeMap never returns null) — identity with
                // adaptation off, the shipped default, so the rect stays exact here; with
                // adaptation on the routed margin rides the new rect by design.
                _predictionDwellDetector.RebaseTarget(predId, cellRect);
        }
    }

    // True once the bar was emptied because a password field has focus (or the password poll could not
    // answer): the first sample after the lock ends rebuilds it, so the normal bar comes back without
    // waiting for a key.
    private bool _barEmptiedForSensitiveContext;

    // D3: whether the last render put the lock sign in the bar's place. The lock must also appear when the
    // bar was ALREADY empty (nothing typed yet) at the moment the lock starts, which the "words on screen"
    // test alone would miss.
    private bool _lockSignShown;

    /// <summary>
    /// The detector has no change event, so the window watches the cached verdict on every gaze sample.
    /// A list rendered BEFORE a password field took focus must not stay on screen (and offer a pick
    /// into the password field), and the bar returns on the first sample after the focus leaves.
    /// </summary>
    private void RefreshBarOnSensitivityChange()
    {
        if (_viewModel is null) return;
        // D3: "locked" is a password field (either detection path) OR a poll that could not answer.
        if (_viewModel.IsSuggestionsLocked)
        {
            _barEmptiedForSensitiveContext = true;
            // The loading hint must go with the suggestions: a hint over a password field
            // reads as if predictions were being prepared for it. The count check alone
            // leaves it standing — the hint is never IN _renderedPredictions.
            if (HasRenderedWords
                || _predictionLoadingHint.Visibility == Visibility.Visible
                || !_lockSignShown)
                UpdatePredictions();          // renders no word while locked, and the lock sign
        }
        else if (_barEmptiedForSensitiveContext)
        {
            _barEmptiedForSensitiveContext = false;
            UpdatePredictions();              // the guard ends the session, so the context holds nothing typed there
        }
    }

    /// <summary>
    /// The loading hint shows only while the bar is empty BECAUSE the first prediction stack is
    /// still building: build in flight, no stack bound yet, the setting on, and the bar a
    /// visible surface (prediction on, text mode, no sensitive field — the password bar stays
    /// empty for privacy). Everything is read live at render time, like
    /// <c>ShowPredictionConfidence</c>; no build problems ever show it (a failed build ends
    /// the in-flight state, and model problems stay log-only by scope). Later rebuilds keep
    /// the old stack serving (<see cref="KeyboardViewModel.HasOrchestrator"/> true), so no
    /// hint; prediction turned off collapses the bar, so no hint.
    /// </summary>
    internal bool ShouldShowPredictionLoadingHint() =>
        _predictionBuildInFlight
        && _viewModel is not null
        && !_viewModel.HasOrchestrator
        && (_settings?.Keyboard.PredictionEnabled ?? true)
        && (_settings?.Keyboard.ShowLMLoadingIndicator ?? true)
        && _viewModel.IsEmojiMode != true
        && _viewModel.IsSuggestionsLocked != true;

    /// <summary>
    /// Whether a stack swap should refresh the bar NOW (review 01 Q1, owner decision
    /// 2026-10-24: later rebuilds stay silent, old suggestions keep working): only when the
    /// bar shows NOTHING — the loading hint, or empty cells with no rendered suggestions
    /// (the first open, before anything was typed). A later rebuild's swap with suggestions
    /// on screen must NOT re-render: the words would swap asynchronously under a resting
    /// gaze, and a prediction dwell in progress would be cleared; the next keystroke brings
    /// the new stack's words.
    /// </summary>
    internal bool ShouldRefreshBarForSwap() =>
        _predictionLoadingHint.Visibility == Visibility.Visible
        || !HasRenderedWords;

    /// <summary>
    /// Whether the bar currently shows at least one word. A reserved slot 0 is NOT a word: the bar
    /// is empty while it waits, which is exactly what the loading hint, the sensitivity refresh and
    /// the swap refresh must see.
    /// </summary>
    private bool HasRenderedWords
    {
        get
        {
            for (var i = 0; i < _renderedPredictions.Count; i++)
                if (_renderedPredictions[i] is not null) return true;
            return false;
        }
    }

    public void UpdatePredictions()
    {
        // F18: this render discards every slot outline, so a live slot step must not outlive it
        // (its overlay is about to leave the tree). The fire that caused a pick restarts the step
        // on the new cell AFTER this call.
        _predictionFiredStep.End();
        var slotCount = Math.Clamp(_settings?.Keyboard.MaxSuggestions ?? KeyboardSettings.MaxSuggestionsCeiling,
            1, MaxRenderedSuggestionSlots);
        var suggestions = _viewModel?.GetSuggestionsWithContext() ?? [];
        // D3: read once, BEFORE any early return, so _lockSignShown never goes stale across the hint branch.
        var locked = _viewModel?.IsSuggestionsLocked == true;
        _lockSignShown = locked;

        _predictionDwellDetector.ClearTargets();
        _registeredPredictionSlots.Clear();
        _predictionOutlines.Clear();
        PredictionBar.Children.Clear();

        // Capture exactly what gets rendered: OnPredictionDwelled indexes THIS list. Slots past
        // this count are quiet placeholders with no dwell target.
        //
        // A boundary render that reserved slot 0 lays the conventional words out from slot 1 on:
        // slot 0 shows the quiet placeholder (no dwell target) until the LM's next word lands, so
        // the bar's geometry never changes when it does.
        _nextWordReserved = _viewModel?.NextWordSlotReserved == true;
        if (_nextWordReserved)
        {
            _renderedPredictions = new List<PredictionResult?>(slotCount) { null };
            _renderedPredictions.AddRange(suggestions.Take(slotCount - 1));
        }
        else
        {
            _renderedPredictions = suggestions.Take(slotCount).Cast<PredictionResult?>().ToList();
        }

        // E1: a new render starts the render-to-dwell clock and the slots-visited count over.
        _barRenderedMs = _viewModel?.E1.NowMs ?? long.MinValue;
        Array.Fill(_slotDwellStartMs, long.MinValue);
        Array.Fill(_slotLastRunStartMs, long.MinValue);
        _slotsVisitedMask = 0;

        if (ShouldShowPredictionLoadingHint())
        {
            // One plain, non-interactive text across the whole bar. The hint surface keeps the
            // cells' exact layout footprint (a cell is _keySize * SuggestionScale + 3+3 margin,
            // the grid's own margin is 0,0,0,6), so the hint→suggestions transition never
            // resizes the window under a resting gaze.
            PredictionBar.Visibility = Visibility.Collapsed;
            _predictionLoadingHint.Height = _keySize * SuggestionScale;
            _predictionLoadingHint.Margin = new Thickness(0, 3, 0, 9);
            _predictionLoadingHint.Width = _keyGridWidth > 0 ? _keyGridWidth : double.NaN;
            _predictionLoadingHintText.Text =
                EyeCtrl.Core.Localization.StringTable.Current.T("overlays.keyboard.predictionsLoading");
            _predictionLoadingHintText.FontSize =
                Math.Max(_keySize * ContainerRatio.Small * SuggestionScale,
                    Legibility.MinimumGlyphFontSize);
            _predictionLoadingHint.Visibility = Visibility.Visible;
            return;
        }
        _predictionLoadingHint.Visibility = Visibility.Collapsed;

        if (PredictionBar is System.Windows.Controls.Primitives.UniformGrid grid)
            grid.Columns = slotCount;
        PredictionBar.Width = _keyGridWidth > 0 ? _keyGridWidth : double.NaN;
        PredictionBar.Visibility = (_settings?.Keyboard.PredictionEnabled ?? true)
            && _viewModel?.IsEmojiMode != true
                ? Visibility.Visible
                : Visibility.Collapsed;

        // F16: only a visible bar shows words; a collapsed one (prediction off, emoji mode) is
        // not a render of anything a finished word could have been offered on.
        if (PredictionBar.Visibility == Visibility.Visible)
            NoteBarRenderedE1();

        // Equal slots spanning the key grid exactly: the bar is as wide as the widest row, so
        // no suggestion can ever grow the window; its height is the same 1.6 key-heights
        // regardless of how many slots are filled.
        var slotWidth = _keyGridWidth > 0 ? _keyGridWidth / slotCount : 0;
        var labelMaxWidth = Math.Max(0, slotWidth - 38); // minus 3+3 margin and 16+16 padding

        // D3: while the bar is locked (a password field, or a poll that could not answer) slot 0 carries a
        // steady lock sign next to the otherwise empty slots; it is not a target and cannot be picked.
        for (int i = 0; i < slotCount; i++)
        {
            if (i < _renderedPredictions.Count && _renderedPredictions[i] is { } result)
            {
                PredictionBar.Children.Add(CreatePredictionCell(i, result, labelMaxWidth));
            }
            else
            {
                PredictionBar.Children.Add(locked && i == 0
                    ? CreateLockedPredictionCell()
                    : CreateEmptyPredictionCell(i));
                // Empty slots keep the outlines list aligned with the slot index.
                _predictionOutlines.Add(null);
            }
        }
    }

    /// <summary>
    /// One slot's cell width: the bar is the key grid wide, divided into equal slots.
    /// </summary>
    private double PredictionLabelMaxWidth(int slotCount)
    {
        var slotWidth = _keyGridWidth > 0 ? _keyGridWidth / slotCount : 0;
        return Math.Max(0, slotWidth - 38); // minus 3+3 margin and 16+16 padding
    }

    /// <summary>
    /// Fills the reserved slot 0 when the language model's next word has landed. The three gates
    /// are deliberate and independent:
    /// <list type="bullet">
    /// <item>slot 0 is still empty — a filled slot is never rewritten in place, so a word the user
    /// may be reading cannot change under the gaze;</item>
    /// <item>no slot has dwell progress in flight — a dwell in progress must not gain a new
    /// candidate beside it (the answer belongs to the next look, not this one); a latched slot's
    /// long-look fill counts as dwell progress (F8);</item>
    /// <item>the boundary is still the one the request was issued for — the VM answers null when
    /// it is not, and an empty list when the answer produced nothing.</item>
    /// </list>
    /// <para>
    /// Only slot 0's cell is replaced. The rest of the bar is untouched: no re-render, no target
    /// clear, no E1 render-clock reset. The new cell gets its dwell target on the next geometry
    /// pass, like any other cell.
    /// </para>
    /// </summary>
    private void TryApplyNextWord()
    {
        if (!_nextWordReserved || _viewModel is null) return;

        // Never rewrite a filled slot: if something is already in slot 0 the reservation is over.
        if (_renderedPredictions.Count == 0 || _renderedPredictions[0] is not null)
        {
            _nextWordReserved = false;
            return;
        }

        // A dwell in flight (any slot) postpones the fill; the answer waits for the next sample.
        // A latched slot's long look IS dwell progress (F8): filling slot 0 would change the word
        // under a look that is already counting toward a repeat pick.
        for (var i = 0; i < _slotDwellStartMs.Length; i++)
            if (_slotDwellStartMs[i] != long.MinValue) return;
        if (_predictionRearm.HasLongLookInFlight) return;

        var next = _viewModel.TryTakeNextWordSuggestions();
        if (next is null) return;          // still running, or the boundary already moved on

        _nextWordReserved = false;
        if (next.Count == 0) return;       // answered with nothing usable: slot 0 stays empty

        var slotCount = Math.Clamp(_settings?.Keyboard.MaxSuggestions ?? KeyboardSettings.MaxSuggestionsCeiling,
            1, MaxRenderedSuggestionSlots);
        var cell = CreatePredictionCell(0, next[0], PredictionLabelMaxWidth(slotCount));
        // CreatePredictionCell appends its outline; this cell belongs to slot 0.
        var overlay = _predictionOutlines[^1];
        _predictionOutlines.RemoveAt(_predictionOutlines.Count - 1);
        _predictionOutlines[0] = overlay;
        _renderedPredictions[0] = next[0];
        PredictionBar.Children.RemoveAt(0);
        PredictionBar.Children.Insert(0, cell);
        // F16: the late fill of slot 0 counts as a render of that slot — at a word boundary it is
        // exactly what puts the next word on the bar.
        if (PredictionBar.Visibility == Visibility.Visible)
            _viewModel.NoteNextWordFilled(next[0].Word);
        // The cell is new, so its dwell clock starts now rather than at the render.
        _slotDwellStartMs[0] = long.MinValue;
        _slotLastRunStartMs[0] = long.MinValue;
        _slotsVisitedMask &= ~1;
    }

    private Border CreatePredictionCell(int index, PredictionResult result, double labelMaxWidth)
    {
        var foreground = GetPredictionForeground(result.Type);
        var predLabel = new TextBlock
        {
            Foreground = foreground,
            // Board A (F17 fixup-01): the new part is SemiBold, the already-typed part Normal.
            // The label's default weight is Normal; SetPredictionText gives only the added run
            // the theme's SemiBold token (600).
            // Sized from the prediction cell, which is 1.6 key-heights tall (see the Border
            // below), clamped at Legibility.MinimumGlyphFontSize for the reason recorded at
            // the key-label site: KeySizeMultiplier's 0.5 floor would otherwise put this at
            // 8.05px, under the 12px accessibility floor (§8.4). Proportional scaling still
            // applies above ~0.75x.
            FontSize = Math.Max(_keySize * ContainerRatio.Small * SuggestionScale,
                Legibility.MinimumGlyphFontSize),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            // The slot is a fixed share of the key grid, so a long word trims inside it. The
            // cap is on the label rather than the Border because the badge variant nests this
            // in a horizontal StackPanel, which measures its children with infinite width.
            MaxWidth = labelMaxWidth,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        SetPredictionText(predLabel, result.Word, foreground);
        System.Windows.Automation.AutomationProperties.SetAutomationId(predLabel, $"Keyboard_Prediction_{index}");

        // Calculate background color with optional confidence shading
        var baseColor = PredictionBarColor;
        if (_settings?.Keyboard.ShowPredictionConfidence == true)
        {
            // Clamp and validate confidence to 0-1 range before converting to alpha
            var confidence = result.Confidence;
            if (double.IsNaN(confidence) || double.IsInfinity(confidence))
            {
                confidence = 0;
            }
            confidence = Math.Clamp(confidence, 0.0, 1.0);

            // Adjust alpha based on confidence (150-230 range for visibility)
            var alpha = (byte)(150 + (confidence * 80));
            baseColor = Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B);
        }

        var brush = new SolidColorBrush(baseColor);

        // Optionally add type badge
        UIElement labelOrStack = predLabel;
        if (_settings?.Keyboard.ShowPredictionTypes == true)
        {
            var badge = CreateTypeBadge(result.Type);
            if (badge != null)
            {
                var stack = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                stack.Children.Add(predLabel);
                stack.Children.Add(badge);
                labelOrStack = stack;
            }
        }

        var btn = new Border
        {
            Height = _keySize * SuggestionScale,
            Margin = new Thickness(3),
            Padding = new Thickness(16, 0, 16, 0),
            Background = brush,
            CornerRadius = Tokens.StandardCornerRadius,
            ClipToBounds = true
        };
        _predictionOutlines.Add(DwellOutlineOverlay.Attach(btn, labelOrStack));
        return btn;
    }

    /// <summary>
    /// F17: in a completion of the word the user is typing, the already-typed leading part is
    /// drawn in <see cref="Tokens.BrushPredictionPrefix"/> so the part the suggestion ADDS stands
    /// out. The split uses the same case-insensitive prefix comparison the predictor uses to
    /// build completions (<see cref="WordPredictor"/>), and only while something is typed: a
    /// next-word suggestion (empty input) and every non-completion stay one run in the type's
    /// colour.
    /// </summary>
    private void SetPredictionText(TextBlock label, string word, Brush foreground)
    {
        var typedLength = _viewModel?.CurrentInput.Length ?? 0;
        if (typedLength > 0
            && typedLength <= word.Length
            && word.StartsWith(_viewModel!.CurrentInput, StringComparison.OrdinalIgnoreCase))
        {
            label.Inlines.Add(new Run(word[..typedLength])
            {
                Foreground = Tokens.BrushPredictionPrefix,
                // Board A: the typed part is regular; the label's default (Normal) supplies it.
            });
            label.Inlines.Add(new Run(word[typedLength..])
            {
                Foreground = foreground,
                FontWeight = Tokens.FontWeightMedium,
            });
            return;
        }

        // A next-word suggestion (nothing typed) and every non-completion are wholly the new part.
        label.Inlines.Add(new Run(word)
        {
            Foreground = foreground,
            FontWeight = Tokens.FontWeightMedium,
        });
    }

    /// <summary>
    /// D3: the lock sign — slot 0 of the empty bar while the bar is locked. A drawn padlock (no icon font, no
    /// emoji font) in the secondary text colour, steady, with no dwell wash and no target: it is a sign,
    /// not a key. Its UIA name is the localized "protected" text.
    /// </summary>
    private Border CreateLockedPredictionCell()
    {
        var size = Math.Max(_keySize * SuggestionScale * 0.5, Legibility.MinimumGlyphFontSize);
        // Shackle (open arc over the body) + body, on a 24 x 24 grid; Uniform keeps the proportions.
        var lockPath = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 7,11 V 7 A 5,5 0 0 1 17,7 V 11 M 4,11 H 20 V 22 H 4 Z"),
            Stroke = Tokens.BrushTextSecondary,
            StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Stretch = Stretch.Uniform,
            Height = size,
            Width = size,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        var cell = new Border
        {
            Height = _keySize * SuggestionScale,
            Margin = new Thickness(3),
            Background = new SolidColorBrush(PredictionBarColor),
            CornerRadius = Tokens.StandardCornerRadius,
            ClipToBounds = true,
            IsHitTestVisible = false,
            Child = lockPath
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(cell, "Keyboard_PredictionsLocked");
        System.Windows.Automation.AutomationProperties.SetName(cell,
            EyeCtrl.Core.Localization.StringTable.Current.T("overlays.keyboard.predictionsLocked"));
        return cell;
    }

    private Border CreateEmptyPredictionCell(int index)
    {
        var cell = new Border
        {
            Height = _keySize * SuggestionScale,
            Margin = new Thickness(3),
            Background = new SolidColorBrush(PredictionBarColor),
            CornerRadius = Tokens.StandardCornerRadius,
            ClipToBounds = true
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(cell, $"Keyboard_PredictionEmpty_{index}");
        return cell;
    }

    /// <summary>
    /// Gets the foreground color for a prediction based on its type.
    /// Uses cached frozen brushes for better WPF rendering performance.
    /// </summary>
    private static Brush GetPredictionForeground(PredictionType type)
    {
        return type switch
        {
            PredictionType.ExactPrefix => ForegroundExactPrefix,
            PredictionType.FuzzyMatch => ForegroundFuzzyMatch,
            PredictionType.NextWord => ForegroundNextWord,
            PredictionType.Phrase => ForegroundPhrase,
            PredictionType.SentenceCompletion => ForegroundSentenceCompletion,
            PredictionType.LMSuggestion => ForegroundLMSuggestion,
            _ => ForegroundExactPrefix
        };
    }

    /// <summary>
    /// Creates an optional type badge for a prediction.
    /// </summary>
    private static Border? CreateTypeBadge(PredictionType type)
    {
        string? symbol = type switch
        {
            PredictionType.NextWord => "\u2192",
            PredictionType.Phrase => "\u22EF",
            PredictionType.FuzzyMatch => "~",
            PredictionType.SentenceCompletion => "\u2606",
            PredictionType.LMSuggestion => "\u2726",
            _ => null
        };

        if (symbol == null) return null;

        return new Border
        {
            Child = new TextBlock
            {
                Text = symbol,
                FontSize = Tokens.FontSizeBody,
                Foreground = Tokens.BrushTextDim,
                Margin = new Thickness(4, 0, 0, 0)
            }
        };
    }

    private void OnPredictionProgress(string targetId, double progress)
    {
        if (!targetId.StartsWith("pred_")) return;
        if (!int.TryParse(targetId.AsSpan(5), out var index)) return;

        // E1: when did this slot's dwell begin, and which slots has the gaze dwelt on since the
        // render? A few field writes per progress callback; nothing is logged here.
        if (index >= 0 && index < _slotDwellStartMs.Length)
        {
            if (progress <= 0)
            {
                // The detector raises progress 0 right BEFORE it activates a target, so the run that
                // is about to complete must be remembered: the pick reads its start from here.
                if (_slotDwellStartMs[index] != long.MinValue)
                    _slotLastRunStartMs[index] = _slotDwellStartMs[index];
                _slotDwellStartMs[index] = long.MinValue;
            }
            else if (_slotDwellStartMs[index] == long.MinValue && _viewModel is not null)
            {
                _slotDwellStartMs[index] = _viewModel.E1.NowMs;
                _slotsVisitedMask |= 1 << index;
            }
        }

        if (index < 0 || index >= _predictionOutlines.Count) return;

        // Same reasoning as the keys: the wash here ran at full strength too, so a suggestion's
        // label collapsed as the user read it — and predictions sit directly above the keys.
        _predictionOutlines[index]?.SetProgress(progress);
    }

    internal void OnPredictionDwelled(string targetId)
    {
        if (_viewModel == null || !targetId.StartsWith("pred_")) return;

        // A stale list from before a password field took focus: a pick on it must do nothing, and the
        // bar is emptied. Then the sensitivity guard, BEFORE E1's pick line reads CurrentInput.
        if (_viewModel.IsSuggestionsLocked)
        {
            UpdatePredictions();
            return;
        }
        _viewModel.EndSessionOnSensitivityChange();

        // Index the RENDERED list — see _renderedPredictions for why a re-fetch here is both a
        // wrong-word hazard and an LM-starvation bug.
        if (int.TryParse(targetId.AsSpan(5), out var index)
            && index >= 0 && index < _renderedPredictions.Count
            && _renderedPredictions[index] is { } picked)
        {
            RecordPickE1(index);
            // Capture the slot's LIVE rect BEFORE the selection: HandlePredictionSelected can end in
            // AutoReturnIfNeeded (a pick from the accents sub-layout), whose swap rebuilds the keys and
            // clears every prediction target, so a lookup after it finds nothing and the latch would
            // remember no geometry at all (a slot that is then absent counts as "still inside" for ever).
            // The rect is what lets a real leave onto the keys re-arm the slot while its target is absent.
            PhysicalRect? latchedRect = null;
            foreach (var target in _predictionDwellDetector.Targets)
            {
                if (target.Id != targetId) continue;
                latchedRect = target.Bounds;
                break;
            }
            // D2 (owner's choice, 15.11): the bar re-renders IMMEDIATELY with the new words and
            // keeps today's per-slot 120 ms latch - no whole-bar hold. Phase 1 measured the risk the
            // owner accepted: in the one reconstructable recorded session, 1 of 5 picks was followed
            // by a continuous 906 ms rest on ANOTHER slot, which would have fired a chain pick nobody
            // asked for. Do not "fix" this with a bar-wide lock without the owner's say-so.
            _viewModel.HandlePredictionSelected(picked.Word);
            _predictionRearm.Latch(targetId, latchedRect, _lastSampleTimestampUs);
            UpdatePredictions();
            _soundService?.PlayKeyClick(); // typing family (D1); AFTER UpdatePredictions so a
                                           // sound failure can never leave the bar stale (S1)
            // F18: the pick re-rendered the bar, so the pre-pick cell is gone; the NEW cell at
            // the picked slot carries the step. Its dwell rect is untouched — the step writes the
            // outline's stroke thickness only. A render that leaves the slot empty (or the bar
            // collapsed) has no outline to step: Start(null) ends the previous step and lights
            // nothing.
            if (index < _predictionOutlines.Count)
                _predictionFiredStep.Start(_predictionOutlines[index]);
        }
    }

    /// <summary>
    /// F16: hands the words this render put on the bar to the view-model, which keeps them in
    /// memory only so the next wordend line can say whether the finished word was already on
    /// offer. A logging fault must never break the render.
    /// </summary>
    private void NoteBarRenderedE1()
    {
        try
        {
            if (_viewModel is null) return;
            var words = new string?[_renderedPredictions.Count];
            for (var i = 0; i < _renderedPredictions.Count; i++)
                words[i] = _renderedPredictions[i]?.Word;
            _viewModel.NoteBarRendered(words);
        }
        catch (Exception)
        {
            // Logging must never break the bar.
        }
    }

    /// <summary>
    /// E1's pick line: slot, source, LENGTHS (never the word), and the reading fingerprint — the
    /// time from the bar's render to this slot's dwell start, and how many OTHER slots the gaze
    /// dwelt on first. Read before the selection changes CurrentInput.
    /// </summary>
    private void RecordPickE1(int index)
    {
        try
        {
            if (_viewModel is null || !_viewModel.E1.Enabled) return;
            var result = _renderedPredictions[index];
            if (result is null) return;
            var dwellStart = index >= _slotDwellStartMs.Length ? long.MinValue
                : _slotDwellStartMs[index] != long.MinValue ? _slotDwellStartMs[index] : _slotLastRunStartMs[index];
            var renderToDwellMs = dwellStart == long.MinValue || _barRenderedMs == long.MinValue
                ? -1 : (int)Math.Max(0, dwellStart - _barRenderedMs);
            var visited = System.Numerics.BitOperations.PopCount((uint)(_slotsVisitedMask & ~(1 << index)));
            // F24: the slot's EFFECTIVE dwell at pick time (adaptation already applied). -1 when
            // the target is gone — a direct OnPredictionDwelled test call has no detector target.
            var effectiveDwellMs = -1;
            foreach (var target in _predictionDwellDetector.Targets)
            {
                if (target.Id != $"pred_{index}") continue;
                effectiveDwellMs = (int)(target.DwellTimeMicroseconds / MathConstants.MicrosecondsPerMillisecond);
                break;
            }
            _viewModel.E1.RecordPick(index, KeyboardE1Recorder.PickSource(result.Type),
                _viewModel.CurrentInput.Length, result.Word.Length, renderToDwellMs, visited, effectiveDwellMs);
        }
        catch (Exception)
        {
            // Logging must never swallow a bar pick.
        }
    }

    private void UpdateKeyVisual(string targetId, double progress)
    {
        // Membership check only — the visual itself is not needed here any more, now that dwell
        // rides _keyOutlines rather than the key's own brush.
        if (!_keyVisuals.ContainsKey(targetId)) return;

        // Thicken the outline; the key's fill and label are left alone, so the label's
        // contrast at the end of a dwell equals its contrast at rest.
        if (_keyOutlines.TryGetValue(targetId, out var outline))
        {
            outline.SetProgress(progress);
        }
    }

    private void ResetKeyVisual(string targetId)
    {
        // Clear the outline first: it is independent of the fill below, so an early return on a
        // missing brush must not leave a half-drawn outline behind.
        if (_keyOutlines.TryGetValue(targetId, out var outline))
        {
            outline.SetProgress(0);
        }

        if (!_keyVisuals.TryGetValue(targetId, out var visuals)) return;
        if (!_keyBrushes.TryGetValue(targetId, out var brush)) return;

        if (_viewModel != null && _keyDefinitions.TryGetValue(targetId, out var key))
        {
            var modifier = GetModifierFromAction(key.SpecialAction);
            if (modifier != null && _viewModel.ActiveModifiers.Contains(modifier.Value))
            {
                brush.Color = KeyColorModifierActive;
                return;
            }
        }

        brush.Color = GetKeyBaseColor(targetId);
    }

    private Color GetKeyBaseColor(string keyId)
    {
        var key = _keyDefinitions.GetValueOrDefault(keyId);
        return key != null ? GetKeyBaseColor(key) : KeyColorNormal;
    }

    private static ModifierKey? GetModifierFromAction(string? specialAction)
    {
        return specialAction?.ToLowerInvariant() switch
        {
            "shift" or "modifier:shift" => ModifierKey.Shift,
            "modifier:ctrl" => ModifierKey.Ctrl,
            "modifier:alt" => ModifierKey.Alt,
            "modifier:win" => ModifierKey.Win,
            "toggle:capslock" => ModifierKey.CapsLock,
            _ => null
        };
    }

    private static Color GetKeyBaseColor(KeyDefinition key)
    {
        var specialAction = key.SpecialAction;
        var isSwitchSub = specialAction?.StartsWith("switchSub:") ?? false;
        var isSpecial = !string.IsNullOrEmpty(specialAction);
        return isSwitchSub ? KeyColorSwitch : isSpecial ? KeyColorSpecial : KeyColorNormal;
    }

    private void UpdateShiftDisplay()
    {
        if (_viewModel == null) return;
        foreach (var (id, (_, label)) in _keyVisuals)
        {
            if (label == null) continue;
            if (_keyDefinitions.TryGetValue(id, out var key) && string.IsNullOrEmpty(key.SpecialAction))
            {
                // Only keys with a shift variant are written: a key without one has nothing to
                // swap, so the write below has no legitimate effect and exactly one destructive
                // one. Emoji.Wpf.TextBlock.Text HIDES System.Windows.Controls.TextBlock.Text --
                // declared `new`, not an override, so there are two distinct DPs -- and the label
                // slot is typed as the base class, so this write lands on the BASE DP: on an
                // Emoji.Wpf glyph it replaces the EmojiInline with a plain Run and every visible
                // cell renders monochrome after the first activation. It does not recover:
                // re-running the derived setter with the same value never re-fires its callback
                // (the derived DP never changed), and nothing rebuilds the grid after an
                // activation, so the cells stay monochrome until a category or page change.
                // This is not a pointless early return; deleting it is what loses the emoji
                // grid's colour.
                if (string.IsNullOrEmpty(key.ShiftOutput)) continue;

                label.Text = _viewModel.IsShifted ? key.ShiftOutput : key.Label;
            }
        }
    }

    private void UpdateModifierVisuals()
    {
        if (_viewModel == null) return;

        foreach (var (id, (container, _)) in _keyVisuals)
        {
            if (!_keyDefinitions.TryGetValue(id, out var key)) continue;
            if (!_keyBrushes.TryGetValue(id, out var brush)) continue;
            var modifier = GetModifierFromAction(key.SpecialAction);
            if (modifier == null) continue;

            var isActive = _viewModel.ActiveModifiers.Contains(modifier.Value);
            brush.Color = isActive ? KeyColorModifierActive : GetKeyBaseColor(key);
        }

        UpdateShiftDisplay();
    }

    /// <summary>
    /// Registers a dwell target and gives it dwell feedback in one act. Every surface that
    /// registers a key visual passes through here — the text grid directly, and the emoji cells,
    /// skin-tone swatches and special buttons through the <see cref="EmojiGridManager"/>
    /// registrar — so "registered as a dwell target" and "has dwell feedback" cannot come apart.
    /// The emoji grid shipped with no feedback for exactly as long as attachment lived at each
    /// call site; a funnel makes that silent omission structurally impossible to repeat.
    /// </summary>
    /// <param name="container">The target's border. Its <c>Child</c> must be unset: the outline
    /// wraps the caption content and installs the wrapper as the Child.</param>
    /// <param name="label">The target's label, kept for the automation name and the id.</param>
    private void RegisterKeyVisual(string id, KeyDefinition keyDef, Border container, TextBlock? label)
        => RegisterKeyVisual(id, keyDef, container, label, label);

    /// <param name="content">The element the outline wraps: the label itself, or the two-line
    /// caption stack whose first line is <paramref name="label"/> (B4).</param>
    private void RegisterKeyVisual(
        string id, KeyDefinition keyDef, Border container, TextBlock? label, FrameworkElement? content)
    {
        _keyOutlines[id] = DwellOutlineOverlay.Attach(container, content);
        _keyDefinitions[id] = keyDef;
        _keyVisuals[id] = (container, label);
    }

    private void ClearKeyState()
    {
        // F18: the grid about to be cleared owns any live key step. End it on the old outline
        // before the dictionary drops it, so no element of the old grid stays stepped and a mode
        // or page change during the 120 ms simply ends the step.
        _keyFiredStep.End();
        _keyVisuals.Clear();
        _keyBrushes.Clear();
        _keyOutlines.Clear();
        _keyDefinitions.Clear();
        _keyScreenPositions.Clear();
        _keyScreenBoxes.Clear();
    }
}
