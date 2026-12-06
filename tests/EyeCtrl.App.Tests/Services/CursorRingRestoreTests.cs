namespace EyeCtrl.App.Tests.Services;

using EyeCtrl.App.Services;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Settings;
using Xunit;

/// <summary>
/// D11: direct coverage of <see cref="CursorRingRestore.ShowIfOpen"/>, the one restore path every
/// ring re-show now goes through. The coordinator-level tests (<c>OverlayVmBindingCoordinatorTests</c>,
/// <c>OverlayMessageCoordinatorTests</c>) prove the three previously-unguarded call sites reach this
/// helper; this file proves the helper itself — mutant M1 (deleting the <c>IsClosed</c> early return)
/// is only reachable through a test at this level, since once a call site uses <c>ShowIfOpen</c> the
/// census's static scan can no longer see a raw <c>.Show()</c> to flag.
/// </summary>
public class CursorRingRestoreTests
{
    private sealed class LifetimeCursorCircle : ICursorCircleOverlay, IOverlayWindowLifetime
    {
        public int ShowCalls { get; private set; }
        public bool IsClosed { get; set; }
        public void Show() => ShowCalls++;
        public void Hide() { }
        public void UpdatePosition(PhysicalPoint point) { }
        public void MoveTo(PhysicalPoint point, bool glide) { }
        public void UpdateAppearance(CursorSettings settings) { }
        public void SetPinned(bool pinned) { }
    }

    [Fact]
    public void ShowIfOpen_OnAnOpenWindow_Shows()
    {
        var ring = new LifetimeCursorCircle();
        ring.ShowIfOpen();
        Check.That(ring.ShowCalls).IsEqualTo(1);
    }

    [Fact]
    public void ShowIfOpen_OnAClosedWindow_DoesNotShow()
    {
        // Mutation M1: delete the `if (cursorCircle is IOverlayWindowLifetime { IsClosed: true })
        // return;` early return in CursorRingRestore.ShowIfOpen → ShowCalls goes to 1, red.
        var ring = new LifetimeCursorCircle { IsClosed = true };
        ring.ShowIfOpen();
        Check.That(ring.ShowCalls).IsEqualTo(0);
    }

    /// <summary>A seam without the lifetime capability — same shape <c>FakeCursorCircleOverlay</c>
    /// uses (Backstage's T08b, M2) — must be treated as a live window: a lifetime-unaware fake is
    /// not evidence of a closed one.</summary>
    private sealed class PlainCursorCircle : ICursorCircleOverlay
    {
        public int ShowCalls { get; private set; }
        public void Show() => ShowCalls++;
        public void Hide() { }
        public void UpdatePosition(PhysicalPoint point) { }
        public void MoveTo(PhysicalPoint point, bool glide) { }
        public void UpdateAppearance(CursorSettings settings) { }
        public void SetPinned(bool pinned) { }
    }

    [Fact]
    public void ShowIfOpen_OnASeamWithoutTheLifetimeCapability_StillShows()
    {
        var ring = new PlainCursorCircle();
        ring.ShowIfOpen();
        Check.That(ring.ShowCalls).IsEqualTo(1);
    }
}
