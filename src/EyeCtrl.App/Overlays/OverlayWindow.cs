namespace EyeCtrl.App.Overlays;

using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using EyeCtrl.App.Services;
using EyeCtrl.Controls.Theme;
using Serilog;

public class OverlayWindow : Window, IOverlayWindowLifetime
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    /// <summary>
    /// The undocumented (read-only) z-band query: 1 = ZBID_DESKTOP, 2 = ZBID_UIACCESS,
    /// 16 = ZBID_SYSTEM_TOOLS. Used by <see cref="ReadWindowBand"/> only; callers must tolerate a
    /// failure (older builds, or a window the shell does not band).
    /// </summary>
    [DllImport("user32.dll", EntryPoint = "GetWindowBand", SetLastError = true)]
    private static extern bool GetWindowBandNative(IntPtr hwnd, out uint band);

    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;

    /// <summary>
    /// Gives every overlay the themed font family. Every window class in this assembly
    /// derives from OverlayWindow (see <c>NoWindowClass_BypassesOverlayWindow</c>), so this
    /// single assignment reaches the whole UI (design spec §8.8).
    ///
    /// A base constructor rather than TextElement.FontFamilyProperty.OverrideMetadata: that
    /// is process-wide and can only be called once, which collides across tests in one
    /// runner. And it runs before the derived class's InitializeComponent, so a deliberate
    /// FontFamily in a window's XAML still wins.
    ///
    /// Read from Tokens rather than a resource lookup because Tokens is static and needs no
    /// WPF Application — see Tokens' own doc comment.
    ///
    /// This assignment sets a LOCAL value, which outranks a Style setter — an implicit Style
    /// that later sets FontFamily on a derived OverlayWindow would be silently ignored here,
    /// unlike FontSize/FontWeight set the same way.
    /// </summary>
    public OverlayWindow()
    {
        FontFamily = Tokens.FontStandard;
        IsVisibleChanged += OnOverlayVisibleChanged;
        Closed += (_, _) => IsClosed = true;
    }

    public bool IsClickThrough { get; init; }

    /// <summary>
    /// True once WPF has closed this window. A coordinator restoring an overlay from a lifetime
    /// path (Backstage's ring restore during an exit teardown) names this state before calling
    /// <c>Show</c>: WPF throws <see cref="InvalidOperationException"/> for any show or visibility
    /// write on a closed window, and the app's dispatcher handler deliberately does not mark that
    /// exception handled. Set from the window's own <see cref="Window.Closed"/> event, so it cannot
    /// disagree with WPF about the one state that makes the window unusable.
    /// </summary>
    public bool IsClosed { get; private set; }

    /// <summary>
    /// Whether this window joins the UIAccess z-band (ZBID_UIACCESS, band 2) when its HWND is
    /// created (the first show). True for every overlay; the settings window overrides it false
    /// because it is an ordinary window (Q13), deliberately outside the C9 F2 overlay-band scope.
    /// It still writes the read-only band line and still uses its own <see cref="RaiseToTop"/> calls.
    /// </summary>
    protected virtual bool EntersUiAccessBand => true;

    /// <summary>
    /// Whether a fallback re-raise in this window needs the order repair. True for every overlay
    /// except the cursor ring: the ring is hidden whenever the surface it could cover (backdrop,
    /// magnifier, action menu, edge bar) is up, so raising it cannot bury an escape hatch
    /// (ring-team review-01 (b)).
    /// </summary>
    protected virtual bool NeedsOrderRepairAfterBandFallback => true;

    /// <summary>
    /// The process token's UIAccess, set once at startup from the same read that writes C10's
    /// token line. Outside a UIAccess process a topmost insert cannot reach ZBID_UIACCESS, so the
    /// show-time verification is skipped entirely: dev, test and CI runs keep their old behaviour.
    /// </summary>
    internal static bool ProcessHasUiAccess { get; set; }

    /// <summary>
    /// The process-wide order repair, set once at startup to the overlay manager's
    /// <see cref="EyeCtrl.App.Services.IOverlayManager.ReassertOverlayOrder"/>. The base cannot
    /// resolve the manager (note and drag/scroll windows are created outside it), so the
    /// composition wires it here once.
    /// </summary>
    internal static Action? ProcessReassertOverlayOrder { get; set; }

    /// <summary>
    /// Test seam for <see cref="ProcessHasUiAccess"/>: whether this window's show-time check may
    /// read the band or raise at all.
    /// </summary>
    internal Func<bool> UiAccessEnabled { get; set; } = static () => ProcessHasUiAccess;

    /// <summary>
    /// Test seam for the band read: return the band, or null when it is unknown. Null (production)
    /// uses the read-only <c>GetWindowBand</c> query.
    /// </summary>
    internal Func<IntPtr, uint?>? ReadBandForTest { get; set; }

    /// <summary>
    /// The HWND the one-time creation raise already ran for (<see cref="IntPtr.Zero"/> before
    /// that). Keyed on the handle rather than a bool so a recreated HWND would still get the raise.
    /// </summary>
    private IntPtr _uiAccessBandHwnd;

    /// <summary>
    /// How many times this window called the native topmost insert, for the headless band gates:
    /// once from the HWND's creation, plus any explicit <see cref="RaiseToTop"/> (real ordering
    /// triggers) and at most one show-time fallback. It never grows from a position update.
    /// </summary>
    internal int BandRaiseCount { get; private set; }

    /// <summary>
    /// The native side of the band raise, injectable so the headless gates can record the call
    /// (HWND, insert-after, flags) without a shown window. Production is the real
    /// <c>SetWindowPos</c>.
    /// </summary>
    internal Action<IntPtr, IntPtr, uint> SetWindowPosForBand { get; set; } = NativeSetWindowPosForBand;

    private static void NativeSetWindowPosForBand(IntPtr hwnd, IntPtr insertAfter, uint flags) =>
        _ = SetWindowPos(hwnd, insertAfter, 0, 0, 0, 0, flags);

    /// <summary>The queued show-time band check (one per hidden→visible transition), for the gates.</summary>
    internal DispatcherOperation? PendingBandCheckForTest => _bandCheckOperation;

    private DispatcherOperation? _bandCheckOperation;

    /// <summary>Whether a band line has been written for <see cref="_bandLogHwnd"/>.</summary>
    private bool _bandLogged;

    /// <summary>The last band logged for <see cref="_bandLogHwnd"/>; null means unknown.</summary>
    private uint? _lastLoggedBand;

    /// <summary>The HWND the log/give-up state belongs to, so a recreated HWND starts fresh.</summary>
    private IntPtr _bandLogHwnd;

    /// <summary>The HWND whose fallback failed to reach band 2; no further attempts are made for it.</summary>
    private IntPtr _fallbackGaveUpHwnd;

    /// <summary>Set once when the platform has no <c>GetWindowBand</c> export (never retried).</summary>
    private static bool _windowBandUnavailable;

    /// <summary>
    /// When true, this window is excluded from screen capture via WDA_EXCLUDEFROMCAPTURE. The
    /// ManualSelection magnifier and action-menu preview grab the screen with GDI CopyFromScreen;
    /// any overlay composited over the captured region (glass backdrop, magnifier, gaze indicator,
    /// cursor circle, activation button, action menu) would otherwise be baked into that capture —
    /// e.g. the dark backdrop showing instead of the real content. Excluded windows stay fully
    /// visible to the user; only screen capture (and screen recordings) skip them.
    /// </summary>
    public bool ExcludeFromScreenCapture { get; init; }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // This is the ONLY place every overlay gets its interaction flags. A subclass constructor
        // cannot do it — SetOverlayInteraction early-returns until the HWND exists. That used to
        // happen only at Show(); since the flicker fix a window may ensure its handle up front
        // (GlassBackdropWindow.ShowBackdrop prepares the material before it becomes visible), and
        // this handler runs then, so the flags and the capture exclusion are in place before the
        // window can be seen either way. The focusable:false here is what gives all overlays
        // WS_EX_NOACTIVATE, i.e. what stops them stealing the foreground; do not weaken it
        // without checking the callers that resolve the user's real foreground window.
        SetOverlayInteraction(clickThrough: IsClickThrough, focusable: false);

        if (ExcludeFromScreenCapture)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
        }

        if (EntersUiAccessBand)
            RaiseIntoUiAccessBandOnce();
    }

    /// <summary>
    /// C9 F2: gives the overlay the z-band the shell cannot cover. With
    /// <c>ShowInTaskbar="False"</c> WPF gives a window a hidden, non-topmost owner, so an overlay
    /// starts in ZBID_DESKTOP (band 1) despite being <c>WS_EX_TOPMOST</c>; Start, Search and the
    /// notification centre live above that band. One
    /// <c>SetWindowPos(HWND_TOPMOST, NOMOVE|NOSIZE|NOACTIVATE)</c> moves it into ZBID_UIACCESS
    /// (band 2) — the band every overlay that already called <see cref="RaiseToTop"/> sits in
    /// (S8 A2 evidence, <c>C:\t\s8\a2-bands.csv</c>).
    ///
    /// <para>
    /// Called from <see cref="OnSourceInitialized"/>: the HWND exists and <c>Show()</c> creates it
    /// before the first visible frame, so the window never appears in band 1. Whether the band
    /// survives later hide/show cycles is NOT assumed: <see cref="CheckBandAfterShow"/> verifies it
    /// on every show and self-heals only when the band reads exactly 1 (fixup-01 F1). Once per
    /// HWND, never from a position update: the ring moves on every gaze frame, and raising there is
    /// exactly the re-assert storm this must not reintroduce.
    /// </para>
    /// </summary>
    internal void RaiseIntoUiAccessBandOnce()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;          // no HWND yet: the HWND-creation call does it
        if (hwnd == _uiAccessBandHwnd) return;    // already raised for this HWND

        _uiAccessBandHwnd = hwnd;
        RaiseIntoBand(hwnd);
    }

    /// <summary>
    /// Schedules the show-time band verification, once per hidden→visible transition. The trigger
    /// is <c>IsVisibleChanged</c>, NOT a <c>WM_WINDOWPOSCHANGED</c> hook: the ring's Left/Top
    /// writes produce that message every gaze frame. The post runs at
    /// <see cref="DispatcherPriority.Loaded"/> so the read sees the final post-ShowWindow state,
    /// and a second transition while a post is pending is coalesced into the same check.
    /// </summary>
    private void OnOverlayVisibleChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
            ScheduleBandCheck();
    }

    private void ScheduleBandCheck()
    {
        if (!IsVisible) return;
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        if (_bandCheckOperation is { Status: DispatcherOperationStatus.Pending }) return;
        _bandCheckOperation = Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded, new Action(CheckBandAfterShow));
    }

    /// <summary>
    /// The show-time check (fixup-01 F1/F2). One read-only <c>GetWindowBand</c> per show, gated on
    /// the process actually having UIAccess (outside it, a topmost insert cannot reach
    /// ZBID_UIACCESS, so there is no read and no raise at all). The line is written on change only,
    /// so the first show always logs and an unchanged re-show stays quiet. Only band 1 exactly is
    /// acted on: band 2 or unknown does nothing.
    /// </summary>
    private void CheckBandAfterShow()
    {
        _bandCheckOperation = null;
        if (!IsVisible) return;
        if (!UiAccessEnabled()) return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (hwnd != _bandLogHwnd)
        {
            // A recreated HWND starts a fresh history; the give-up is per HWND.
            _bandLogHwnd = hwnd;
            _bandLogged = false;
            _lastLoggedBand = null;
            _fallbackGaveUpHwnd = IntPtr.Zero;
        }

        var band = ReadBand(hwnd);
        LogBandIfChanged(hwnd, band);

        if (band != 1) return;              // band 2 or unknown: nothing to do
        if (!EntersUiAccessBand) return;    // Settings: read-only line, never raised
        if (hwnd == _fallbackGaveUpHwnd) return;

        ApplyBandFallback(hwnd);
    }

    /// <summary>
    /// One synchronous fallback re-raise for a demoted window, in the same show post as the read.
    /// It logs the band before/after as a "fallback re-raise"; if the band still is not 2 the
    /// window gives up for this HWND (one log, no loop, no retry on later shows). A non-ring
    /// fallback also asks the overlay manager once to restore the visible ordering, because the
    /// raise just put this window above everything shown before it.
    /// </summary>
    private void ApplyBandFallback(IntPtr hwnd)
    {
        RaiseIntoBand(hwnd);
        var after = ReadBand(hwnd);
        _bandLogged = true;
        _lastLoggedBand = after;

        Log.Information(
            "Overlay band: {Overlay} hwnd=0x{Hwnd:X} fallback re-raise band {Before} -> {After}",
            GetType().Name, hwnd.ToInt64(), 1,
            after is { } afterValue ? afterValue.ToString(CultureInfo.InvariantCulture) : "unknown");

        if (after != 2)
        {
            _fallbackGaveUpHwnd = hwnd;
            Log.Warning(
                "Overlay band: {Overlay} hwnd=0x{Hwnd:X} fallback re-raise did not reach band 2 "
                + "(band {Band}); giving up for this HWND",
                GetType().Name, hwnd.ToInt64(),
                after is { } failedValue ? failedValue.ToString(CultureInfo.InvariantCulture) : "unknown");
        }

        if (NeedsOrderRepairAfterBandFallback)
        {
            try
            {
                ProcessReassertOverlayOrder?.Invoke();
            }
            catch (Exception ex)
            {
                // A best-effort z-order repair must never take the process down from a show.
                Log.Warning(ex, "Overlay band: the order repair after a fallback failed");
            }
        }
    }

    /// <summary>Writes the per-HWND band line at show time, on change only (the first show logs).</summary>
    private void LogBandIfChanged(IntPtr hwnd, uint? band)
    {
        if (_bandLogged && band == _lastLoggedBand) return;
        _bandLogged = true;
        _lastLoggedBand = band;
        Log.Information(
            "Overlay band: {Overlay} hwnd=0x{Hwnd:X} band={Band}",
            GetType().Name, hwnd.ToInt64(),
            band is { } value ? value.ToString(CultureInfo.InvariantCulture) : "unknown");
    }

    private uint? ReadBand(IntPtr hwnd) =>
        ReadBandForTest is { } read ? read(hwnd) : ReadWindowBand(hwnd);

    /// <summary>
    /// The production read-only band query, failure-tolerant. A platform without the export is
    /// remembered once; an unreadable window is simply unknown, and never acted on.
    /// </summary>
    private static uint? ReadWindowBand(IntPtr hwnd)
    {
        if (_windowBandUnavailable) return null;
        try
        {
            return GetWindowBandNative(hwnd, out var band) ? band : null;
        }
        catch (EntryPointNotFoundException)
        {
            _windowBandUnavailable = true;
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>One topmost insert with the exact flags the band fix permits.</summary>
    private void RaiseIntoBand(IntPtr hwnd)
    {
        BandRaiseCount++;
        SetWindowPosForBand(hwnd, HWND_TOPMOST, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>
    /// Re-inserts this window at the top of the top-most Z-order band without moving, resizing, or
    /// activating it. Keeps an overlay above sibling top-most overlays shown after it — e.g. the
    /// manual-selection gaze indicator, which must draw above the opaque magnifier even though its
    /// own ViewModel may have shown it first (a second Show() is a no-op that would not re-raise it).
    ///
    /// <para>
    /// For REAL ordering triggers only (a strip re-shown above notes, the gaze dot above the
    /// magnifier / edge bar). The band membership is established once by
    /// <see cref="RaiseIntoUiAccessBandOnce"/> and verified on every show by
    /// <see cref="CheckBandAfterShow"/>; never call this from a position update or a
    /// per-frame path — that is the stutter/z-order-thrash bug, and the focusable:false styles
    /// plus SWP_NOACTIVATE here are what keep the overlay from stealing the foreground.
    /// </para>
    /// </summary>
    public void RaiseToTop()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            RaiseIntoBand(hwnd);
    }

    /// <summary>
    /// Adjusts the overlay's extended window style at runtime.
    /// </summary>
    /// <param name="clickThrough">When true, mouse input passes through to windows below.</param>
    /// <param name="focusable">
    /// When true the window can be activated and receive keyboard input (e.g. for Esc handling
    /// or focusable buttons). Independent of <paramref name="clickThrough"/>, so a window can be
    /// keyboard-focusable yet still let the mouse pass through (used during calibration capture).
    /// </param>
    public void SetOverlayInteraction(bool clickThrough, bool focusable)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var style = GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW;

        if (clickThrough) style |= WS_EX_TRANSPARENT;
        else style &= ~WS_EX_TRANSPARENT;

        if (focusable) style &= ~WS_EX_NOACTIVATE;
        else style |= WS_EX_NOACTIVATE;

        SetWindowLong(hwnd, GWL_EXSTYLE, style);
    }
}
