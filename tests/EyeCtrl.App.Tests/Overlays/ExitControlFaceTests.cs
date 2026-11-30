namespace EyeCtrl.App.Tests.Overlays;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using CommunityToolkit.Mvvm.Messaging;
using EyeCtrl.App.Overlays;
using EyeCtrl.App.Services;
using EyeCtrl.App.Services.Coordinators;
using EyeCtrl.App.Tests.Fixtures;
using EyeCtrl.App.Views;
using EyeCtrl.Controls;
using EyeCtrl.Controls.Icons;
using EyeCtrl.Controls.Theme;
using EyeCtrl.Core;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Processing;
using EyeCtrl.Core.Services;
using EyeCtrl.Core.Settings;
using EyeCtrl.ViewModels;
using EyeCtrl.ViewModels.Messages;

/// <summary>
/// D6b (owner pick B, 30.11): every exit control wears the face the switcher, Quick Actions,
/// Backstage and the keyboard edge already use, the bold-X <see cref="DwellArcButton"/> disc. Settings
/// keeps its big r85 hit ring, the first-run guide is untouched, the note ✕ stays red.
///
/// <para>
/// Two things are pinned for every surface: the FACE (the production factory's anatomy, read off the
/// object the window painted: the drawn icon, its Solo size, the neutral or red brushes, no text
/// symbol) and the HIT (the dwell target the view model registered contains the drawn disc, at
/// DPI 2.0). The registered side is read from the live registration, never recomputed from the
/// constants that produced it, and the drawn side comes from the painted elements, so the two are
/// derived by different code. Windows are never shown: the edge bar and backdrop are measured on
/// their canvases, Settings and the guide go through <see cref="InvisibleTestWindow.Prepare"/>.
/// </para>
/// </summary>
[Collection("DpiHelper Tests (App)")]
public class ExitControlFaceTests
{
    /// <summary>The owner's display scale (3840×2400 at 200 %).</summary>
    private const double Dpi = 2.0;

    private static void AtDpi(Action body)
    {
        var (previousX, previousY) = (DpiHelper.ScaleX, DpiHelper.ScaleY);
        try
        {
            DpiHelper.Update(Dpi, Dpi);
            body();
        }
        finally
        {
            DpiHelper.Update(previousX, previousY);
        }
    }

    /// <summary>
    /// The anatomy every exit shares: no text symbol, the registry icon's own geometry at
    /// <see cref="ContainerRatio.Solo"/> of the disc, and the neutral brushes, or the danger red when
    /// <paramref name="red"/> (the note ✕, which loses the note and has Undo).
    /// </summary>
    private static void AssertBoldDiscFace(string what, DwellArcButton disc, ActionIcon icon, double radiusDip, bool red)
    {
        Check.WithCustomMessage($"{what}: draws a text symbol; the exit face is a drawn icon on the shared disc.")
            .That(disc.Symbol).IsNull();

        var geometry = ActionIcons.For(icon);
        Path layer;
        if (geometry.Fill is not null)
        {
            layer = disc.IconFill ?? throw new InvalidOperationException($"{what}: no filled icon layer was drawn.");
            Check.WithCustomMessage($"{what}: the filled layer is not the registry's {icon} geometry.")
                .That(ReferenceEquals(layer.Data, geometry.Fill)).IsTrue();
        }
        else
        {
            layer = disc.IconStroke ?? throw new InvalidOperationException($"{what}: no stroked icon layer was drawn.");
            Check.WithCustomMessage($"{what}: the stroked layer is not the registry's {icon} geometry.")
                .That(ReferenceEquals(layer.Data, geometry.Stroke)).IsTrue();
        }

        Check.WithCustomMessage($"{what}: the disc is not {2 * radiusDip} DIP across.")
            .That(disc.Background.Width).IsEqualTo(2 * radiusDip);
        var scale = ((ScaleTransform)layer.RenderTransform).ScaleX;
        Check.WithCustomMessage($"{what}: the icon is not drawn at ContainerRatio.Solo of the disc.")
            .That(scale).IsCloseTo(2 * radiusDip * ContainerRatio.Solo / ActionIcons.GridSize, 1e-9);

        var mark = (SolidColorBrush)(layer.Fill ?? layer.Stroke)!;
        var rim = (SolidColorBrush)disc.Background.Stroke;
        if (red)
        {
            Check.WithCustomMessage($"{what}: the icon must stay the danger red (the note ✕ loses the note).")
                .That(mark.Color).IsEqualTo(Tokens.AccentDanger);
            Check.WithCustomMessage($"{what}: the rim must stay the danger red.")
                .That(rim.Color).IsEqualTo(Tokens.AccentDanger);
        }
        else
        {
            Check.WithCustomMessage($"{what}: the icon must be the neutral text colour, not a danger red.")
                .That(mark.Color).IsEqualTo(Tokens.TextPrimary);
            Check.WithCustomMessage($"{what}: the rim must be the neutral border colour.")
                .That(rim.Color).IsEqualTo(Tokens.BorderSubtle);
            Check.WithCustomMessage($"{what}: the disc must carry the neutral surface fill.")
                .That(((SolidColorBrush)disc.Background.Fill).Color).IsEqualTo(Tokens.SurfaceMedium);
        }
    }

    // ───────────────────────── edge-bar exits: drag ✕/↩, scroll ⏹, repeat ⏹ ─────────────────────────

    public static IEnumerable<object[]> EdgeExits =>
    [
        ["Drag_cancel", ActionIcon.Close],
        ["Drag_back", ActionIcon.Back],
        ["scroll-stop", ActionIcon.Stop],
        ["repeat-stop", ActionIcon.Stop],
    ];

    [StaTheory]
    [MemberData(nameof(EdgeExits))]
    public void EdgeExit_IsTheBoldDisc_AndItsRegisteredCircleContainsTheDrawnDisc_AtDpi2(string id, ActionIcon icon)
    {
        AtDpi(() =>
        {
            WpfApplicationGate.EnsureApplicationWithTokens();
            var definition = id switch
            {
                "Drag_cancel" => DragCoordinator.CreateCancelButtonDefinition(600),
                "Drag_back" => DragCoordinator.CreateBackButtonDefinition(600),
                "scroll-stop" => ScrollModeController.CreateScrollStopButtonDefinition(
                    600, ScrollModeController.StopButtonVerticalOffsetPhysical),
                "repeat-stop" => RepeatModeController.CreateRepeatStopButtonDefinition(
                    600, RepeatModeController.StopButtonVerticalOffsetPhysical),
                _ => throw new KeyNotFoundException(id),
            };

            var vm = new EdgeButtonBarViewModel(new EyeCtrlSettings(), new WeakReferenceMessenger());
            var window = InvisibleTestWindow.Prepare(new EdgeButtonBarWindow { DataContext = vm });
            vm.ShowButtons([definition], new PhysicalPoint(3600, 1200));
            window.SyncButtons();

            var disc = window.DrawnButtons[id];
            AssertBoldDiscFace(id, disc, icon, UIConstants.ButtonRadius, red: false);

            var target = vm.DetectorForTest.Targets.Single(t => t.Id == id);
            var drawnCentre = new Point(
                (window.Left + Canvas.GetLeft(disc.Background) + disc.Background.Width / 2) * Dpi,
                (window.Top + Canvas.GetTop(disc.Background) + disc.Background.Height / 2) * Dpi);
            var drawnRadiusPhysical = disc.Background.Width / 2 * Dpi;
            var offCentre = Math.Sqrt(
                Math.Pow(drawnCentre.X - target.Center.X, 2) + Math.Pow(drawnCentre.Y - target.Center.Y, 2));

            Check.WithCustomMessage(
                    $"{id} at DPI 2.0: the registered hit circle (r {target.Radius:0.#} px at "
                    + $"({target.Center.X:0.#},{target.Center.Y:0.#})) does not contain the drawn disc "
                    + $"(r {drawnRadiusPhysical:0.#} px at ({drawnCentre.X:0.#},{drawnCentre.Y:0.#})).")
                .That(offCentre + drawnRadiusPhysical <= target.Radius + 1e-6).IsTrue();
            Check.WithCustomMessage($"{id}: the registered hit radius is no longer the shared r50.")
                .That(target.Radius / Dpi).IsCloseTo(UIConstants.ButtonRadius, 1e-9);
        });
    }

    [Fact]
    public void TheStopIcon_IsAFilledSquareInTheRegistry_AndTheBackIcon_IsTheReturnArrow()
    {
        var stop = ActionIcons.For(ActionIcon.Stop);
        Check.WithCustomMessage("Stop must be fill-only, like Close: a solid mark, no hairline.")
            .That(stop.Stroke is null && stop.Fill is not null).IsTrue();
        Check.WithCustomMessage("Stop must be a square: the drawn stop square the owner chose.")
            .That(stop.Fill!.Bounds.Width).IsCloseTo(stop.Fill.Bounds.Height, 1e-9);
        Check.WithCustomMessage("Stop must be centred on the 24-unit grid.")
            .That(stop.Fill.Bounds.Left + stop.Fill.Bounds.Width / 2).IsCloseTo(ActionIcons.GridSize / 2, 1e-9);
        Check.WithCustomMessage("Stop must be as heavy as Close, or it reads as a different family.")
            .That(stop.Fill.Bounds.Width).IsGreaterOrEqualThan(12);

        Check.WithCustomMessage("Drag back must use the registry's return arrow.")
            .That(DragCoordinator.CreateBackButtonDefinition(600).Icon).IsEqualTo(ActionIcon.Back);
    }

    // ───────────────────────── backdrop hide ✕ ─────────────────────────

    [StaFact]
    public void BackdropHide_IsTheBoldDisc_AndItsRegisteredCircleContainsTheDrawnDisc_AtDpi2()
    {
        AtDpi(() =>
        {
            WpfApplicationGate.EnsureApplicationWithTokens();
            var messenger = new WeakReferenceMessenger();
            using var vm = new GlassBackdropViewModel(new EyeCtrlSettings(), messenger);
            var centre = new PhysicalPoint(3840 - 2 * UIConstants.BackdropHideButtonOffset, 2 * UIConstants.BackdropHideButtonOffset);
            messenger.Send(new ShowBackdropMessage(centre));

            var window = InvisibleTestWindow.PrepareOffScreen(new GlassBackdropWindow());
            window.DrawHideButton(centre);
            var disc = (DwellArcButton?)typeof(GlassBackdropWindow)
                .GetField("_hideButton", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(window)
                ?? throw new InvalidOperationException("GlassBackdropWindow._hideButton is gone or was not drawn.");
            AssertBoldDiscFace("backdrop hide", disc, ActionIcon.Close, UIConstants.ButtonRadius, red: false);

            var target = vm.DetectorForTest.Targets.Single();
            var drawnCentre = new Point(
                (Canvas.GetLeft(disc.Background) + disc.Background.Width / 2) * Dpi,
                (Canvas.GetTop(disc.Background) + disc.Background.Height / 2) * Dpi);
            var offCentre = Math.Sqrt(
                Math.Pow(drawnCentre.X - target.Center.X, 2) + Math.Pow(drawnCentre.Y - target.Center.Y, 2));
            Check.WithCustomMessage(
                    $"backdrop hide at DPI 2.0: the registered circle (r {target.Radius:0.#}) does not contain the drawn disc "
                    + $"(r {disc.Background.Width / 2 * Dpi:0.#}, {offCentre:0.#} px off centre).")
                .That(offCentre + disc.Background.Width / 2 * Dpi <= target.Radius + 1e-6).IsTrue();
        });
    }

    // ───────────────────────── Settings close: disc r50, hit ring STAYS r85 ─────────────────────────

    [StaFact]
    public void SettingsClose_IsTheNeutralBoldDisc_AndKeepsItsR85HitRing_AtDpi2()
    {
        AtDpi(() =>
        {
            WpfApplicationGate.EnsureApplicationWithTokens();
            var cleanups = new List<Action>();
            SettingsWindow? window = null;
            try
            {
                window = InvisibleTestWindow.Prepare(OverlayClientOriginTests.BuildSettingsWindow(cleanups));
                window.Show();
                window.UpdateLayout();
                var viewModel = (SettingsWindowViewModel)window.DataContext;

                var disc = window.CloseDisc ?? throw new InvalidOperationException("SettingsWindow drew no close disc.");
                AssertBoldDiscFace("settings close", disc, ActionIcon.Close, UIConstants.ButtonRadius, red: false);

                // The host reserves the layout slot: XAML 100 DIP == the const == 2 × the shared radius, and
                // it is no longer the red wash (the old rounded square).
                var host = (Border)window.FindName("CloseButton")!;
                Check.WithCustomMessage("SettingsWindow.CloseButtonSize drifted from the XAML Width of CloseButton.")
                    .That(host.Width).IsEqualTo(SettingsWindow.CloseButtonSize);
                Check.That(host.Height).IsEqualTo(SettingsWindow.CloseButtonSize);
                Check.That(SettingsWindow.CloseButtonSize).IsEqualTo(2 * UIConstants.ButtonRadius);
                Check.WithCustomMessage("the close host still paints the old red wash.")
                    .That(((SolidColorBrush)host.Background).Color).IsEqualTo(Colors.Transparent);

                // The HIT: the registered circle is read from the live registration. The 85 is the owner's
                // measured-bias margin (r85); the face shrank to r50 and the ring did not.
                var target = viewModel.TargetsForTest(DwellCategory.Tab).Single(t => t.Id == "close");
                Check.WithCustomMessage(
                        $"Settings close's hit radius is {target.Radius / Dpi:0.##} DIP; it must stay 85 (D6b keeps the big ring).")
                    .That(target.Radius / Dpi).IsCloseTo(85, 1e-9);

                window.UpdateGaze(new PhysicalPoint(0, 0), 0);   // the position push the live window runs per frame
                var scale = PresentationSource.FromVisual(window)!.CompositionTarget!.TransformToDevice.M11;
                var drawnCentre = disc.Background.PointToScreen(
                    new Point(disc.Background.ActualWidth / 2, disc.Background.ActualHeight / 2));
                var offCentreDip = Math.Sqrt(
                    Math.Pow(drawnCentre.X - target.Center.X, 2) + Math.Pow(drawnCentre.Y - target.Center.Y, 2)) / scale;
                Check.WithCustomMessage(
                        $"Settings close: the drawn disc (r {UIConstants.ButtonRadius} DIP, {offCentreDip:0.##} DIP off the "
                        + $"registered centre) is not inside the registered r{target.Radius / Dpi:0.#} circle.")
                    .That(offCentreDip + UIConstants.ButtonRadius <= target.Radius / Dpi + 1e-6).IsTrue();

                // The dwell feedback is the disc's own rim arc now, not a colour wash.
                viewModel.TabProgress = new Dictionary<string, double> { ["close"] = 0.5 };
                Check.WithCustomMessage("a 50 % dwell on Settings close did not draw the rim arc.")
                    .That(disc.ProgressPath.Visibility).IsEqualTo(Visibility.Visible);
                viewModel.TabProgress = new Dictionary<string, double> { ["close"] = 0.0 };
                Check.That(disc.ProgressPath.Visibility).IsEqualTo(Visibility.Collapsed);
            }
            finally
            {
                if (window is not null)
                {
                    try { window.Close(); } catch { /* best effort */ }
                }
                foreach (var cleanup in cleanups)
                {
                    try { cleanup(); } catch { /* best effort */ }
                }
            }
        });
    }

    // ───────────────────────── first-run guide ✕: UNCHANGED ─────────────────────────

    [StaFact]
    public void GuideClose_StaysTheLargeRedDisc_WithItsR90Ring_AtDpi2()
    {
        AtDpi(() =>
        {
            WpfApplicationGate.EnsureApplicationWithTokens();
            var vm = new FirstRunGuideViewModel(new WeakReferenceMessenger(), 0,
                new EyeCtrlSettings(), sink: null, dwellRegistry: null);
            var window = new FirstRunGuideWindow(vm);
            InvisibleTestWindow.Prepare(window);
            window.Show();
            try
            {
                window.SetChromeClose(true, "✕");
                var canvas = (Canvas)window.ChromeCloseHost.Content;

                // The owner's 19.11 ruling: a larger red round X. r72 face, dark fill, red icon and arc.
                var (dangerFill, _) = ModalButtonPalette.For(ModalChoiceKind.Negative, Tokens.Current);
                var (darkFill, _) = ModalButtonPalette.For(ModalChoiceKind.Neutral, Tokens.Current);
                var face = canvas.Children.OfType<Ellipse>().Single(e => e.Width == 144);
                Check.WithCustomMessage("the guide's ✕ face is no longer r72 (D6b leaves it untouched).")
                    .That(face.Height).IsEqualTo(144);
                Check.WithCustomMessage("the guide's ✕ fill is no longer the dark neutral.")
                    .That(((SolidColorBrush)face.Fill).Color).IsEqualTo(darkFill);

                // The rim is part of the guide's colour: the neutral border stroke, not a red one.
                Check.WithCustomMessage("the guide's ✕ rim is no longer the neutral border colour.")
                    .That(((SolidColorBrush)face.Stroke).Color).IsEqualTo(Tokens.BorderSubtle);

                var paths = canvas.Children.OfType<Path>().ToList();
                var icon = paths.Single(p => p.Fill is SolidColorBrush);
                Check.WithCustomMessage("the guide's ✕ icon is no longer the registry's Close geometry.")
                    .That(ReferenceEquals(icon.Data, ActionIcons.For(ActionIcon.Close).Fill)).IsTrue();
                Check.WithCustomMessage("the guide's ✕ is no longer the red bold-X icon.")
                    .That(((SolidColorBrush)icon.Fill).Color).IsEqualTo(dangerFill);
                Check.WithCustomMessage("the guide's ✕ icon is no longer drawn at Solo of its r72 disc.")
                    .That(((ScaleTransform)icon.RenderTransform).ScaleX)
                    .IsCloseTo(144 * ContainerRatio.Solo / ActionIcons.GridSize, 1e-9);
                Check.WithCustomMessage("the guide's ✕ progress arc is no longer red.")
                    .That(paths.Any(p => p.Stroke is SolidColorBrush b && b.Color == dangerFill)).IsTrue();

                var target = vm.DetectorForTest.Targets.Single(t => t.Id == "guide_close");
                Check.WithCustomMessage(
                        $"the guide's ✕ hit radius is {target.Radius / (Dpi * vm.SurfaceScale):0.##} DIP at surface scale "
                        + $"{vm.SurfaceScale:0.##}; it must stay 90 (D6b does not touch the guide).")
                    .That(target.Radius / (Dpi * vm.SurfaceScale)).IsCloseTo(90, 1e-9);
            }
            finally
            {
                window.Close();
            }
        });
    }

    // ───────────────────────── note ✕: the shared disc, stays RED; the other glyphs stay as they are ─────────────────────────

    [StaFact]
    public void NoteClose_IsTheRedBoldDisc_AndTheOtherNoteGlyphsKeepTheirFace()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        var window = InvisibleTestWindow.Prepare(new NoteWindow("d6b"));
        window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        window.SetState(NoteState.Display);
        window.SetRevealed(true);

        var disc = window.DiscForTest("close")
            ?? throw new InvalidOperationException("the note ✕ is not drawn through the shared DwellArcButton.");
        AssertBoldDiscFace("note ✕", disc, ActionIcon.Close, LayoutConstants.NoteButtonRadius, red: true);

        // The slot the caretaker input and the geometry pins read is the disc's own Background, and its
        // label is the hidden UIA anchor (the disc has no text glyph).
        Check.That(ReferenceEquals(window.ButtonsForTest()["d6b:close"], disc.Background)).IsTrue();
        Check.That(ReferenceEquals(window.LabelsForTest()["d6b:close"], disc.AutomationAnchor)).IsTrue();
        Check.That(disc.Background.Visibility).IsEqualTo(Visibility.Visible);

        // The face shows, hides and progresses as one: the layers with no slot of their own follow.
        window.UpdateDwellProgress("d6b:close", 0.5);
        Check.WithCustomMessage("a 50 % dwell on the note ✕ did not draw the disc's rim arc.")
            .That(disc.ProgressPath.Visibility).IsEqualTo(Visibility.Visible);
        window.UpdateDwellProgress("d6b:close", 0.0);
        Check.That(disc.ProgressPath.Visibility).IsEqualTo(Visibility.Collapsed);

        // A reveal change redraws the card, so the disc is looked up again after each change.
        window.SetRevealed(false);
        disc = window.DiscForTest("close")!;
        Check.WithCustomMessage("hiding the note controls left the ✕ icon drawn.")
            .That(disc.IconFill!.Visibility).IsEqualTo(Visibility.Collapsed);
        Check.That(disc.RimHalo.Visibility).IsEqualTo(Visibility.Collapsed);
        Check.That(disc.Background.Visibility).IsEqualTo(Visibility.Collapsed);
        window.SetRevealed(true);
        disc = window.DiscForTest("close")!;
        Check.That(disc.IconFill!.Visibility).IsEqualTo(Visibility.Visible);
        Check.That(disc.RimHalo.Visibility).IsEqualTo(Visibility.Visible);

        // The other eight glyphs are out of scope: plain Ellipse + text label, no shared disc.
        foreach (var (suffix, glyph) in new[] { ("edit", "✎"), ("move", "↕"), ("done", "✓"), ("discard", "↩"), ("cancel", "⊘") })
        {
            Check.WithCustomMessage($"the note {suffix} glyph moved onto the shared disc; D6b only changes the ✕.")
                .That(window.DiscForTest(suffix)).IsNull();
            Check.That(window.LabelsForTest()[$"d6b:{suffix}"].Text).IsEqualTo(glyph);
            Check.That(window.ButtonsForTest()[$"d6b:{suffix}"].StrokeThickness).IsEqualTo(1);
        }
    }
}
