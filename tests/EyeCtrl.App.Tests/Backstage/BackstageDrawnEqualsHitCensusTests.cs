namespace EyeCtrl.App.Tests.Backstage;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Messaging;
using EyeCtrl.App.Overlays;
using EyeCtrl.App.Services;
using EyeCtrl.App.Tests.Fixtures;
using EyeCtrl.App.Views;
using EyeCtrl.Core.Enums;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Processing;
using EyeCtrl.Core.Services;
using EyeCtrl.Core.Settings;
using EyeCtrl.ViewModels;
using EyeCtrl.ViewModels.Messages;

/// <summary>
/// Ticket 06's drawn-equals-hit census: for EVERY Backstage dwell target, in EVERY state the
/// surface can be in, the geometry the owner's eye sees is the geometry the dwell detector will
/// hit-test. A control that is drawn but not gazeable is a control that does not exist for an
/// owner who drives this PC solely by eye-tracking.
///
/// <para>
/// <b>The shape that gives this teeth.</b> Drive the state change → settle layout → read the LIVE
/// visual tree (<c>PointToScreen</c>) → compare against what is ALREADY registered, with
/// <b>no position push in between</b>. That last clause is the whole test: both shipped defects
/// (Ticket 04 F1's 0×0 install cards, Wave D F1's 72 px stale card rects) were in <i>when</i>
/// <see cref="BackstageWindow.UpdatePositions"/> ran relative to layout, not in what it computed.
/// A census that calls <c>UpdatePositions()</c> and then compares <c>face.Root.PointToScreen(...)</c>
/// to <c>target.Bounds</c> is comparing a computation to itself and passes over every defect.
/// </para>
///
/// <para>
/// <b>Two forbidden helpers.</b> No <c>CentreOf(target)</c> (sampling a target against its own
/// centre is true by construction — Wave D F1 exactly), and no <c>RectInWindow</c>
/// (<c>TransformToAncestor(window)</c> is window-relative; <see cref="DwellTarget.Bounds"/> is a
/// screen <see cref="PhysicalRect"/>, and normalising one into the other until they agree lands
/// back at the first failure mode). Every drawn number here comes from <c>PointToScreen</c>.
/// </para>
///
/// <para>
/// <b>The queue trap, and which side of the state change to drain it on.</b> The open path queues
/// its own <c>UpdatePositions</c> at Loaded priority (<c>ShowSession</c>), and the install rebuild
/// queues another. Each row drains that queue BEFORE it changes the state (see
/// <see cref="CensusHarness.Settle"/>). Draining it AFTER the change is the trap: the probe rebuild
/// is dispatched at Normal priority, which outranks Loaded, so a still-pending open-path pass runs
/// after a broken rebuild and repairs it — the exact mechanism that made Ticket 04 F1 invisible.
/// This harness NEVER calls <see cref="BackstageWindow.UpdatePositions"/> itself, so no row can
/// refresh the registration it is judging.
/// </para>
///
/// <para>
/// <b>⚠️ LOAD-BEARING — the no-push property (review 01 F3, measured).</b> If the harness ever
/// pushed positions between a state change and a read, the census would compare a computation to
/// itself and pass over every defect. Measured on this file: R1 (a 210 DIP header growth queued at
/// Loaded AFTER the position pass) is <b>RED ×3</b> — the three main-surface tests; R1 plus one
/// <c>UpdatePositions()</c> at the four read sites is <b>GREEN ×4</b>, and that pump takes BOTH real
/// paused REDs with it. The delta is exactly the push this harness does not make. The two marker
/// comments at <see cref="CensusHarness.Settle"/> and above write the rule down where it lives; the
/// file-level scan <see cref="TheCensusFile_MakesNoPositionPush_OutsideComments"/> enforces it
/// mechanically, so an edit at a read site cannot pass silently.
/// </para>
///
/// <para>
/// <b>Modal coverage boundary (review 01 F5).</b> The modal rows pin the drawn rectangle at
/// REGISTRATION — the B8 contract: a rectangular target with the real half-extents, never the
/// circular fallback. No modal row drives a state change after the modal opens, so modal
/// <i>staleness</i> is uncovered by construction. That is not a live hazard today:
/// <c>ModalOverlay</c> is a full-window sibling of the content and <c>ModalCard</c> is centred, so
/// header growth does not move the choices, and a DPI change re-pushes. Revisit this sentence if
/// anything inside <c>ModalCard</c> can change size while a modal is open.
/// </para>
///
/// <para>
/// Every test goes through <see cref="InvisibleTestWindow.Prepare"/>, so the owner's gaze is never
/// seized by a test window.
/// </para>
/// </summary>
[Collection("WpfApplication")]
public class BackstageDrawnEqualsHitCensusTests
{
    private const string CardAutomationPrefix = "Backstage_Card_";
    private const string ChoiceAutomationPrefix = "Backstage_Choice_";
    private const string InstallPlaceholderAutomationId = "Backstage_InstallPlaceholder";

    private static readonly SetupUpdateOffer Offer =
        new(@"C:\inbox\2.0.0", @"C:\inbox\2.0.0\EyeCtrl.Setup.exe", "2.0.0", "1.0.0");

    private sealed class FakeGateways : ISetupGateways
    {
        public bool Installed { get; set; } = true;
        public bool PreviousAvailable { get; set; }
        public string? PreviousVersion { get; set; } = "1.0.0";
        public bool PolicyBlocks { get; set; }
        public SetupUpdateOffer? UpdateOffer { get; set; }
        public bool UpdateOfferPending { get; set; }
        public Action? WhenDone { get; private set; }
        public SetupHandoffStart UpdateHandoffResult { get; set; } = SetupHandoffStart.Started;

        public void BeginUpdateOfferProbe(Action whenDone) => WhenDone = whenDone;

        public SetupHandoffStart StartUpdateHandoff(SetupUpdateOffer offer) => UpdateHandoffResult;

        public SetupHandoffStart StartRollbackHandoff() => SetupHandoffStart.Started;

        public SetupHandoffStart StartUninstallHandoff() => SetupHandoffStart.Started;
    }

    /// <summary>
    /// A real (invisible) Backstage window driven exactly as production drives it: Configure,
    /// ShowBackstage, then each row drains the dispatcher's own queued work. The harness NEVER
    /// calls <see cref="BackstageWindow.UpdatePositions"/> — a test-initiated push after a state
    /// change would repair the registration the census is about.
    /// </summary>
    private sealed class CensusHarness : IDisposable
    {
        public WeakReferenceMessenger Messenger { get; } = new();
        public EyeCtrlSettings Settings { get; } = new();
        public BackstageViewModel ViewModel { get; }
        public BackstageWindow Window { get; }
        public FakeGateways? Gateways { get; }
        public bool OfferSupervisor { get; set; }

        public CensusHarness(FakeGateways? gateways = null)
        {
            WpfApplicationGate.EnsureApplicationWithTokens();
            Gateways = gateways;
            ViewModel = new BackstageViewModel(Messenger, Settings);
            Window = InvisibleTestWindow.Prepare(new BackstageWindow());
            Window.Configure(
                Messenger,
                ViewModel,
                () => new BackstageStatusView(
                    new BackstageStatusSnapshot("Version 1.0", "Installed · Standard", "Supervisor connected"),
                    ShowSupervisor: true),
                () => OfferSupervisor,
                () => { },
                _ => { },
                () => UiLanguage.English,
                gateways,
                uninstallHandoff: null,
                isPaused: () => false);
            Window.ShowBackstage();

            // The app's startup step, mirrored here: DpiHelper must carry the scale of the REAL
            // presentation source, or the close disc's registered radius (DpiHelper-derived) and
            // its drawn radius (PointToScreen) are numbers from two different scales on a 200 %
            // display. This does not touch any registration; both sides stay independently derived.
            var source = PresentationSource.FromVisual(Window);
            if (source?.CompositionTarget is { } target)
                DpiHelper.Initialize(target.TransformToDevice.M11, target.TransformToDevice.M22);
        }

        /// <summary>
        /// ⚠️ LOAD-BEARING — "deliberately not a position push" (review 01 F3, measured). Runs the
        /// dispatcher's OWN queued work to quiescence: production's open-path
        /// <c>UpdatePositions</c>, any probe rebuild it dispatched, and the layout pass those
        /// trigger. Nothing in this helper calls <c>UpdatePositions</c>. Every row calls it BEFORE
        /// it changes the state: draining a pending open-path pass after a broken rebuild would
        /// repair a mutant, and draining it before is what makes the row honest. Measured: one
        /// <c>UpdatePositions()</c> added at the four read sites turns a 210 DIP stale-registration
        /// mutant (RED ×3) AND both real paused REDs GREEN ×4.
        /// <para>
        /// Drains the WINDOW's dispatcher, not <c>Dispatcher.CurrentDispatcher</c>, so a harness
        /// that ever built the window on another thread cannot silently drain an empty queue and
        /// take M1's teeth with it (review 01 F7).
        /// </para>
        /// </summary>
        public void Settle() =>
            Window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);

        /// <summary>
        /// Completes the update probe on the caller's thread, then lets production's own rebuild
        /// and the position pass it queues run. Callers MUST have settled the open path first, or
        /// its pending pass repairs a broken registration (see the queue-trap note on the class).
        /// </summary>
        public void CompleteProbe()
        {
            Check.WithCustomMessage("CompleteProbe was called on a harness with no probe to complete.")
                .That(Gateways?.WhenDone).IsNotNull();
            Gateways!.WhenDone!.Invoke();
            Settle();
        }

        public void Dispose()
        {
            Window.HideBackstage();
            ViewModel.Dispose();
        }
    }

    // ── The census ────────────────────────────────────────────────────────────────────────────

    [StaFact]
    public void EveryCardAndTheCloseDisc_InEveryMainSurfaceState_DrawsWhatItHits()
    {
        var covered = new HashSet<string>(StringComparer.Ordinal);

        // Plain: nothing extra shown, dev build (no install row at all).
        using (var h = new CensusHarness())
        {
            h.Settle();
            Check.WithCustomMessage("plain: the dev build must not draw the install section")
                .That(h.Window.InstallSectionVisible).IsFalse();
            AssertSurface("plain", h, DrawMainFaces(h.Window), covered);
        }

        // Install row present, BEFORE the probe completes: the same-height non-interactive
        // placeholder stands in for Update; only Rollback and Uninstall are live targets.
        using (var h = new CensusHarness(new FakeGateways
               {
                   Installed = true,
                   UpdateOfferPending = true,
                   PreviousAvailable = true,
               }))
        {
            h.Settle();
            Check.WithCustomMessage("install row before the probe: Uninstall card was not drawn")
                .That(h.Window.CardFace(BackstageViewModel.UninstallCardId)).IsNotNull();
            Check.WithCustomMessage("install row before the probe: the Update placeholder was not drawn")
                .That(InstallPlaceholder(h.Window)).IsNotNull();
            AssertSurface("install row before the probe", h, DrawMainFaces(h.Window), covered);
        }

        // Install row present, AFTER the probe completes — the Ticket 04 F1 state.
        using (var h = new CensusHarness(new FakeGateways
               {
                   Installed = true,
                   UpdateOfferPending = true,
                   PreviousAvailable = true,
               }))
        {
            // ⚠️ LOAD-BEARING — M1 (Ticket 04 F1), and the one pump whose removal flips it.
            // Drain the open path's queued Loaded UpdatePositions BEFORE the probe completes.
            // The probe rebuild is dispatched at Normal priority, which outranks Loaded: without
            // this line, a synchronous 0×0 registration inside the rebuild runs first and this
            // still-pending pass then computes the rebuilt faces' live rectangles and REPAIRS it.
            // Measured: with this line removed, THIS test goes GREEN; the suite still reds —
            // BackstageInstallRowTests.ProbeCompletion_RegistersTheNewCardsWithLiveRectangles
            // catches M1 too. Do not read this single-test pair as the only cover.
            h.Settle();

            h.Gateways!.UpdateOffer = Offer;
            h.Gateways.UpdateOfferPending = false;
            h.CompleteProbe();

            Check.WithCustomMessage("install row after the probe: the Update card was not drawn")
                .That(h.Window.CardFace(BackstageViewModel.UpdateCardId)).IsNotNull();
            Check.WithCustomMessage("install row after the probe: the Rollback card was not drawn")
                .That(h.Window.CardFace(BackstageViewModel.RollbackCardId)).IsNotNull();
            Check.WithCustomMessage("install row after the probe: the Uninstall card was not drawn")
                .That(h.Window.CardFace(BackstageViewModel.UninstallCardId)).IsNotNull();
            AssertSurface("install row after the probe", h, DrawMainFaces(h.Window), covered);
        }

        // The staleness half: a new Backstage card id must fail here BY NAME until a state above
        // covers it. Enumerated from the compiled constants, not from a hand-kept list.
        var targetIds = TargetIdsFromCode().ToList();
        Check.WithCustomMessage(
                "The code enumeration found no Backstage card id at all: this staleness half would "
                + "be vacuous. Check the constant names the reflection reads.")
            .That(targetIds).Not.IsEmpty();
        var uncovered = targetIds
            .Where(id => !covered.Contains(id))
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
        Check.WithCustomMessage(
                "Backstage target id(s) exist in code but no census state covers them: "
                + string.Join(", ", uncovered)
                + ". Add a state to this census that draws and registers them — a hand-kept "
                + "allow-list is the vacuous guard this half exists to replace.")
            .That(uncovered).IsEmpty();
    }

    /// <summary>
    /// The cell that FOUND the defect. Before Wave D's fix, showing the paused badge grew the
    /// header row after the open path's position pass, and every session card's drawn face slid
    /// 72 px below its registered rect (the close disc 36 px) — the Wave D F1 mechanism, live on
    /// the pre-fix base. Wave D now reserves the badge's slot (the host is always laid out; the
    /// badge flips Visible/Hidden), so the geometry holds, and this row guards that it stays held.
    /// It is a separate row so a RED names this state on its own and the main-surface rows stay
    /// individually diagnosable.
    /// <para>
    /// This is the dev-build shape (three session cards + close disc). The owner's build is the
    /// installed one, and its three install cards sit BELOW the header too, so they would move
    /// with it — that cell is pinned separately by
    /// <see cref="PausedBadge_WithTheFullInstallRow_Shown_DrawsWhatItHits"/>. Both rows went green
    /// together when this branch merged main with the Wave D fix, and both were then proven able
    /// to fail again with the paused drive removed (report §7).
    /// </para>
    /// </summary>
    [StaFact]
    public void PausedBadge_Shown_DrawsWhatItHits() =>
        AssertPausedBadgeState("paused badge shown", gateways: null);

    /// <summary>
    /// The paused cell on the OWNER'S build: an installed build drawing the full install row
    /// (Update, Rollback, Uninstall), so all seven main-surface targets are on screen in this
    /// state. Those three cards sit below the header row, so they would move with it if the
    /// reserved slot ever grew again; leaving this out would leave the one combination the owner
    /// actually meets covered in theory but not in fact.
    /// </summary>
    [StaFact]
    public void PausedBadge_WithTheFullInstallRow_Shown_DrawsWhatItHits() =>
        AssertPausedBadgeState(
            "paused badge shown (installed, full install row)",
            new FakeGateways
            {
                Installed = true,
                UpdateOffer = Offer,
                PreviousAvailable = true,
            });

    private static void AssertPausedBadgeState(string state, FakeGateways? gateways)
    {
        using var h = new CensusHarness(gateways);
        h.Settle();
        h.Messenger.Send(new GazeCursorMovedMessage(new PhysicalPoint(10, 10), 0) { IsPaused = true });

        var host = (ContentControl)h.Window.FindName("PausedBadgeHost");
        Check.WithCustomMessage($"{state}: the paused badge was not shown, so the row would be vacuous")
            .That(host.Visibility).IsEqualTo(Visibility.Visible);

        // Settle LAYOUT only. There is no pending position pass to run here (Settle above drained
        // the open path), and running one now would be the forbidden repair.
        h.Window.UpdateLayout();

        var badge = (FrameworkElement)host.Content;
        Check.WithCustomMessage(
                $"{state}: the paused badge drew zero height (ActualHeight={badge.ActualHeight} DIP): the "
                + "state cannot move the header, so the row would be vacuous.")
            .That(badge.ActualHeight).IsStrictlyGreaterThan(0);

        // The real view-level guard on the merged base: PausedBadgeHost is always laid out (its
        // XAML has no Visibility and is never collapsed), and ApplyPausedBadge flips THIS element
        // between Visible and Hidden. The host check above and the height check (Hidden is still
        // measured) therefore pass either way; this line is what proves the badge was drawn.
        Check.WithCustomMessage(
                $"{state}: the paused badge itself is {badge.Visibility}, not Visible — no paused "
                + "badge was drawn.")
            .That(badge.Visibility).IsEqualTo(Visibility.Visible);

        // ⚠️ Review 01 F1: deliberately the LAST view check. Reaching this line proves the guards
        // above did not fire. On the merged base the host and height checks are constant-true (the
        // host is always laid out and Hidden is still measured); the badge check is the live view
        // guard, and this VM check is the backstop that catches a dead paused path even if the
        // badge were somehow left Visible. Without it these cells would pass with the IsPaused
        // drive deleted entirely.
        Check.WithCustomMessage(
                $"{state}: the VM never entered the paused state, so the row would be vacuous")
            .That(h.ViewModel.PausedIndicatorVisible).IsTrue();

        var drawn = DrawMainFaces(h.Window);
        // Floor the drawn set in BOTH cells so an empty/partial surface cannot pass by drawing
        // less: the dev cell must show its three cards + close disc; the installed cell must show
        // those AND its three install cards (the owner's build has more to lose). AssertSurface
        // would also red a registered target with no face; this names the missing element at the
        // state, which is easier to act on.
        var required = new List<string>
        {
            BackstageViewModel.QuitCardId,
            BackstageViewModel.RestartCardId,
            BackstageViewModel.CalibrateCardId,
            BackstageViewModel.CloseTargetId,
        };
        if (gateways is not null)
        {
            required.Add(BackstageViewModel.UpdateCardId);
            required.Add(BackstageViewModel.RollbackCardId);
            required.Add(BackstageViewModel.UninstallCardId);
        }
        foreach (var id in required)
        {
            Check.WithCustomMessage($"{state}: the surface did not draw '{id}'")
                .That(drawn.ContainsKey(id)).IsTrue();
        }

        AssertSurface(state, h, drawn, new HashSet<string>(StringComparer.Ordinal));
    }

    [StaFact]
    public void EveryModal_EveryChoice_DrawsWhatItHits()
    {
        var covered = new HashSet<string>(StringComparer.Ordinal);
        var coveredModalIds = new HashSet<string>(StringComparer.Ordinal);

        var rows = new (string State, string ModalId, Func<FakeGateways?> Gateways, Action<CensusHarness> Drive)[]
        {
            ("modal: quit confirm", BackstageWindow.QuitModalId, () => null,
                h => h.ViewModel.ActivateForMouse(BackstageViewModel.QuitCardId)),
            ("modal: restart confirm (two choices)", BackstageWindow.RestartModalId, () => null,
                h => h.ViewModel.ActivateForMouse(BackstageViewModel.RestartCardId)),
            ("modal: restart confirm (three choices)", BackstageWindow.RestartModalId, () => null,
                h =>
                {
                    h.OfferSupervisor = true;
                    h.ViewModel.ActivateForMouse(BackstageViewModel.RestartCardId);
                }),
            ("modal: restart in progress", BackstageWindow.RestartInProgressModalId, () => null,
                h => h.Messenger.Send(new RestartInProgressMessage())),
            ("modal: restart refused", BackstageWindow.RestartRefusedModalId, () => null,
                h => h.Messenger.Send(new RestartUnavailableMessage("census reason"))),
            ("modal: update confirm", BackstageWindow.UpdateModalId,
                () => new FakeGateways { Installed = true, UpdateOffer = Offer },
                h => h.ViewModel.ActivateForMouse(BackstageViewModel.UpdateCardId)),
            ("modal: rollback confirm", BackstageWindow.RollbackModalId,
                () => new FakeGateways { Installed = true, PreviousAvailable = true },
                h => h.ViewModel.ActivateForMouse(BackstageViewModel.RollbackCardId)),
            ("modal: uninstall confirm", BackstageWindow.UninstallModalId,
                () => new FakeGateways { Installed = true },
                h => h.ViewModel.ActivateForMouse(BackstageViewModel.UninstallCardId)),
            ("modal: install failed", BackstageWindow.InstallFailedModalId,
                () => new FakeGateways
                {
                    Installed = true,
                    UpdateOffer = Offer,
                    UpdateHandoffResult = SetupHandoffStart.Failed,
                },
                h =>
                {
                    h.ViewModel.ActivateForMouse(BackstageViewModel.UpdateCardId);
                    h.ViewModel.ActivateForMouse(BackstageWindow.UpdateInstallChoiceId);
                }),
        };

        foreach (var (state, modalId, gateways, drive) in rows)
        {
            using var h = new CensusHarness(gateways());
            // Drain production's open-path pass before the state change. The modal's own
            // registration is synchronous (OpenModal → UpdateLayout → UpdateModalChoicePositions),
            // so nothing here refreshes it afterwards.
            h.Settle();
            drive(h);
            h.Window.UpdateLayout();

            coveredModalIds.Add(modalId);
            Check.WithCustomMessage($"{state}: the surface is not in that modal state (ModalId={h.ViewModel.ModalId})")
                .That(h.ViewModel.ModalId).IsEqualTo(modalId);

            var drawn = DrawModalChoices(h.Window);
            Check.WithCustomMessage($"{state}: the modal draws no choice, so the row would be vacuous")
                .That(drawn).Not.IsEmpty();
            AssertSurface(state, h, drawn, covered);
        }

        var choiceIds = ChoiceIdsFromCode().ToList();
        Check.WithCustomMessage(
                "The code enumeration found no Backstage modal choice id at all: this staleness half "
                + "would be vacuous.")
            .That(choiceIds).Not.IsEmpty();
        var uncovered = choiceIds
            .Where(id => !covered.Contains(id))
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
        Check.WithCustomMessage(
                "Backstage modal choice id(s) exist in code but no census modal state covers them: "
                + string.Join(", ", uncovered)
                + ". Add the modal to the table above.")
            .That(uncovered).IsEmpty();

        // Review 01 F4: choices alone cannot see a new MODAL STATE. Five of the eight modals are
        // built from CancelChoiceId plus an existing yes-id, so a new confirmation in that shape
        // adds no new choice id. Key the half on the modal ids as well.
        var modalIds = ModalIdsFromCode().ToList();
        Check.WithCustomMessage(
                "The code enumeration found no Backstage modal id at all: this staleness half would "
                + "be vacuous.")
            .That(modalIds).Not.IsEmpty();
        var uncoveredModalIds = modalIds
            .Where(id => !coveredModalIds.Contains(id))
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
        Check.WithCustomMessage(
                "Backstage modal id(s) exist in code but no census row opens them: "
                + string.Join(", ", uncoveredModalIds)
                + ". A new modal built from CancelChoiceId plus an existing yes-id adds no new "
                + "choice id, so the choice half cannot see it — add a row to the table above.")
            .That(uncoveredModalIds).IsEmpty();
    }

    /// <summary>
    /// Wave D's auto-close countdown pill is in this base (merged at <c>c915f10a</c>), and this row
    /// had its first real run there. It is keyed on the DRIVER, never on a member name: a name-keyed
    /// row is how this state silently stops being tested (review 01 F2, measured — an
    /// always-Visible reserved host whose name matches, while the state-bearing child does not,
    /// makes the row pass over a surface where no countdown was ever shown).
    /// <para>
    /// Three outcomes, all deliberate: no <c>*utoClose*</c> member anywhere AND no
    /// <c>SetAutoCloseCountdown</c> → skip by name (a base that removes the pill; unreachable
    /// here); a member is present but the driver is not → RED *by name* ("rewire this row, do NOT
    /// let it pass"); driver present → invoke it, require
    /// <c>AutoCloseCountdownSecondsForTest &gt; 0</c>, require the state-bearing badge (not the
    /// reserved <c>*Host</c> slot) to be Visible with non-zero height, then census. The row was
    /// proven able to fail on the merged base by suppressing the badge while the driver ran
    /// (report §7, Proof A).
    /// </para>
    /// <para>
    /// The presence probe uses <c>"utoClose"</c> so it matches both <c>_autoCloseBadge</c> and
    /// <c>AutoCloseBadgeHost</c> without guessing casing. Driver and probe names re-checked against
    /// the Wave D merge target: <c>SetAutoCloseCountdown</c>,
    /// <c>AutoCloseCountdownSecondsForTest</c>.
    /// </para>
    /// </summary>
    [StaFact]
    public void AutoCloseCountdownPillState_IsCovered_WhenTheWaveDPillExists()
    {
        const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const string driverName = "SetAutoCloseCountdown";
        const string secondsProbeName = "AutoCloseCountdownSecondsForTest";
        const string presenceNeedle = "utoClose";

        var windowType = typeof(BackstageWindow);
        var driver = windowType.GetMethod(driverName, All);
        var anyPillMember = windowType.GetMembers(All)
            .Any(m => m.Name.Contains(presenceNeedle, StringComparison.Ordinal));

        if (driver is null && !anyPillMember)
        {
            Assert.Skip(
                $"The auto-close countdown pill is absent from this base (no {driverName} driver "
                + "and no *utoClose* member): the state row is written but cannot be driven here.");
        }

        // A member exists but the driver does not: the pill arrived under different names. This is
        // a blocking RED, not a skip — a silently passing row named for a state it never enters is
        // exactly what the ticket forbade.
        Check.WithCustomMessage(
                $"A Wave D auto-close member exists but the {driverName} driver does not: the pill "
                + "arrived under different names, so this row cannot drive the countdown state. "
                + "Rewire this row (driver + its seconds probe) — do NOT let it pass over a surface "
                + "where the pill was never shown.")
            .That(driver).IsNotNull();

        using var h = new CensusHarness();
        h.Settle();

        var secondsBefore = ReadSecondsProbe(h.Window, secondsProbeName);
        driver!.Invoke(h.Window, [7]);
        h.Window.UpdateLayout();

        var secondsAfter = ReadSecondsProbe(h.Window, secondsProbeName);
        Check.WithCustomMessage(
                $"After {driverName}(7), {secondsProbeName} is {secondsAfter} (was {secondsBefore}): "
                + "the countdown state was not entered, so the row would be vacuous.")
            .That(secondsAfter).IsStrictlyGreaterThan(0);

        // The state-bearing badge — the element Wave D shows/hides — not the always-Visible
        // reserved host. Excluding *Host is what stops the row binding to the slot again.
        var badge = windowType.GetMembers(All)
            .Where(m => m.Name.Contains(presenceNeedle, StringComparison.Ordinal)
                        && !m.Name.EndsWith("Host", StringComparison.OrdinalIgnoreCase))
            .Select(m => m switch
            {
                FieldInfo field => field.GetValue(h.Window),
                PropertyInfo property when property.GetIndexParameters().Length == 0
                    => property.GetValue(h.Window),
                _ => null,
            })
            .OfType<FrameworkElement>()
            .FirstOrDefault();

        Check.WithCustomMessage(
                "The countdown driver ran, but no state-bearing *utoClose* FrameworkElement could be "
                + "reached (only a *Host reserved slot, or none at all). This row cannot prove the "
                + "pill was drawn — rewire it rather than letting it pass.")
            .That(badge).IsNotNull();

        Check.WithCustomMessage(
                $"After {driverName}(7), the state-bearing badge is {badge!.Visibility}, not Visible: "
                + "the countdown state was entered but no pill was drawn.")
            .That(badge.Visibility).IsEqualTo(Visibility.Visible);
        Check.WithCustomMessage(
                "The state-bearing countdown badge drew zero height "
                + $"(ActualHeight={badge.ActualHeight} DIP): the row would be vacuous.")
            .That(badge.ActualHeight).IsStrictlyGreaterThan(0);

        AssertSurface("auto-close countdown pill shown", h, DrawMainFaces(h.Window),
            new HashSet<string>(StringComparer.Ordinal));
    }

    /// <summary>
    /// Reads a Wave D seconds probe by name, preferring a property and falling back to a field, so
    /// the row does not break on which shape the merge base chose. A missing probe is a named RED.
    /// </summary>
    private static int ReadSecondsProbe(BackstageWindow window, string name)
    {
        const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = typeof(BackstageWindow);
        var property = type.GetProperty(name, All);
        object? value = property is not null && property.GetIndexParameters().Length == 0
            ? property.GetValue(window)
            : type.GetField(name, All)?.GetValue(window);

        Check.WithCustomMessage(
                $"The countdown driver exists but {name} does not (or is not readable): this row "
                + "cannot prove the countdown state was entered. Rewire it rather than letting it pass.")
            .That(value).IsNotNull();

        return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Mechanical guard for the property the census's teeth rest on: no position push may appear in
    /// this file outside a comment. A push added at a read site would compare a computation to
    /// itself — the exact blinding mode the ticket names (review 01 F3, measured: R1 is RED ×3 and
    /// R1 plus one push at the read sites is GREEN ×4). Comments are stripped so this file's many
    /// prose mentions do not match, and every needle is assembled from two halves so this
    /// assertion's own message cannot match either.
    /// <para>
    /// The needles are the doors, not one spelling (review 03 F-a, measured):
    /// <c>ApplyDpiChangeAfterLayout</c> is a position push under another name (its first statement
    /// is <c>UpdatePositions()</c>), and <c>RestoreMainSurface</c> re-registers from the remembered
    /// layout. A scan that banned only one spelling let the other through.
    /// </para>
    /// </summary>
    [Fact]
    public void TheCensusFile_MakesNoPositionPush_OutsideComments()
    {
        var needles = new[]
        {
            "Update" + "Positions(",
            "ApplyDpiChange" + "AfterLayout(",
            "Restore" + "MainSurface(",
        };
        var path = System.IO.Path.Combine(SourceScanner.RepoRoot().FullName,
            "tests", "EyeCtrl.App.Tests", "Backstage", "BackstageDrawnEqualsHitCensusTests.cs");

        Check.WithCustomMessage($"The census file was not found at {path}: this scan would be vacuous.")
            .That(System.IO.File.Exists(path)).IsTrue();

        var source = SourceScanner.StripComments(System.IO.File.ReadAllText(path));
        Check.WithCustomMessage($"The scan read no census source at {path}: it would be vacuous.")
            .That(source.Contains("PointToScreen(", StringComparison.Ordinal)).IsTrue();

        var found = needles.Where(n => source.Contains(n, StringComparison.Ordinal)).ToList();
        Check.WithCustomMessage(
                "The census file calls a position-refreshing member outside a comment: "
                + string.Join(", ", found)
                + ". Nothing may re-push or re-register between a state change and a read — that "
                + "turns the census into a comparison of a computation to itself (review 01 F3: R1 "
                + "RED ×3, R1 + one push GREEN ×4). ApplyDpiChangeAfterLayout is a position push "
                + "under another name. Drain with h.Settle() BEFORE the state change; after it, "
                + "settle layout only.")
            .That(found).IsEmpty();
    }

    // ── Assertions ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The whole census for one surface state: every registered target has a drawn face, every
    /// drawn face has a registered target, and each pair's geometry agrees. Mismatches are
    /// COLLECTED so one RED names every target in the state, not just the first one NFluent met.
    /// <para>
    /// Every row funnels its read through this method, so a position push added just before a call
    /// would be the one edit that blinds the whole file. It is banned by the source scan
    /// <see cref="TheCensusFile_MakesNoPositionPush_OutsideComments"/>; do not weaken that scan.
    /// </para>
    /// </summary>
    private static void AssertSurface(
        string state,
        CensusHarness h,
        IReadOnlyDictionary<string, FrameworkElement> drawn,
        HashSet<string> covered)
    {
        var registered = h.ViewModel.DetectorForTest.Targets
            .ToDictionary(t => t.Id, StringComparer.Ordinal);
        var mismatches = new List<string>();

        foreach (var id in registered.Keys
                     .Where(id => !drawn.ContainsKey(id))
                     .OrderBy(id => id, StringComparer.Ordinal))
        {
            mismatches.Add(
                $"{state}: target '{id}' is registered but has no drawn face on screen — a hit "
                + "area the owner cannot see.");
        }

        foreach (var id in drawn.Keys
                     .Where(id => !registered.ContainsKey(id))
                     .OrderBy(id => id, StringComparer.Ordinal))
        {
            mismatches.Add(
                $"{state}: drawn face '{id}' has no registered dwell target — drawn does not mean "
                + "reachable.");
        }

        foreach (var (id, face) in drawn.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            covered.Add(id);
            if (!registered.TryGetValue(id, out var target))
                continue;

            mismatches.AddRange(
                string.Equals(id, BackstageViewModel.CloseTargetId, StringComparison.Ordinal)
                    ? CloseDiscMismatches(state, target, (Ellipse)face)
                    : CardMismatches(state, id, target, face));
        }

        // The census's one assertion. Its teeth are NOT in this line by itself — removing it
        // greens every mutant alike, which is why the load-bearing property is documented where it
        // lives: the class summary's "no-push" paragraph and CensusHarness.Settle. Those carry the
        // measured R1 → RED ×3 / R1+push → GREEN ×4 pair (review 01 F3). This assertion only means
        // something because the registered rects above are whatever production itself last pushed,
        // and the drawn rects are read from the live tree afterwards.
        Check.WithCustomMessage(
                "Backstage drawn-vs-hit mismatch(es):\n  " + string.Join("\n  ", mismatches))
            .That(mismatches).IsEmpty();
    }

    private static IEnumerable<string> CardMismatches(
        string state, string id, DwellTarget target, FrameworkElement face)
    {
        var drawn = DrawnRect(face);

        if (!target.Bounds.HasValue)
        {
            yield return
                $"{state}: card '{id}' is registered as a CIRCLE (Bounds=null, Radius={Px(target.Radius)}), "
                + $"not the drawn rectangle [{Px(drawn)}]. A circular fallback is not the drawn face.";
        }
        else if (target.Bounds.Value != drawn)
        {
            // Exact equality, deliberately: production's registration and this read both call
            // PointToScreen(0, 0) and PointToScreen(ActualWidth, ActualHeight) on the SAME element,
            // so the four doubles are bit-identical. The close disc needs an epsilon — see
            // NearlyEqual.
            yield return
                $"{state}: card '{id}' — registered bounds [{Px(target.Bounds.Value)}] do not equal the "
                + $"drawn face [{Px(drawn)}]. A gaze on the drawn face would not hit the target.";
        }

        if (target.Radius != 0)
        {
            yield return
                $"{state}: card '{id}' has Radius={Px(target.Radius)}; a rectangular target must not carry one.";
        }
    }

    private static IEnumerable<string> CloseDiscMismatches(
        string state, DwellTarget target, Ellipse disc)
    {
        var drawn = DrawnRect(disc);
        var drawnCentreX = drawn.X + (drawn.Width / 2);
        var drawnCentreY = drawn.Y + (drawn.Height / 2);
        var drawnRadius = drawn.Width / 2;

        if (target.Bounds is { } registeredRect)
        {
            yield return
                $"{state}: the close disc is registered as a RECTANGLE (Bounds=[{Px(registeredRect)}]); it is "
                + "drawn as a circle.";
        }

        if (!NearlyEqual(drawn.Width, drawn.Height))
        {
            yield return
                $"{state}: the close disc is drawn as {Px(drawn.Width)} x {Px(drawn.Height)}, not a "
                + "circle — a squashed face does not match a circular hit area.";
        }

        if (!NearlyEqual(target.Center.X, drawnCentreX) || !NearlyEqual(target.Center.Y, drawnCentreY))
        {
            yield return
                $"{state}: close disc centre registered [{Px(target.Center)}] but drawn "
                + $"[{Px(new PhysicalPoint(drawnCentreX, drawnCentreY))}].";
        }

        if (!NearlyEqual(target.Radius, drawnRadius))
        {
            yield return
                $"{state}: close disc hit radius registered {Px(target.Radius)} but the drawn disc's radius "
                + $"is {Px(drawnRadius)}. A stale radius is dead ring area, or a hit ring the owner cannot see.";
        }
    }

    /// <summary>
    /// Physical screen pixels, with the unit on every number. Every geometry value this census
    /// asserts comes from <c>PointToScreen</c> (physical px), while the production constants
    /// nearby are named <c>…Dip</c>; on this owner's 200 % display they differ by exactly 2×, so a
    /// bare number in a RED is ambiguous to the next reader.
    /// </summary>
    private static string Px(PhysicalRect rect) =>
        $"X={rect.X}px, Y={rect.Y}px, Width={rect.Width}px, Height={rect.Height}px";

    /// <summary>Physical screen pixels, unit on each coordinate.</summary>
    private static string Px(PhysicalPoint point) => $"X={point.X}px, Y={point.Y}px";

    /// <summary>Physical screen pixels, unit on the value.</summary>
    private static string Px(double value) => $"{value}px";

    /// <summary>
    /// The close disc's epsilon. Unlike a card, its numbers come from different sources and
    /// different arithmetic: the registered CENTRE is <c>CloseHost</c>'s centre; the registered
    /// RADIUS is <c>DpiHelper.LogicalToPhysicalX(UIConstants.ButtonRadius)</c> — the third source,
    /// and the one <c>ApplyDpiChangeAfterLayout</c> exists for; and the drawn centre/radius are the
    /// mid-point and half-width of the drawn <see cref="Ellipse"/>'s own rectangle. The halves can
    /// round differently, so 1e-6 is a floating-point guard, not a tolerance for real drift.
    /// </summary>
    private static bool NearlyEqual(double a, double b) => Math.Abs(a - b) <= 1e-6;

    // ── Live visual tree ─────────────────────────────────────────────────────────────────────

    /// <summary>Every drawn main-surface face: each card border plus the close disc's own ellipse.</summary>
    private static Dictionary<string, FrameworkElement> DrawMainFaces(BackstageWindow window)
    {
        var drawn = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal);
        AddCards(window, "SessionCards", drawn);
        AddCards(window, "InstallCards", drawn);
        if (window.CloseDisc?.Background is { } disc)
            drawn[BackstageViewModel.CloseTargetId] = disc;
        return drawn;
    }

    private static void AddCards(BackstageWindow window, string panelName,
        Dictionary<string, FrameworkElement> drawn)
    {
        var panel = (Panel)window.FindName(panelName);
        foreach (var face in panel.Children.OfType<FrameworkElement>())
        {
            var automationId = AutomationProperties.GetAutomationId(face);
            if (automationId.StartsWith(CardAutomationPrefix, StringComparison.Ordinal))
                drawn[automationId[CardAutomationPrefix.Length..]] = face;
        }
    }

    private static Dictionary<string, FrameworkElement> DrawModalChoices(BackstageWindow window)
    {
        var drawn = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal);
        var panel = (Panel)window.FindName("ModalChoices");
        foreach (var face in panel.Children.OfType<FrameworkElement>())
        {
            var automationId = AutomationProperties.GetAutomationId(face);
            if (automationId.StartsWith(ChoiceAutomationPrefix, StringComparison.Ordinal))
                drawn[automationId[ChoiceAutomationPrefix.Length..]] = face;
        }

        return drawn;
    }

    private static Border? InstallPlaceholder(BackstageWindow window) =>
        ((Panel)window.FindName("InstallCards")).Children
            .OfType<Border>()
            .SingleOrDefault(b => AutomationProperties.GetAutomationId(b) == InstallPlaceholderAutomationId);

    /// <summary>
    /// The element's real on-screen rectangle in physical px — the same units as
    /// <see cref="DwellTarget.Bounds"/>, derived from the live visual tree via
    /// <c>PointToScreen</c> (never <c>TransformToAncestor</c>, never the target's own centre).
    /// </summary>
    private static PhysicalRect DrawnRect(FrameworkElement face)
    {
        var topLeft = face.PointToScreen(new Point(0, 0));
        var bottomRight = face.PointToScreen(new Point(face.ActualWidth, face.ActualHeight));
        return new PhysicalRect(
            topLeft.X, topLeft.Y,
            bottomRight.X - topLeft.X, bottomRight.Y - topLeft.Y);
    }

    // ── Id enumeration (the staleness half) ─────────────────────────────────────────────────

    /// <summary>
    /// Every Backstage target id the COMPILED CODE declares as a card or the close disc. Reflected
    /// from the constants rather than hand-listed: a new card id appears here on the day it is
    /// declared, so the census fails by that name until a state covers it.
    /// </summary>
    private static IEnumerable<string> TargetIdsFromCode() =>
        StringConstants(typeof(BackstageViewModel))
            .Where(pair => pair.Name.EndsWith("CardId", StringComparison.Ordinal)
                           || string.Equals(pair.Name, nameof(BackstageViewModel.CloseTargetId), StringComparison.Ordinal))
            .Select(pair => pair.Value)
            .Distinct(StringComparer.Ordinal);

    /// <summary>
    /// Every Backstage modal-choice id the code can draw: the <c>*ChoiceId</c> constants on the
    /// window, plus the two notice choices <see cref="RestartNotices"/> declares inline (the
    /// in-progress and refusal acknowledgements, which have no window constant).
    /// </summary>
    private static IEnumerable<string> ChoiceIdsFromCode() =>
        StringConstants(typeof(BackstageWindow))
            .Where(pair => pair.Name.EndsWith("ChoiceId", StringComparison.Ordinal))
            .Select(pair => pair.Value)
            .Concat(RestartNotices.InProgressChoices(UiLanguage.English).Select(choice => choice.Id))
            .Concat(RestartNotices.RefusedChoices(UiLanguage.English).Select(choice => choice.Id))
            .Distinct(StringComparer.Ordinal);

    /// <summary>
    /// Every Backstage modal id the code can open: the <c>*ModalId</c> constants on the window.
    /// Keyed separately from the choice ids because a new modal built from <c>CancelChoiceId</c>
    /// plus an existing yes-id adds no new choice id (review 01 F4).
    /// </summary>
    private static IEnumerable<string> ModalIdsFromCode() =>
        StringConstants(typeof(BackstageWindow))
            .Where(pair => pair.Name.EndsWith("ModalId", StringComparison.Ordinal))
            .Select(pair => pair.Value)
            .Distinct(StringComparer.Ordinal);

    private static IEnumerable<(string Name, string Value)> StringConstants(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(field => field.IsLiteral && field.FieldType == typeof(string))
            .Select(field => (field.Name, (string)field.GetRawConstantValue()!));
}
