namespace EyeCtrl.Controls.Tests;

using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using EyeCtrl.Controls.Theme;
using NFluent;
using Xunit;

/// <summary>
/// <see cref="DwellOutlineOverlay"/> replaces the fill wash on the keyboard, the prediction bar
/// and the emoji category tabs. That wash ran at full strength, so a normal key's label fell
/// from 10.42:1 at rest to 1.08:1 at full dwell under Midnight (12.91 to 1.18 Ember, 19.17 to
/// 1.25 Contrast) — the keyboard is the most-dwelled surface in the app, and the collapse was
/// worst in the theme built for low vision.
/// </summary>
public class DwellOutlineOverlayTests
{
    private static double Channel(byte c)
    {
        var v = c / 255.0;
        return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    private static double Luminance(Color c) =>
        0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

    private static double Contrast(Color a, Color b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static Border NewKey(Color fill, double size = 70) => new()
    {
        Width = size,
        Height = size,
        Background = new SolidColorBrush(fill),
        CornerRadius = Tokens.StandardCornerRadius
    };

    [StaFact]
    public void Attach_PutsContentAndBothOutlinesUnderTheTarget()
    {
        var key = NewKey(Tokens.SurfaceKey);
        var label = new TextBlock { Text = "A" };

        var overlay = DwellOutlineOverlay.Attach(key, label);

        Check.That(key.Child).IsSameReferenceAs(overlay.Layout);
        Check.That(overlay.Layout.Children.Cast<UIElement>())
            .Contains(label, overlay.Halo, overlay.Outline);
        // Accent last so it paints over the halo, which is the outline's outer edge.
        Check.That(overlay.Layout.Children[overlay.Layout.Children.Count - 1])
            .IsSameReferenceAs(overlay.Outline);
    }

    [StaFact]
    public void SetProgress_ThickensBothOutlines_AndClamps()
    {
        var overlay = DwellOutlineOverlay.Attach(NewKey(Tokens.SurfaceKey), null);

        Check.That(overlay.Outline.StrokeThickness).IsEqualTo(0.0);
        Check.That(overlay.Halo.StrokeThickness).IsEqualTo(0.0);

        overlay.SetProgress(0.5);
        Check.That(overlay.Outline.StrokeThickness).IsEqualTo(DwellOutlineOverlay.MaxThickness / 2);
        Check.That(overlay.Halo.StrokeThickness)
            .IsStrictlyGreaterThan(overlay.Outline.StrokeThickness);

        overlay.SetProgress(1.0);
        var haloAtFull = overlay.Halo.StrokeThickness;
        Check.That(haloAtFull).IsStrictlyGreaterThan(DwellOutlineOverlay.MaxThickness);

        overlay.SetProgress(2);
        Check.That(overlay.Outline.StrokeThickness).IsEqualTo(DwellOutlineOverlay.MaxThickness);
        Check.That(overlay.Halo.StrokeThickness).IsEqualTo(haloAtFull);

        overlay.SetProgress(-1);
        Check.That(overlay.Outline.StrokeThickness).IsEqualTo(0.0);
        Check.That(overlay.Halo.StrokeThickness).IsEqualTo(0.0);
    }

    /// <summary>
    /// At rest there must be no outline at all. A halo that lingered at zero progress would
    /// read as a permanent border on every key rather than as feedback.
    /// </summary>
    [StaFact]
    public void AtRest_NeitherOutlineIsDrawn()
    {
        var overlay = DwellOutlineOverlay.Attach(NewKey(Tokens.SurfaceKey), null);

        overlay.SetProgress(0.8);
        overlay.SetProgress(0);

        Check.That(overlay.Outline.StrokeThickness).IsEqualTo(0.0);
        Check.That(overlay.Halo.StrokeThickness).IsEqualTo(0.0);
    }

    /// <summary>
    /// The whole reason the feedback moved off the fill: neither the key's fill nor its label
    /// may change with progress, so contrast at the end of a dwell equals contrast at rest.
    /// </summary>
    [StaFact]
    public void SetProgress_TouchesNeitherTheFillNorTheLabel()
    {
        var key = NewKey(Tokens.SurfaceKey);
        var label = new TextBlock { Text = "A", Foreground = Tokens.BrushTextPrimary };
        var overlay = DwellOutlineOverlay.Attach(key, label);

        foreach (var p in new[] { 0.0, 0.25, 0.5, 0.75, 1.0 })
        {
            overlay.SetProgress(p);
            Check.WithCustomMessage($"key fill moved at progress {p}")
                .That(((SolidColorBrush)key.Background).Color).IsEqualTo(Tokens.SurfaceKey);
            Check.WithCustomMessage($"label brush changed at progress {p}")
                .That(label.Foreground).IsSameReferenceAs(Tokens.BrushTextPrimary);
        }
    }

    /// <summary>
    /// The stroke is centred on the geometry edge, so its outward half would paint past the
    /// target's rounded silhouette — a WPF Border does not clip its Child to CornerRadius.
    /// Pinned structurally rather than by pixel, for a reason worth recording: the render test
    /// below samples the EXTREME corners, which the arc leaves transparent either way, so
    /// deleting the clip left the whole suite green (measured). What the clip actually changes
    /// is 47 pixels along the corner ARCS, by about 10/255 of alpha — real, but subtle
    /// anti-aliasing rather than a visible nub, and too small to assert on robustly.
    /// </summary>
    [StaFact]
    public void TheLayout_IsClippedToTheTargetsRoundedSilhouette()
    {
        const int size = 70;
        var key = NewKey(Tokens.SurfaceKey, size);
        var overlay = DwellOutlineOverlay.Attach(key, null);

        key.Measure(new Size(size, size));
        key.Arrange(new Rect(0, 0, size, size));
        key.UpdateLayout();

        Check.WithCustomMessage(
                "the outline's layout is unclipped, so the outward half of its stroke paints "
                + "past the key's rounded corners.")
            .That(overlay.Layout.Clip).IsInstanceOf<RectangleGeometry>();

        var clip = (RectangleGeometry)overlay.Layout.Clip;
        Check.That(clip.RadiusX).IsEqualTo(Tokens.CornerRadiusStandard);
        Check.That(clip.RadiusY).IsEqualTo(Tokens.CornerRadiusStandard);
        Check.That(clip.Rect).IsEqualTo(new Rect(0, 0, size, size));
    }

    /// <summary>
    /// The clip and the outline radius come from the LARGEST of all four corners, not just the
    /// bottom two. Unlike a bottom-edge bar, an outline runs through every corner. Uses a
    /// non-uniform radius because with <c>Tokens.StandardCornerRadius</c> (uniform) the two
    /// derivations agree and nothing could distinguish them.
    /// </summary>
    [StaFact]
    public void TheClipRadius_ComesFromTheLargestCorner_NotJustTheBottomOnes()
    {
        const int size = 70;
        var key = new Border
        {
            Width = size,
            Height = size,
            Background = new SolidColorBrush(Tokens.SurfaceKey),
            // Largest corner is the TOP-left; the bottom pair is smaller.
            CornerRadius = new CornerRadius(20, 2, 2, 2)
        };
        var overlay = DwellOutlineOverlay.Attach(key, null);

        key.Measure(new Size(size, size));
        key.Arrange(new Rect(0, 0, size, size));
        key.UpdateLayout();

        Check.WithCustomMessage(
                "the clip radius ignores the top corners, so an outline traced through them "
                + "paints past the target's silhouette.")
            .That(((RectangleGeometry)overlay.Layout.Clip).RadiusX).IsEqualTo(20.0);
        Check.That(overlay.Outline.RadiusX).IsEqualTo(20.0);
    }

    [StaFact]
    public void TheOutline_IsAccentOverAHalo_AndIsNotHitTestable()
    {
        var overlay = DwellOutlineOverlay.Attach(NewKey(Tokens.SurfaceKey), null);

        Check.That(overlay.Outline.Stroke).IsEqualTo(Tokens.BrushAccent);
        Check.That(overlay.Halo.Stroke).IsEqualTo(Tokens.BrushStrokeHalo);
        Check.That(overlay.Outline.IsHitTestVisible).IsFalse();
        Check.That(overlay.Halo.IsHitTestVisible).IsFalse();
    }

    /// <summary>
    /// The accent alone does not carry every fill the keyboard uses: on an ACTIVE modifier under
    /// Contrast it is 1.91:1. The halo is what rescues that case at 15.30:1. Gates
    /// max(accent, halo) against every key fill in every theme, so removing either term fails.
    /// </summary>
    [Theory]
    [InlineData("SurfaceKey")]
    [InlineData("SurfaceKeyModifier")]
    [InlineData("SurfaceKeyActive")]
    public void TheOutline_IsPerceptibleAgainstEveryKeyFill_InEveryTheme(string fillName)
    {
        foreach (var theme in ThemeRegistry.All)
        {
            var fill = fillName switch
            {
                "SurfaceKey" => theme.SurfaceKey,
                "SurfaceKeyModifier" => theme.SurfaceKeyModifier,
                _ => theme.SurfaceKeyActive
            };

            var best = Math.Max(Contrast(theme.Accent, fill), Contrast(theme.StrokeHalo, fill));
            Check.WithCustomMessage(
                    $"{theme.Name}: outline vs {fillName} reaches only {best:F2}:1 "
                    + $"(accent {Contrast(theme.Accent, fill):F2}, halo "
                    + $"{Contrast(theme.StrokeHalo, fill):F2}) — the outline must clear 3:1 by "
                    + "one term or the other, or the user cannot see the dwell.")
                .That(best).IsStrictlyGreaterThan(3.0);
        }
    }

    /// <summary>
    /// The emoji grid joined the outlined dwell targets with ticket 6, and its fills are not the
    /// key ramp's: cells sit on <c>SurfaceMedium</c>, the special buttons on
    /// <c>SurfaceKeySwitch</c>, and the ACTIVE skin-tone swatch on <c>ToggleOn</c>. Measured
    /// (WCAG): accent-on-SurfaceMedium 11.12 / 10.22 / 14.69 (Midnight / Ember / Contrast), with
    /// halo 1.42 / 1.42 / 1.14; accent-on-SurfaceKeySwitch 6.27 / 7.26 / 7.07, halo 2.51 / 2.00 /
    /// 2.37; accent-on-ToggleOn 3.13 / 3.00 / 1.09, halo 5.04 / 4.83 / 15.30. As on the ACTIVE
    /// modifier, the Contrast theme's swatch is a case the halo exists for: the accent alone is
    /// 1.09:1 there, the halo 15.30:1.
    /// </summary>
    [Theory]
    [InlineData("SurfaceMedium")]
    [InlineData("SurfaceKeySwitch")]
    [InlineData("ToggleOn")]
    public void TheOutline_IsPerceptibleAgainstTheEmojiSurfaces_InEveryTheme(string fillName)
    {
        foreach (var theme in ThemeRegistry.All)
        {
            var fill = fillName switch
            {
                "SurfaceMedium" => theme.SurfaceMedium,
                "SurfaceKeySwitch" => theme.SurfaceKeySwitch,
                _ => theme.ToggleOn
            };

            var best = Math.Max(Contrast(theme.Accent, fill), Contrast(theme.StrokeHalo, fill));
            Check.WithCustomMessage(
                    $"{theme.Name}: outline vs {fillName} reaches only {best:F2}:1 (accent "
                    + $"{Contrast(theme.Accent, fill):F2}, halo {Contrast(theme.StrokeHalo, fill):F2}) "
                    + "— an emoji dwell target must clear 3:1 by one term or the other, or the "
                    + "user cannot see the progress.")
                .That(best).IsStrictlyGreaterThan(3.0);
        }
    }

    /// <summary>
    /// A padded target must still be outlined at its own edge, not at its content box.
    ///
    /// A WPF Border arranges its Child inside its Padding, so an overlay installed as that Child
    /// is inset by it — and an outline inset from the edge stops being an outline. Found in
    /// review on the prediction buttons (<c>Padding(16,0,16,0)</c>): the accent band started
    /// 16 DIP in with the halo floating inside the button, a ~13% dead belt at each end, and it
    /// rendered differently from the unpadded keys and category tabs. Every other pixel-level
    /// test here uses an unpadded target, which is exactly why none of them caught it.
    /// </summary>
    [StaFact]
    public void APaddedTarget_IsOutlinedAtItsOwnEdge_NotAtItsContentBox()
    {
        const int w = 120;
        const int h = 70;
        var padded = new Border
        {
            Width = w,
            Height = h,
            Padding = new Thickness(16, 0, 16, 0),
            Background = new SolidColorBrush(Tokens.SurfaceKey),
            CornerRadius = Tokens.StandardCornerRadius
        };
        var label = new TextBlock
        {
            Text = "prediction",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var overlay = DwellOutlineOverlay.Attach(padded, label);
        overlay.SetProgress(1.0);

        padded.Measure(new Size(w, h));
        padded.Arrange(new Rect(0, 0, w, h));
        padded.UpdateLayout();

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(padded);
        var stride = w * 4;
        var pixels = new byte[stride * h];
        rtb.CopyPixels(pixels, stride, 0);

        Color At(int x, int y) => Color.FromRgb(
            pixels[y * stride + x * 4 + 2], pixels[y * stride + x * 4 + 1], pixels[y * stride + x * 4]);

        // A couple of DIPs in from the LEFT edge, vertically centred where no corner arc reaches:
        // the accent must be here. If the overlay were inset by the 16 DIP padding this would
        // still be the key's plain fill.
        var nearEdge = At(2, h / 2);
        Check.WithCustomMessage(
                $"pixel at (2,{h / 2}) is R{nearEdge.R},G{nearEdge.G},B{nearEdge.B}, not the "
                + $"Accent R{Tokens.Accent.R},G{Tokens.Accent.G},B{Tokens.Accent.B} — the outline "
                + "is tracing the padded content box instead of the target's own edge, so a "
                + "padded button shows a frame floating inside it rather than feedback on it.")
            .That((nearEdge.R, nearEdge.G, nearEdge.B))
            .IsEqualTo((Tokens.Accent.R, Tokens.Accent.G, Tokens.Accent.B));

        // And the content area well inside the padding must still be the target's own fill —
        // an outline, not a wash, and not a band parked where the padding used to be.
        var inside = At(w / 2, h / 2);
        Check.WithCustomMessage(
                $"the padded target's centre is R{inside.R},G{inside.G},B{inside.B} at full dwell, "
                + "not its own fill.")
            .That((inside.R, inside.G, inside.B))
            .IsEqualTo((Tokens.SurfaceKey.R, Tokens.SurfaceKey.G, Tokens.SurfaceKey.B));
    }

    /// <summary>
    /// The padding an outlined target carried must end up around its content, not lost: the
    /// label has to sit exactly where it did before the overlay was attached.
    /// </summary>
    [StaFact]
    public void Attaching_ToAPaddedTarget_LeavesTheContentWhereItWas()
    {
        const int w = 160;
        const int h = 70;
        // ASYMMETRIC on purpose. With symmetric padding a centred label sits at the same point
        // whether the padding is applied or dropped, so the test could not tell the difference —
        // verified: dropping it entirely left this green. Asymmetry makes the centre move.
        var pad = new Thickness(24, 4, 8, 12);

        static Point Centre(Border host, TextBlock label, int w, int h)
        {
            host.Measure(new Size(w, h));
            host.Arrange(new Rect(0, 0, w, h));
            host.UpdateLayout();
            var tl = label.TransformToAncestor(host).Transform(new Point(0, 0));
            return new Point(tl.X + label.ActualWidth / 2, tl.Y + label.ActualHeight / 2);
        }

        static (Border Target, TextBlock Label) NewPadded(Thickness pad, int w, int h) => (
            new Border
            {
                Width = w,
                Height = h,
                Padding = pad,
                Background = new SolidColorBrush(Tokens.SurfaceKey),
                CornerRadius = Tokens.StandardCornerRadius
            },
            new TextBlock
            {
                Text = "prediction",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });

        var (plain, plainLabel) = NewPadded(pad, w, h);
        plain.Child = plainLabel;

        var (outlined, outlinedLabel) = NewPadded(pad, w, h);
        DwellOutlineOverlay.Attach(outlined, outlinedLabel);

        Check.WithCustomMessage(
                "attaching the overlay moved the content of a padded target — the padding must be "
                + "re-applied around the content, not dropped.")
            .That(Centre(outlined, outlinedLabel, w, h))
            .IsEqualTo(Centre(plain, plainLabel, w, h));
    }

    /// <summary>
    /// Measured, not assumed: a growing stroke changes a <see cref="Shape"/>'s desired size, so
    /// the risk was that dwelling would shift the label or grow an auto-width button. It does
    /// neither, because the outline is <c>Stretch</c>-aligned and the stroke's outward half is
    /// clipped. Both the fixed-size case (a key) and the auto-width case (a prediction button)
    /// are covered, since only the latter can grow.
    /// </summary>
    [StaFact]
    public void Dwelling_MovesNoLabel_AndGrowsNoButton()
    {
        foreach (var autoWidth in new[] { false, true })
        {
            var target = autoWidth
                ? new Border
                {
                    MinWidth = 120,
                    Height = 70,
                    Padding = new Thickness(16, 0, 16, 0),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Background = new SolidColorBrush(Tokens.SurfaceKey),
                    CornerRadius = Tokens.StandardCornerRadius
                }
                : NewKey(Tokens.SurfaceKey);

            var label = new TextBlock
            {
                Text = autoWidth ? "prediction" : "A",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var overlay = DwellOutlineOverlay.Attach(target, label);

            var panel = new StackPanel();
            panel.Children.Add(target);
            var host = new Border { Child = panel, Width = 400, Height = 300 };

            void Layout()
            {
                host.Measure(new Size(400, 300));
                host.Arrange(new Rect(0, 0, 400, 300));
                host.UpdateLayout();
            }

            Layout();
            var restPos = label.TransformToAncestor(target).Transform(new Point(0, 0));
            var restSize = new Size(target.ActualWidth, target.ActualHeight);

            overlay.SetProgress(1.0);
            Layout();
            var dwellPos = label.TransformToAncestor(target).Transform(new Point(0, 0));
            var dwellSize = new Size(target.ActualWidth, target.ActualHeight);

            var which = autoWidth ? "auto-width button" : "fixed key";
            Check.WithCustomMessage(
                    $"{which}: label moved from {restPos} to {dwellPos} as the outline grew — "
                    + "the layout the user's muscle memory is built on must not shift on dwell.")
                .That(dwellPos).IsEqualTo(restPos);
            Check.WithCustomMessage($"{which}: grew from {restSize} to {dwellSize} on dwell.")
                .That(dwellSize).IsEqualTo(restSize);
        }
    }

    /// <summary>
    /// Rendering proof, which no property read can give: at full dwell the accent must actually
    /// PAINT (an Opacity-0 or zero-thickness outline satisfies every assertion above while
    /// showing the user nothing), and it must not paint outside the target's rounded silhouette
    /// — a WPF Border does not clip its Child to CornerRadius, and half of a stroke falls
    /// outside the geometry edge by default.
    /// </summary>
    [StaFact]
    public void AtFullDwell_TheOutlinePaints_AndStaysInsideTheRoundedSilhouette()
    {
        const int size = 70;
        var key = NewKey(Tokens.SurfaceKey, size);
        var overlay = DwellOutlineOverlay.Attach(key, new TextBlock { Text = "A" });
        overlay.SetProgress(1.0);

        key.Measure(new Size(size, size));
        key.Arrange(new Rect(0, 0, size, size));
        key.UpdateLayout();

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(key);
        var stride = size * 4;
        var pixels = new byte[stride * size];
        rtb.CopyPixels(pixels, stride, 0);

        Color At(int x, int y) => Color.FromRgb(
            pixels[y * stride + x * 4 + 2], pixels[y * stride + x * 4 + 1], pixels[y * stride + x * 4]);
        byte Alpha(int x, int y) => pixels[y * stride + x * 4 + 3];

        // Nothing outside the 8 DIP corner band.
        foreach (var (x, y) in new[] { (0, 0), (size - 1, 0), (0, size - 1), (size - 1, size - 1) })
        {
            Check.WithCustomMessage(
                    $"pixel at ({x},{y}) has alpha {Alpha(x, y)} — the outline is painting past "
                    + "the key's rounded silhouette.")
                .That(Alpha(x, y)).IsEqualTo((byte)0);
        }

        // Mid-edge, a couple of DIPs in: the accent must be there. Colour, not alpha — the key
        // fill is opaque, so alpha reads 255 whether or not the outline drew.
        var mid = At(size / 2, 2);
        Check.WithCustomMessage(
                $"pixel at ({size / 2},2) is R{mid.R},G{mid.G},B{mid.B}, not the Accent "
                + $"R{Tokens.Accent.R},G{Tokens.Accent.G},B{Tokens.Accent.B} — the outline is in "
                + "the visual tree but paints nothing at full dwell.")
            .That((mid.R, mid.G, mid.B))
            .IsEqualTo((Tokens.Accent.R, Tokens.Accent.G, Tokens.Accent.B));

        // The centre must still be the key's own fill: an outline, not a wash.
        var centre = At(size / 2, size / 2);
        Check.WithCustomMessage(
                $"the key's centre is R{centre.R},G{centre.G},B{centre.B} at full dwell, not its "
                + "own fill — the feedback is washing the fill rather than outlining it.")
            .That((centre.R, centre.G, centre.B))
            .IsEqualTo((Tokens.SurfaceKey.R, Tokens.SurfaceKey.G, Tokens.SurfaceKey.B));
    }

    /// <summary>
    /// Wave D F18: the fired step is a second thickness rule on the SAME two outlines — no new
    /// visual, no colour change — held above the fill's own progress and released back onto it.
    /// Mutation: a SetFired that leaves the accent at MaxThickness (not bolder) → RED; a
    /// SetFired(false) that zeroes the outline instead of returning to the recorded progress →
    /// RED.
    /// </summary>
    [StaFact]
    public void SetFired_LiftsBothOutlinesAboveFullDwell_AndReleasesOntoTheProgressFill()
    {
        var overlay = DwellOutlineOverlay.Attach(NewKey(Tokens.SurfaceKey), null);

        Check.WithCustomMessage("the fired step must be bolder than the full dwell it confirms.")
            .That(DwellOutlineOverlay.FiredThickness)
            .IsStrictlyGreaterThan(DwellOutlineOverlay.MaxThickness);
        Check.WithCustomMessage("the fired step's DIP value is part of the look; retune deliberately.")
            .That(DwellOutlineOverlay.FiredThickness).IsEqualTo(6.0);

        overlay.SetProgress(1.0);
        var haloDelta = overlay.Halo.StrokeThickness - overlay.Outline.StrokeThickness;
        Check.WithCustomMessage("the halo must sit outside the accent, as at every progress.")
            .That(haloDelta).IsStrictlyGreaterThan(0);

        overlay.SetProgress(0.3);
        overlay.SetFired(true);
        Check.That(overlay.IsFired).IsTrue();
        Check.WithCustomMessage("the fired accent is not at FiredThickness.")
            .That(overlay.Outline.StrokeThickness).IsEqualTo(DwellOutlineOverlay.FiredThickness);
        Check.WithCustomMessage("the fired halo kept a stale gap: it must stay outside the accent.")
            .That(overlay.Halo.StrokeThickness - overlay.Outline.StrokeThickness).IsEqualTo(haloDelta);

        overlay.SetProgress(0.8);   // a dwell filling during the step must not erase the step...
        Check.WithCustomMessage("a progress write while fired dropped the step to the fill.")
            .That(overlay.Outline.StrokeThickness).IsEqualTo(DwellOutlineOverlay.FiredThickness);

        overlay.SetFired(false);
        Check.That(overlay.IsFired).IsFalse();
        Check.WithCustomMessage("ending the step did not land on the fill's own progress (0.8).")
            .That(overlay.Outline.StrokeThickness)
            .IsCloseTo(DwellOutlineOverlay.MaxThickness * 0.8, 1e-9);
        Check.That(overlay.Halo.StrokeThickness - overlay.Outline.StrokeThickness).IsEqualTo(haloDelta);

        overlay.SetProgress(0);
        Check.WithCustomMessage("the rest look is not zero thickness.")
            .That((overlay.Outline.StrokeThickness, overlay.Halo.StrokeThickness)).IsEqualTo((0.0, 0.0));
    }

    /// <summary>
    /// Polarity-keeping: the step writes thickness only. The same accent and halo brushes, the
    /// same transparent fill, the same target fill, the same overlay container (the Grid that sits
    /// between the key and its content) and the same content — so a fired key is never less
    /// visible than at rest and never turns into a wash (the dwell-wash contrast collapse).
    /// The container's Background is asserted BY REFERENCE: a wash there would paint the whole key
    /// accent under the label, which is exactly the defect this rule exists for.
    /// Mutation: a SetFired that recolours a stroke, or sets Layout.Background to a brush → RED.
    /// </summary>
    [StaFact]
    public void SetFired_TouchesNeitherTheBrushesNorTheFillNorTheContent()
    {
        var key = NewKey(Tokens.SurfaceKey);
        var label = new TextBlock { Text = "A", Foreground = Tokens.BrushTextPrimary };
        var overlay = DwellOutlineOverlay.Attach(key, label);
        overlay.SetProgress(0.4);

        var accent = overlay.Outline.Stroke;
        var halo = overlay.Halo.Stroke;
        var accentFill = overlay.Outline.Fill;
        var haloFill = overlay.Halo.Fill;
        var keyFill = key.Background;
        // The reference is null today (Attach installs a plain Grid); an accent wash on fire is a
        // DIFFERENT reference, which is what makes this a pin rather than a coincidence.
        var layoutBackground = overlay.Layout.Background;

        overlay.SetFired(true);
        Check.That(overlay.Outline.Stroke).IsSameReferenceAs(accent);
        Check.That(overlay.Halo.Stroke).IsSameReferenceAs(halo);
        Check.That(overlay.Outline.Fill).IsSameReferenceAs(accentFill);
        Check.That(overlay.Halo.Fill).IsSameReferenceAs(haloFill);
        Check.That(key.Background).IsSameReferenceAs(keyFill);
        Check.That(((SolidColorBrush)key.Background).Color).IsEqualTo(Tokens.SurfaceKey);
        Check.That(label.Foreground).IsSameReferenceAs(Tokens.BrushTextPrimary);
        Check.WithCustomMessage(
                "the fired step washed the overlay's own container (Layout.Background changed) — "
                + "a full accent fill under the label is the dwell-wash contrast collapse.")
            .That(ReferenceEquals(overlay.Layout.Background, layoutBackground)).IsTrue();

        overlay.SetFired(false);
        Check.That(overlay.Outline.Stroke).IsSameReferenceAs(accent);
        Check.That(overlay.Halo.Stroke).IsSameReferenceAs(halo);
        Check.That(key.Background).IsSameReferenceAs(keyFill);
        Check.That(label.Foreground).IsSameReferenceAs(Tokens.BrushTextPrimary);
        Check.WithCustomMessage("the release left a wash on the overlay's own container.")
            .That(ReferenceEquals(overlay.Layout.Background, layoutBackground)).IsTrue();
    }

    /// <summary>
    /// Rendering proof that the step is actually WIDER on screen, not just a wider number: at 3x
    /// device scale, 15 px (5 DIP) inside the top edge is the key's own fill at full dwell
    /// (accent 4 DIP + halo 1 DIP) and the accent at the fired step (accent 6 DIP). One DIP of
    /// margin on each side, so anti-aliasing cannot decide the assertion. The CENTRE is sampled
    /// too: with no content attached it is the key's own fill in both, so a wash on the overlay's
    /// grid (between the key and its content) turns the stepped centre accent and goes RED.
    /// Mutations: SetFired leaves the thickness at MaxThickness → the band sample stays fill →
    /// RED; a fired Layout.Background wash → the centre sample changes → RED.
    /// </summary>
    [StaFact]
    public void TheFiredStep_PaintsWiderThanTheFullDwell()
    {
        const int size = 70;
        const int scale = 3;
        const int probeY = 15;   // 5 DIP: past the full dwell's 4 + 1 DIP bands, inside the step's 6

        // Two SIBLING visuals, each rendered once: WPF caches a visual's retained drawing until a
        // render pass, which a pumpless STA test never runs, so re-rendering one key after SetFired
        // would sample the old thickness. No content: the centre sample must be the key's fill,
        // never a glyph pixel.
        var fullDwell = NewKey(Tokens.SurfaceKey, size);
        var fullDwellOutline = DwellOutlineOverlay.Attach(fullDwell, null);
        fullDwellOutline.SetProgress(1.0);

        var fired = NewKey(Tokens.SurfaceKey, size);
        var firedOutline = DwellOutlineOverlay.Attach(fired, null);
        firedOutline.SetProgress(1.0);
        firedOutline.SetFired(true);

        Color RenderAndSample(Border key, int x, int y)
        {
            key.Measure(new Size(size, size));
            key.Arrange(new Rect(0, 0, size, size));
            key.UpdateLayout();

            var rtb = new RenderTargetBitmap(size * scale, size * scale, 96 * scale, 96 * scale,
                PixelFormats.Pbgra32);
            rtb.Render(key);
            var stride = size * scale * 4;
            var pixels = new byte[stride * (size * scale)];
            rtb.CopyPixels(pixels, stride, 0);
            var offset = y * stride + x * 4;
            return Color.FromRgb(pixels[offset + 2], pixels[offset + 1], pixels[offset]);
        }

        var atFullDwell = RenderAndSample(fullDwell, size * scale / 2, probeY);
        var atStep = RenderAndSample(fired, size * scale / 2, probeY);

        Check.WithCustomMessage(
                $"at {probeY} px ({probeY / (double)scale:F1} DIP) inside the edge the full dwell is "
                + $"R{atFullDwell.R},G{atFullDwell.G},B{atFullDwell.B}, not the key fill — the probe "
                + "point no longer distinguishes the two weights; move it, do not weaken the assertion.")
            .That((atFullDwell.R, atFullDwell.G, atFullDwell.B))
            .IsEqualTo((Tokens.SurfaceKey.R, Tokens.SurfaceKey.G, Tokens.SurfaceKey.B));
        Check.WithCustomMessage(
                $"the fired step paints R{atStep.R},G{atStep.G},B{atStep.B} at the same point, not "
                + $"the Accent R{Tokens.Accent.R},G{Tokens.Accent.G},B{Tokens.Accent.B} — the step "
                + "is not visibly wider than the dwell it confirms.")
            .That((atStep.R, atStep.G, atStep.B))
            .IsEqualTo((Tokens.Accent.R, Tokens.Accent.G, Tokens.Accent.B));

        var restCentre = RenderAndSample(fullDwell, size * scale / 2, size * scale / 2);
        var stepCentre = RenderAndSample(fired, size * scale / 2, size * scale / 2);
        Check.WithCustomMessage(
                $"the fired key's centre is R{stepCentre.R},G{stepCentre.G},B{stepCentre.B}, not the "
                + $"rest key's R{restCentre.R},G{restCentre.G},B{restCentre.B} — the step washed the "
                + "key under its label (the dwell-wash contrast collapse).")
            .That((stepCentre.R, stepCentre.G, stepCentre.B))
            .IsEqualTo((restCentre.R, restCentre.G, restCentre.B));
        Check.WithCustomMessage(
                $"the fired key's centre is R{stepCentre.R},G{stepCentre.G},B{stepCentre.B}, not its "
                + $"own fill R{Tokens.SurfaceKey.R},G{Tokens.SurfaceKey.G},B{Tokens.SurfaceKey.B}.")
            .That((stepCentre.R, stepCentre.G, stepCentre.B))
            .IsEqualTo((Tokens.SurfaceKey.R, Tokens.SurfaceKey.G, Tokens.SurfaceKey.B));
    }
}
