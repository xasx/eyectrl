namespace EyeCtrl.App.Services;

using System.Threading;
using EyeCtrl.Core.Models;

/// <summary>
/// Auto-hides the docked toolbar when gaze isn't on it, and summons it back by looking past the
/// docked screen edge. Runs a two-state hysteresis machine on the gaze thread against cached
/// geometry; dispatches visibility changes to the UI thread only on transitions.
///
/// See docs/superpowers/specs/2026-07-09-toolbar-auto-hide-design.md.
/// </summary>
public sealed class ToolbarAutoHideController
{
    // ── Tunables (defaults from the spec) ──
    /// <summary>
    /// The three summon/hide tunables as one immutable value, swapped by a single reference write
    /// (D5 / ticket c): they are now Settings, so the owner can change them while the controller
    /// runs on the gaze thread. One record, like <see cref="Geometry"/>, because a half-applied
    /// set (a new dwell against an old depth) would be a summon band nobody configured.
    /// </summary>
    private sealed record Timings(long HideDelayUs, long SummonDelayUs, double OffScreenMarginPx,
        double SideMarginPx, double SideDepthPx);

    private volatile Timings _timings;   // hide: run of "gaze off toolbar"; summon: run of "gaze past docked edge"

    /// <summary>
    /// How far BACK ONTO the screen (px, along the docked axis, raw tracker coordinates) the gaze
    /// must be before a started summon run is given up. A run that has started is wobble-tolerant:
    /// the gaze falling back across the summon threshold, or even onto the first pixels of the
    /// screen, is the tracker's noise at the screen edge, not the owner changing their mind.
    /// 30 px was read off the owner's logs (12.-21.11, 93 logged resets): 86 of 93 resets ended on
    /// a sample still off-screen (80) or within the first 13 px on screen (6); the other 7 were a
    /// real look away (43, 54, 166, 181, 534, 624, 1617 px). Anything from 20 to 40 px splits the
    /// logged resets identically; 30 is the middle. At 200 % that is 15 DIP, inside the toolbar
    /// band's own height.
    /// </summary>
    internal const double ClearReturnMarginPx = 30;
    private readonly Func<bool>? _calibrationActive;
    private readonly Func<PhysicalPoint, PhysicalPoint>? _toScreen;

    // ── Geometry (cached, physical px) ──
    /// <summary>
    /// Screen bounds and summon rectangle as one immutable value, swapped by a single reference
    /// write.
    /// </summary>
    /// <remarks>
    /// The screen size used to be two <c>readonly</c> doubles, so a resolution change could never
    /// be applied — and the summon rectangle, the escape hatch a user reaches for when anything
    /// else has gone wrong, was measured against a screen that no longer existed.
    /// <para>
    /// They are one record because they must change TOGETHER. Refreshing the rect and the bounds
    /// independently is the failure this fix exists to avoid a subtler form of: the summon region
    /// would be expressed in the new geometry while <see cref="IsPastDockedEdge"/> still tested
    /// against the old screen, so the toolbar could become unreachable with no bug anywhere in the
    /// logic. The surrounding comment's tolerance for a one-sample-stale rect is about a rect that
    /// is merely OLD; it was never a tolerance for a rect and a screen size that disagree.
    /// </para>
    /// </remarks>
    private sealed record Geometry(double ScreenW, double ScreenH, PhysicalRect ToolbarRect);

    private volatile Geometry _geometry;
    private string _edge; // "Top"/"Bottom"/"Left"/"Right" — settable (changes on DockedEdge edit)
    private string _edgeKey; // lower-cased _edge, normalized once so IsPastDockedEdge doesn't allocate per sample
    private volatile bool _enabled; // mutable: re-evaluated when IsDocked changes at runtime

    // ── Runtime state ──
    // _suspended / _paused / _enabled / _state are written on the UI thread (SetSuspended / SetPaused /
    // UpdateEnabled / ResetToVisible) and read in Feed() (gaze thread) → marked volatile, mirroring
    // the ModalInteractionState.KeyboardVisible / .SettingsOpen flags (read in
    // ToolbarLifecycleCoordinator.SetupGazeRouting's early-out). The two anchor fields below are written by UI-thread resets
    // (SetSuspended/UpdateEnabled) and by Feed on the gaze thread; long is wider than 32 bits so C#
    // forbids `volatile long` (CS0677) — accesses go through Volatile.Read/Volatile.Write instead,
    // which provides the same acquire/release semantics the comment intended.
    // _visibility is written once by Attach() before the GazeSampled subscription begins
    // (happens-before guarantee), so it need not be volatile; marking it would be purely defensive.
    //
    // _edge and _edgeKey are written on the UI thread (UpdateEdge) and read on the gaze thread;
    // they're not marked volatile. A stale edge would at worst cause a one-sample-stale decision
    // (acceptable — the same one-frame-stale rationale ModalInteractionState uses for its
    // KeyboardVisible/SettingsOpen flags).
    //
    // The rect is NO LONGER among them. It moved into the volatile _geometry record alongside the
    // screen bounds, because the two must change together: this comment's tolerance was for a rect
    // that is merely OLD, and it was never a tolerance for a rect and a screen size that disagree —
    // that combination can leave the toolbar unsummonable, which is a lockout rather than a stale
    // frame. Torn reads of the rect are gone as a side effect: a record swap is one reference write.
    //
    // Sentinel discipline: long.MinValue means "unseeded / not counting". Do NOT use 0 — real
    // tracker timestamps carry an arbitrary large epoch (TobiiStreamEngineProvider monotonic µs),
    // and the tests start at t=0, so 0 is a legitimate value that must not be overloaded with
    // "no active run" semantics (that bug caused both test failures and instant-hide-at-launch).
    public enum State { Visible, Hidden }
    private const long Unseeded = long.MinValue;
    // Longest stretch without a valid sample (invalid frames, or no frames at all) the Hidden-case
    // summon run survives; measured between the valid samples on either side of it. 400 ms keeps
    // the longest invalid stretch in the user's 443 s recording (302 ms) without being anything
    // like a walk-away: longer means the user was not there for the run, so the next valid sample
    // starts a fresh one.
    private const long SummonGapCapUs = 400_000;
    private volatile State _state = State.Visible;
    private long _hideAnchorUs = Unseeded;   // Visible: timestamp of the start of the current off-toolbar run (or last on-toolbar sample)
    private long _summonRunUs = Unseeded;     // Hidden:  start of the current sustained past-edge run
    private volatile bool _suspended;
    private volatile bool _paused;

    // The filling edge cue (D5 / ticket a). A live summon run shows a strip along the docked edge
    // that fills over the summon dwell: the owner is looking past the edge, off-screen, and
    // nothing else tells them "coming" or "hold on". _cueStep is the last quantized progress sent
    // to the seam (-1 = the cue is not up); Interlocked, because EndSummonRun is also reached from
    // UI-thread resets (SetSuspended, ResetToVisible, ...) while Feed runs on the gaze thread.
    // The cue appears only once the run is CueShowAfterUs old — the same 100 ms gate as the
    // logged run lines — so a one-sample flick past the edge does not flash a window.
    private const long CueShowAfterUs = 100_000;

    // The live summon run's progress (D5 / ticket b): the time spent advancing, gaze thread only.
    // _summonRunUs stays the run's START (the log lines measure from it); these carry the freeze
    // rule. FreezeCapUs mirrors SummonGapCapUs: a run that goes longer than the longest honest gap
    // WITHOUT crediting a single interval is not a dip any more — the owner is reading the top
    // row — and ends. The freeze clock restarts only when an interval is CREDITED (two consecutive
    // advancing samples); a lone advancing sample between frozen ones does not restart it
    // (review F1a: it used to, so a stream alternating "just off-screen" / "the first 30 px"
    // kept a run alive for 20 s and a short look then completed it).
    private const long FreezeCapUs = 400_000;
    private long _summonProgressUs;
    private long _summonLastUs;
    private long _summonFrozenSinceUs = Unseeded;
    private bool _summonPrevOffScreen;
    private const int CueSteps = 25;
    private int _cueStep = -1;
    private long _cueLastEmitUs;

    // The cue is re-sent at least this often while a run is alive, whether or not its step moved:
    // the cue window's own watchdog (600 ms) takes the strip down when updates stop, and a run
    // can legitimately go several hundred ms without gaining a step (frozen, or a long dwell
    // with small steps). Review F5.
    private const long CueRefreshUs = 200_000;

    /// <summary>
    /// How far past the screen edge (px) a sample must be to ADVANCE a live summon run; samples
    /// between the edge and this line FREEZE it like the first pixels on screen do. The inner line
    /// is <c>min(AdvanceInsetCapPx, summon depth)</c>, so it can never lie beyond the depth that
    /// starts a run (the depth setting's floor is 20 px, so today it is always 20).
    /// <para>
    /// WHY 20 (D5 fixup-01, review F1b; the coordinator's ruling "go -20" after the table below).
    /// The tracker's noise at the screen edge is CORRELATED (AR(1)), which makes runs of
    /// consecutive samples in the 0..-10 px strip common; a plain "any off-screen sample
    /// advances" rule let a glance past the edge followed by READING the top row (tabs, title
    /// bars) complete a summon. Real controller, 2000 attempts per cell, 33 Hz, sigma 15 px,
    /// 3 s of reading after the glance, rho 0.7 (rho 0.5 in brackets). Columns: any off-screen
    /// sample advances / inner line -10 / inner line -20 (shipped).
    /// <code>
    /// false summon after a glance        y&lt;0           y&lt;-10         y&lt;-20
    ///   150 ms glance, read at +5       28.8 [19.4]    4.3 [0.6]     0.0 [0.0]
    ///   150 ms glance, read at +10       9.7 [ 4.0]    0.3 [0.1]     0.0 [0.0]
    ///   330 ms glance, read at +5       54.2 [48.0]   18.0 [10.7]    2.4 [0.3]
    ///   330 ms glance, read at +10      29.6 [20.1]    6.4 [ 1.9]    0.3 [0.0]
    ///   330 ms glance, read at +20       4.9 [ 1.1]    0.2 [0.0]     0.0 [0.0]
    /// reach, gaze resting at y          y&lt;0           y&lt;-10         y&lt;-20
    ///   -45                             97.4 [99.4]   97.4 [99.4]   96.9 [99.2]
    ///   -55                             99.8 [100 ]   99.8 [100 ]   99.8 [100 ]
    ///   -70                             100  [100 ]   100  [100 ]   100  [100 ]
    /// </code>
    /// A wall-clock cap on the run (dwell + 600 ms) was measured as variant (ii) and barely helped
    /// (330 ms glance at +5: 51.9 %), so it was not shipped.
    /// </para>
    /// <para>
    /// THE COST, stated honestly: the inner line also trims the shallow-hover path (a hover that
    /// touches -50 once and then sits in -50..0 used to keep advancing). Hover held for 3 s at
    /// rho 0.7, any off-screen sample advances / inner line -20 (re-measured on the shipped
    /// rule): at -30 97.5 / 96.3 %, at -25 89.2 / 80.8 %, at -20 68.8 / 48.4 %, at -15 43.0 /
    /// 16.9 %, at -10 18.6 / 3.2 %, at -5 6.9 / 0.1 %; held for 1 s the shipped rule gives -30
    /// 45.7 %, -25 23.4 %, -20 8.7 %, -10 0.3 %. So at the default depth a shallow look at -25
    /// held for 3 s STILL summons four times in five, and one at -10 almost never does. Today's
    /// rule summoned none of these.
    /// </para>
    /// </summary>
    internal const double AdvanceInsetCapPx = 20;

    /// <summary>Replay-only override of the inner line (the variant table compares 0 / 10 / 20).
    /// Production never sets it.</summary>
    internal double? AdvanceInsetOverridePx { get; init; }

    /// <summary>The summon run is over (fired, given up, or reset from outside): clear its start
    /// and take the cue down. The ONLY place _summonRunUs is cleared, so the cue can never outlive
    /// its run.</summary>
    private void EndSummonRun()
    {
        Volatile.Write(ref _summonRunUs, Unseeded);
        if (Interlocked.Exchange(ref _cueStep, -1) >= 0)
            _visibility?.HideSummonCue();
    }

    // The guide-hidden hold (spec §5 claim 6): the first-run guide hides the toolbar on steps
    // 1–4/6–8. While held, the two shipped paths that would resurrect a hidden toolbar — the
    // async ForceShow inside SetSuspended, and ReassertVisibility's else-branch SetActive(true)
    // (calibration transitions) — are suppressed; release restores unconditionally (r4 F5).
    // ORDER: arm the hold BEFORE SetSuspended(true) — SetSuspended posts its ForceShow when
    // Hidden, and a hold armed after loses that race (r1 F11).
    private bool _guideHiddenHold;

    // Diagnostic-transition trackers (gaze thread only, Feed is their only writer). See _diagnostics.
    private bool _lastSampleOnToolbar;
    private bool _lastSampleValid = true;

    // Summon-start lines are persist-gated like the reset lines: a gaze flickering across the
    // threshold starts and resets a run every few samples, and an ungated start line would log at
    // up to half the sample rate. The flag marks the CURRENT run as logged; cleared on run start,
    // on the threshold transition and by nothing else.
    private bool _summonStartLogged;

    // What the live run's START sample was judged against (D5b), for its log line: the line is
    // written 100 ms later, when the gaze may be elsewhere along the edge. Gaze-thread only.
    private double _summonRunDepthPx;
    private bool _summonRunBeside;

    // The summon margin band (past the screen edge, short of the summon threshold — see
    // IsInsideSummonMarginBand). Entry is logged only after the band has held for the same 100 ms
    // the run lines use, so flicker at the threshold logs nothing; invalid samples freeze the band
    // state (a blink while hovering must not read as "left the band"). Both gaze-thread-only.
    private long? _marginBandSinceUs;
    private bool _marginBandLogged;

    // Timestamp of the last VALID sample seen while Hidden; null on entry to Hidden. The Hidden
    // case returns early on invalid samples (spec §State machine: "Invalid samples reset neither
    // timer"), so this is what measures the gap that ends a summon run: on the next valid sample, a
    // stretch longer than SummonGapCapUs means the user was away — invalid frames, or no frames at
    // all, because a walk-away's TIMED_OUT storm sends neither — and the run is killed rather than
    // resumed. Gaze-thread only.
    private long? _lastValidHiddenUs;

    // ── Output seam ──
    private IToolbarVisibility? _visibility;

    // Optional diagnostic sink (production wiring: Serilog; tests: null). The 2026-09-26 field
    // failure — a hide with no summon for 25 s of edge gaze — was undiagnosable from the log
    // because the summon run's start/reset and every state write were silent. These lines exist
    // to make one real run decisive. Every call site is edge-triggered or persist-gated, never
    // per sample: state writes (SetPaused/SetSuspended, change-only), sample-validity flips,
    // toolbar-rect enter/leave, summon-run start/reset/threshold gated to runs of ≥100 ms, and
    // the margin-band enter/leave gated to holds of ≥100 ms.
    private Action<string>? _diagnostics;

    public ToolbarAutoHideController(bool enabled, string edge, double screenW, double screenH,
        PhysicalRect toolbarRect, int hideDelayMs, int summonDelayMs, double offScreenMarginPx,
        Func<bool>? calibrationActive = null,
        Func<PhysicalPoint, PhysicalPoint>? toScreen = null,
        double sideMarginPx = 0,
        double sideDepthPx = 0)
    {
        _enabled = enabled;
        _edge = edge;
        _edgeKey = edge.ToLowerInvariant();
        _geometry = new Geometry(screenW, screenH, toolbarRect);
        _timings = new Timings(hideDelayMs * 1000L, summonDelayMs * 1000L, offScreenMarginPx,
            sideMarginPx, sideDepthPx);
        _calibrationActive = calibrationActive;
        _toScreen = toScreen;
    }

    /// <summary>Binds the diagnostic sink. Call once during wiring, before the first sample.</summary>
    internal void AttachDiagnostics(Action<string> sink) => _diagnostics = sink;

    private void Diag(string message) => _diagnostics?.Invoke(message);

    /// <summary>Binds the output seam. Real wiring passes an OverlayManager adapter; tests pass a fake.</summary>
    public void Attach(IToolbarVisibility visibility)
    {
        _visibility = visibility;
        visibility.PositionIndicator(_edge);
    }

    /// <summary>Whether the controller is currently suspended. Test-visible read of <see cref="_suspended"/>
    /// (mirrors <see cref="QuickActionsSummonController.IsSuspended"/>).</summary>
    internal bool IsSuspended => _suspended;

    // ── Configuration setters (called from ToolbarLifecycleCoordinator on the UI thread) ──

    public void SetPaused(bool paused)
    {
        // No-change early-out, mirroring SetSuspended below. Load-bearing, not tidiness:
        // ToolbarLifecycleCoordinator mirrors EVERY StateChangedMessage into this method, and
        // that message fires on each Fixation<->FreeLook flip — several times a second during
        // ordinary gaze. Without the guard, a hidden toolbar re-asserted the hide below at roughly
        // 1.4 Hz forever, each time costing a dispatcher hop, a DwellDetector.ResetAllState (via
        // the adapter's SetActive(false)) and a Hide() on an already-hidden window — all on the
        // UI thread that renders the gaze cursor and services dwell. A 2026-09-07 live run
        // measured 129 such re-asserts against 3 real hides.
        if (paused == _paused) return;
        _paused = paused;
        Diag($"paused={paused} (state={_state})");

        // Paused hides like any other state (owner decision 2026-09-26, after that day's
        // instrumented run; it reverses the 2026-09-24 trap guard): the toolbar auto-hides while
        // paused, and the way back is the edge summon the pause-indicator strip marks, then dwell
        // Play. The 2026-09-24 log (the stranding the trap guard answered) shows 10 paused summons
        // and 11 paused auto-hides, and no resume followed any of them — the summon worked. The
        // whole way back is now observed: the user's logs show paused → summon → resume on
        // 2026-09-28 (20:29:53) and twice on 2026-09-30 (02:54:13 → 02:54:27; 02:55:01 Paused →
        // 02:57:10 summoned → 02:57:12 FreeLook), and ToolbarPausedReturnTests walks
        // paused → Hidden → summon → Play → resume headless on all four edges at 3840×2400.
        // Caveats: tray actions don't log, so the live resumes are very likely gaze, not provable
        // from the log; and "observed" is not "always taken" — the same logs hold paused summons
        // with no resume, which tools/paused_session_scan.py flags and cannot tell apart from a
        // deliberately parked pause. The tray ForceShow remains the non-gaze escape hatch.
        //
        // If the band is already HIDDEN, no hide/show transition will fire to carry the pause
        // change into the visibility seam — re-assert the hide, keeping the seam and toolbar dwell
        // consistent with the Hidden state (dwell re-deactivated, window re-hidden). HideToolbar
        // does NOT touch the pause indicator under the strip-neutral contract (spec H1): the
        // paused argument only reaches the adapter's log, and the strip's own mirror in
        // ToolbarLifecycleCoordinator commands it on the same StateChangedMessage.
        if (_state == State.Hidden && _enabled && !_suspended)
            _visibility?.HideToolbar(paused);
    }

    public void SetSuspended(bool suspended)
    {
        if (suspended == _suspended) return;
        _suspended = suspended;
        Diag($"suspended={suspended} (state={_state})");
        if (suspended)
        {
            // Recover from hidden so the user isn't stranded while the Settings window is up (the
            // keyboard no longer suspends auto-hide — its escape is the edge-bar Close; see the
            // 2026-09-10 keyboard spec).
            if (_state == State.Hidden && _enabled && !_guideHiddenHold)
                _visibility?.ForceShow();
            if (!_guideHiddenHold)
                _state = State.Visible;
            Volatile.Write(ref _hideAnchorUs, Unseeded);  // unsuspend starts a fresh hide countdown
            EndSummonRun();
        }
        else
        {
            // Just unsuspended: reset the hide countdown so it doesn't instantly hide.
            Volatile.Write(ref _hideAnchorUs, Unseeded);
        }
    }

    /// <summary>The first-run guide's hold: while true the controller stays hidden and deaf to
    /// ForceShow/ReassertVisibility re-arms, whatever SetSuspended says.</summary>
    public void SetGuideHiddenHold(bool held)
    {
        _guideHiddenHold = held;
        if (held)
        {
            _state = State.Hidden;
            _visibility?.HideToolbar(_paused);
            Volatile.Write(ref _hideAnchorUs, Unseeded);
            EndSummonRun();
            _lastValidHiddenUs = null;
        }
    }

    /// <summary>
    /// Re-asserts the controller's current visibility + dwell activity. Call when an external
    /// dwell suppressor (calibration) ends, so re-activation respects a hide that occurred while
    /// the suppressor held Feed in early-return. Without this, a terminal calibration state
    /// (Active/Failed/Idle) blind-activates dwell even when the toolbar has since auto-hidden —
    /// leaving Close dwellable with no toolbar visible.
    /// </summary>
    /// <remarks>
    /// State-aware counterpart to a blind <see cref="IToolbarVisibility.SetActive"/>(true). When the
    /// controller is Hidden (and enabled, not suspended), re-asserts the hide so dwell stays
    /// deactivated AND the toolbar stays hidden; otherwise activates dwell. This is what makes the
    /// auto-hide controller the single source of truth for re-activation instead of the calibration
    /// handler at <see cref="EventCoordinator"/>.
    /// </remarks>
    public void ReassertVisibility()
    {
        if (_visibility == null) return;
        if (_state == State.Hidden && _enabled && !_suspended && !_guideHiddenHold)
            _visibility.HideToolbar(_paused);   // re-asserts hide AND SetActive(false)
        else if (!_guideHiddenHold)
            _visibility.SetActive(true);
    }

    /// <summary>Refreshes the cached toolbar rect (call on the UI thread after layout/dock changes).</summary>
    public void UpdateToolbarRect(PhysicalRect rect)
    {
        var g = _geometry;
        _geometry = new Geometry(g.ScreenW, g.ScreenH, rect);
    }

    /// <summary>The currently docked edge ("Top"/"Bottom"/"Left"/"Right") — the whole-edge summon
    /// band's only input (corner fix 2026-10-17, fixup 01: no span, the gate has no x-range test).</summary>
    internal string Edge => _edge;

    /// <summary>
    /// Re-publishes the screen bounds and the summon rectangle together after a display,
    /// resolution or scaling change.
    /// </summary>
    /// <remarks>
    /// One call rather than a bounds setter plus <see cref="UpdateToolbarRect"/>, because the two
    /// values are only meaningful with respect to each other: a rect from the new screen judged
    /// against the old bounds (or the reverse) can leave the toolbar permanently unsummonable.
    /// Making the pair inseparable in the API is what stops a future caller updating one and
    /// forgetting the other.
    /// </remarks>
    public void UpdateGeometry(double screenW, double screenH, PhysicalRect toolbarRect)
    {
        if (screenW <= 0 || screenH <= 0) return;   // transient 0x0 during a mode switch
        _geometry = new Geometry(screenW, screenH, toolbarRect);
    }

    /// <summary>
    /// Applies the owner's hide delay, summon dwell and summon depth (D5 / ticket c). Takes effect
    /// from the next sample; a summon run already counting keeps its start and is judged against
    /// the new dwell, which is the only sane reading of "the dwell is now 600 ms".
    /// </summary>
    public void UpdateTimings(int hideDelayMs, int summonDelayMs, double offScreenMarginPx) =>
        _timings = _timings with
        {
            HideDelayUs = hideDelayMs * 1000L,
            SummonDelayUs = summonDelayMs * 1000L,
            OffScreenMarginPx = offScreenMarginPx,
        };

    /// <summary>
    /// Applies the side rule (D5b): the toolbar's span is its rectangle plus
    /// <paramref name="sideMarginPx"/> at each end along the docked edge, and a summon run starting
    /// beside that span must reach <paramref name="sideDepthPx"/> past the edge. A side depth at or
    /// below the summon depth is no rule at all. Takes effect from the next sample; a live run is
    /// not re-judged, because the rule only decides where a run STARTS.
    /// </summary>
    public void UpdateSideSummon(double sideMarginPx, double sideDepthPx) =>
        _timings = _timings with { SideMarginPx = sideMarginPx, SideDepthPx = sideDepthPx };

    /// <summary>Refreshes the active docked edge (call when DockedEdge changes in settings).</summary>
    public void UpdateEdge(string edge)
    {
        _edge = edge;
        _edgeKey = edge.ToLowerInvariant();
    }

    /// <summary>
    /// Re-evaluates enablement (call when IsDocked changes at runtime). If transitioning to
    /// disabled, force-shows the toolbar and resets to Visible so a now-floating toolbar doesn't
    /// auto-hide. Idempotent on no-op transitions.
    /// </summary>
    public void UpdateEnabled(bool enabled)
    {
        if (enabled == _enabled) return;
        _enabled = enabled;
        if (!enabled && _visibility != null)
        {
            _visibility.ForceShow();
            _state = State.Visible;
            Volatile.Write(ref _hideAnchorUs, Unseeded);
            EndSummonRun();
        }
    }

    // ── The pure decision (gaze thread) ──

    /// <summary>
    /// Feeds one raw gaze sample and applies any state transition. Returns the resulting state.
    /// Pure with respect to external effects — only touches <see cref="_visibility"/> on transitions.
    /// </summary>
    public State Feed(GazePoint sample, long timestampUs)
    {
        if (!_enabled || _suspended || _visibility == null)
            return _state;
        if (_calibrationActive?.Invoke() == true)
            return _state; // suspended during calibration

        // Sample validity is tracked in BOTH states, edge-triggered. While Hidden the summon
        // decision reads raw coordinates, so "never attempted" must be distinguishable from "gaze
        // was lost" and from "hovering short of the threshold" — the silent six minutes of
        // 2026-09-26 23:19–23:25 (Hidden, no line at all) is exactly what Visible-only tracking
        // could not see.
        if (!sample.IsValid)
        {
            if (_lastSampleValid)
                Diag("gaze samples went INVALID (hide/summon tests skip these)");
            _lastSampleValid = false;
        }
        else if (!_lastSampleValid)
        {
            Diag("gaze samples valid again");
            _lastSampleValid = true;
        }

        switch (_state)
        {
            case State.Visible:
            {
                // Paused runs the same countdown as unpaused (owner decision 2026-09-26, reversing
                // the 2026-09-24 trap guard): the band hides under paused gaze exactly as it does
                // unpaused, and the Hidden case below summons it back with no pause gate. The way
                // back while paused: past-edge gaze (the pause-indicator strip marks that edge),
                // then dwell the Play toggle.

                // The rect is screen geometry captured from the live window, but the sample arrives
                // pre-calibration (GazeSampled fires before the calibration transform in
                // GazeEngine.OnGazePoint). Map into screen space for THIS test only — and only for
                // valid samples: an invalid one pays no mapper call. IsPastDockedEdge below keeps
                // raw coordinates: off-screen gaze is outside the transform's fitted domain.
                if (!sample.IsValid)
                {
                    // Blink: ignored, does NOT reset the hide countdown (per spec). The validity
                    // flip already logged above.
                }
                else
                {
                    var probe = _toScreen is null
                        ? new PhysicalPoint(sample.X, sample.Y)
                        : _toScreen(new PhysicalPoint(sample.X, sample.Y));
                    if (_geometry.ToolbarRect.Contains(probe.X, probe.Y))
                    {
                        if (!_lastSampleOnToolbar)
                            Diag("gaze entered the toolbar rect");
                        _lastSampleOnToolbar = true;

                        // Gaze on toolbar — anchor to "now" so the hide countdown measures time since
                        // the LAST on-toolbar sample (a later off-toolbar run resumes the count from here).
                        Volatile.Write(ref _hideAnchorUs, timestampUs);
                    }
                    else
                    {
                        if (_lastSampleOnToolbar)
                            Diag("gaze left the toolbar rect");
                        _lastSampleOnToolbar = false;

                        // Off-toolbar run. Seed the anchor on the first such sample, then measure elapsed.
                        var anchor = Volatile.Read(ref _hideAnchorUs);
                        if (anchor == Unseeded)
                        {
                            anchor = timestampUs;
                            Volatile.Write(ref _hideAnchorUs, anchor);
                        }
                        if (timestampUs - anchor >= _timings.HideDelayUs)
                        {
                            Diag($"hide fired after {(timestampUs - anchor) / 1000} ms off-toolbar");
                            _state = State.Hidden;
                            EndSummonRun();
                            _lastValidHiddenUs = null; // the first Hidden sample measures its own gap
                            _visibility.HideToolbar(_paused);
                        }
                    }
                }
                break;
            }

            case State.Hidden:
            {
                // A blink is not a broken summon run (spec §State machine: "Invalid samples reset
                // neither timer", and this is now the only gaze way out of Paused, so forgiving
                // beats precise): skip the run test and let the run keep counting through the gap.
                if (!sample.IsValid)
                    return _state;

                // The gap that DOES end a run is measured between the valid samples on either side
                // of it, so it covers invalid frames and frame silence alike (a walk-away ends in a
                // TIMED_OUT storm, where no callbacks arrive at all). A run that straddles a gap
                // longer than SummonGapCapUs is dead; this sample seeds a fresh one below.
                if (_lastValidHiddenUs is long lastValid
                    && timestampUs - lastValid > SummonGapCapUs
                    && Volatile.Read(ref _summonRunUs) != Unseeded)
                {
                    EndSummonRun();
                    _summonStartLogged = false;
                }
                _lastValidHiddenUs = timestampUs;

                // The depth a run starting at THIS sample must reach: the summon depth, or the deeper
                // side depth beside the toolbar's span (D5b).
                var startDepth = StartDepthPx(sample, out var beside);

                // The summon margin band: past the screen edge but short of the summon threshold
                // (top: -50 ≤ raw y < 0; -100 beside the toolbar). This is where a user summaring too
                // shallowly sits — the state the log previously could not distinguish from not trying
                // at all. Entry is logged only after the band has held 100 ms, exit only if entry
                // logged, and invalid samples freeze the band state (a blink while hovering is not a
                // leave).
                if (sample.IsValid)
                {
                    var inBand = IsInsideSummonMarginBand(sample, startDepth);
                    if (inBand)
                    {
                        _marginBandSinceUs ??= timestampUs;
                        // Not inside a LIVE run (review F3): a run's gaze sits in the band all the
                        // time now, and its summon is a success, not a "short of the threshold".
                        if (!_marginBandLogged && timestampUs - _marginBandSinceUs.Value >= 100_000
                            && Volatile.Read(ref _summonRunUs) == Unseeded)
                        {
                            _marginBandLogged = true;
                            Diag(string.Create(
                                System.Globalization.CultureInfo.InvariantCulture,
                                $"raw gaze inside the summon margin band for 100+ ms (raw y={sample.Y:F0}, x={sample.X:F0}, margin={startDepth:F0}) — short of the summon threshold"));
                        }
                    }
                    else if (_marginBandSinceUs is not null)
                    {
                        if (_marginBandLogged)
                            Diag("raw gaze left the summon margin band");
                        _marginBandLogged = false;
                        _marginBandSinceUs = null;
                    }
                }

                // A run STARTS only past the summon threshold, but once started it survives wobble
                // (D5 / ticket b). The 12.-21.11 logs show the gaze hovering AT the threshold: 86 of
                // 93 logged resets were a sample still off-screen or within 13 px of the edge,
                // tracker noise, and each one threw away up to 420 ms of a summon the owner was
                // making. Three zones along the docked axis, for a LIVE run:
                //   - past the inner line (AdvanceInsetCapPx, 20 px past the edge, short of the
                //     summon threshold included): the gaze is still looking out; the run ADVANCES;
                //   - from the inner line to ClearReturnMarginPx on screen: the run FREEZES — it
                //     keeps its progress but gains none, so reading the top row of the screen
                //     (tabs, title bars) cannot complete a summon; a run that credits no interval
                //     for FreezeCapUs ends;
                //   - ClearReturnMarginPx or more on screen: clearly back; the run ENDS.
                // Progress is the time spent advancing, counted over an interval only when both its
                // samples advance (a dip costs its whole interval, never gains).
                var runStart = Volatile.Read(ref _summonRunUs);
                // The side depth only decides where a run STARTS; a live run is judged against the
                // summon depth and the inner line wherever the gaze goes along the edge. (For a live
                // run the depth passed here cannot change the outcome: anything past either depth is
                // already past the inner line, so the choice below states intent only.)
                var pastEdge = IsPastDockedEdge(sample,
                    runStart == Unseeded ? startDepth : _timings.OffScreenMarginPx);

                var keep = pastEdge;
                var advancing = IsAdvancing(sample);   // the inner line is min(cap, depth), so past-the-depth always advances
                if (runStart != Unseeded && !pastEdge)
                {
                    if (IsClearlyBackOnScreen(sample))
                        keep = false;
                    else if (advancing)
                        keep = true;
                    else
                    {
                        // Frozen: the clock for the freeze cap starts at the last advancing sample.
                        if (_summonFrozenSinceUs == Unseeded) _summonFrozenSinceUs = _summonLastUs;
                        keep = timestampUs - _summonFrozenSinceUs <= FreezeCapUs;
                    }
                }

                if (keep)
                {
                    if (runStart == Unseeded)
                    {
                        runStart = timestampUs;
                        Volatile.Write(ref _summonRunUs, runStart);
                        _summonProgressUs = 0;
                        _summonLastUs = timestampUs;
                        _summonPrevOffScreen = true;       // the start sample is past the edge
                        _summonFrozenSinceUs = Unseeded;
                        _summonStartLogged = false;
                        _summonRunDepthPx = startDepth;
                        _summonRunBeside = beside;
                    }
                    else
                    {
                        if (advancing && _summonPrevOffScreen)
                        {
                            _summonProgressUs += timestampUs - _summonLastUs;
                            _summonFrozenSinceUs = Unseeded;   // only a CREDITED interval restarts the freeze clock
                        }
                        _summonPrevOffScreen = advancing;
                        _summonLastUs = timestampUs;
                    }
                    if (_summonProgressUs >= _timings.SummonDelayUs)
                    {
                        _state = State.Visible;
                        EndSummonRun();
                        Volatile.Write(ref _hideAnchorUs, timestampUs); // start the post-summon hide countdown fresh
                        _summonStartLogged = false;
                        _marginBandLogged = false;
                        _marginBandSinceUs = null;
                        Diag("summon threshold reached");
                        _visibility.ShowToolbar();
                    }
                    else
                    {
                        EmitCue(_summonProgressUs, timestampUs);
                    }

                    if (!_summonStartLogged && timestampUs - runStart >= 100_000 && _state == State.Hidden)
                    {
                        // Gated to runs of ≥100 ms exactly like the reset line below: a flicker
                        // across the threshold starts a run per sample-pair, and an ungated start
                        // line would log at up to half the sample rate. (2cc6745c's commit message
                        // wrongly claimed this gate already covered the start line.)
                        _summonStartLogged = true;
                        Diag(string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"summon run started (raw y={sample.Y:F0}, x={sample.X:F0}, margin={_summonRunDepthPx:F0}{(_summonRunBeside ? ", beside the toolbar" : "")})"));
                    }
                }
                else
                {
                    // Condition broken — reset the summon countdown. Only a run that lasted ≥100 ms
                    // is worth a line; together with the gated start line, threshold flicker is
                    // silent and a real attempt leaves exactly two lines (started + reset). The
                    // sample is guaranteed valid here (invalid samples returned above), so this
                    // line can never print the provider's invalid sentinel (raw y=0, x=0) as a
                    // position — the misleading "jump to the top-left corner" the r1 review named.
                    if (runStart != Unseeded)
                    {
                        EndSummonRun();
                        LogRunReset(runStart, timestampUs, sample);
                    }
                }
                break;
            }
        }

        return _state;
    }

    /// <summary>The reset line, gated to runs of 100 ms or more exactly like the start line.</summary>
    private void LogRunReset(long runStart, long timestampUs, GazePoint sample)
    {
        if (timestampUs - runStart >= 100_000)
            Diag(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"summon run reset after {(timestampUs - runStart) / 1000} ms (raw y={sample.Y:F0}, x={sample.X:F0})"));
    }

    /// <summary>Sends the live run's progress to the cue seam when its quantized step moves, and at
    /// least every <see cref="CueRefreshUs"/> otherwise (the window's watchdog needs the heartbeat).</summary>
    private void EmitCue(long progressUs, long timestampUs)
    {
        if (progressUs < CueShowAfterUs) return;
        var t = _timings;
        var step = (int)Math.Min(CueSteps, Math.Max(0, progressUs * CueSteps / Math.Max(1, t.SummonDelayUs)));
        var previous = Interlocked.Exchange(ref _cueStep, step);
        if (previous == step && timestampUs - _cueLastEmitUs < CueRefreshUs) return;
        _cueLastEmitUs = timestampUs;
        _visibility?.SetSummonCue((double)step / CueSteps);
    }

    // Deliberately on raw tracker coordinates while the rect test in Feed maps through the
    // calibration transform: off-screen gaze lies outside the domain the transform was fit to, and
    // extrapolating there is less trustworthy than not mapping at all.
    //
    // The residual is worth naming rather than leaving implicit: the summon threshold and the rect
    // edge are then measured in different spaces, so the point where a summon triggers sits a
    // calibration-offset away from where the toolbar visually ends. Small in practice — Load rejects
    // any transform that deviates far from identity — but it is the same class of mismatch Fix 4
    // removed from the rect test, not an absence of one.
    private bool IsPastDockedEdge(GazePoint s, double margin)
    {
        if (!s.IsValid) return false; // invalid samples never summon (per spec)

        // One read of the geometry, so both branches of the switch and any future multi-axis test
        // are judged against the same screen. Two reads could straddle a display change.
        var g = _geometry;
        return _edgeKey switch
        {
            "top"    => s.Y < -margin,
            "bottom" => s.Y > g.ScreenH + margin,
            "left"   => s.X < -margin,
            "right"  => s.X > g.ScreenW + margin,
            _        => false, // unknown/malformed edge never summons (defensive)
        };
    }

    /// <summary>
    /// How far past the docked edge a summon run starting at this sample must reach (D5b, owner's
    /// pick I1): the summon depth within the toolbar's span along that edge, the side depth beside
    /// it (<paramref name="beside"/>), and never shallower than the summon depth.
    /// <para>
    /// WHILE PAUSED there is no side rule: the whole edge keeps the summon depth. The edge summon is
    /// a gaze way out of Paused and the pause strip marks the whole edge; a false summon while
    /// paused is harmless, a missed one is not.
    /// </para>
    /// <para>
    /// WHY: the 30.11 sitting's false summons all began beside the toolbar, where the browser's tabs
    /// are; the tracker reads that top row 25-45 px above the screen, so plain reading crossed the
    /// 50 px line. 23 of the 25 summons the owner then used began inside the span.
    /// </para>
    /// <para>
    /// The span test reads the raw sample against the toolbar rect, the same raw-versus-screen
    /// mismatch <see cref="IsPastDockedEdge"/> names; a 300 px margin dwarfs it. An unmeasured
    /// (empty) rect means no side rule: the toolbar must not get harder to reach exactly when its
    /// place is unknown.
    /// </para>
    /// </summary>
    private double StartDepthPx(GazePoint s, out bool beside)
    {
        var t = _timings;
        beside = false;
        if (_paused || t.SideDepthPx <= t.OffScreenMarginPx) return t.OffScreenMarginPx;

        var rect = _geometry.ToolbarRect;
        if (rect.Width <= 0 || rect.Height <= 0) return t.OffScreenMarginPx;

        beside = _edgeKey switch
        {
            "top" or "bottom" => s.X < rect.X - t.SideMarginPx || s.X > rect.X + rect.Width + t.SideMarginPx,
            "left" or "right" => s.Y < rect.Y - t.SideMarginPx || s.Y > rect.Y + rect.Height + t.SideMarginPx,
            _ => false,
        };
        return beside ? t.SideDepthPx : t.OffScreenMarginPx;
    }

    // Past the screen edge (by AdvanceInsetPx), whatever the summon depth: the zone where a live
    // run ADVANCES. Same raw-coordinate domain and one-geometry-read discipline as IsPastDockedEdge.
    private bool IsAdvancing(GazePoint s)
    {
        if (!s.IsValid) return false;
        var g = _geometry;
        var inset = AdvanceInsetOverridePx ?? Math.Min(AdvanceInsetCapPx, _timings.OffScreenMarginPx);
        return _edgeKey switch
        {
            "top"    => s.Y < -inset,
            "bottom" => s.Y > g.ScreenH + inset,
            "left"   => s.X < -inset,
            "right"  => s.X > g.ScreenW + inset,
            _        => false,
        };
    }

    // Same raw-coordinate domain and one-geometry-read discipline as IsPastDockedEdge: the gaze is
    // CLEARLY back on the screen once it is ClearReturnMarginPx inside the docked edge. The only
    // thing that ends a started summon run (D5 / ticket b). Edge-agnostic to the summon depth, so
    // a deep summon setting never makes a run harder to give up on.
    private bool IsClearlyBackOnScreen(GazePoint s)
    {
        if (!s.IsValid) return false;
        var g = _geometry;
        return _edgeKey switch
        {
            "top"    => s.Y >= ClearReturnMarginPx,
            "bottom" => s.Y <= g.ScreenH - ClearReturnMarginPx,
            "left"   => s.X >= ClearReturnMarginPx,
            "right"  => s.X <= g.ScreenW - ClearReturnMarginPx,
            _        => true, // unknown/malformed edge: nothing to hold a run for
        };
    }

    // Same raw-coordinate domain and one-geometry-read discipline as IsPastDockedEdge: the band
    // between the screen edge and the summon threshold (top: -depth ≤ raw y < 0, where the depth is
    // the one a run would have to reach to start here). Only the Hidden case consults it, for the
    // persist-gated margin-band line.
    private bool IsInsideSummonMarginBand(GazePoint s, double margin)
    {
        if (!s.IsValid) return false;
        var g = _geometry;
        return _edgeKey switch
        {
            "top"    => s.Y < 0 && s.Y >= -margin,
            "bottom" => s.Y > g.ScreenH && s.Y <= g.ScreenH + margin,
            "left"   => s.X < 0 && s.X >= -margin,
            "right"  => s.X > g.ScreenW && s.X <= g.ScreenW + margin,
            _        => false,
        };
    }

    // ── Test-only helpers (used by ToolbarAutoHideControllerTests) ──
    // (InternalsVisibleTo("EyeCtrl.App.Tests") IS declared from EyeCtrl.App now, so internal hooks
    //  are available — see QuickActionsSummonController.IsSuspended. These pre-existing helpers
    //  remain public for back-compat with the tests that drive them. Acceptable for a controller
    //  whose entire purpose is testable state transitions.)

    public void HideForTest(IToolbarVisibility vis)
    {
        _state = State.Hidden;
        vis.HideToolbar(_paused);
    }

    /// <summary>
    /// Test/tray-fallback hook: force the state machine to Visible and reset both run anchors,
    /// so the toolbar doesn't immediately re-hide after being force-shown.
    /// </summary>
    public void ResetToVisible()
    {
        _state = State.Visible;
        Volatile.Write(ref _hideAnchorUs, Unseeded);
        EndSummonRun();
    }

    /// <summary>Mirrors <see cref="ResetToVisible"/>: state → Hidden, anchors cleared, hidden via
    /// the adapter. Step-5 entry uses this so summon detection is live immediately (r4 F2).</summary>
    public void ResetToHidden()
    {
        _state = State.Hidden;
        _visibility?.HideToolbar(_paused);
        Volatile.Write(ref _hideAnchorUs, Unseeded);
        EndSummonRun();
        _lastValidHiddenUs = null;
    }

    // Expose state name for any future assertion diagnostics.
    public string StateName => _state.ToString();
}
