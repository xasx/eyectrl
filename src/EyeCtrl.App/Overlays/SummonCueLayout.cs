namespace EyeCtrl.App.Overlays;

using System.Windows;

/// <summary>
/// Where the summon cue goes (D5). Pure: logical (DIP) rectangles in, rectangles out, so the
/// placement acceptance runs headless at any DPI and the window calls the same function.
///
/// <para>
/// The cue is a strip along the WHOLE docked edge, like the pause strip, so it is seen in the
/// periphery whichever way the owner is looking past the edge. It is thicker than the pause strip
/// (<see cref="ThicknessDip"/> against 12) because the owner is not looking at it: at 200 % the
/// summon threshold is 25 DIP past the edge and the strip has to be read from there.
/// </para>
/// </summary>
internal static class SummonCueLayout
{
    /// <summary>The strip's thickness along the docked edge, in DIP.</summary>
    internal const double ThicknessDip = 16;

    /// <summary>The strip's bounds in screen-logical DIP for <paramref name="edge"/> (any case; anything else is Top).</summary>
    internal static Rect Strip(Rect workArea, string? edge) => edge?.ToLowerInvariant() switch
    {
        "bottom" => new Rect(workArea.Left, workArea.Bottom - ThicknessDip, workArea.Width, ThicknessDip),
        "left" => new Rect(workArea.Left, workArea.Top, ThicknessDip, workArea.Height),
        "right" => new Rect(workArea.Right - ThicknessDip, workArea.Top, ThicknessDip, workArea.Height),
        _ => new Rect(workArea.Left, workArea.Top, workArea.Width, ThicknessDip),
    };

    /// <summary>
    /// The filled part of the strip, in the strip's own coordinates: from the strip's start (left
    /// or top) for <paramref name="progress"/> of its length. Progress is clamped to 0..1.
    /// </summary>
    internal static Rect Fill(Size strip, string? edge, double progress)
    {
        var p = double.IsNaN(progress) ? 0 : Math.Clamp(progress, 0, 1);
        return edge?.ToLowerInvariant() is "left" or "right"
            ? new Rect(0, 0, strip.Width, strip.Height * p)
            : new Rect(0, 0, strip.Width * p, strip.Height);
    }
}
