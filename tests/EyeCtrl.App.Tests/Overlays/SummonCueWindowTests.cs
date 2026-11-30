namespace EyeCtrl.App.Tests.Overlays;

using System.IO;
using System.Windows;
using EyeCtrl.App.Overlays;
using EyeCtrl.App.Services;
using EyeCtrl.App.Tests.Fixtures;
using Xunit;

/// <summary>
/// D5's filling edge cue: its layout, the real window (constructed through
/// <c>InvisibleTestWindow.Prepare</c>, never shown plainly), the guarantee that it is only a
/// picture (click-through, no dwell target of its own). The adapter's hand-off to it is pinned in
/// ToolbarVisibilityAdapterHeadlessTests.
/// </summary>
[Collection("WpfApplication")]
public class SummonCueWindowTests
{
    private static readonly Rect WorkArea = new(0, 0, 1920, 1152);

    // ── layout (pure) ──

    [Theory]
    [InlineData("Top", 0, 0, 1920, 16)]
    [InlineData("Bottom", 0, 1136, 1920, 16)]
    [InlineData("Left", 0, 0, 16, 1152)]
    [InlineData("Right", 1904, 0, 16, 1152)]
    public void TheStrip_RunsTheWholeDockedEdge(string edge, double x, double y, double w, double h)
    {
        Check.That(SummonCueLayout.Strip(WorkArea, edge)).IsEqualTo(new Rect(x, y, w, h));
    }

    [Fact]
    public void TheStrip_IsThickerThanThePauseStrip_SoThePeripheryCanReadIt()
    {
        Check.That(SummonCueLayout.ThicknessDip > ResumeStripLayout.StripThicknessDip).IsTrue();
    }

    [Theory]
    [InlineData("Top", 0.0, 0)]
    [InlineData("Top", 0.5, 960)]
    [InlineData("Top", 1.0, 1920)]
    [InlineData("Top", 7.0, 1920)]
    [InlineData("Bottom", 0.25, 480)]
    public void TheFill_GrowsAlongAHorizontalEdge(string edge, double progress, double width)
    {
        var strip = SummonCueLayout.Strip(WorkArea, edge).Size;
        var fill = SummonCueLayout.Fill(strip, edge, progress);

        Check.That(fill.Width).IsCloseTo(width, 1e-9);
        Check.That(fill.Height).IsEqualTo(16);
    }

    [Theory]
    [InlineData("Left")]
    [InlineData("Right")]
    public void TheFill_GrowsDownASideEdge(string edge)
    {
        var strip = SummonCueLayout.Strip(WorkArea, edge).Size;
        var fill = SummonCueLayout.Fill(strip, edge, 0.5);

        Check.That(fill.Height).IsCloseTo(576, 1e-9);
        Check.That(fill.Width).IsEqualTo(16);
    }

    // ── the window ──

    [StaFact]
    public void TheWindow_ShowsFillsAndHides_AndFollowsTheEdge()
    {
        // Mutation: ApplyFill ignoring progress → the half-way assertion REDs; Hide not hiding → RED.
        WpfApplicationGate.EnsureApplicationWithTokens();
        var window = InvisibleTestWindow.Prepare(new SummonCueWindow());
        try
        {
            window.SetEdge("Top");
            Check.That(window.IsVisible).IsFalse();

            window.ShowProgress(0.5);
            Check.That(window.IsVisible).IsTrue();
            Check.That(window.FillRect.Width).IsCloseTo(window.LastStrip.Width * 0.5, 1e-6);
            Check.That(window.FillRect.Height).IsCloseTo(window.LastStrip.Height, 1e-6);
            Check.That(window.WatchdogArmed).IsTrue();

            window.ShowProgress(0.75);
            Check.That(window.FillRect.Width).IsCloseTo(window.LastStrip.Width * 0.75, 1e-6);

            window.SetEdge("Left");
            window.ShowProgress(0.5);
            Check.That(window.FillRect.Height).IsCloseTo(window.LastStrip.Height * 0.5, 1e-6);
            Check.That(window.FillRect.Width).IsCloseTo(window.LastStrip.Width, 1e-6);

            window.Hide();
            Check.That(window.IsVisible).IsFalse();
            Check.That(window.WatchdogArmed).IsFalse();
        }
        finally { window.Close(); }
    }

    [StaFact]
    public void TheWatchdog_TakesTheCueDown_WhenTheControllerGoesSilent()
    {
        // Mutation: no watchdog (Expire a no-op) → the cue outlives a walk-away → RED.
        WpfApplicationGate.EnsureApplicationWithTokens();
        var window = InvisibleTestWindow.Prepare(new SummonCueWindow());
        try
        {
            window.ShowProgress(0.4);
            Check.That(window.IsVisible).IsTrue();

            window.Expire();

            Check.That(window.IsVisible).IsFalse();
        }
        finally { window.Close(); }
    }

    [StaFact]
    public void TheWindow_IsClickThrough_AndNothingInItIsHitTestable()
    {
        // The cue must not steal input: the window is click-through and its canvas is not
        // hit-testable. Mutation: remove IsClickThrough="True" or IsHitTestVisible="False" → RED.
        WpfApplicationGate.EnsureApplicationWithTokens();
        var window = InvisibleTestWindow.Prepare(new SummonCueWindow());
        try
        {
            Check.That(window.IsClickThrough).IsTrue();
            Check.That(window.CueCanvas.IsHitTestVisible).IsFalse();

            // The init property is not the claim; the claim is the real window style (review F6).
            var handle = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            var style = GetWindowLong(handle, GwlExStyle);
            Check.WithCustomMessage("WS_EX_TRANSPARENT must be set: the cue is click-through")
                .That((style & WsExTransparent) != 0).IsTrue();
            Check.WithCustomMessage("WS_EX_NOACTIVATE must be set: the cue never takes the foreground")
                .That((style & WsExNoActivate) != 0).IsTrue();
        }
        finally { window.Close(); }
    }

    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExNoActivate = 0x08000000;

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [Fact]
    public void TheCue_OwnsNoDwellTarget_AtTheSource()
    {
        // The window may not register a dwell target or run a detector: it is a picture. A source
        // pin, like the repo's other "this window owns no target" guards. Mutation: add a
        // DwellTarget to the code-behind → RED.
        var dir = Path.Combine(SourceScanner.RepoRoot().FullName, "src", "EyeCtrl.App", "Overlays");
        foreach (var file in new[] { "SummonCueWindow.xaml.cs", "SummonCueWindow.xaml", "SummonCueLayout.cs" })
        {
            var text = File.ReadAllText(Path.Combine(dir, file));
            foreach (var forbidden in new[] { "DwellTarget", "DwellDetector", "IDwellTargetRegistry", "AddTarget", "DwellArcButton" })
                Check.WithCustomMessage($"{file} mentions {forbidden}: the summon cue must own no dwell target")
                    .That(text.Contains(forbidden, StringComparison.Ordinal)).IsFalse();
        }
    }
}
