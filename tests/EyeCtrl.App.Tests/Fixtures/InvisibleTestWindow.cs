namespace EyeCtrl.App.Tests.Fixtures;

using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using EyeCtrl.App.Overlays;

/// <summary>
/// Makes a REAL window shown by a test invisible and non-activating, BEFORE its first
/// <c>Show()</c>. The owner controls the PC only by eye-tracking: a test that paints a window on
/// the screen (a toolbar, a keyboard, a banner, a ring) takes the foreground, covers what they are
/// looking at and can trigger their gaze dwell. Every test that calls a showing API on a real window
/// goes through this helper (or the live-check opt-in, or an allow-list entry with a reason);
/// <c>NoVisibleTestWindowGuardTests</c> scans the test sources and fails otherwise.
///
/// <para>
/// <see cref="Prepare{T}"/> is the default and is F6's pattern: all the windows it is used for
/// (Toolbar, EdgeButtonBar, EyeCareBanner, EyeCareExercise, ActionMenu, Keyboard) are layered
/// (<c>AllowsTransparency=True</c>), so <c>Opacity = 0</c> makes them paint nothing while layout,
/// geometry, hit-testing, animations and events run identically; <c>ShowActivated = false</c> keeps
/// them from taking the foreground. It is only safe while production never writes the window's
/// <c>Opacity</c> (or animates it) after the show — a fade-in would raise it again.
/// <c>InvisibleTestWindowTests</c> pins that for each of those window types by scanning the product
/// source. The helper now REFUSES a non-layered window (a thrown exception before it can ever be
/// shown): <c>Opacity = 0</c> paints nothing only on a layered window, so on an ordinary one it
/// would leave a full window on the owner's screen.
/// </para>
///
/// <para>
/// <see cref="PrepareRing"/> is the cursor ring's recipe: <c>CursorCircleWindow</c> writes its own
/// Opacity (the quiet look in its constructor, the pin in <c>SetPinned</c>), so the Opacity = 0
/// recipe cannot be trusted to keep it hidden. The ring is parked at -30000 instead and tagged
/// OFF-SCREEN, which the runtime monitor judges by rectangle rather than trusting the tag. No
/// skip: a ring that loses its position is an offence, not a reason to skip.
/// </para>
///
/// <para>
/// <see cref="PrepareCloaked{T}"/> is for a window whose product code DOES write its own Opacity
/// (<c>ActivationButtonWindow</c> fades in on <c>ShowAt</c>; no test needs this today: its window tests never call
/// <c>Show()</c> and must NOT create the handle early, see below), and for every non-layered
/// window (<c>TaskSwitcherWindow</c>): it is cloaked through DWM
/// (<c>DWMWA_CLOAK</c>), which hides a window from composition whatever its Opacity does and keeps
/// its position, size and visuals — the same mechanism the product's <c>GlassBackdropWindow</c> uses
/// to hide a first frame. For the switcher it also anchors the product's one-way
/// <c>KeepCloakedForTests</c> seam at its single <c>WriteCloak</c> site, so the product's own
/// uncloak-after-first-frame records a request but cannot undo the cloak. It creates the
/// window handle early (<c>EnsureHandle</c>), so use it only
/// where no test step depends on the handle not existing yet. THAT HAS BITTEN: a window that already has an HWND
/// stores <c>Left</c>/<c>Top</c> through the real monitor's DPI (whole device pixels), so a test that fakes the scale
/// with <c>DpiHelper.Initialize</c> and reads <c>Left</c>/<c>Top</c> back (ActivationButtonWindowTests'
/// "drawn centre = B") is off by one pixel on a machine whose real DPI differs (CI at 1.0).
/// </para>
/// </summary>
internal static class InvisibleTestWindow
{
    private const int DwmaCloak = 13;
    private const int DwmaCloaked = 14;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    /// <summary>
    /// Opacity 0 and no activation, applied before the first show. Returns the window.
    /// Throws for a non-layered window (<c>AllowsTransparency=False</c>): Opacity = 0 paints
    /// nothing only on a layered window, so this recipe would leave the window fully visible.
    /// Throws for <see cref="CursorCircleWindow"/>: it writes its own Opacity, so use
    /// <see cref="PrepareRing"/> instead.
    /// </summary>
    internal static T Prepare<T>(T window) where T : Window
    {
        if (!window.AllowsTransparency)
            throw new InvalidOperationException(
                $"{window.GetType().Name} is not layered (AllowsTransparency=False): Opacity = 0 " +
                "paints nothing only on a layered window. Use PrepareCloaked (and its stay-cloaked seam).");

        // The ring raises its own Opacity (the quiet look, then the pin) after this recipe has set
        // it to 0, and the runtime monitor TRUSTS this recipe's tag — so the recipe would leave a
        // shown ring visible without a report. Refuse it before any show and name the working
        // recipe. The completeness pin in InvisibleTestWindowTests also fails a source that tries
        // it, so a test catches this even where the runtime throw is not reached.
        if (window is CursorCircleWindow)
            throw new InvalidOperationException(
                $"{window.GetType().Name} writes its own Opacity (the quiet and pinned looks), so " +
                "Opacity = 0 cannot hide it. Use InvisibleTestWindow.PrepareRing(window): off-screen, with no skip.");

        window.Opacity = 0;
        window.ShowActivated = false;
        RuntimeWindowMonitor.MarkPrepared(window);
        return window;
    }

    /// <summary>
    /// The cursor ring's recipe: parked at -30000 before its first show, no activation, and tagged
    /// OFF-SCREEN, so <see cref="RuntimeWindowMonitor"/> judges it by its RECTANGLE — never by the
    /// Opacity recipe's trusted tag. <c>CursorCircleWindow</c> writes its own Opacity (the quiet
    /// look in the constructor, the pin in <c>SetPinned</c>), so Opacity = 0 is not what hides it;
    /// setting it as well is only a second layer for a ring a future test might move before showing.
    /// There is no skip: -30000 is off every monitor, the same position the glass-backdrop probes
    /// use. Unlike the backdrop there is no <c>PositionForShow</c> seam: a test that updates the
    /// ring's position before showing it relies on the off-screen tag (judged by rectangle), not on
    /// a trusted tag. The monitor judges a SHOW event and whatever is still open at test end: a ring
    /// shown off-screen, moved onto a monitor, then closed before the test ends is not reported.
    /// </summary>
    internal static CursorCircleWindow PrepareRing(CursorCircleWindow window)
    {
        window.Opacity = 0;
        window.ShowActivated = false;
        window.Left = -30000;
        window.Top = -30000;
        RuntimeWindowMonitor.MarkPrepared(window, offScreen: true);
        return window;
    }

    /// <summary>
    /// No activation, and the window is cloaked by DWM before its first show (its Opacity is left
    /// alone, because the window's own code writes it). A <c>TaskSwitcherWindow</c> additionally
    /// anchors the product's one-way <c>KeepCloakedForTests</c> seam, so the product's
    /// uncloak-after-render records a request but can never lift this cloak while the test runs.
    /// Returns the window.
    /// </summary>
    internal static T PrepareCloaked<T>(T window) where T : Window
    {
        window.ShowActivated = false;
        if (window is TaskSwitcherWindow switcher)
            switcher.KeepCloakedForTests();
        var handle = new WindowInteropHelper(window).EnsureHandle();
        var on = 1;
        _ = DwmSetWindowAttribute(handle, DwmaCloak, ref on, sizeof(int));
        // The cloak-judged tag: never trusted by tag, judged by DWMWA_CLOAKED at test end.
        RuntimeWindowMonitor.MarkPrepared(window, cloaked: true);
        return window;
    }

    /// <summary>
    /// For <c>GlassBackdropWindow</c>, which is NOT layered (<c>AllowsTransparency=False</c>, so Opacity does
    /// not hide it) and cloaks itself around its own show: it keeps the product's full-screen sizing but is
    /// positioned at -30000 through the existing <c>PositionForShow</c> seam, the way the backdrop tests already
    /// show it, and it never takes the foreground. It holds only for <c>ShowBackdrop</c> (which calls
    /// <c>PositionForShow</c> first); the window's plain <c>Show()</c> uncloaks and re-covers the screen without the
    /// seam, so <c>NoVisibleTestWindowGuardTests</c> rejects a <c>PrepareOffScreen</c> window that is shown any other
    /// way. Use only where the test asserts nothing about an absolute on-screen position. Returns the window.
    /// </summary>
    internal static GlassBackdropWindow PrepareOffScreen(GlassBackdropWindow window)
    {
        window.ShowActivated = false;
        window.PositionForShow = w =>
        {
            OverlayPositioning.CoverPrimaryScreen(w);
            w.Left = -30000;
            w.Top = -30000;
        };
        // a DISTINCT tag: the runtime check does not take this window's word for it, it judges its rectangle (a plain Show() would land on a monitor)
        RuntimeWindowMonitor.MarkPrepared(window, offScreen: true);
        return window;
    }

    /// <summary>
    /// True when DWM reports the (never shown) window as cloaked by the application; null when DWM
    /// cannot say (no composition, no handle) — the caller skips instead of asserting then.
    /// </summary>
    internal static bool? IsCloaked(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return null;
        return DwmGetWindowAttribute(handle, DwmaCloaked, out var value, sizeof(int)) == 0 ? value != 0 : null;
    }
}
