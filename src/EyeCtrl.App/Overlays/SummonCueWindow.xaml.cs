namespace EyeCtrl.App.Overlays;

using EyeCtrl.App.Services;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

/// <summary>
/// The filling edge cue (D5): a thin strip along the docked edge that fills over the summon dwell
/// while the owner looks past the edge to bring the hidden toolbar back. It is the answer to
/// "nothing says too shallow, hold on, or coming" — the owner's gaze is off-screen, so the cue is
/// read with the periphery.
///
/// <para>
/// Click-through and drawn only: it owns no dwell target and nothing in it is hit-testable. It is
/// a self-expiring cue — every <see cref="ShowProgress"/> re-arms a short watchdog, so if the gaze
/// provider goes silent mid-run (a walk-away sends no sample to end the run) the strip takes
/// itself down rather than staying on the edge.
/// </para>
/// </summary>
public partial class SummonCueWindow : OverlayWindow, ISummonCueOverlay
{
    /// <summary>
    /// How long the cue outlives its last update. The controller updates once per quantized step
    /// (at most dwell/25 apart — 60 ms at the 1500 ms maximum dwell), so this is several steps
    /// past the slowest honest cadence.
    /// </summary>
    internal const int WatchdogMs = 600;

    private readonly DispatcherTimer _watchdog;
    private string _edge = "Top";
    private double _progress;

    public SummonCueWindow()
    {
        InitializeComponent();
        _watchdog = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(WatchdogMs),
        };
        _watchdog.Tick += (_, _) => Expire();
        Relayout();
    }

    /// <summary>The strip's bounds in screen-logical DIP, as last laid out — the placement test seam.</summary>
    internal Rect LastStrip { get; private set; }

    /// <summary>The fill's current extent in the strip's own coordinates — the visual test seam.</summary>
    internal Rect FillRect => new(Canvas.GetLeft(CueFill), Canvas.GetTop(CueFill), CueFill.Width, CueFill.Height);

    /// <summary>The last progress shown (0..1).</summary>
    internal double Progress => _progress;

    /// <summary>Whether the watchdog is currently armed — the expiry test seam.</summary>
    internal bool WatchdogArmed => _watchdog.IsEnabled;

    /// <summary>The watchdog's expiry: the controller stopped updating the cue, so take it down.
    /// Internal so a test can fire it without waiting on the clock.</summary>
    internal void Expire() => Hide();

    public void SetEdge(string edge)
    {
        _edge = edge;
        Relayout();
    }

    public void ShowProgress(double progress)
    {
        _progress = double.IsNaN(progress) ? 0 : Math.Clamp(progress, 0, 1);
        if (!IsVisible)
        {
            // Placed on every show, not only when the edge changes: the work area can have moved.
            Relayout();
            Show();
            RaiseToTop();
        }
        ApplyFill();
        _watchdog.Stop();
        _watchdog.Start();
    }

    public new void Hide()
    {
        _watchdog.Stop();
        _progress = 0;
        if (IsVisible) base.Hide();
    }

    private void Relayout()
    {
        var strip = SummonCueLayout.Strip(SystemParameters.WorkArea, _edge);
        LastStrip = strip;

        // No SizeToContent: explicit Width/Height take effect directly.
        Left = strip.Left;
        Top = strip.Top;
        Width = strip.Width;
        Height = strip.Height;

        CueTrack.Width = strip.Width;
        CueTrack.Height = strip.Height;
        Canvas.SetLeft(CueTrack, 0);
        Canvas.SetTop(CueTrack, 0);
        ApplyFill();
    }

    private void ApplyFill()
    {
        var fill = SummonCueLayout.Fill(LastStrip.Size, _edge, _progress);
        Canvas.SetLeft(CueFill, fill.Left);
        Canvas.SetTop(CueFill, fill.Top);
        CueFill.Width = fill.Width;
        CueFill.Height = fill.Height;
    }
}
