namespace EyeCtrl.App.Services;

using System.Collections.Generic;
using EyeCtrl.Core.Calibration;
using EyeCtrl.Core.Diagnostics;
using EyeCtrl.Core.Enums;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Settings;
using EyeCtrl.ViewModels;

// Seams for the overlay windows, following IEdgeButtonBar's template and for its reason.
//
// IOverlayManager exposed every overlay as its concrete WPF window, so a test reaching any
// coordinator that touched one had to stand up a real window — an STA thread, a process-wide
// Application singleton, and the app-level resource dictionary the windows' theme bindings resolve
// against. That cost is not hypothetical: it is why DragCoordinator's success path had no headless
// coverage, and why deleting its release-on-dispose left that whole file green while the physical
// mouse button stayed pressed after tray Exit.
//
// Each interface carries ONLY what consumers outside OverlayManager actually call. That set was
// determined by compiling against deliberately EMPTY interfaces and reading the 49 resulting
// errors, not by copying each window's public surface — the two differ substantially, and copying
// would have re-exported members only the owner uses.
//
// Excluded on purpose, because including them would pull WPF back across the seam:
//   * window lifetime (Close) and layout internals;
//   * DataContext / SetViewModel / Configure(vm) binding, which is the owner's job;
//   * anything no consumer calls.
//
// One member is deliberately NOT a mirror of what the code did before. Consumers of the toolbar
// read Left, Top, ActualWidth and ActualHeight — raw WPF Window layout — and an interface exposing
// those four would be a Window in all but name: a fake would have to fabricate layout numbers, and
// the geometry tests that matter would then be asserting against the fake's arithmetic instead of
// the window's. IToolbarOverlay.GetPhysicalBounds() replaces all four, so the seam answers "where
// are you, in physical pixels" — a question a fake can answer honestly and a caller can use
// without knowing WPF. The DPI conversion moved into the window, next to the layout values it
// converts.

/// <summary>
/// An overlay that can be instrumented for the Stage-2 ring-quantization measurement: does sub-pixel
/// positioning survive to the window, or is it rounded to whole device pixels?
/// <para>
/// Kept OUT of <see cref="ICursorCircleOverlay"/> deliberately, even though the same window implements
/// both and the App calls these through the manager. The overlay seams above exist so a coordinator can
/// be tested without standing up a real window; this is the opposite kind of thing — a capability only
/// the real window can have, since the whole measurement is a read-back of where the window manager
/// actually put it. Declaring it on the main seam would oblige every future fake to carry a diagnostic
/// it can only stub, and would answer "what does a cursor ring do for the app" with something that is
/// not about the app at all.
/// </para>
/// <para>
/// Queried by pattern-match at the call site, the same shape <c>IGazeProviderDecorator</c> uses: an
/// overlay that does not implement this is simply not instrumented, which is the correct behaviour
/// rather than a missing case.
/// </para>
/// </summary>
public interface IRingQuantizationInstrument
{
    /// <summary>Attaches the probe and the settings carrying its live gate.</summary>
    void AttachQuantizationProbe(RingQuantizationProbe probe, DiagnosticsSettings diagnostics);

    /// <summary>Emits the instrument's verdict and cadence summary. Called at shutdown.</summary>
    void ReportQuantization();
}

/// <summary>
/// The lifetime state of a REAL overlay window. WPF refuses <c>Show</c>, <c>Hide</c> and
/// <c>Visibility</c> writes after a window has closed, and a coordinator's teardown can run after
/// the exit has already closed the overlays — Backstage's 2026-11-30 restart did exactly that. A
/// consumer that restores an overlay from a lifetime path asks this first.
/// <para>
/// Deliberately separate from each overlay's behaviour seam, the same shape as
/// <see cref="IRingQuantizationInstrument"/>: window lifetime is a capability only the real window
/// has, so a seam fake is correctly treated as a live window and needs no member it cannot answer.
/// </para>
/// </summary>
public interface IOverlayWindowLifetime
{
    /// <summary>
    /// True once WPF has closed the window. No show, hide or visibility write may follow; the only
    /// correct action is to leave the overlay alone.
    /// </summary>
    bool IsClosed { get; }
}

/// <summary>The always-visible gaze cursor ring.</summary>
public interface ICursorCircleOverlay
{
    void Show();
    void Hide();
    void UpdatePosition(PhysicalPoint point);

    /// <summary>
    /// Moves the ring to <paramref name="point"/> as one call carrying the glide flag, so the window
    /// never sees a position before it knows it is a pin edge (critique M3): the ring's own lifetime
    /// decides when to glide, never the jump size. <paramref name="glide"/> true marks a glide frame —
    /// the window writes the same two properties but leaves instrument 2 out of it, whose cadence
    /// histogram must keep measuring the ring's steady-state writes, not an animation.
    /// </summary>
    void MoveTo(PhysicalPoint point, bool glide);

    void UpdateAppearance(CursorSettings settings);

    /// <summary>
    /// Raises the ring to its bold look while a fixation is held. Until then the ring is quiet
    /// (reduced emphasis) in FreeLook; the pin is what makes stillness the "you're holding" signal.
    /// </summary>
    void SetPinned(bool pinned);

    /// <summary>
    /// One brief weight step confirming a dwell fired (Wave C C1); a no-op while the ring is
    /// hidden. Display only: no position, pin or visibility change. A default no-op so the many
    /// overlay fakes that never observe it need no member; the real window implements it.
    /// </summary>
    void FlashFired() { }

    /// <summary>
    /// Switches the ring to its blocked look while the detector reports that Windows is discarding
    /// EyeCtrl's input (C10): a PAIRED DASH per band, never a dim or a colour change, because C1's
    /// lesson is that the owner's pointer must never get harder to see. It must not touch
    /// <c>Window.Opacity</c> — that is the pin/quiet channel — and it is display only: no position,
    /// pin, visibility or view-model state changes. A default no-op so fakes need no member.
    /// </summary>
    /// <param name="blocked">True while the detector reports a block. The look follows the detector,
    /// not the banner: a dismissed banner keeps the dashed cue. False restores the settings-driven
    /// appearance.</param>
    void SetBlocked(bool blocked) { }

    /// <summary>Raises this window above any later-created fullscreen topmost overlay (the
    /// guide). Default no-op so the test fakes need no member; the real OverlayWindow's
    /// implementation (:377) overrides it.</summary>
    void RaiseToTop() { }
}

/// <summary>The activation button's dwell feedback, drawn where the dwell is counted.</summary>
public interface IActivationButtonOverlay
{
    void Show();

    /// <summary>
    /// Places the disc centred on <paramref name="buttonCenter"/> — the offer's B — and sizes the
    /// window around the fixed 100 DIP face. <paramref name="hitRadiusPixels"/> is the offer's
    /// counted hit radius (physical px); the drawn disc is deliberately inside it, and there is no
    /// offset parameter because the drawn centre must be the counted centre.
    /// </summary>
    void ShowAt(PhysicalPoint buttonCenter, double hitRadiusPixels);

    /// <summary>Hides with the fade-out animation.</summary>
    void Hide();

    /// <summary>Hides without animating — used when the interaction state changes underneath.</summary>
    void HideImmediate();

    void UpdateDwellProgress(double progress);

    /// <summary>
    /// Dims the held fill while the engine's pause grace runs (B2). Display only: the fill's value,
    /// colour and clip are untouched.
    /// </summary>
    /// <param name="paused">True while the dwell is paused.</param>
    void SetFillPaused(bool paused);
}

/// <summary>The manual-selection magnifier.</summary>
public interface IManualSelectionOverlay
{
    void Show(PhysicalPoint center, int radius, double magnification,
        PhysicalPoint? gazePoint = null, bool recapture = true);

    void UpdateCenter(PhysicalPoint center, int radius, double magnification,
        PhysicalPoint? gazePoint = null, bool recapture = true);

    void Hide();

    /// <summary>Maps a point on the magnified view back to the real screen coordinate.</summary>
    PhysicalPoint GetRealPhysicalPoint(PhysicalPoint gazeOnScreen);

    /// <summary>
    /// The centre, in physical pixels, of the capture currently displayed. The capture is centred
    /// on the requested point (near an edge its off-screen part is transparent), so this is that
    /// point; every mapping between the magnified view and real screen coordinates reads it.
    /// </summary>
    PhysicalPoint EffectiveCaptureCenter { get; }

    /// <summary>
    /// One brief weight step on the rim (Wave C C1), for a magnifier opened by an accepted
    /// activation offer. Rim only: capture, zoom and recapture are untouched. A default no-op for
    /// the fakes, like <see cref="ICursorCircleOverlay.FlashFired"/>.
    /// </summary>
    void FlashRim() { }
}

/// <summary>The radial action menu.</summary>
public interface IActionMenuOverlay
{
    // Twelve parameters, kept as-is rather than "improved" into an options object. Reshaping the
    // call while narrowing the type would mix a mechanical change with a behavioural one, and this
    // seam's job is to remove the WPF dependency, not to redesign the menu's API.
    // <paramref name="previewMagnification"/> is the preview's own factor. Both production paths
    // pass 1.0: the menu shows the picked spot at 1× and the magnifier's configured factor is
    // deliberately not carried into the preview. The parameter stays so the pure geometry seam
    // keeps its factor coverage.
    void Show(PhysicalPoint center, List<InteractionAction> actions, bool showBackButton,
        int dwellTimeMs, double ringRadius, double previewCircleSize, string borderColor,
        PositionIndicatorStyle positionIndicatorStyle, PhysicalPoint? zoomCenter = null,
        int? zoomRadius = null, PhysicalPoint? gazePoint = null, bool showLabels = false,
        double previewMagnification = 1.0);

    void Hide();
}

/// <summary>The utility toolbar.</summary>
public interface IToolbarOverlay
{
    bool IsVisible { get; }

    /// <summary>Whether the toolbar has published its dwell targets yet.</summary>
    bool TargetsInitialized { get; }

    void Show();
    void Hide();

    /// <summary>
    /// Builds the band at the given metrics. <paramref name="includeReset"/> is the caller's
    /// <c>AdaptationSettings.Enabled</c>: Reset is on the band only while adaptation is on
    /// (Task 7, D5/M5).
    /// </summary>
    void Initialize(double buttonSize, int dwellTimeMs, bool includeReset);
    void SetMode(bool isDocked, string edge);
    void SetSelectionModeState(SelectionMode mode);
    void SetPausedState(bool isPaused);
    void UpdateGaze(PhysicalPoint screenPoint, long timestampMicroseconds);

    /// <summary>Rebinds the buttons to the live view model after a mode or size change.</summary>
    void BindToViewModel();

    // ── Slide transition ──
    // The auto-hide adapter drives these, so they have to be on the seam for it to be testable
    // without a window. They are intent-level ("slide in", "am I sliding") rather than WPF
    // mechanics, so exposing them costs the seam nothing.

    /// <summary>True while a slide animation is in flight.</summary>
    bool IsSliding { get; }

    /// <summary>True when visible AND not in the middle of sliding away.</summary>
    bool IsOnScreen { get; }

    /// <summary>The toolbar's on-screen thickness in DIP (its window height) — the extent the
    /// keyboard yields by when both sit at the same edge (KeyboardCoordinator's occupancy
    /// mapping). Intent-level like the slide members: the seam speaks DIP because both
    /// surfaces position in DIP, so callers must not feed it the physical-px rect.</summary>
    double ExtentDip { get; }

    /// <summary>Shows the toolbar already in its resting position, with no animation.</summary>
    void ShowAtRest();

    /// <summary>Shows the toolbar off-edge and slides it into its resting position.</summary>
    void ShowThenSlideIn();

    /// <summary>Slides the toolbar off-edge, then hides it and invokes <paramref name="onHidden"/>.</summary>
    void SlideOutThenHide(Action onHidden);

    /// <summary>
    /// The window's bounds in physical pixels.
    /// </summary>
    /// <remarks>
    /// Replaces four raw WPF layout reads (Left/Top/ActualWidth/ActualHeight) that callers were
    /// converting through DpiHelper themselves. Moving the conversion into the window keeps the
    /// seam free of WPF and gives the auto-hide controller a value it can use directly — the same
    /// rect that decides whether gaze is on the toolbar, which is what keeps it from hiding under
    /// the user's gaze.
    /// </remarks>
    PhysicalRect GetPhysicalBounds();

    /// <summary>Raises this window above any later-created fullscreen topmost overlay (the
    /// guide). Default no-op so the test fakes need no member; the real OverlayWindow's
    /// implementation (:377) overrides it.</summary>
    void RaiseToTop() { }
}

/// <summary>The paused-state edge strip, with its Resume target while the toolbar is hidden (B2a).</summary>
public interface IPauseIndicatorOverlay
{
    void Show();
    void Hide();
    void SetEdge(string edge);

    /// <summary>Raises this window above any later-created fullscreen topmost overlay (the
    /// guide). The real implementation lives on OverlayWindow (:377); the adapter calls it on
    /// every band raise, so fakes implement it explicitly rather than inheriting a no-op.</summary>
    void RaiseToTop();

    /// <summary>The toolbar band became visible or hidden: the Resume target hides while the band
    /// (which has its own Play) is up.</summary>
    void SetBandVisible(bool visible);

    /// <summary>The toolbar band's rest rectangle in physical pixels; the Resume target is placed
    /// clear of it.</summary>
    void SetBandBounds(PhysicalRect bounds);

    /// <summary>The paused state from the strip's own command (B2b split it from Show/Hide: the
    /// window is also shown for TrackingLost and NoTracker, which have no Resume target).</summary>
    void SetPaused(bool paused);

    /// <summary>B1's committed control state (B2b): TrackingLost and NoTracker show their own label.</summary>
    void SetControlState(ControlState state);

    /// <summary>
    /// The label card's visible bounds in physical pixels, for the note gate (B2b: the strip is an
    /// occluder in every state). False while the window or the card is not shown. The card only,
    /// never the edge-wide window.
    /// </summary>
    bool TryGetVisibleBounds(out PhysicalRect bounds);
}

/// <summary>
/// The summon cue (D5): a thin strip along the docked edge that fills over the summon dwell while
/// the owner looks past the edge to bring the hidden toolbar back. Click-through, no dwell target.
/// </summary>
public interface ISummonCueOverlay
{
    /// <summary>Shows the strip filled to <paramref name="progress"/> (0..1) of its length.</summary>
    void ShowProgress(double progress);

    /// <summary>Hides the strip.</summary>
    void Hide();

    /// <summary>Docks the strip along the given edge ("Top"/"Bottom"/"Left"/"Right").</summary>
    void SetEdge(string edge);
}

/// <summary>The cue of a manager that has none (the test seam constructor): does nothing.</summary>
internal sealed class NullSummonCue : ISummonCueOverlay
{
    internal static readonly NullSummonCue Instance = new();
    public void ShowProgress(double progress) { }
    public void Hide() { }
    public void SetEdge(string edge) { }
}

/// <summary>The manual-selection gaze dot.</summary>
public interface IManualSelectionIndicatorOverlay
{
    bool IsVisible { get; }
    void Show();
    void Hide();
    void UpdatePosition(double screenX, double screenY);
    void UpdateOuterDiameter(double diameter);
    void AnimateReset(double targetDiameter, int durationMs);
    void RaiseToTop();

    /// <summary>
    /// Sets the held dwell anchor's mark. The anchor is a fixed screen point (the dot moves, the
    /// anchor does not), so it is drawn in the same window as the dot but offset from it; callers
    /// pass <paramref name="visible"/> false to release the mark.
    /// </summary>
    void UpdateAnchor(double screenX, double screenY, bool visible);
}

/// <summary>The dimming backdrop behind modal overlays.</summary>
public interface IGlassBackdropOverlay
{
    /// <summary>Whether the backdrop is currently on screen. Read by the injection paths' log
    /// (the clicking investigation's E3(c)) at the moment input is about to be injected.</summary>
    bool IsVisible { get; }

    /// <summary>
    /// Production's show path: position, handle, material, dim layer and ✕ are prepared while the
    /// window is hidden, and it is shown last, so the first visible frame is the finished backdrop.
    /// </summary>
    void ShowBackdrop(BackdropSettings settings, PhysicalPoint hideButtonCenter);

    void Show();
    void Hide();

    /// <summary>
    /// Completes a DEFERRED hide synchronously when one is pending, and does nothing otherwise.
    /// <see cref="Hide"/> on the real window posts its completion at Background priority — the
    /// magnifier → menu hand-off must not blink — but the INJECTION paths (a menu click/scroll in
    /// <c>KeyboardInteractionDispatcher</c>, and the drag's <c>MouseDown</c> in
    /// <c>DragCoordinator</c>) inject REAL OS input, and this is the one overlay that is not
    /// layered: WS_EX_TRANSPARENT and WM_NCHITTEST/HTTRANSPARENT only pass mouse input to
    /// same-thread or layered windows, so an injected click while the backdrop is still visible
    /// lands on the backdrop itself instead of the target app. The hand-off injects nothing and
    /// never calls this, so its deferral (which <see cref="ShowBackdrop"/> cancels) is untouched;
    /// so is a backdrop that is legitimately shown with no pending hide (this is a no-op then).
    /// </summary>
    void CompleteHideNow();
    void ApplyBackdrop(BackdropSettings settings);
    void DrawHideButton(PhysicalPoint buttonCenter, double progress = 0);
    void UpdateHideButtonProgress(double progress);

    /// <summary>
    /// Shows or clears the held-dwell look on the hide button (<c>DwellArcButton.SetPaused</c>): the
    /// progress arc dims while the gaze left the button inside the pause grace (C5 H3). Display
    /// only; a redraw re-applies the last value.
    /// </summary>
    void SetHideButtonPaused(bool paused);

    /// <summary>Shows the "Press Esc to exit" hint — the caregiver-facing signage for manual selection.</summary>
    void ShowEscapeHint();

    /// <summary>Hides the escape hint.</summary>
    void HideEscapeHint();
}

/// <summary>The calibration surface.</summary>
public interface ICalibrationOverlay
{
    void Show();
    void Hide();
    void UpdateVisualState(CalibrationState state, double progress);
    void DismissCalibration();
}

/// <summary>The resolved-target highlight rectangle.</summary>
public interface ITargetHighlightOverlay
{
    void Configure(string color, double thickness, double opacity);
    void ShowHighlight();
    void HideHighlight();
    void PositionAt(PhysicalRect bounds);
}

/// <summary>The tracker track-status box.</summary>
public interface ITrackStatusOverlay
{
    void Show();
    void Hide();
    void StartTracking();
    void StopTracking();
    void PositionTopRight();

    /// <summary>
    /// The card's visible bounds in physical pixels while it is on screen (T2 fixup 01, review
    /// M1): the note gate's occluder source. False (and <paramref name="bounds"/> default) while
    /// it is not showing. The card is opaque, click-through, and parked top-right for as long as
    /// TrackStatusSettings.Enabled — exactly the persistent, invisible-cover shape the gate's
    /// occluder conjunct exists for.
    /// </summary>
    bool TryGetVisibleBounds(out PhysicalRect bounds);
}

/// <summary>
/// The toolbar band the task switcher must keep its tiles clear of: the band's real on-screen
/// bounds in PHYSICAL pixels (<see cref="IToolbarOverlay.GetPhysicalBounds"/>) plus the edge it is
/// docked to. The coordinator passes it only while the band is docked and on screen; <c>null</c>
/// (floating or hidden) means "edge margins only" — the T1 landing guard covers the
/// floating-toolbar landing.
/// </summary>
public readonly record struct ToolbarKeepOut(PhysicalRect Bounds, string DockedEdge);

/// <summary>The task switcher.</summary>
public interface ITaskSwitcherOverlay
{
    /// <summary>
    /// Shows the fullscreen switcher, laying its tiles clear of <paramref name="toolbarKeepOut"/>
    /// (the docked band's real bounds) when one is given.
    /// </summary>
    void ShowFullScreen(ToolbarKeepOut? toolbarKeepOut);

    void HideOverlay();
}

/// <summary>The contracting locked-mode aiming cursor.</summary>
public interface IRepeatCursorOverlay
{
    void Update(RepeatCursorViewModel vm);
    void ShowCursor();
    void HideCursor();
}

/// <summary>The modes menu panel (toolbar-triggered input-mode switches).</summary>
public interface IModesMenuOverlay
{
    /// <summary>Places the panel top-centre under the toolbar and reports the row's dwell target.</summary>
    void ShowAtTopCentre();
    void HideMenu();
}

/// <summary>The quick-actions grid.</summary>
public interface IQuickActionsGridOverlay
{
    void Show();
    void Hide();
    void PositionOnEdge(string edge);
    void SyncTilePositions();
}
