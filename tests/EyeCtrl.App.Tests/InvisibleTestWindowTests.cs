namespace EyeCtrl.App.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using EyeCtrl.App.Overlays;
using EyeCtrl.App.Tests.Fixtures;
using NFluent;
using Xunit;

/// <summary>
/// The proof, without ever showing a window, that <see cref="InvisibleTestWindow"/> does its job for
/// every window type the App tests show. Each test builds a NEW window, prepares it and checks the
/// state that makes its first <c>Show()</c> invisible and non-activating — nothing here shows
/// anything. The second half pins the assumption <c>Opacity = 0</c> rests on: product code never
/// writes (or animates) the window's own Opacity after the show, so the window cannot become visible
/// again mid-test.
///
/// <para>
/// Residual risk, named: this proves the PREPARED STATE, not the pixels. A window with
/// <c>AllowsTransparency=True</c> and <c>Opacity = 0</c> paints nothing — F6's pattern, confirmed on
/// the keyboard window by the R1-c reviewers — but a future window type that is not layered, or a
/// product change that raises a window's Opacity, is caught only by the pins below (and by the first
/// real run after review, which the coordinator does with the owner's go).
/// </para>
/// </summary>
[Collection("WpfApplication")]
public class InvisibleTestWindowTests
{
    private static string Product(string relative) =>
        File.ReadAllText(Path.Combine(SourceScanner.RepoRoot().FullName, "src", "EyeCtrl.App", relative.Replace('/', Path.DirectorySeparatorChar)));

    private static void AssertPrepared(Window window)
    {
        Check.WithCustomMessage($"{window.GetType().Name} must be layered (AllowsTransparency): Opacity = 0 only hides a layered window")
            .That(window.AllowsTransparency).IsTrue();
        Check.That(window.IsVisible).IsFalse();
        InvisibleTestWindow.Prepare(window);
        Check.WithCustomMessage($"{window.GetType().Name}: Opacity").That(window.Opacity).IsEqualTo(0.0);
        Check.WithCustomMessage($"{window.GetType().Name}: ShowActivated").That(window.ShowActivated).IsFalse();
        Check.WithCustomMessage($"{window.GetType().Name}: still not shown by the helper").That(window.IsVisible).IsFalse();
    }

    [StaFact]
    public void Prepare_MakesEveryShownWindowTypeTransparentAndNonActivating_BeforeAnyShow()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        foreach (var window in new Window[]
                 {
                     new ToolbarWindow(), new EdgeButtonBarWindow(), new EyeCareBannerWindow(),
                     new EyeCareExerciseWindow(), new ActionMenuWindow(), new KeyboardWindow(),
                     new PauseIndicatorWindow(), new ManualSelectionGazeIndicatorWindow(),
                     new BackstageWindow(), new SummonCueWindow(),
                 })
        {
            try { AssertPrepared(window); }
            finally { window.Close(); }
        }
    }

    /// <summary>
    /// S4-B: the task switcher is NON-layered (DWM thumbnails do not render into a layered window),
    /// so <c>Prepare</c>'s Opacity = 0 recipe cannot hide it. <c>PrepareCloaked</c> must cloak it
    /// through DWM instead.
    /// </summary>
    [StaFact]
    public void TheTaskSwitcher_IsNonLayered_AndPrepareCloakedCloaksIt()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        var window = new TaskSwitcherWindow();
        try
        {
            Check.WithCustomMessage(
                    "TaskSwitcherWindow must be NON-layered (AllowsTransparency=False): DWM thumbnails " +
                    "do not render into a layered window, and Prepare (Opacity = 0) is not its recipe.")
                .That(window.AllowsTransparency).IsFalse();

            InvisibleTestWindow.PrepareCloaked(window);

            Check.That(window.ShowActivated).IsFalse();
            Check.That(window.IsVisible).IsFalse();
            var cloaked = InvisibleTestWindow.IsCloaked(window);
            Assert.SkipWhen(cloaked is null, "DWM did not report the cloak state (no composition): the cloak cannot be read back here.");
            Check.WithCustomMessage("the switcher is not cloaked by DWM after PrepareCloaked").That(cloaked == true).IsTrue();
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// The runtime backstop behind <c>NoVisibleTestWindowGuardTests</c>'s source scan: if a test
    /// ever hands the non-layered switcher to <c>Prepare</c>, it fails loudly BEFORE any show can
    /// paint a full-screen window — and the failed call must not have applied the layered recipe.
    /// </summary>
    [StaFact]
    public void Prepare_RefusesTheNonLayeredTaskSwitcher_SoOpacityZeroCanNeverPaintIt()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        var window = new TaskSwitcherWindow();
        try
        {
            InvalidOperationException? ex = null;
            try { InvisibleTestWindow.Prepare(window); }
            catch (InvalidOperationException e) { ex = e; }

            Check.That(ex).IsNotNull();
            Check.That(ex!.Message).Contains("not layered").And.Contains("PrepareCloaked");
            Check.WithCustomMessage("the refused Prepare must not have set Opacity = 0 (the layered recipe)")
                .That(window.Opacity).IsEqualTo(1.0);
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// S4-B's invisibility proof for the switcher: the window is prepared cloaked, the PRODUCT's
    /// show path runs for real (that is where an unpainted first frame would appear), and the
    /// product's own uncloak must not lift the fixture's cloak. The show is allowed ONLY after DWM
    /// reads the cloak back as true; where DWM cannot cloak (no composition) the test skips rather
    /// than painting a full-screen non-layered window on the owner's screen.
    /// </summary>
    [StaFact]
    public void ThePreparedTaskSwitcher_StaysCloaked_AcrossTheProductShowPath()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        var window = new TaskSwitcherWindow();
        try
        {
            InvisibleTestWindow.PrepareCloaked(window);

            // SAFETY GATE, before any show: the window may be shown only while DWM reports it
            // cloaked. A null/false answer means DWM cannot hide it here — skip, do not show.
            var before = InvisibleTestWindow.IsCloaked(window);
            Assert.SkipWhen(before is null, "DWM did not report the cloak state (no composition): refusing to show the switcher.");
            Assert.SkipWhen(before != true, "DWM did not cloak the prepared switcher: refusing to paint a full-screen non-layered window.");

            window.ShowFullScreen(toolbarKeepOut: null);

            Check.That(window.IsVisible).IsTrue();
            Check.WithCustomMessage(
                    "the prepared switcher uncloaked during the product show — a full-screen non-layered window would paint")
                .That(InvisibleTestWindow.IsCloaked(window) == true).IsTrue();

            window.HideOverlay();
            Check.That(window.IsVisible).IsFalse();
            Check.WithCustomMessage("the prepared switcher uncloaked when the show path hid it")
                .That(InvisibleTestWindow.IsCloaked(window) == true).IsTrue();
        }
        finally { window.Close(); }
    }

    [StaFact]
    public void Prepare_ReturnsTheSameWindow_SoItWrapsAConstruction()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        var window = new ToolbarWindow();
        try { Check.That(ReferenceEquals(InvisibleTestWindow.Prepare(window), window)).IsTrue(); }
        finally { window.Close(); }
    }

    [StaFact]
    public void ToolbarTestHelpers_NewBoundToolbar_ReturnsAnInvisiblePreparedWindow()
    {
        var (window, _) = ToolbarTestHelpers.NewBoundToolbar();
        try
        {
            Check.That(window.Opacity).IsEqualTo(0.0);
            Check.That(window.ShowActivated).IsFalse();
        }
        finally { window.Close(); }
    }

    [StaFact]
    public void PrepareCloaked_CloaksTheNeverShownActivationButtonWindow_AndKeepsItsOpacityToItself()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        var window = new ActivationButtonWindow();
        try
        {
            InvisibleTestWindow.PrepareCloaked(window);

            Check.That(window.ShowActivated).IsFalse();
            Check.That(window.IsVisible).IsFalse();
            var cloaked = InvisibleTestWindow.IsCloaked(window);
            Assert.SkipWhen(cloaked is null, "DWM did not report the cloak state (no composition): the cloak cannot be read back here.");
            Check.WithCustomMessage("the window is not cloaked by DWM after PrepareCloaked").That(cloaked == true).IsTrue();
        }
        finally { window.Close(); }
    }

    // ---- the assumption Opacity = 0 rests on: product code never raises the window's own Opacity ----------

    /// <summary>
    /// Every window type the tests prepare with <c>Opacity = 0</c>
    /// (<see cref="InvisibleTestWindow.Prepare{T}" />), with its product path stem (no extension).
    /// SettingsWindow is the one outside <c>Overlays/</c>; it joined the list when
    /// <c>SettingsWindowHandleTests</c> started showing the real window prepared (review-08 L3).
    /// </summary>
    private static readonly (string Name, string Stem)[] OpacityPreparedWindows =
    [
        ("ToolbarWindow", "Overlays/ToolbarWindow"),
        ("EdgeButtonBarWindow", "Overlays/EdgeButtonBarWindow"),
        ("EyeCareBannerWindow", "Overlays/EyeCareBannerWindow"),
        ("EyeCareExerciseWindow", "Overlays/EyeCareExerciseWindow"),
        ("ActionMenuWindow", "Overlays/ActionMenuWindow"),
        ("KeyboardWindow", "Overlays/KeyboardWindow"),
        ("PauseIndicatorWindow", "Overlays/PauseIndicatorWindow"),
        ("ManualSelectionGazeIndicatorWindow", "Overlays/ManualSelectionGazeIndicatorWindow"),
        ("BackstageWindow", "Overlays/BackstageWindow"),
        ("SummonCueWindow", "Overlays/SummonCueWindow"),
        ("SettingsWindow", "Views/SettingsWindow"),
    ];

    // `Opacity = ...` with no receiver (the window's own), `this.Opacity`, or an animation / SetValue of `OpacityProperty` on the
    // window itself (also with a qualified property name). Elements inside the window (`Banner.Opacity`, `x.Opacity`) have a receiver.
    internal static readonly Regex OwnOpacityWrite = new(
        @"(?<![\w.])(this\.)?Opacity\s*=(?!=)" +
        @"|(?<![\w.])(this\.)?(?:BeginAnimation|SetCurrentValue|SetValue)\s*\(\s*(?:[\w.]*\.)?OpacityProperty");

    private const string WindowWords =
        "toolbar|keyboard|edgeBar|edgeButtonBar|banner|exercise|actionMenu|pauseIndicator|indicator|taskSwitcher|switcher|summonCue";

    // `x.Keyboard.Opacity = 1` / `Context.OverlayManager.Keyboard.Opacity = 1` (any case after a dot), or a bare lower-case variable
    // `keyboard.Opacity = 1` / `_toolbar.Opacity = 1` (a bare capitalised name is an XAML element inside its own window, e.g. Banner.Opacity);
    // the write is `.Opacity =`, or BeginAnimation / SetCurrentValue / SetValue of an `OpacityProperty` (qualified or not).
    internal static readonly Regex OutsideOpacityWrite = new(
        @"(?:\.(?i:" + WindowWords + @")\w*|(?<![\w.])_?(?:" + WindowWords + @")\w*)" +
        @"\.(?:Opacity\s*=(?!=)|(?:BeginAnimation|SetCurrentValue|SetValue)\s*\(\s*(?:[\w.]*\.)?OpacityProperty)");

    [Fact]
    public void TheOpacityWriteRegexes_MatchEveryShapeOfAWrite_AndNotAnElementsOwnOpacity()
    {
        foreach (var code in new[]
                 {
                     "Context.OverlayManager.Keyboard.Opacity = 1;",
                     "Context.OverlayManager.Keyboard.BeginAnimation(System.Windows.UIElement.OpacityProperty, fade);",
                     "keyboard.BeginAnimation(UIElement.OpacityProperty, null);",
                     "_toolbar.SetCurrentValue(System.Windows.Window.OpacityProperty, 1.0);",
                     "toolbarWindow.SetValue(UIElement.OpacityProperty, 1.0);",
                     "overlays.Toolbar.Opacity = 0.5;",
                 })
            Check.WithCustomMessage(code).That(OutsideOpacityWrite.IsMatch(code)).IsTrue();
        foreach (var code in new[]
                 {
                     "Opacity = 1;", "this.Opacity = 1;", "BeginAnimation(OpacityProperty, fade);", "this.BeginAnimation(UIElement.OpacityProperty, fade);",
                     "SetCurrentValue(System.Windows.UIElement.OpacityProperty, 1.0);", "SetValue(OpacityProperty, 1.0);",
                 })
            Check.WithCustomMessage(code).That(OwnOpacityWrite.IsMatch(code)).IsTrue();
        // an element's own opacity, or a comparison, is not a window write
        foreach (var code in new[] { "Banner.Opacity = 1;", "x.Opacity = 1;", "if (keyboard.Opacity == 1) { }", "var o = keyboard.Opacity;" })
            Check.WithCustomMessage(code).That(OutsideOpacityWrite.IsMatch(code)).IsFalse();
        Check.That(OwnOpacityWrite.IsMatch("Banner.Opacity = 1;")).IsFalse();
        Check.That(OwnOpacityWrite.IsMatch("if (Opacity == 1) { }")).IsFalse();
    }

    [Fact]
    public void TheWindowsPreparedByOpacity_NeverWriteOrAnimateTheirOwnOpacity()
    {
        var ownWrite = OwnOpacityWrite;
        foreach (var (name, stem) in OpacityPreparedWindows)
        {
            var code = NoVisibleTestWindowGuardTests.StripCommentsAndStrings(Product($"{stem}.xaml.cs"));
            Check.WithCustomMessage($"{name}.xaml.cs writes the window's own Opacity: Opacity = 0 no longer hides it in a test")
                .That(ownWrite.IsMatch(code)).IsFalse();
        }
    }

    [Fact]
    public void NoProductFile_WritesOrAnimatesTheOpacityOfAPreparedWindowTypeFromTheOutside()
    {
        var root = Path.Combine(SourceScanner.RepoRoot().FullName, "src", "EyeCtrl.App");
        var outside = OutsideOpacityWrite;
        var hits = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(f => outside.IsMatch(NoVisibleTestWindowGuardTests.StripCommentsAndStrings(File.ReadAllText(f))))
            .Select(f => Path.GetRelativePath(root, f)).ToList();
        Check.WithCustomMessage("Product code touches the Opacity of a toolbar/keyboard/edge-bar/banner/exercise/action-menu object: " +
                                string.Join(", ", hits))
            .That(hits).IsEmpty();
    }

    [Fact]
    public void TheWindowsPreparedByOpacity_AreDeclaredLayeredInXaml()
    {
        foreach (var (name, stem) in OpacityPreparedWindows)
            Check.WithCustomMessage($"{name}.xaml must keep AllowsTransparency=\"True\"")
                .That(Product($"{stem}.xaml")).Contains("AllowsTransparency=\"True\"");
    }

    [Fact]
    public void TheWindowsPreparedByOpacity_HaveNoWindowOpacityAnimationSetterOrTriggerInXaml()
    {
        // The C# pins cannot see XAML: a Loaded storyboard, a style Setter or a trigger could raise the window's
        // Opacity after the show. The root element's own attributes, any <Setter Property="Opacity"> and any
        // animation whose TargetProperty names Opacity are rejected (element-level Opacity="0.9" attributes are fine).
        foreach (var (name, stem) in OpacityPreparedWindows)
        {
            var xaml = Regex.Replace(Product($"{stem}.xaml"), @"<!--.*?-->", "", RegexOptions.Singleline);
            var root = Regex.Match(xaml, @"<(?![?!/])[^>]*>", RegexOptions.Singleline).Value;
            Check.WithCustomMessage($"{name}.xaml: the root element sets Opacity").That(Regex.IsMatch(root, @"\sOpacity\s*=")).IsFalse();
            Check.WithCustomMessage($"{name}.xaml: a Setter targets Opacity").That(Regex.IsMatch(xaml, @"Property\s*=\s*""Opacity""")).IsFalse();
            Check.WithCustomMessage($"{name}.xaml: an animation targets Opacity")
                .That(Regex.IsMatch(xaml, @"TargetProperty\s*=\s*""[^""]*Opacity")).IsFalse();
        }
    }

    [StaFact]
    public void PrepareOffScreen_PositionsTheBackdropFarOffEveryMonitor_WhenItsSeamRuns()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        var window = new GlassBackdropWindow();
        try
        {
            InvisibleTestWindow.PrepareOffScreen(window);

            Check.That(window.ShowActivated).IsFalse();
            window.PositionForShow(window);    // what ShowBackdrop runs before its show; nothing is shown here
            Check.WithCustomMessage("the backdrop must be positioned off every monitor").That(window.Left).IsStrictlyLessThan(-10000.0);
            Check.That(window.Top).IsStrictlyLessThan(-10000.0);
            Check.That(window.IsVisible).IsFalse();
        }
        finally { window.Close(); }
    }

    [Fact]
    public void TheActivationButtonWindowTests_NeverCreateTheWindowHandleBeforeShowAt()
    {
        // test-windows-invisible fixup 02: PrepareCloaked's early HWND made the centring tests' fake-DPI read-back off by one pixel
        // on CI (real DPI 1.0, faked 2.0). The window tests never show a window, so they need no helper and no early handle.
        var code = NoVisibleTestWindowGuardTests.StripCommentsAndStrings(
            File.ReadAllText(Path.Combine(SourceScanner.RepoRoot().FullName, "tests", "EyeCtrl.App.Tests", "Overlays", "ActivationButtonWindowTests.cs")));
        foreach (var forbidden in new[] { "PrepareCloaked", "EnsureHandle", "WindowInteropHelper", "InvisibleTestWindow" })
            Check.WithCustomMessage($"ActivationButtonWindowTests uses {forbidden}: an HWND created before ShowAt rounds Left/Top through the real DPI")
                .That(code.Contains(forbidden, StringComparison.Ordinal)).IsFalse();
        Check.WithCustomMessage("the activation-button window tests exist and call ShowAt")
            .That(Regex.IsMatch(code, @"new\s+ActivationButtonWindow\s*\(\s*\)[\s\S]*\.ShowAt\s*\(")).IsTrue();
    }

    [Fact]
    public void TheActivationButtonWindow_WritesItsOwnOpacity_SoItIsCloakedNotPreparedByOpacity()
    {
        // The reason PrepareCloaked exists instead of Prepare: ShowAt fades the window in through Opacity.
        // If this ever stops being true the note on InvisibleTestWindow.PrepareCloaked can be relaxed.
        var code = NoVisibleTestWindowGuardTests.StripCommentsAndStrings(Product("Overlays/ActivationButtonWindow.xaml.cs"));
        Check.That(Regex.IsMatch(code, @"BeginAnimation\s*\(\s*OpacityProperty")).IsTrue();
    }
}
