namespace EyeCtrl.App.Tests.Keyboard;

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EyeCtrl.App.Tests.TestSupport;
using EyeCtrl.Controls;
using EyeCtrl.Controls.Theme;
using NFluent;
using Xunit;

/// <summary>
/// F18 fixup-01 F1 (review-01): the fired step must NEVER become a wash. The step is a thickness
/// write on the outline's two rectangles; a full accent fill on the overlay's own Grid (between
/// the key and its content) is the dwell-wash contrast collapse the polarity rule exists for.
/// <para>
/// Render proof in both themes: the stepped key's CENTRE pixel equals the same key's centre at
/// rest, and equals the key's own fill. The sample cannot land on a glyph — no content is
/// attached — so an accent Background on the overlay's Grid turns it accent and goes RED.
/// </para>
/// <para>
/// A standalone key at the keyboard's 1.75x geometry (122.5 DIP), rendered at 2x. No window is
/// built or shown.
/// </para>
/// </summary>
[Collection("ActiveTheme")]
public class KeyboardFiredStepRenderTests
{
    private const double KeySize = 70 * 1.75;
    private const double Scale = 2.0;

    /// <summary>One fresh key per call: WPF caches a visual's retained drawing until a render pass.</summary>
    private static Color CentrePixel(bool fired)
    {
        var key = new Border
        {
            Width = KeySize,
            Height = KeySize,
            Background = new SolidColorBrush(Tokens.SurfaceKey),
            CornerRadius = Tokens.StandardCornerRadius,
        };
        var overlay = DwellOutlineOverlay.Attach(key, null);
        overlay.SetProgress(0);
        if (fired) overlay.SetFired(true);

        key.Measure(new Size(KeySize, KeySize));
        key.Arrange(new Rect(0, 0, KeySize, KeySize));
        key.UpdateLayout();

        var pixels = (int)Math.Ceiling(KeySize * Scale);
        var rtb = new RenderTargetBitmap(pixels, pixels, 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
        rtb.Render(key);
        var stride = pixels * 4;
        var buffer = new byte[stride * pixels];
        rtb.CopyPixels(buffer, stride, 0);
        var offset = (pixels / 2) * stride + (pixels / 2) * 4;
        return Color.FromRgb(buffer[offset + 2], buffer[offset + 1], buffer[offset]);
    }

    [StaTheory]
    [InlineData("Midnight")]
    [InlineData("Daylight")]
    public void TheFiredStep_LeavesTheKeyCentreAtItsOwnFill(string themeName)
    {
        using var scope = ThemeScope.Activate(ThemeRegistry.Resolve(themeName));

        var rest = CentrePixel(fired: false);
        var stepped = CentrePixel(fired: true);

        Check.WithCustomMessage(
                $"{themeName}: the fired key's centre is R{stepped.R},G{stepped.G},B{stepped.B}, "
                + $"not the rest key's R{rest.R},G{rest.G},B{rest.B} — the step washed the key "
                + "under its label (the dwell-wash contrast collapse).")
            .That((stepped.R, stepped.G, stepped.B))
            .IsEqualTo((rest.R, rest.G, rest.B));
        Check.WithCustomMessage(
                $"{themeName}: the fired key's centre is R{stepped.R},G{stepped.G},B{stepped.B}, "
                + $"not its own fill R{Tokens.SurfaceKey.R},G{Tokens.SurfaceKey.G},B{Tokens.SurfaceKey.B}.")
            .That((stepped.R, stepped.G, stepped.B))
            .IsEqualTo((Tokens.SurfaceKey.R, Tokens.SurfaceKey.G, Tokens.SurfaceKey.B));
    }
}
