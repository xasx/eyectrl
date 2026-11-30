namespace EyeCtrl.App.Services.Coordinators;

using System.ComponentModel;
using EyeCtrl.App.Overlays;
using EyeCtrl.Core.Localization;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Services;
using EyeCtrl.Core.Settings;
using EyeCtrl.ViewModels;
using EyeCtrl.ViewModels.Messages;
using CommunityToolkit.Mvvm.Messaging;
using Serilog;

/// <summary>
/// Owns the drag surface of <see cref="EventCoordinator"/>: the <c>DragStarted</c> hook that presses
/// the mouse and raises the trail overlay, the drop/cancel message registrations, the drag-trail VM
/// binding (including the right-edge cancel/back buttons), and the global ESC-hatch subscription
/// that cancels an in-flight drag (issue #141). Extracted from <c>EventCoordinator</c> as part of
/// the sub-coordinator decomposition (cluster 4).
/// <para>
/// <b>The invariant this class owes the user: every <c>MouseDown</c> it issues is matched by a
/// <c>MouseUp</c>, on every exit path.</b> A <c>SendInput</c> button-down is global OS state that
/// outlives this process, so a drag left un-released does not end when the app does — the successor
/// starts in <c>FreeLook</c>, where the gaze engine moves the cursor, and the user's gaze becomes a
/// continuous drag they cannot stop. Worse, the instinctive response to a stuck drag is tray Exit or
/// Settings → Restart, which is exactly the path that cements it. Five paths therefore release:
/// drop, cancel, the fatal-exit last-gasp release, dispose, and a failure of the post-press trail
/// start. (F3 runs the drag's setup — overlay, anchor, cancel button — before the press, so a
/// failure there sends no press at all. The one step after the press, the message that starts the
/// trail view model, is guarded by its own catch: it drives the VM and its overlay updates, which
/// is exactly the kind of code the old post-press window contained, so a throw in it releases
/// before aborting rather than escaping with the button held.)
/// </para>
/// <para>
/// Those five paths all run IN this process. A hard kill (the Supervisor's force-kill, Task
/// Manager, a native crash) runs none of them, so the press is also recorded in the context's
/// <see cref="EventCoordinationContext.HeldButtonMarker"/> — written after the press and cleared by
/// <see cref="ReleaseHeldButton"/> after every successful release — which lets the Supervisor and
/// the next App startup undo it from outside (C3).
/// </para>
/// <para>
/// The drag-entry methods are <see langword="internal"/> so tests drive them directly, following
/// <see cref="QuickActionDispatcher"/>'s precedent (no reflection).
/// </para>
/// </summary>
internal sealed class DragCoordinator : CoordinatorBase
{
    /// <summary>
    /// The anchor the drag's Cancel/Back pair is placed against: the shared right-edge exit
    /// anchor every non-keyboard mode uses, so the out slot is the same absolute place here as
    /// in the action menu, manual selection, repeat and scroll.
    /// </summary>
    internal static PhysicalPoint ExitAnchorPhysical => ScreenGeometry.SharedRightEdgeExitAnchor();

    /// <summary>
    /// S8 B11 (sitting 07.11, owner decision): the drag's Cancel and Back no-drop zones are this
    /// many button radii wide, not the drawn button's own radius. With the zone equal to the ✕, the
    /// equally large drop disc dropped the window on a look 1 px beside it (drag 10 ended 145 px
    /// from the ✕ centre, radius 100 px). The buttons themselves — size and dwell — are unchanged;
    /// the two zones overlap (centres 120 DIP apart), which is fine because both mean "no drop".
    /// </summary>
    internal const double DragExitZoneRadiusFactor = 2.0;

    /// <summary>The Cancel/Back no-drop zone radius in physical px (100 DIP at the shipped sizes).</summary>
    internal static double ExitZoneRadiusPhysical =>
        DragExitZoneRadiusFactor * DpiHelper.LogicalToPhysicalX(UIConstants.ButtonRadius);

    private IDragTrailOverlay? _dragTrailOverlay;
    private PhysicalPoint _dragGrabOrigin;

    /// <summary>
    /// S8 B11: true from the press until the drag's end has been logged, so every drag end — drop,
    /// Cancel, ESC, lost gaze, Pause — writes exactly ONE <c>Drag: end</c> line, even when a second
    /// end path (a queued ESC behind a drop) runs after the first. UI thread only.
    /// </summary>
    private bool _dragEndPending;

    /// <summary>
    /// Builds the trail overlay. The default is production's real window; tests replace it with a
    /// recording fake so a drag can be driven without an HWND on the desktop (see
    /// <see cref="IDragTrailOverlay"/>). A factory rather than an instance so the overlay is still
    /// built per drag, exactly as before.
    /// </summary>
    internal Func<IDragTrailOverlay> CreateTrailOverlay { get; set; } = static () => new DragTrailOverlay();

    /// <summary>
    /// The exception that aborted the most recent drag's setup, or null if its setup completed (or
    /// no drag has been attempted). Cleared at the start of every drag, so it always describes the
    /// LAST attempt.
    /// <para>
    /// It exists because the setup catch used to report only to the process-global Serilog logger,
    /// which a test process leaves unconfigured: when the intermittent CI failure aborted a drag
    /// to FreeLook, the exception that caused it was unrecoverable from the test output. A test
    /// that expects a drag to start asserts this is null FIRST, so the next flake names its cause
    /// instead of failing with only the state it left behind.
    /// </para>
    /// </summary>
    internal Exception? LastSetupFailure { get; private set; }

    /// <summary>
    /// True between issuing <c>MouseDown</c> and its matching <c>MouseUp</c>. This coordinator's own
    /// record of what it did to the OS, deliberately NOT derived from
    /// <c>InteractionManager.CurrentState</c>: during teardown the state machine may already have
    /// been reset or be mid-transition, and a release that consults it would then skip the release
    /// precisely when it matters. What must be undone is the SendInput call, so the flag tracks the
    /// SendInput call.
    /// <para>
    /// An int (0/1) consumed with <see cref="Interlocked"/>, not a bool: the fatal-exit release
    /// runs on the FAULTING thread (AppDomain.UnhandledException can fire on any thread), so a
    /// plain check-then-act could double-send MouseUp against a simultaneous legitimate release —
    /// or, with no memory barrier, never observe the press at all. Exchange makes the release
    /// exactly-once across every path, cross-thread.
    /// </para>
    /// </summary>
    private int _osButtonHeld;
    protected override void OnInitialize()
    {
        var context = Context!;
        context.InteractionManager.DragStarted += OnDragStarted;
        // A5: Pause during a drag CANCELS it (owner decision 2026-10-22) before the state flips
        // to Paused. The hook is the same OnDragCancel path the Cancel button and ESC use, so the
        // release-first ordering and the exactly-once _osButtonHeld claim are preserved.
        context.InteractionManager.CancelDragForPause += OnPauseCancelDrag;
        context.DragTrailVM.PropertyChanged += OnDragTrailVMPropertyChanged;
        context.DragTrailVM.ExitZoneEntered += OnExitZoneEntered;
        context.Messenger.Register<DragCoordinator, DragDropMessage>(this, (_, m) =>
            context.Dispatcher.BeginInvoke(() => OnDragDrop(m)));
        context.Messenger.Register<DragCoordinator, DragCancelMessage>(this, (_, m) =>
            context.Dispatcher.BeginInvoke(() => OnDragCancel(m.Reason)));

        // DragDismissManualSelectionMessage is intentionally NOT registered here. Only
        // DragTrailViewModel reacts to it (transitions DragSubState back to FreeDrag). The old
        // EventCoordinator handler invoked a defensive ManualSelection overlay hide inside
        // ScrollModeController, which was a no-op because Dragging and ManualSelectionActive are
        // mutually exclusive InteractionStates — so consuming the message here would discard it
        // without effect. (The Drag_back button at OnDragTrailVMPropertyChanged still sends it.)
        context.EscapeHatch.EscapePressed += OnEscapePressed;
    }

    /// <summary>
    /// Pool thread (global hatch, issue #141): ESC pressed anywhere in the system cancels the
    /// drag. The ComponentDispatcher filter this replaced could only see keystrokes aimed at
    /// EyeCtrl's own windows — and drag exists to act on other apps, which hold the foreground.
    /// The Send is marshaled to the UI thread BEFORE fan-out (review PR #142): Messenger
    /// delivers synchronously to every recipient, and <see cref="DragTrailViewModel"/>'s
    /// <c>DragCancelMessage</c> handler does not marshal — sending from the pool thread would
    /// run its dwell teardown off the UI thread. The state guard lives INSIDE the dispatched
    /// action: <see cref="OnDragCancel"/> sends an unconditional MouseUp, and a stray one could
    /// release a caregiver's physically held button if the drag ended between the guard and
    /// the send.
    /// </summary>
    private void OnEscapePressed()
    {
        var context = Context;
        if (context is null) return;
        context.Dispatcher.BeginInvoke(() =>
        {
            if (context.InteractionManager.CurrentState == InteractionState.Dragging)
                context.Messenger.Send(new DragCancelMessage(DragCancelReason.Esc));
        });
    }

    /// <summary>
    /// The fixed UPPER "out" slot: one radius-plus-half-gap above the shared right-edge anchor
    /// (negative Y, 60 DIP at the shipped sizes). Cancel is the drag's exit and always lives here.
    /// </summary>
    internal static double CancelButtonVerticalOffsetPhysical =>
        -DpiHelper.LogicalToPhysicalY(UIConstants.EdgeButtonSlotOffset);

    /// <summary>The mirrored lower slot (positive Y), taken by the secondary Back button.</summary>
    internal static double BackButtonVerticalOffsetPhysical =>
        DpiHelper.LogicalToPhysicalY(UIConstants.EdgeButtonSlotOffset);

    /// <summary>
    /// Builds the drag-cancel button (the fixed upper out slot on the right edge, r50 like every
    /// other edge-bar exit). Static and internal so the symbol/label sweep test can reach the
    /// definition without a live coordinator — the same pattern as
    /// <see cref="ScrollModeController.CreateScrollStopButtonDefinition"/>.
    /// </summary>
    internal static EdgeButtonDefinition CreateCancelButtonDefinition(int dwellMs)
        => new(
            "Drag_cancel", string.Empty, dwellMs,
            m => m.Send(new DragCancelMessage(DragCancelReason.CancelButton)),
            VerticalOffset: CancelButtonVerticalOffsetPhysical,
            RadiusLogical: UIConstants.ButtonRadius,
            Icon: ActionIcon.Close,
            AccessibleName: StringTable.Current.T("overlays.edge.cancelDrag"));

    /// <summary>
    /// Builds the post-drop back button (the lower slot, below the anchor). Static and internal for
    /// the same reason as <see cref="CreateCancelButtonDefinition"/>.
    /// </summary>
    internal static EdgeButtonDefinition CreateBackButtonDefinition(int dwellMs)
        => new(
            "Drag_back", string.Empty, dwellMs,
            m => m.Send(new DragDismissManualSelectionMessage()),
            VerticalOffset: BackButtonVerticalOffsetPhysical,
            RadiusLogical: UIConstants.ButtonRadius,
            Icon: ActionIcon.Back,
            AccessibleName: StringTable.Current.T("overlays.edge.back"));

    /// <summary>
    /// C7: the edges whose 10–30 px off-screen band may be a summon approach for THIS drag,
    /// snapshotted with the bounds at drag start. The toolbar's docked edge counts while auto-hide
    /// is on — there is no separate switch: with a real tracker a docked toolbar auto-hides, which
    /// is why <see cref="ActivationOfferCoordinator"/> gates its summon band on the same
    /// <c>Toolbar.IsDocked</c>. The Quick Actions edge counts while Quick Actions is enabled, and
    /// is resolved through <see cref="QuickActionsCoordinator.ComputeActualSummonEdge"/> so the flip
    /// against the toolbar's dock cannot drift from the summon itself. Every other edge (floating
    /// toolbar, Quick Actions disabled) is a plain edge, where the drag credits the band.
    /// </summary>
    private DragSummonEdges SummonEdgesForThisDrag()
    {
        var settings = Context!.Settings;
        var edges = DragSummonEdges.None;
        if (settings.Toolbar.IsDocked)
            edges |= ToSummonEdge(settings.Toolbar.DockedEdge);
        if (settings.QuickActions.Enabled)
            edges |= ToSummonEdge(QuickActionsCoordinator.ComputeActualSummonEdge(
                settings.QuickActions.SummonEdge, settings.Toolbar.DockedEdge));
        return edges;
    }

    /// <summary>The settings vocabulary ("Top"/"Bottom"/"Left"/"Right") as a C7 edge flag.</summary>
    private static DragSummonEdges ToSummonEdge(string edge) => edge.ToLowerInvariant() switch
    {
        "top" => DragSummonEdges.Top,
        "bottom" => DragSummonEdges.Bottom,
        "left" => DragSummonEdges.Left,
        "right" => DragSummonEdges.Right,
        _ => DragSummonEdges.None,
    };

    internal void OnDragStarted(PhysicalPoint grabOrigin)
    {
        if (Context is null) return;

        LastSetupFailure = null;
        _dragGrabOrigin = grabOrigin;

        // F2 (clicking investigation §4, pre-existing): InteractionManager.OnActionSelected invokes
        // HideActionMenu SYNCHRONOUSLY and then raises DragStarted, but the hide it invoked has only
        // been POSTED — so the menu window AND the backdrop are both still on screen at the grab
        // point, and the press below would land on them. Order:
        //   1. the menu VM goes false, the same property change the posted hide would deliver, so its
        //      coordinator listener hides the menu window and posts the backdrop's deferred hide;
        //      the later, queued hide sets an already-false property and raises nothing (idempotent);
        //   2. the backdrop's pending hide is completed synchronously (F1) before anything else.
        //      A listenerless context (focused coordinator tests) leaves nothing pending, so the
        //      completion is a no-op there — as it is when no menu/backdrop was up at all.
        // The overlay manager is read through a NULLABLE local: the drag-release tests run a harness
        // with no OverlayManager on purpose (TestFakes.MakeDragContext — their teardown must throw
        // AFTER the release), and the press must still happen there. A `?.` on
        // Context.OverlayManager itself would make the compiler treat it as maybe-null for the rest
        // of this method (CS8602 at the setup's EdgeButtonBar below).
        if (Context.ActionMenuVM is { } menuVm)
            menuVm.IsVisible = false;
        IOverlayManager? overlays = Context.OverlayManager;
        var backdrop = overlays?.GlassBackdrop;
        backdrop?.CompleteHideNow();

        // F3 (owner D1, "a drag that can't get ready does nothing"): every step that can fail —
        // building, configuring and showing the trail window, the right-edge anchor's DPI
        // arithmetic, building the cancel button, and putting it on the bar — runs BEFORE the
        // press. A failure here therefore never clicks at the grab point: the drag simply does not
        // start, and no OS button state was changed. This replaced the old order, which pressed
        // first and, on failure, released again at the grab origin — a click the user never asked
        // for. The press is now the first thing that touches OS-global state, and only once the
        // user's way out (the cancel button) is already on screen. Everything above the press is
        // window-free after the F2 seam; the ONE step below it is guarded separately.
        try
        {
            _dragTrailOverlay = CreateTrailOverlay();
            _dragTrailOverlay.Configure(Context.Settings.Drag.TrailColor, Context.Settings.Drag.TrailOpacity);
            _dragTrailOverlay.Show();

            // The anchor reserves the SAME r50 the cancel/back buttons now use (they are no longer
            // the old r20 drag-button size), so the pair fits fully on screen like every other
            // edge-bar exit.
            var anchor = ExitAnchorPhysical;
            var cancelDef = CreateCancelButtonDefinition(Context.Settings.Dwell.DragRightEdgeButtonDwellMs);
            Context.OverlayManager.EdgeButtonBar.ShowButtons(
                new[] { cancelDef }, anchor, EdgeBarOwner.Drag);

            // PX1: tell the trail which rests belong to the bar's own exits. Built from the SAME
            // anchor the bar draws at, so the zone cannot drift from the button. Both buttons are
            // supplied for the whole drag: Back's slot is the lower one whether or not its button
            // is currently drawn, and a rest there must not drop either. S8 B11: each zone is
            // DragExitZoneRadiusFactor button radii wide, so a near miss of the ✕ cannot drop.
            var exitRadius = ExitZoneRadiusPhysical;
            var zones = new List<DragExitZone>
            {
                new(anchor + new PhysicalPoint(0, CancelButtonVerticalOffsetPhysical), exitRadius, "cancel"),
                new(anchor + new PhysicalPoint(0, BackButtonVerticalOffsetPhysical), exitRadius, "back"),
            };

            // A5 fixup-01 F2 (owner decision): drag + Pause = CANCEL, never a drop. In Auto
            // Selection the drag settles after 500 ms while the toolbar Pause dwell is 700 ms, so
            // a rest on the toolbar Pause would DROP at the toolbar before Pause could fire.
            // fixup-02 G2: the zone is a LIVE query, not a snapshot — the toolbar can re-dock,
            // re-layout or be summoned mid-drag, and it disappears while the band is not
            // dwell-active (a hidden band's Pause cannot fire). Only the Pause button, not the
            // whole band — a rest anywhere else on the toolbar still drops.
            if (Context.ToolbarVM is { } toolbar)
                Context.DragTrailVM.SetPauseExitZoneProvider(() => toolbar.PauseDragExitZone);
            else
                Context.DragTrailVM.SetPauseExitZoneProvider(null);

            // A5 fixup-03 H1: past the screen edge is the toolbar/Quick-Actions summon gesture, so
            // it must never settle or release a drag into an off-screen point the OS clamps onto the
            // edge row. The small tolerance keeps the edge row itself (and tracker jitter) usable.
            // C7: the summon edges go with the bounds, snapshotted per drag, so the trail can credit
            // the band on the edges where no summon can fire and keep C6's withheld band only where
            // one can. The VM never reads settings itself.
            Context.DragTrailVM.SetScreenBounds(
                ScreenGeometry.PrimaryScreenBoundsPhysical(),
                ScreenGeometry.OffScreenTolerancePhysical,
                SummonEdgesForThisDrag());

            Context.DragTrailVM.SetExitZones(zones);
        }
        catch (Exception ex)
        {
            LastSetupFailure = ex;
            Log.Error(ex, "Drag setup failed before the button was pressed; aborting the drag without a press.");
            AbortDragAfterSetupFailure();
            return;
        }

        Log.Information("Drag: MouseDown at ({X:F0}, {Y:F0}) [BackdropVisible={BackdropVisible}]",
            grabOrigin.X, grabOrigin.Y, backdrop?.IsVisible ?? false);

        Context.InputSimulator.MouseDown(grabOrigin);
        Volatile.Write(ref _osButtonHeld, 1);
        _dragEndPending = true;

        // C3: the press is now real OS state, so record it where a process that never runs this
        // class's release paths can still find it. Written AFTER the press (the marker must never
        // claim a press the OS did not see) and best-effort (a failed marker write must not abort a
        // drag that is already holding the button).
        MarkHeldButton();

        // The trail start is the ONE step that still runs AFTER the press, and it can throw: the
        // Send fans out synchronously into DragTrailViewModel.Receive, whose property setters
        // re-enter OnDragTrailVMPropertyChanged and call Update on the overlay — DPI arithmetic and
        // a WPF window, the same failure kinds the old post-press window contained. Without this
        // guard a throw here escaped OnDragStarted with the button still down (the stuck-button
        // failure this class exists to prevent) and LastSetupFailure stayed null, so F1's
        // diagnostic missed it too. The abort releases FIRST; after the press a press+release is
        // unavoidable, but it must not be a press with no release.
        try
        {
            Context.Messenger.Send(new StartDragTrailMessage(grabOrigin));
        }
        catch (Exception ex)
        {
            LastSetupFailure = ex;
            Log.Error(ex, "Drag trail start failed after the button was pressed; releasing it and aborting the drag.");
            AbortDragAfterSetupFailure();
            ResetDragTrailVmToIdle();
        }
    }

    /// <summary>
    /// Unwinds a drag that never became usable. Deliberately swallowing: this runs because
    /// something already failed, and letting the recovery throw would return the caller to the
    /// crash path with the button state it was trying to fix. Release comes first — every later
    /// step is cosmetic by comparison, and it is a no-op only when the failure happened before the
    /// press (the F3 setup). When the failure came from the post-press trail start, this release is
    /// the whole point. That is why it stays first regardless of which caller got here.
    /// </summary>
    private void AbortDragAfterSetupFailure()
    {
        // Not a drag end (the drag never became usable); the caller's Log.Error is its line.
        _dragEndPending = false;
        ReleaseHeldButton(_dragGrabOrigin);

        try { Context?.OverlayManager.EdgeButtonBar.Hide(EdgeBarOwner.Drag); }
        catch (Exception ex) { Log.Error(ex, "Failed to hide the edge button bar while aborting a drag."); }

        try { CloseDragOverlay(); }
        catch (Exception ex) { Log.Error(ex, "Failed to close the drag trail overlay while aborting a drag."); }

        // Back to FreeLook, or the user is stuck in a Dragging state with nothing to drag: the
        // drag never became usable, so its cancel path is not reachable (the state-only exit is
        // the only reset this abort can rely on).
        try { Context?.InteractionManager.CompleteDrag(); }
        catch (Exception ex) { Log.Error(ex, "Failed to reset interaction state while aborting a drag."); }
    }

    /// <summary>
    /// Puts the drag-trail view model back to idle after a start that threw part-way through, or
    /// after a Pause-cancel (A5 fixup-01 F1).
    /// <para>
    /// A <c>StartDragTrailMessage</c> fans out synchronously into <c>DragTrailViewModel.Receive</c>,
    /// which sets its properties one at a time; this coordinator's own PropertyChanged handler calls
    /// the overlay's <c>Update</c> on several of them. A throw part-way through therefore leaves the
    /// VM half-initialised — possibly <c>IsDragActive</c> true with no dwell targets, because
    /// <c>SetupDwellTargets</c> is the last statement. Cancelling it restores the idle state, so the
    /// NEXT drag starts clean.
    /// </para>
    /// <para>
    /// The Pause-cancel reaches <see cref="OnDragCancel"/> directly, so it does not get the
    /// <see cref="DragCancelMessage"/> fan-out the Cancel button, ESC and lost gaze get — without
    /// this the trail stayed <c>IsDragActive</c> while paused, dwelled with the pause-grace opt-in
    /// and sent a ghost drop after ~4 s (F1). Call this after every direct cancel.
    /// </para>
    /// <para>
    /// Delivered by calling the VM's own <c>Receive</c>, not through the messenger: the coordinator
    /// is itself registered for <see cref="DragCancelMessage"/> as a DEFERRED teardown, and the drag
    /// has already been fully unwound — re-posting that teardown would only repeat the hide and
    /// close on a later dispatcher turn, after the state has been reset.
    /// </para>
    /// </summary>
    private void ResetDragTrailVmToIdle()
    {
        try { Context?.DragTrailVM.Receive(new DragCancelMessage()); }
        catch (Exception ex) { Log.Error(ex, "Failed to reset the drag-trail view model."); }
    }

    /// <summary>
    /// Releases the button if this coordinator is holding it, and only then clears the flag.
    /// Idempotent, so a drop followed by a dispose releases exactly once and the down/up counts
    /// stay balanced. The flag is cleared AFTER the call so a throwing <c>MouseUp</c> leaves the
    /// release outstanding for <see cref="OnDispose"/> to retry rather than marking it done.
    /// </summary>
    private void ReleaseHeldButton(PhysicalPoint at)
    {
        if (Context is null) return;
        // Claim with Exchange (not read-then-write): exactly one caller across ALL paths —
        // dispatcher, dispose, and the cross-thread fatal-exit release — sends the MouseUp.
        if (Interlocked.Exchange(ref _osButtonHeld, 0) == 0) return;
        try
        {
            Context.InputSimulator.MouseUp(at);
        }
        catch
        {
            // A FAILED send leaves the release outstanding, not done: restore the claim so the
            // next release path (OnDispose is the retry) still fires — the guarantee the
            // dispose/cancel/drop ordering tests pin.
            // Residual window (round-2 nit 3, documented): between the Exchange above and this
            // restore, the flag reads 0 — a concurrent fatal-exit release landing there returns
            // having done nothing, and the process dies with the button held. Reachable only if
            // MouseUp THROWS: the shipped Win32InputSimulator cannot (SendRaw logs shortfalls
            // instead of throwing); the only thrower is the tests' ThrowOnFirstReleaseSimulator.
            Volatile.Write(ref _osButtonHeld, 1);
            throw;
        }

        // C3: the release is real, so the cross-process record goes away. AFTER the send: a failed
        // MouseUp keeps the marker, so a process that dies before the retry still tells the
        // Supervisor/next startup that one button-up is owed. Best-effort: a failed clear only
        // means one later (inert) button-up.
        ClearHeldButtonMarker();
    }

    /// <summary>
    /// C3: records the now-real press in the cross-process marker, so a hard kill that runs none
    /// of this class's release paths still leaves the Supervisor (which sent the kill) and the
    /// next App start able to release the button. No marker in the context (tests that do not care
    /// about OS state) is a no-op. Marker IO is bookkeeping around OS-global state that is already
    /// changed, so it never throws into the drag: a failed write is logged, and the ordinary
    /// release paths still release the button.
    /// </summary>
    private void MarkHeldButton()
    {
        try
        {
            Context?.HeldButtonMarker?.Set();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to record the held-button marker; a hard kill would leave the left button pressed.");
        }
    }

    /// <summary>
    /// C3: clears the cross-process marker after a successful release, on every release path that
    /// goes through <see cref="ReleaseHeldButton"/>. Never throws: the button has already been
    /// released, and a throwing clear must not turn a drop into a crash (or skip the cosmetic
    /// teardown after it). A failed clear leaves a stale marker, which only ever costs one later
    /// button-up with no matching press — inert at the OS.
    /// </summary>
    private void ClearHeldButtonMarker()
    {
        try
        {
            Context?.HeldButtonMarker?.Clear();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to clear the held-button marker; a later startup may send one inert button-up.");
        }
    }

    /// <summary>
    /// Last-gasp release for fatal-exception paths: sends the matching MouseUp for a held drag
    /// button and NOTHING else — no overlay work, no interaction-state transitions, either of
    /// which may be mid-tear when the process is dying. A SendInput button-down is OS-global
    /// state that outlives the process: dying with the button held leaves the successor in
    /// FreeLook, where the user's gaze becomes a drag they cannot stop. Safe from any thread
    /// (AppDomain.UnhandledException fires on the faulting thread): the Interlocked flag makes
    /// the release exactly-once against every other release path.
    /// </summary>
    internal void ReleaseHeldButtonForFatalExit() => ReleaseHeldButton(_dragGrabOrigin);

    // Release FIRST on both paths, before any overlay work.
    //
    // These used to hide the edge-button bar first, which put two overlay dereferences ahead of
    // the only step that touches OS-global state. A throw in EdgeButtonBar.Hide() — the bar is
    // reached through IOverlayManager, and its window can be closed or absent — skipped the
    // release entirely and escaped into the dispatcher, so the crash-to-die policy killed the
    // process with the button still pressed. The visual teardown is cosmetic and belongs to a
    // process that may be about to die; the release is not.
    internal void OnDragDrop(DragDropMessage msg)
    {
        ReleaseHeldButton(msg.DropPoint);
        LogDropEnd(msg);
        Context?.OverlayManager.EdgeButtonBar.Hide(EdgeBarOwner.Drag);
        Context?.InteractionManager.CompleteDrag();
        CloseDragOverlay();
    }

    /// <summary>
    /// S8 B11: the drop's one end line. A drop and a cancel used to be indistinguishable in the log
    /// (both just "State → FreeLook"), so the sitting could not tell a near-miss drop from a
    /// cancel. Logged after the release (the release stays first), once per drag.
    /// </summary>
    private void LogDropEnd(DragDropMessage msg)
    {
        if (!_dragEndPending) return;
        _dragEndPending = false;

        var final = msg.DropPoint;
        if (msg.Diagnostics is not { } d)
        {
            Log.Information("Drag: end cause=drop final=({FinalX:F0}, {FinalY:F0})", final.X, final.Y);
            return;
        }

        // S8 B10: the magnet's edge, and the clamped point it started from.
        Log.Information(
            "Drag: end cause=drop trigger={Trigger} magnet={Magnet} raw=({RawX:F0}, {RawY:F0}) "
            + "clamped=({ClampedX:F0}, {ClampedY:F0}) final=({FinalX:F0}, {FinalY:F0}) "
            + "disc=({DiscX:F0}, {DiscY:F0}) r={DiscRadius:F0} rest={RestCount} withheld={Withheld} "
            + "exitEntries={ExitEntries} armedBy={ArmedBy} armMs={ArmMs}",
            KebabCase(d.Trigger.ToString()), KebabCase(d.Magnet.ToString()),
            d.RawPoint.X, d.RawPoint.Y, d.ClampedPoint.X, d.ClampedPoint.Y, final.X, final.Y,
            d.DiscCenter.X, d.DiscCenter.Y, d.DiscRadiusPhysical,
            d.RestCount, d.RestWithheldCount, d.ExitZoneEntries,
            ArmedByName(d.ArmedBy), ArmMsText(d.ArmMs));
    }

    /// <summary>The log vocabulary for what armed the drop: <c>never</c>, <c>distance</c>, <c>time</c>.</summary>
    internal static string ArmedByName(DragArmedBy armedBy) => KebabCase(armedBy.ToString());

    /// <summary>The arming time in whole ms, or <c>-</c> when the drop never armed.</summary>
    private static string ArmMsText(long? armMs) =>
        armMs is { } ms ? ms.ToString(System.Globalization.CultureInfo.InvariantCulture) : "-";

    /// <summary>
    /// S8 B11: the cancel's one end line — the cause, the grab origin (where the button is
    /// released) and the drag's exit entries. Once per drag, like the drop's.
    /// </summary>
    private void LogCancelEnd(DragCancelReason reason)
    {
        if (!_dragEndPending) return;
        _dragEndPending = false;

        var trail = Context?.DragTrailVM;
        Log.Information(
            "Drag: end cause={Cause} origin=({OriginX:F0}, {OriginY:F0}) exitEntries={ExitEntries} "
            + "armedBy={ArmedBy} armMs={ArmMs}",
            CauseName(reason), _dragGrabOrigin.X, _dragGrabOrigin.Y,
            trail?.ExitZoneEntries ?? 0,
            ArmedByName(trail?.ArmedBy ?? DragArmedBy.Never), ArmMsText(trail?.ArmMs));
    }

    /// <summary>
    /// The log vocabulary for a cancel's cause: the reason's name in kebab case
    /// (<c>cancel-button</c>, <c>esc</c>, <c>lost-gaze</c>, <c>pause</c>, <c>unknown</c>). Derived,
    /// not spelled out, so it cannot drift from the enum (and is no UI text for the ratchet).
    /// </summary>
    internal static string CauseName(DragCancelReason reason) => KebabCase(reason.ToString());

    /// <summary>"LostGaze" → "lost-gaze".</summary>
    private static string KebabCase(string pascal)
    {
        var text = new System.Text.StringBuilder(pascal.Length + 4);
        for (var i = 0; i < pascal.Length; i++)
        {
            if (i > 0 && char.IsUpper(pascal[i])) text.Append('-');
            text.Append(char.ToLowerInvariant(pascal[i]));
        }
        return text.ToString();
    }

    /// <summary>S8 B11: one Debug line per exit entry (coordinates only).</summary>
    private static void OnExitZoneEntered(string zone, PhysicalPoint gaze) =>
        Log.Debug("Drag: exit entered zone={Zone} at ({X:F0}, {Y:F0})", zone, gaze.X, gaze.Y);

    /// <summary>
    /// Cancels an active drag: release the held button at the grab point, then tear the surface
    /// down. The release is FIRST and is attempted whatever else happens (F3). Everything after it
    /// is cosmetic and guarded with log-and-continue: it runs on the Pause path too, and a throw
    /// there used to leave Pause dead and the user stuck in <c>Dragging</c> — where the pointer
    /// follows the gaze with a held button. A failed release restores the exactly-once claim, so
    /// <see cref="OnDispose"/> (or the fatal-exit path) retries it; moving on is still safer than
    /// refusing to pause.
    /// </summary>
    internal void OnDragCancel(DragCancelReason reason = DragCancelReason.Unknown)
    {
        try
        {
            ReleaseHeldButton(_dragGrabOrigin);
        }
        catch (Exception ex)
        {
            // Attempted first and still outstanding: ReleaseHeldButton restored the claim.
            // G5 (fixup-02): on the non-Pause paths (Cancel, ESC, lost gaze) this used to escape
            // into the dispatcher, where crash-to-die applied and the fatal-exit handler retried the
            // release. Now the cancel finishes in FreeLook — where the pointer follows the gaze —
            // with the button possibly held until dispose. Unreachable with the shipped
            // Win32InputSimulator (SendRaw logs shortfalls instead of throwing); only a test double
            // can throw here.
            Log.Error(ex, "The drag release failed; the cancel continues and dispose will retry it.");
        }

        LogCancelEnd(reason);

        try { Context?.OverlayManager.EdgeButtonBar.Hide(EdgeBarOwner.Drag); }
        catch (Exception ex) { Log.Error(ex, "Failed to hide the edge button bar while cancelling a drag."); }

        try { Context?.InteractionManager.CompleteDrag(); }
        catch (Exception ex) { Log.Error(ex, "Failed to reset interaction state while cancelling a drag."); }

        try { CloseDragOverlay(); }
        catch (Exception ex) { Log.Error(ex, "Failed to close the drag trail overlay while cancelling a drag."); }
    }

    /// <summary>
    /// A5's pause entry: <c>InteractionManager.TogglePause</c> raises this BEFORE it enters
    /// <c>Paused</c>, and the state flip waits for this handler to return. It runs the existing
    /// cancel path (release at the grab point → hide the bar → <c>CompleteDrag</c> → close the
    /// trail) and then resets the trail VM, which the direct call otherwise skips (F1).
    /// <para>
    /// <c>TogglePause</c> is UI-thread-only in production, so this normally runs inline. The
    /// dispatcher hop still marshals — and WAITS — so a future off-thread caller cannot
    /// fire-and-forget and let Paused overtake the release. When the dispatcher cannot run the
    /// work (shutdown), the claim is left for dispose and the pause proceeds (F3/F7).
    /// </para>
    /// </summary>
    private void OnPauseCancelDrag()
    {
        if (!RunOnUiThreadSynchronously(() =>
            {
                OnDragCancel(DragCancelReason.Pause);
                ResetDragTrailVmToIdle();
            }))
            Log.Error("The Pause drag cancel could not run (the UI dispatcher is shutting down); "
                + "pausing with the drag button possibly still held. The claim is left for dispose.");
    }

    private void CloseDragOverlay()
    {
        _dragTrailOverlay?.Close();
        _dragTrailOverlay = null;
    }

    private void OnDragTrailVMPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Context is null || _dragTrailOverlay == null) return;
        var vm = Context.DragTrailVM;

        switch (e.PropertyName)
        {
            case nameof(DragTrailViewModel.CursorPosition):
            case nameof(DragTrailViewModel.SettleProgress):
            case nameof(DragTrailViewModel.ReleaseButtonCenter):
            // C2: the drop disc's size, progress and grace-paused look reach the overlay too.
            case nameof(DragTrailViewModel.ReleaseRadiusPhysical):
            case nameof(DragTrailViewModel.ReleaseProgress):
            case nameof(DragTrailViewModel.IsReleasePaused):
            // S8 B11: the disc hides on an exit entry and reappears on the return.
            case nameof(DragTrailViewModel.IsReleaseHidden):
                _dragTrailOverlay.Update(
                    vm.GrabOrigin, vm.CursorPosition, vm.SettleProgress, vm.ReleaseDisc);
                break;
            case nameof(DragTrailViewModel.ShowBack):
                var bar = Context.OverlayManager.EdgeButtonBar;
                if (Context.DragTrailVM.ShowBack)
                {
                    var backDef = CreateBackButtonDefinition(Context.Settings.Dwell.DragRightEdgeButtonDwellMs);
                    bar.AddButton(backDef);
                }
                else
                {
                    bar.RemoveButton("Drag_back");
                }
                _dragTrailOverlay.Update(
                    vm.GrabOrigin, vm.CursorPosition, vm.SettleProgress, vm.ReleaseDisc);
                break;
        }
    }

    protected override void OnDispose()
    {
        if (Context is null) return;

        // FIRST, and guarded. Dispose runs on tray Exit, Settings → Restart, and Windows logoff —
        // all deliberate, all previously leaving the button pressed because nothing on this path
        // consulted the drag at all. The successor process then starts in FreeLook with the button
        // still down and the user's gaze becomes an unstoppable drag. Everything else in this
        // method is bookkeeping inside a process that is going away; this is the only step whose
        // omission outlives it, so it must not be skipped by an earlier line throwing.
        try
        {
            ReleaseHeldButton(_dragGrabOrigin);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to release the drag button during dispose; it may still be held.");
        }

        Context.InteractionManager.DragStarted -= OnDragStarted;
        Context.InteractionManager.CancelDragForPause -= OnPauseCancelDrag;
        Context.DragTrailVM.PropertyChanged -= OnDragTrailVMPropertyChanged;
        Context.DragTrailVM.ExitZoneEntered -= OnExitZoneEntered;
        Context.EscapeHatch.EscapePressed -= OnEscapePressed;
        CloseDragOverlay();
    }
}
