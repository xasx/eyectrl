namespace EyeCtrl.ViewModels.Messages;

using EyeCtrl.Core.Calibration;
using EyeCtrl.Core.Diagnostics;
using EyeCtrl.Core.Keyboard;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Processing;

// Core -> ViewModel

/// <summary>
/// Sent to show the activation button at the live offer's button centre (ticket 8). The button's
/// lifetime follows the OFFER — it appears at the accepted settle and stays up through the linger —
/// never the fixation onset or end.
/// </summary>
/// <param name="ButtonCenter">
/// B, the button centre in physical screen pixels. The window's drawn centre must read back exactly
/// this value at the live scale.
/// </param>
/// <param name="HitRadiusPx">
/// The offer's hit radius in physical pixels (<c>LayoutConstants.ActivationButtonHitRadiusPx</c>).
/// The halo's outer radius never exceeds it: no drawn feedback may lie outside the counted area.
/// </param>
/// <param name="OfferPoint">
/// P, the offer's settle point in physical pixels, or null where the sender has none. The ring's VM uses
/// it to tell a near-miss settle (nearer B than P) from a swallowed one (nearer P), as the engine does.
/// </param>
/// <param name="FixationRadiusPx">
/// The engine's effective fixation radius R in physical pixels (adaptation included), or null where the
/// sender has none. The no-move zone around B is <see cref="HitRadiusPx"/> + R.
/// </param>
public record ShowActivationButtonMessage(PhysicalPoint ButtonCenter, double HitRadiusPx,
    PhysicalPoint? OfferPoint = null, double? FixationRadiusPx = null);

public record HideActivationButtonMessage;

/// <summary>
/// Sent by the adapter when Core's offer dwell completes (ticket 8): the fired offer's snapshot (id
/// and P). The activation VM turns it into the completion hand-off and the cue; the adapter resolves
/// Auto Selection at the offer's P and accepts or declines by the snapshot's id.
/// </summary>
public record ActivationOfferFiredMessage(ActivationOffer Offer);

/// <summary>
/// Sent when the ring pins at an accepted settle: the ring moves to the settle centroid
/// (<see cref="Position"/>, physical pixels) and stays literally still until the fixation ends. This is
/// independent of the activation button's lifetime — the button still shows at onset in ticket 7 —
/// because a ring frozen through the button's linger would read as a ring that no longer follows the
/// eye (critique B1).
/// </summary>
public record PinRingMessage(PhysicalPoint Position);

/// <summary>
/// Sent on every exit from the Fixation state: the ring releases the pin and snaps back to gaze
/// (the ViewModel keeps the latest sample for exactly this). A detector-keyed release would miss the
/// keyboard toggle, which ends the fixation while suppression stops the detector feed (re-check N2).
/// </summary>
public record ReleaseRingMessage;

/// <summary>
/// The age clock's completion, as a message shape. Ticket 8 made the age signal replay-only and its
/// fixup stopped the adapter from posting this at all (nothing received it); Core's
/// <c>GazeEngine.FixationActivated</c> event remains for the replay. The record is kept as the shape
/// the activation VM's immunity is pinned against — it must complete nothing even if something posts
/// it again. TimestampMicroseconds and CreditedAgeUs are Core's ledger values.
/// </summary>
public record FixationActivatedMessage(long TimestampMicroseconds, long CreditedAgeUs);

/// <summary>
/// Sent to show action menu.
/// All position coordinates are in physical screen pixels.
/// </summary>
public record ShowActionMenuMessage(PhysicalPoint Center, IReadOnlyList<InteractionAction> Actions, bool ShowBack, int DwellTimeMs, PhysicalPoint GazePoint, int ManualSelectionDisplayRadius = 0, double CircleSize = 250)
{
    /// <summary>Physical screen pixel center of the ManualSelection circle (ManualSelection entry point). Null for non-ManualSelection paths.</summary>
    public PhysicalPoint? ManualSelectionCenter { get; init; }
    /// <summary>Logical/DIP radius of the ManualSelection circle (CircleRadiusPixels). Null for non-ManualSelection paths.</summary>
    public int? ManualSelectionRadius { get; init; }
    /// <summary>Resolved control info in AutoSelection mode. Null otherwise.</summary>
    public ControlInfo? ResolvedControl { get; init; }
}

public record HideActionMenuMessage;

public record StateChangedMessage(InteractionState NewState);

/// <summary>
/// Sent to start ManualSelection mode.
/// Center and GazePoint are in physical screen pixels.
/// </summary>
public record StartManualSelectionMessage(PhysicalPoint Center, int Radius, double Magnification, PhysicalPoint GazePoint, bool Recapture = true);

/// <summary>
/// Sent when a manual selection completes normally (an action was chosen or the user closed it).
/// Overlays tear down their manual-selection visuals. Distinct from
/// <see cref="ManualSelectionHiddenMessage"/>, which is the abnormal/forced-dismissal path
/// (e.g. state machine leaves ManualSelection without user completion); both must hide
/// the overlay, hence the intentionally identical handler bodies.
/// </summary>
public record EndManualSelectionMessage;

/// <summary>
/// Sent when the manual selection overlay is force-hidden without a completed selection.
/// See <see cref="EndManualSelectionMessage"/> for the normal-completion counterpart.
/// </summary>
public record ManualSelectionHiddenMessage;

/// <summary>
/// Asks the magnifier to close, exactly as its ✕ does (<see cref="EndManualSelectionMessage"/> is
/// the presenter's teardown half). <paramref name="CloseReason"/> names the exit for the
/// "Magnifier closed by …" line; null keeps the historical attribution to the ✕ (edge-close), so
/// every existing sender is unchanged.
/// </summary>
public record ManualSelectionCloseMessage(string? CloseReason = null);

public record ManualSelectionRecaptureMessage;

/// <summary>
/// Sent when an action is requested.
/// Point is in physical screen pixels.
/// </summary>
public record ActionRequestedMessage(InteractionAction Action, PhysicalPoint Point, bool IsPreciseTarget = false, IReadOnlySet<ModifierKey>? Modifiers = null);

// ManualSelection Dwell Service Messages
/// <summary>
/// Sent by ManualSelectionDwellService when user completes dwell within ManualSelection.
/// Contains the precise on-screen physical point where the dwell occurred while the ManualSelection overlay is shown
/// (that is, the point within the magnified overlay, not yet converted to the underlying real (unmagnified) screen coordinate).
/// </summary>
public record ManualSelectionDwellCompletedMessage(PhysicalPoint PrecisePoint);

/// <summary>
/// Sent by ManualSelectionDwellService to update the ManualSelection gaze indicator position.
/// Published at ~30Hz during ManualSelection mode.
/// GazePoint is in physical screen pixels.
/// </summary>
public record UpdateManualSelectionIndicatorPositionMessage(PhysicalPoint GazePoint);

/// <summary>
/// Sent by ManualSelectionDwellService to update dwell progress on the indicator.
/// Progress ranges from 0.0 to 1.0.
/// </summary>
public record UpdateManualSelectionIndicatorProgressMessage(double Progress);

/// <summary>
/// Sent by ManualSelectionDwellService to reset the ManualSelection indicator (abort dwell).
/// </summary>
public record ResetManualSelectionIndicatorMessage;

/// <summary>
/// Sent by ManualSelectionDwellService when the dwell anchor seats (<see cref="Anchor"/> is the
/// held point) or is released (<see cref="Anchor"/> is null). The anchor is what the dwell commits
/// to; the gaze dot may drift from it, and drawing the two as distinct marks is what shows that
/// drift-vs-intent gap before the commit. Physical screen pixels.
/// </summary>
public record ManualSelectionAnchorChangedMessage(PhysicalPoint? Anchor);

// ViewModel -> Core
/// <summary>
/// The activation VM's completion hand-off for a fired offer (ticket 8). The adapter resolves Auto
/// Selection at <see cref="Offer"/>'s P, then accepts or declines by its id. Carrying the snapshot is
/// what lets a late or stale completion be rejected without touching whatever offer is live now
/// (review A F2).
/// </summary>
public record ActivationCompletedMessage(ActivationOffer Offer);
public record ActionSelectedMessage(InteractionAction Action, IReadOnlySet<ModifierKey>? Modifiers = null);
public record BackSelectedMessage;

/// <summary>
/// Toggles the action names on the ring's targets. Sent by the Help button on the right-edge bar.
///
/// A toggle rather than a momentary reveal: you cannot read a label while dwelling something
/// else, so a "names while held" gesture would show them only when they are least useful. Scoped
/// to the menu session — <see cref="HideActionMenuMessage"/> clears it.
/// </summary>
public record ToggleActionMenuLabelsMessage;

/// <summary>
/// Toggles one action-menu modifier's latch (left-edge bar). The latch lives in
/// <see cref="ActionMenuViewModel"/> and dies with the menu session.
/// </summary>
public record ToggleActionMenuModifierMessage(ModifierKey Modifier);

/// <summary>
/// The user dismissed the action menu without choosing anything — the right-edge Close target.
/// Distinct from <see cref="HideActionMenuMessage"/>, which only tears down the overlay: this one
/// goes to <c>InteractionManager.OnActionMenuDismissed</c> so the state machine leaves the menu
/// too, and <see cref="HideActionMenuMessage"/> follows from there.
/// </summary>
public record ActionMenuDismissedMessage;

/// <summary>
/// Sent by a pause control to toggle <see cref="InteractionState.Paused"/>. <c>Source</c> is the
/// closed id the stranding ledger records (toolbar, strip, tray, probe), so the log can answer how
/// the owner left a pause; a producer that does not name one records <c>unknown</c>.
/// </summary>
public record PauseToggledMessage(string Source = StrandingLedger.PauseSources.Unknown);
public record SelectionModeChangedMessage(SelectionMode Mode);
public record KeyboardToggledMessage;

/// <summary>Show the gaze keyboard (idempotent — never hides). Sent by the action-menu ring's
/// Keyboard action; handled with the toolbar toggle's suppression semantics (spec ledger #1-#2).</summary>
public record KeyboardShowRequestedMessage;
/// <summary>Hide the gaze keyboard and release fixation suppression. Sent by the keyboard edge
/// bar's Close button (spec ledger #13) — NOT the text-field seam message.</summary>
public record KeyboardHideRequestedMessage;
/// <summary>Flip the keyboard between the Top and Bottom screen edges. Sent by the keyboard edge
/// bar's Flip button (spec ledger #15).</summary>
public record KeyboardEdgeToggledMessage;

/// <summary>Where a settings request should land.</summary>
public enum SettingsTarget
{
    /// <summary>The default landing tab — the toolbar's Settings button and the tray double-click.</summary>
    Default = 0,

    /// <summary>
    /// General page 1 with the language row in view — the App tray's "Sprache / Language" item
    /// (D9's reading-free recovery path). No prompt is raised by the link itself; the user
    /// chooses from the row.
    /// </summary>
    GeneralPage1 = 1
}

/// <param name="Target">Where to navigate once the window is up; <see cref="SettingsTarget.Default"/>
/// keeps the historical behaviour (open on the last/default tab).</param>
public record SettingsRequestedMessage(SettingsTarget Target = SettingsTarget.Default);

/// <summary>Raise the first-run guide: the per-run raise in SettingsUiCoordinator builds and shows
/// the guide card. Sent at startup (while <c>General.SafetySetupDone</c> is false) and from the
/// Settings → General row.</summary>
public record FirstRunGuideRequestedMessage;
public record KeyActivatedMessage(string Key, IReadOnlySet<ModifierKey>? Modifiers = null);
public record PredictionSelectedMessage(string Word, int DeleteCount = 0);
public record SpecialKeyMessage(string KeyName, IReadOnlySet<ModifierKey>? Modifiers = null);

/// <summary>Sent by the toolbar reset button and tray item to clear all struggle-adaptation back to
/// baseline — the always-reachable escape (design §8.6). Handled by <c>AdaptationResetHandler</c>.</summary>
public record ResetAdaptationMessage;

/// <summary>Clears ONLY the Phase-2 learned offsets (settings-page action, §10 <c>ResetLearnedBaseline</c>);
/// momentary adaptation is untouched — unlike <see cref="ResetAdaptationMessage"/>, the full §8.6 escape.</summary>
public record ResetLearnedOffsetsMessage;

/// <summary>Sent to show the glass backdrop. HideButtonCenter is in physical screen pixels.</summary>
public record ShowBackdropMessage(PhysicalPoint HideButtonCenter);
public record HideBackdropMessage;
public record BackdropDismissMessage;

public record CalibrationRequestedMessage;

/// <summary>
/// Starts the measure-only bias probe: a calibration-shaped, five-target run that records raw gaze
/// offset into the self-contained sidecar and applies nothing.
/// </summary>
/// <remarks>
/// Deliberately separate from <see cref="CalibrationRequestedMessage"/> rather than a flag on it, so
/// the probe can only be started by its own deliberate entry point and never by "Calibrate Now" — the
/// two do opposite things to the user's gaze mapping, and a mis-click that silently skipped the
/// transform would be indistinguishable from a calibration that did not work.
/// </remarks>
public record MeasureOnlyCalibrationRequestedMessage;
public record CalibrationCompletedMessage(bool Success, double? MeanErrorPixels);
public record CalibrationCancelledMessage;
public record CalibrationStateChangedMessage(CalibrationState State, double ProgressPercent);
public record CalibrationTargetPositionMessage(PhysicalPoint Position, int TargetIndex, int TotalTargets);
public record CalibrationClearRequestedMessage;

// Drag trail messages
/// <summary>
/// Sent by InteractionManager (via EventCoordinator) to start a drag trail.
/// GrabOrigin is in physical screen pixels.
/// </summary>
public record StartDragTrailMessage(PhysicalPoint GrabOrigin);

/// <summary>
/// Sent by DragTrailViewModel when the drag should complete (drop at <paramref name="DropPoint"/>).
/// <paramref name="Diagnostics"/> is what the drop was made of, for the coordinator's drag-end log
/// line only (S8 B11); null when a caller has none.
/// </summary>
public record DragDropMessage(PhysicalPoint DropPoint, DragDropDiagnostics? Diagnostics = null);

/// <summary>What completed a drop: the release disc's dwell or the Auto Selection settle.</summary>
public enum DragDropTrigger
{
    /// <summary>The gaze-following release disc's dwell completed.</summary>
    ReleaseDwell,

    /// <summary>The Auto Selection settle completed.</summary>
    Settle,
}

/// <summary>
/// S8 B11: how one drop came about, filled by <c>DragTrailViewModel</c> at the moment of the drop
/// and logged once by <c>DragCoordinator</c>. Coordinates only (physical px), no behaviour.
/// </summary>
/// <param name="Trigger">The release dwell or the settle.</param>
/// <param name="RawPoint">The rest centroid (or the settle point) before <c>ClampDropPoint</c>.</param>
/// <param name="DiscCenter">The drop disc's centre at the drop.</param>
/// <param name="DiscRadiusPhysical">The drop disc's live radius at the drop.</param>
/// <param name="RestCount">The rest's credited sample count.</param>
/// <param name="RestWithheldCount">The withheld (C6) samples during that rest.</param>
/// <param name="ExitZoneEntries">How many times this drag entered an exit (zone or off-screen).</param>
/// <param name="ClampedPoint">The point after <c>ClampDropPoint</c>, before the edge magnet.</param>
/// <param name="Magnet">The edge the S8 B10 magnet pulled the drop onto, or None.</param>
/// <param name="ArmedBy">What armed the drop (Never: an Auto Selection settle before arming).</param>
/// <param name="ArmMs">Ms from the drag's first gaze sample to arming; null when never armed.</param>
public sealed record DragDropDiagnostics(
    DragDropTrigger Trigger,
    PhysicalPoint RawPoint,
    PhysicalPoint DiscCenter,
    double DiscRadiusPhysical,
    int RestCount,
    int RestWithheldCount,
    int ExitZoneEntries,
    PhysicalPoint ClampedPoint,
    DragMagnetEdges Magnet,
    DragArmedBy ArmedBy,
    long? ArmMs);

/// <summary>What let the drag's release dwell arm (owner Q1 = A, 11.11), for the drag-end log line.</summary>
public enum DragArmedBy
{
    /// <summary>Not armed: the gaze stayed near the „Ziehen" item and the drag was under 2 s old.</summary>
    Never,

    /// <summary>The gaze went 300 DIP from where it rested when the drag started.</summary>
    Distance,

    /// <summary>The drag reached 2 s.</summary>
    Time,
}

/// <summary>Why a drag was cancelled, for the coordinator's drag-end log line (S8 B11).</summary>
public enum DragCancelReason
{
    /// <summary>A sender that names no reason.</summary>
    Unknown,

    /// <summary>The edge bar's „Ziehen abbrechen" (✕) button.</summary>
    CancelButton,

    /// <summary>The global Escape hatch.</summary>
    Esc,

    /// <summary>The lost-gaze exit.</summary>
    LostGaze,

    /// <summary>Pause during a drag (A5).</summary>
    Pause,
}

/// <summary>Sent by the edge bar's cancel button (or the Escape key) to cancel the drag (MouseUp at origin).</summary>
public record DragCancelMessage(DragCancelReason Reason = DragCancelReason.Unknown);

/// <summary>Sent by the edge bar's back button to dismiss mid-drag manual selection (back to free drag).</summary>
public record DragDismissManualSelectionMessage;

/// <summary>Sent when the user dwells on the scroll stop button (edge bar) to exit scroll mode.</summary>
public record ExitScrollModeMessage;

/// <summary>Sent by the repeat-mode stop button (edge bar) or the Escape hatch to end locked repeat mode.</summary>
public record ExitRepeatModeMessage;

/// <summary>Sent by the Modes menu row (or any future entry point) to start locked-action dwell-to-act mode with the chosen click action.</summary>
public record EnterRepeatModeMessage(InteractionAction Action);

/// <summary>Dwell progress (0..1) of the armed locked-action dwell — drives the contracting repeat cursor.</summary>
public record RepeatDwellProgressChangedMessage(double Progress);

/// <summary>
/// The action locked in dwell-to-act mode, or null when the mode is off. Sent by the repeat
/// controller on mode enter/exit; consumed by the toolbar to swap the Modes button's icon (D30).
/// </summary>
public record RepeatActionChangedMessage(InteractionAction? Action);

/// <summary>Sent by the toolbar Modes button to toggle the modes menu overlay.</summary>
public record ModesMenuToggledMessage;

/// <summary>
/// Sent by the toolbar Backstage button: raise the fullscreen Backstage menu. Nothing handles it
/// yet — the window and its coordinator arrive in the Backstage tickets that follow this one, and
/// the message being sent into a void is the deliberate contract-first state, not a missing wire.
/// </summary>
public record BackstageRequestedMessage;

/// <summary>
/// Sent by the Backstage surface when the user closes it (the Close disc, Esc or a card that hands
/// the screen back). Separate from <see cref="BackstageRequestedMessage"/> so the request and the
/// teardown cannot be confused by a toggle-shaped handler; no handler exists yet (tickets 2-3).
/// </summary>
public record CloseBackstageMessage;

// Task Switcher messages
/// <summary>Sent by the toolbar Task Switcher button to toggle the overlay.</summary>
public record TaskSwitcherToggledMessage;

/// <summary>Sent by a Task Switcher tile when the user selects a window.</summary>
/// <param name="Hwnd">Handle of the window to bring to front.</param>
public record TaskSwitcherSelectionMessage(IntPtr Hwnd);

/// <summary>
/// Sent by the Task Switcher's "Show desktop" tile when it fires: minimise every window of the
/// session, then the switcher is already closing. Consumed by the App's
/// <c>QuickActionDispatcher</c> on the UI (gaze-dwell) thread, which calls
/// <c>IWindowManager.MinimizeNonBlocking</c> once per handle, so a hung window cannot stall dwell — never
/// the shell's MinimizeAll/ToggleDesktop, which would also minimise EyeCtrl's own surfaces and take
/// away the owner's only control.
/// </summary>
/// <param name="Hwnds">
/// The windows this session enumerated — the left-out foreground window included, EyeCtrl's own
/// process and any window the enumeration filtered out excluded. A snapshot taken at the open, so
/// the action cannot touch a window that appeared after the owner saw the grid.
/// </param>
public record TaskSwitcherShowDesktopMessage(IReadOnlyList<IntPtr> Hwnds);

/// <summary>
/// Published after a dwell activation's effect has run on an EyeCtrl surface (the overlay VM base
/// class, the settings window, the emoji category bar, the eye-care banner, notes, and manual
/// selection — spec 2026-09-23 §Mechanism). Consumed by the App's DwellCueService for the
/// dwell-completion sound. Post-effect and detector-event-boundary are load-bearing invariants;
/// empty payload by design (ledger D5).
/// </summary>
public record DwellActivationMessage;

/// <summary>
/// Published whenever <c>NoteManager</c>'s dwell-target set changes structurally — a note created,
/// removed, or flipped between its edit/move/display states (each swap re-registers the note's
/// buttons). The D17 gaze-consumer inventory re-runs the preview panel's collision check on it
/// (review F1: a note parked under the panel with its dwell buttons still fed is exactly the
/// R4-H1 harm class). Deliberately NOT raised per gaze sample while a note is being moved — the
/// <c>:place</c> target's centre rides the gaze, and a re-check per sample would be a per-sample
/// inventory walk; the move is bracketed by the StartMove and FinishMove raises. Empty payload by
/// design: the inventory re-reads the live rects.
/// </summary>
public record NoteTargetsChangedMessage;

/// <summary>
/// Published by <c>NoteManager</c> when a note enters or leaves Edit (P1 D6): sent once with
/// <c>Editing: true</c> on every entry into Edit — a switch between editors sends EXACTLY ONE
/// <c>(true)</c> for the new editor, with no <c>(false)</c> in between (P1 D6/D8), because that
/// one message is what clears the keyboard's typing context (ResetInputContext) — and with
/// <c>Editing: false</c> on the ✓ Done exit and on Dispose mid-Edit. The keyboard VM consumes it:
/// the flag drives the "→ Note" indicator and the input-context reset.
/// </summary>
/// <param name="Editing">True when a note entered Edit; false when editing ended.</param>
public record NoteEditingChangedMessage(bool Editing);
