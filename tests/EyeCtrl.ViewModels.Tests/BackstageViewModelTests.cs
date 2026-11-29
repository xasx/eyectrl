namespace EyeCtrl.ViewModels.Tests;

using CommunityToolkit.Mvvm.Messaging;
using EyeCtrl.Core.Diagnostics;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Settings;
using EyeCtrl.ViewModels;
using EyeCtrl.ViewModels.Messages;

/// <summary>
/// The headless half of the Backstage menu (Ticket 02). The safety-critical rows are:
/// the pause opt-in (the owner must be able to quit/restart from inside a pause), the
/// single-detector modal swap (no background card can be dwelt through a confirmation), and the
/// leave-before-arm latch (an opening gaze, or the modal button that just dismissed a modal, cannot
/// fire the card underneath it).
/// </summary>
[Collection("DpiHelper Tests (ViewModels)")]
public class BackstageViewModelTests
{
    private static readonly PhysicalPoint CardCentre = new(620, 580);
    private static readonly PhysicalRect CardRect = new(500, 500, 240, 160);
    private static readonly PhysicalPoint Away = new(10, 10);
    private static readonly PhysicalPoint CloseCentre = new(1800, 100);
    private static readonly PhysicalPoint ModalChoiceCentre = new(1500, 700);

    private static BackstageViewModel NewVm(WeakReferenceMessenger messenger, EyeCtrlSettings? settings = null) =>
        new(messenger, settings ?? new EyeCtrlSettings());

    /// <summary>Ticket 03: a card and a modal choice dwell at max(toolbar, task-switcher tile).</summary>
    private static long CardDwellUs(EyeCtrlSettings settings) =>
        Math.Max(settings.Dwell.ToolbarButtonDwellMs, settings.Dwell.TaskSwitcherTileDwellMs) * 1_000L;

    /// <summary>The close disc deliberately keeps the toolbar's quicker dwell.</summary>
    private static long CloseDwellUs(EyeCtrlSettings settings) =>
        settings.Dwell.ToolbarButtonDwellMs * 1_000L;

    private static void ShowWithCardAndClose(BackstageViewModel vm)
    {
        vm.ShowOverlay();
        vm.UpdateCardPosition(BackstageViewModel.QuitCardId, CardRect);
        vm.UpdateCloseButtonPosition(CloseCentre);
    }

    /// <summary>Sends the one sample outside every target that arms the latch.</summary>
    private static void Arm(WeakReferenceMessenger messenger, long timestampUs = 0) =>
        messenger.Send(new GazeCursorMovedMessage(Away, timestampUs));

    private static void Dwell(WeakReferenceMessenger messenger, PhysicalPoint at, long fromUs, long throughUs,
        bool paused = false) =>
        DwellDrive.Hold(fromUs, throughUs,
            t => messenger.Send(new GazeCursorMovedMessage(at, t) { IsPaused = paused }));

    [Fact]
    public void PausedSamples_ActivateACard_BecauseBackstageIsTheEscape()
    {
        // The owner controls this PC only by gaze and can get stuck in pause. Backstage opts into
        // dwell-while-paused so Quit/Restart stay reachable; a card must therefore fire from paused
        // samples, not only from unpaused ones.
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        using var vm = NewVm(messenger, settings);
        ShowWithCardAndClose(vm);
        Arm(messenger);

        var fired = new List<string>();
        vm.CardActivated += fired.Add;

        var dwellUs = CardDwellUs(settings);
        Dwell(messenger, CardCentre, 30_000, 30_000 + dwellUs, paused: true);

        Check.That(vm.DwellActiveWhilePausedForTest).IsTrue();
        Check.That(fired).ContainsExactly(BackstageViewModel.QuitCardId);
    }

    [Fact]
    public void ModalSwap_BackgroundCard_CannotDwellThroughTheModal()
    {
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        using var vm = NewVm(messenger, settings);
        ShowWithCardAndClose(vm);
        Arm(messenger);

        var cards = new List<string>();
        var choices = new List<string>();
        vm.CardActivated += cards.Add;
        vm.ModalChoiceActivated += choices.Add;

        // The gaze starts its dwell on the Quit card, then Quit's confirmation opens. The card's
        // 120 ms of accumulated dwell is still live at that instant.
        Dwell(messenger, CardCentre, 30_000, 150_000);
        vm.ShowModal("quit");
        vm.RegisterModalChoice("modal_cancel");
        vm.UpdateModalChoiceCentre("modal_cancel", ModalChoiceCentre);

        // ONLY the modal's own choice is registered. The card and the Close disc are gone.
        Check.That(vm.DetectorForTest.Targets.Select(t => t.Id))
            .ContainsExactly("modal_cancel");
        Check.That(vm.IsModalOpen).IsTrue();

        // A full dwell on where the card was must do nothing at all.
        Dwell(messenger, CardCentre, 200_000, 200_000 + CardDwellUs(settings));
        Check.That(cards).IsEmpty();
        Check.That(choices).IsEmpty();

        // The modal's own button is live (and was armed while the gaze rested on the card).
        Dwell(messenger, ModalChoiceCentre, 2_000_000,
            2_000_000 + CardDwellUs(settings));
        Check.That(choices).ContainsExactly("modal_cancel");
    }

    [Fact]
    public void ModalSwap_SurvivesAReLayoutWhileTheModalIsOpen()
    {
        // Ticket 3's window re-runs layout when the modal opens, on a DPI change and on a theme
        // change. A re-reported card/close face must only update the remembered geometry while the
        // modal owns the surface — registering it live would put a background card BEHIND the
        // confirmation, and OnTargetActivated would then deliver its id as a modal choice.
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        using var vm = NewVm(messenger, settings);
        ShowWithCardAndClose(vm);
        Arm(messenger);

        var cards = new List<string>();
        var choices = new List<string>();
        vm.CardActivated += cards.Add;
        vm.ModalChoiceActivated += choices.Add;

        vm.ShowModal("quit");
        vm.RegisterModalChoice("modal_cancel");
        vm.UpdateModalChoiceCentre("modal_cancel", ModalChoiceCentre);

        vm.UpdateCardPosition(BackstageViewModel.QuitCardId, CardRect);
        vm.UpdateCloseButtonPosition(CloseCentre);

        Check.That(vm.DetectorForTest.Targets.Select(t => t.Id))
            .ContainsExactly("modal_cancel");

        var dwellUs = CardDwellUs(settings);
        Dwell(messenger, CardCentre, 200_000, 200_000 + dwellUs);
        Check.That(cards).IsEmpty();
        Check.That(choices).IsEmpty();
    }

    [Fact]
    public void CardProgress_IsResetOnEveryClearPath()
    {
        // ClearTargets() emits no progress: an interrupted card bar would stay frozen part-filled,
        // which reads as "still armed" right next to Quit. Every path that clears the grid must
        // drop the cards' bars to zero.
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        settings.Dwell.DwellPauseGraceMs = 0;   // each Partial() starts from zero
        using var vm = NewVm(messenger, settings);
        ShowWithCardAndClose(vm);

        var events = new List<ProgressEvent>();
        vm.CardProgress += (id, progress) => events.Add(new ProgressEvent(id, progress));

        long clock = 0;
        void PartialCardDwell()
        {
            messenger.Send(new GazeCursorMovedMessage(Away, clock));   // arm the latch
            Dwell(messenger, CardCentre, clock + 30_000, clock + 150_000);
            clock += 200_000;
        }

        PartialCardDwell();
        events.Clear();
        vm.ShowModal("quit");
        Check.That(events).ContainsExactly(new ProgressEvent(BackstageViewModel.QuitCardId, 0));

        vm.DismissModal();
        PartialCardDwell();
        events.Clear();
        vm.HideOverlay();
        Check.That(events).ContainsExactly(new ProgressEvent(BackstageViewModel.QuitCardId, 0));

        vm.ShowOverlay();
        vm.UpdateCardPosition(BackstageViewModel.QuitCardId, CardRect);
        vm.UpdateCloseButtonPosition(CloseCentre);
        PartialCardDwell();
        events.Clear();
        vm.RestoreMainSurface();
        Check.That(events).ContainsExactly(new ProgressEvent(BackstageViewModel.QuitCardId, 0));

        PartialCardDwell();
        events.Clear();
        vm.ShowOverlay();
        Check.That(events).ContainsExactly(new ProgressEvent(BackstageViewModel.QuitCardId, 0));
    }

    private sealed record ProgressEvent(string Id, double Progress);

    [Fact]
    public void Latch_TargetRegisteredUnderTheRestingGaze_DoesNotFireUntilTheGazeLeaves()
    {
        // The opening gaze (the toolbar Backstage disc) must not complete the first card it lands
        // on. Registration holds the target; only a sample outside its release area arms it.
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        using var vm = NewVm(messenger, settings);
        ShowWithCardAndClose(vm);

        var fired = new List<string>();
        vm.CardActivated += fired.Add;
        var dwellUs = CardDwellUs(settings);

        // No Arm() yet: the gaze is already on the card when it is registered.
        Dwell(messenger, CardCentre, 0, dwellUs + 30_000);
        Check.That(fired).IsEmpty();

        Arm(messenger, dwellUs + 60_000);
        Dwell(messenger, CardCentre, dwellUs + 90_000, (2 * dwellUs) + 120_000);
        Check.That(fired).ContainsExactly(BackstageViewModel.QuitCardId);
    }

    [Fact]
    public void ReLayoutOfALiveCard_KeepsItsDwell()
    {
        // A DPI change or a theme rebuild re-reports the same face. That must rebase the target,
        // never re-register and re-hold it: a held target under the resting gaze would silently
        // stall a dwell the owner had already started.
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        using var vm = NewVm(messenger, settings);
        ShowWithCardAndClose(vm);
        Arm(messenger);

        var fired = new List<string>();
        vm.CardActivated += fired.Add;
        var dwellUs = CardDwellUs(settings);

        Dwell(messenger, CardCentre, 30_000, 150_000);
        vm.UpdateCardPosition(BackstageViewModel.QuitCardId, CardRect);
        Dwell(messenger, CardCentre, 180_000, 180_000 + dwellUs);

        Check.That(fired).ContainsExactly(BackstageViewModel.QuitCardId);
    }

    [Fact]
    public void CardActivation_ClearsEveryTarget_BeforeDispatching()
    {
        // The Settings/guide precedent: clear before the handler runs, so a re-entrant look or a
        // target left under the gaze cannot fire the same act twice.
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        using var vm = NewVm(messenger, settings);
        ShowWithCardAndClose(vm);
        Arm(messenger);

        var targetsSeenByHandler = -1;
        vm.CardActivated += _ => targetsSeenByHandler = vm.DetectorForTest.Targets.Count;

        var dwellUs = CardDwellUs(settings);
        Dwell(messenger, CardCentre, 30_000, 30_000 + dwellUs);

        Check.That(targetsSeenByHandler).IsEqualTo(0);
    }

    [Fact]
    public void CloseDwell_ReportsProgressAndPaused_AndResetsOnEveryClear()
    {
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        using var vm = NewVm(messenger, settings);
        ShowWithCardAndClose(vm);
        Arm(messenger);

        // Progress routes to the round disc's own observable.
        Dwell(messenger, CloseCentre, 30_000, 180_000);
        Check.That(vm.CloseDwellProgress).IsStrictlyGreaterThan(0);
        Check.That(vm.CloseDwellProgress).IsStrictlyLessThan(1);

        var fired = 0;
        vm.CloseRequested += () => fired++;
        var dwellUs = CloseDwellUs(settings);
        Dwell(messenger, CloseCentre, 300_000, 300_000 + dwellUs);
        Check.That(fired).IsEqualTo(1);
        Check.That(vm.IsVisible).IsFalse();
        Check.That(vm.CloseDwellProgress).IsEqualTo(0);
        Check.That(vm.CloseDwellPaused).IsFalse();

        // Every (re)open and modal transition starts the disc from zero.
        vm.ShowOverlay();
        vm.CloseDwellProgress = 0.5;
        vm.CloseDwellPaused = true;
        vm.ShowOverlay();
        Check.That(vm.CloseDwellProgress).IsEqualTo(0);
        Check.That(vm.CloseDwellPaused).IsFalse();

        vm.CloseDwellProgress = 0.5;
        vm.CloseDwellPaused = true;
        vm.ShowModal("quit");
        Check.That(vm.CloseDwellProgress).IsEqualTo(0);
        Check.That(vm.CloseDwellPaused).IsFalse();

        vm.CloseDwellProgress = 0.5;
        vm.CloseDwellPaused = true;
        vm.DismissModal();
        Check.That(vm.CloseDwellProgress).IsEqualTo(0);
        Check.That(vm.CloseDwellPaused).IsFalse();

        vm.ShowOverlay();
        vm.CloseDwellProgress = 0.5;
        vm.CloseDwellPaused = true;
        vm.HideOverlay();
        Check.That(vm.CloseDwellProgress).IsEqualTo(0);
        Check.That(vm.CloseDwellPaused).IsFalse();
    }

    [Fact]
    public void CloseTargetPauseChanged_RoutesToCloseDwellPaused()
    {
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        settings.Dwell.DwellPauseGraceMs = 350;
        using var vm = NewVm(messenger, settings);
        vm.ShowOverlay();
        vm.UpdateCloseButtonPosition(CloseCentre);
        Arm(messenger);

        Dwell(messenger, CloseCentre, 30_000, 300_000);
        messenger.Send(new GazeCursorMovedMessage(Away, 330_000));
        Check.That(vm.CloseDwellPaused).IsTrue();

        messenger.Send(new GazeCursorMovedMessage(CloseCentre, 360_000));
        Check.That(vm.CloseDwellPaused).IsFalse();
    }

    [Fact]
    public void HiddenSamples_NeverAccumulate_EvenWithTargetsRegistered()
    {
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        using var vm = NewVm(messenger, settings);
        ShowWithCardAndClose(vm);
        Arm(messenger);

        var fired = new List<string>();
        vm.CardActivated += fired.Add;
        vm.IsVisible = false;   // the base's visibility gate must survive this class's override

        var dwellUs = CardDwellUs(settings);
        Dwell(messenger, CardCentre, 30_000, 30_000 + dwellUs);
        Check.That(fired).IsEmpty();
    }

    [Fact]
    public void GapHeldSamples_NeverAccumulate()
    {
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        using var vm = NewVm(messenger, settings);
        ShowWithCardAndClose(vm);
        Arm(messenger);

        var fired = new List<string>();
        vm.CardActivated += fired.Add;

        // A blink streams the frozen last position; it must not complete a dwell.
        var dwellUs = CardDwellUs(settings);
        DwellDrive.Hold(30_000, 30_000 + dwellUs,
            t => messenger.Send(new GazeCursorMovedMessage(
                new GazeFrame(CardCentre, t, IsInGap: true))));

        Check.That(fired).IsEmpty();
    }

    [Fact]
    public void ShowOverlay_ClearsThePreviousSessionsLayout()
    {
        // The VM is a DI singleton. A card from the last session must not be resurrected by a
        // RestoreMainSurface() after the next open, before that open's layout ran.
        var messenger = new WeakReferenceMessenger();
        using var vm = NewVm(messenger);
        vm.ShowOverlay();
        vm.UpdateCardPosition(BackstageViewModel.QuitCardId, CardRect);
        vm.IsVisible = false;   // hidden without the explicit HideOverlay clear

        vm.ShowOverlay();
        vm.RestoreMainSurface();

        Check.That(vm.DetectorForTest.Targets).IsEmpty();
    }

    [Fact]
    public void StatusStrip_SetStatusAndPauseBadge_AreAppliedWithoutTouchingDwellState()
    {
        var messenger = new WeakReferenceMessenger();
        using var vm = NewVm(messenger);
        vm.SetStatus("Version 1.4.2.0", "Installed · Standard", "Supervision off");
        vm.ShowOverlay();

        Check.That(vm.VersionText).IsEqualTo("Version 1.4.2.0");
        Check.That(vm.InstallText).IsEqualTo("Installed · Standard");
        Check.That(vm.SupervisorText).IsEqualTo("Supervision off");

        messenger.Send(new GazeCursorMovedMessage(Away, 0) { IsPaused = true });
        Check.That(vm.PausedIndicatorVisible).IsTrue();

        messenger.Send(new GazeCursorMovedMessage(Away, 30_000) { IsPaused = false });
        Check.That(vm.PausedIndicatorVisible).IsFalse();

        messenger.Send(new GazeCursorMovedMessage(Away, 60_000) { IsPaused = true });
        vm.HideOverlay();
        Check.That(vm.PausedIndicatorVisible).IsFalse();

        // The open kept the texts; hide must not blank them either (the next open pushes fresh ones).
        Check.That(vm.VersionText).IsEqualTo("Version 1.4.2.0");
        Check.That(vm.InstallText).IsEqualTo("Installed · Standard");
        Check.That(vm.SupervisorText).IsEqualTo("Supervision off");
    }

    [Fact]
    public void CloseRequestSource_GazeDwellReportsDisc_AndMouseActivationReportsMouse()
    {
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        using var vm = NewVm(messenger, settings);
        ShowWithCardAndClose(vm);
        Arm(messenger);

        var sources = new List<string>();
        vm.CloseRequested += () => sources.Add(vm.CloseRequestSource);

        Dwell(messenger, CloseCentre, 30_000, 30_000 + CloseDwellUs(settings));
        Check.That(sources).ContainsExactly(StrandingLedger.BackstageSources.Disc);

        ShowWithCardAndClose(vm);
        sources.Clear();
        vm.ActivateForMouse(BackstageViewModel.CloseTargetId);
        Check.That(sources).ContainsExactly(StrandingLedger.BackstageSources.Mouse);

        // Review-01 X2: the mouse flag is per activation, not sticky. A mouse/TD-Control close
        // followed by the owner's gaze close must report disc again.
        ShowWithCardAndClose(vm);
        Arm(messenger);
        sources.Clear();
        Dwell(messenger, CloseCentre, 1_500_000, 1_500_000 + CloseDwellUs(settings));
        Check.That(sources).ContainsExactly(StrandingLedger.BackstageSources.Disc);
    }

    [Fact]
    public void CardAndModalDwell_AreTheTaskSwitcherMax_NotTheToolbarValue()
    {
        // Ticket 03: a Backstage card is Quit / Restart / Calibrate, so it follows the Task Switcher
        // tile's max(TaskSwitcherTileDwellMs, ToolbarButtonDwellMs). Inheriting the toolbar value
        // made Quit faster than switching a window and let a shorter toolbar dwell silently shorten
        // Quit. The close disc deliberately keeps the quick toolbar value.
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        settings.Dwell.ToolbarButtonDwellMs = 600;
        settings.Dwell.TaskSwitcherTileDwellMs = 900;
        using var vm = NewVm(messenger, settings);
        ShowWithCardAndClose(vm);

        Check.That(vm.DetectorForTest.Targets.Single(t => t.Id == BackstageViewModel.QuitCardId)
                .DwellTimeMicroseconds).IsEqualTo(900_000L);
        Check.That(vm.DetectorForTest.Targets.Single(t => t.Id == BackstageViewModel.CloseTargetId)
                .DwellTimeMicroseconds).IsEqualTo(600_000L);

        vm.ShowModal("quit");
        vm.RegisterModalChoice("modal_cancel");
        Check.That(vm.DetectorForTest.Targets.Single().DwellTimeMicroseconds).IsEqualTo(900_000L);

        // The reverse order binds too: a long toolbar dwell must not be shortened by a short tile.
        settings.Dwell.ToolbarButtonDwellMs = 900;
        settings.Dwell.TaskSwitcherTileDwellMs = 500;
        vm.DismissModal();
        Check.That(vm.DetectorForTest.Targets.Single(t => t.Id == BackstageViewModel.QuitCardId)
                .DwellTimeMicroseconds).IsEqualTo(900_000L);
    }

    [Fact]
    public void ModalChoice_IsTheDrawnRectangle_SoACornerOfTheButtonHits()
    {
        // Acceptance criterion: the real half-extent of the rendered choice, not a 70 DIP circle on
        // a wider button. A 170 x 100 button's top-left corner is outside an inscribed-looking r70
        // circle, so a corner dwell only fires if the target really is the drawn rectangle.
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        using var vm = NewVm(messenger, settings);
        vm.ShowOverlay();
        vm.ShowModal("quit");
        vm.RegisterModalChoice("modal_cancel", 85, 50);
        var rect = new PhysicalRect(1000, 600, 170, 100);
        vm.UpdateModalChoiceRect("modal_cancel", rect);

        var target = vm.DetectorForTest.Targets.Single();
        Check.That(target.Bounds).IsNotNull();
        Check.That(target.Bounds!.Value).IsEqualTo(rect);

        var activated = new List<string>();
        vm.ModalChoiceActivated += activated.Add;

        Arm(messenger);
        Dwell(messenger, new PhysicalPoint(1005, 605), 30_000, 30_000 + CardDwellUs(settings));
        Check.That(activated).ContainsExactly("modal_cancel");
    }

    [Fact]
    public void ModalProgress_IsResetWhenOneModalReplacesAnotherOrDismissesMidDwell()
    {
        // N7: ClearTargets emits no progress. Without a modal counterpart to ResetCardProgress, a
        // choice's bar froze part-filled when a notice replaced the confirmation or a dismiss landed
        // mid-dwell.
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        settings.Dwell.DwellPauseGraceMs = 0;
        using var vm = NewVm(messenger, settings);
        vm.ShowOverlay();
        vm.ShowModal("quit");
        vm.RegisterModalChoice("modal_cancel", 85, 50);
        vm.UpdateModalChoiceRect("modal_cancel", new PhysicalRect(1000, 600, 170, 100));
        Arm(messenger);

        var events = new List<ProgressEvent>();
        vm.ModalProgress += (id, progress) => events.Add(new ProgressEvent(id, progress));

        Dwell(messenger, new PhysicalPoint(1050, 650), 30_000, 150_000);
        Check.That(events.Any(e => e.Id == "modal_cancel" && e.Progress > 0)).IsTrue();

        events.Clear();
        vm.ShowModal("restart");
        Check.That(events).ContainsExactly(new ProgressEvent("modal_cancel", 0));

        vm.RegisterModalChoice("restart_ok", 230, 50);
        vm.UpdateModalChoiceRect("restart_ok", new PhysicalRect(1000, 600, 460, 100));
        Arm(messenger, 200_000);
        Dwell(messenger, new PhysicalPoint(1050, 650), 230_000, 350_000);

        events.Clear();
        vm.DismissModal();
        Check.That(events).ContainsExactly(new ProgressEvent("restart_ok", 0));
    }

    [Fact]
    public void RestoreMainSurface_WhileAModalIsOpen_LeavesOnlyTheModalChoicesAlive()
    {
        // N6: the guard is not defensive. A re-layout during a confirmation must only remember the
        // card/close geometry; clearing here would put the grid under the modal, and a card id
        // would arrive as the modal answer.
        var messenger = new WeakReferenceMessenger();
        using var vm = NewVm(messenger);
        ShowWithCardAndClose(vm);
        vm.ShowModal("quit");
        vm.RegisterModalChoice("modal_cancel", 85, 50);
        vm.UpdateModalChoiceRect("modal_cancel", new PhysicalRect(1000, 600, 170, 100));

        vm.RestoreMainSurface();

        Check.That(vm.IsModalOpen).IsTrue();
        Check.That(vm.DetectorForTest.Targets.Select(t => t.Id)).ContainsExactly("modal_cancel");
    }

    [Fact]
    public void PausedSample_StampsThePauseFlagTheBaseContractReads()
    {
        var messenger = new WeakReferenceMessenger();
        using var vm = NewVm(messenger);
        vm.ShowOverlay();

        messenger.Send(new GazeCursorMovedMessage(Away, 0) { IsPaused = true });
        Check.That(vm.LastSampleWasPausedForTest).IsTrue();

        messenger.Send(new GazeCursorMovedMessage(Away, 30_000) { IsPaused = false });
        Check.That(vm.LastSampleWasPausedForTest).IsFalse();
    }

    [Fact]
    public void MouseActivation_ClearsTargetsBeforeDispatch_AndIsInertWhenHidden()
    {
        var messenger = new WeakReferenceMessenger();
        using var vm = NewVm(messenger);
        ShowWithCardAndClose(vm);

        var fired = new List<string>();
        vm.CardActivated += fired.Add;
        var targetsSeenByHandler = -1;
        vm.CardActivated += _ => targetsSeenByHandler = vm.DetectorForTest.Targets.Count;

        vm.ActivateForMouse(BackstageViewModel.QuitCardId);
        Check.That(fired).ContainsExactly(BackstageViewModel.QuitCardId);
        Check.That(targetsSeenByHandler).IsEqualTo(0);

        vm.IsVisible = false;
        vm.ActivateForMouse(BackstageViewModel.QuitCardId);
        Check.That(fired).HasSize(1);
    }

    [Fact]
    public void ResetCardProgress_ToleratesAHandlerThatReEntersTheVm()
    {
        // N8: ResetCardProgress raises an external event while iterating the live registration
        // list. A synchronous handler that hides the overlay would clear that list mid-foreach and
        // throw. The snapshot keeps a re-entrant handler from breaking a modal transition.
        var messenger = new WeakReferenceMessenger();
        using var vm = NewVm(messenger);
        ShowWithCardAndClose(vm);

        var reentered = false;
        vm.CardProgress += (id, progress) =>
        {
            if (progress != 0 || reentered) return;
            reentered = true;
            vm.HideOverlay();
        };

        Check.ThatCode(() => vm.ShowModal("quit")).DoesNotThrow();
    }

    [Fact]
    public void RemovingACard_DropsItFromTheRememberedLayoutAndTheDetector()
    {
        var messenger = new WeakReferenceMessenger();
        using var vm = NewVm(messenger);
        ShowWithCardAndClose(vm);

        vm.RemoveCard(BackstageViewModel.QuitCardId);
        Check.That(vm.DetectorForTest.Targets.Select(t => t.Id))
            .ContainsExactly(BackstageViewModel.CloseTargetId);

        // A modal dismiss restores only what is still remembered.
        vm.ShowModal("quit");
        vm.DismissModal();
        Check.That(vm.DetectorForTest.Targets.Select(t => t.Id))
            .ContainsExactly(BackstageViewModel.CloseTargetId);
    }

    /// <summary>
    /// Wave D's progress signal: ANY target's bar beginning to fill raises
    /// <see cref="BackstageViewModel.DwellProgress"/>, whatever kind of target it is. This is the
    /// event the auto-close timer resets on, so the three target kinds the audit names — the
    /// cards, the modal choices and the Close disc — are covered by one hook rather than three
    /// that could drift. A zero-progress report (the gaze leaving a target, a reset) is not
    /// progress and must not raise it.
    /// </summary>
    [Fact]
    public void DwellProgress_FiresForPartialDwellOnCardsTheCloseDiscAndModalChoices_ButNotForZero()
    {
        var messenger = new WeakReferenceMessenger();
        var settings = new EyeCtrlSettings();
        // Grace off so leaving the target reports a real 0, not a paused frozen progress: the
        // zero-is-not-progress pin is about the reset signal, not the pause cue.
        settings.Dwell.DwellPauseGraceMs = 0;
        using var vm = NewVm(messenger, settings);
        ShowWithCardAndClose(vm);

        var events = new List<(string Id, double Progress)>();
        vm.DwellProgress += (id, progress) => events.Add((id, progress));

        // A card, stopped well short of the shortest shipped dwell.
        Arm(messenger);
        Dwell(messenger, CardCentre, 30_000, 120_000);
        Check.WithCustomMessage("a partially filled card raised no dwell progress")
            .That(events.Any(e => e.Id == BackstageViewModel.QuitCardId
                                  && e.Progress > 0 && e.Progress < 1)).IsTrue();

        // The Close disc.
        events.Clear();
        Arm(messenger, 200_000);
        Dwell(messenger, CloseCentre, 230_000, 320_000);
        Check.WithCustomMessage("a partially filled Close disc raised no dwell progress")
            .That(events.Any(e => e.Id == BackstageViewModel.CloseTargetId
                                  && e.Progress > 0 && e.Progress < 1)).IsTrue();

        // A modal choice, through the production rectangular registration.
        events.Clear();
        vm.ShowModal("quit");
        vm.RegisterModalChoice("modal_cancel", 100, 50);
        vm.UpdateModalChoiceRect("modal_cancel",
            new PhysicalRect(ModalChoiceCentre.X - 100, ModalChoiceCentre.Y - 50, 200, 100));
        Arm(messenger, 400_000);
        Dwell(messenger, ModalChoiceCentre, 430_000, 520_000);
        Check.WithCustomMessage("a partially filled modal choice raised no dwell progress")
            .That(events.Any(e => e.Id == "modal_cancel" && e.Progress > 0 && e.Progress < 1)).IsTrue();

        // Leaving the choice reports 0; zero is not progress.
        events.Clear();
        messenger.Send(new GazeCursorMovedMessage(Away, 600_000));
        Check.WithCustomMessage("zero progress was reported as dwell progress")
            .That(events).IsEmpty();
    }
}
