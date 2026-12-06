namespace EyeCtrl.App.Tests.Fixtures;

using EyeCtrl.App.Overlays;
using EyeCtrl.App.Services;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Settings;

/// <summary>
/// A REAL cursor-ring window behind the overlay seam, counting the restores it is asked to perform
/// and then delegating to the window — Backstage T08's probe, shared by D7's Settings/guide/scroll
/// lifetime tests. The real WPF lifetime is the point: after the window is closed, the delegated
/// <c>Show()</c> throws the production <see cref="InvalidOperationException"/>, and a restore the
/// guard must skip shows up as a non-zero <see cref="Shows"/> (a pure fake would hide both). The
/// lifetime capability delegates to the real window too, so the production condition reads the
/// window's state rather than this seam object's.
/// </summary>
internal sealed class RingWindowProbe : ICursorCircleOverlay, IOverlayWindowLifetime
{
    private readonly CursorCircleWindow _window;

    public RingWindowProbe(CursorCircleWindow window) => _window = window;

    /// <summary>Every restore attempted, including the one that throws on a closed window.</summary>
    public int Shows { get; private set; }

    public bool IsClosed => _window.IsClosed;

    public void Show()
    {
        Shows++;
        ((ICursorCircleOverlay)_window).Show();
    }

    public void Hide() => ((ICursorCircleOverlay)_window).Hide();
    public void UpdatePosition(PhysicalPoint point) => ((ICursorCircleOverlay)_window).UpdatePosition(point);
    public void MoveTo(PhysicalPoint point, bool glide) => ((ICursorCircleOverlay)_window).MoveTo(point, glide);
    public void UpdateAppearance(CursorSettings settings) =>
        ((ICursorCircleOverlay)_window).UpdateAppearance(settings);
    public void SetPinned(bool pinned) => ((ICursorCircleOverlay)_window).SetPinned(pinned);
}
