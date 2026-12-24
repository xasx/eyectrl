namespace EyeCtrl.App.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using EyeCtrl.App.Overlays;
using EyeCtrl.App.Tests.Fixtures;
using EyeCtrl.Core.Models;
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

    private static string? ProductFileOrNull(string relative)
    {
        var path = Path.Combine(SourceScanner.RepoRoot().FullName, "src", "EyeCtrl.App", relative.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(path) ? path : null;
    }

    /// <summary>The window's code file: <c>.xaml.cs</c> for a XAML window, <c>.cs</c> for a code-built one.</summary>
    private static string ProductCode(string stem) =>
        ProductFileOrNull($"{stem}.xaml.cs") ?? ProductFileOrNull($"{stem}.cs")
        ?? throw new FileNotFoundException($"Neither {stem}.xaml.cs nor {stem}.cs exists in src/EyeCtrl.App");

    private static HashSet<string> WindowTypes() =>
        typeof(CursorCircleWindow).Assembly.GetTypes()
            .Where(t => typeof(Window).IsAssignableFrom(t) && t.IsClass && !t.IsAbstract)
            .Select(t => t.Name)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The test sources the completeness pin derives from (the helper's own tests and the guard are excluded).</summary>
    private static IEnumerable<(string Relative, string Text)> TestSources()
    {
        var project = Path.Combine(SourceScanner.RepoRoot().FullName, "tests", "EyeCtrl.App.Tests");
        foreach (var path in Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(project, path).Replace('\\', '/');
            if (relative.StartsWith("obj/", StringComparison.Ordinal) || relative.StartsWith("bin/", StringComparison.Ordinal)) continue;
            if (relative is "NoVisibleTestWindowGuardTests.cs" or "Fixtures/InvisibleTestWindow.cs" or "InvisibleTestWindowTests.cs") continue;
            yield return (relative, File.ReadAllText(path));
        }
    }

    // `new SolidColorBrush(...) { Opacity = … }` is an INNER element's opacity inside an object
    // initializer, not the window's own. Blank those bodies before applying the own-write pattern.
    private static readonly Regex ObjectInitializer = new(
        @"\bnew\s+[\w.<>]+\s*(?:\([^;{}]*\))?\s*\{(?<body>[^{};]*)\}", RegexOptions.Compiled);

    private static string StripObjectInitializerBodies(string code) =>
        ObjectInitializer.Replace(code, m => m.Value[..m.Value.IndexOf('{')] + "{" + new string(' ', m.Groups["body"].Length) + "}");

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

    /// <summary>
    /// D9: the ring's recipe is off-screen, not Opacity = 0 (the product writes its own Opacity).
    /// Nothing is shown: the assertions read the prepared state and the OFF-SCREEN tag's judgement.
    /// A ring that loses the position is an offence, so this direct pin is the M2 teeth.
    /// </summary>
    [StaFact]
    public void PrepareRing_PositionsTheRingOffEveryMonitor_AndKeepsTheOpacityLayer()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        var ring = new CursorCircleWindow();
        try
        {
            InvisibleTestWindow.PrepareRing(ring);

            Check.WithCustomMessage("the ring must be parked off every monitor")
                .That(ring.Left).IsStrictlyLessThan(-10000.0);
            Check.That(ring.Top).IsStrictlyLessThan(-10000.0);
            Check.That(ring.ShowActivated).IsFalse();
            Check.WithCustomMessage("the second layer: Opacity = 0").That(ring.Opacity).IsEqualTo(0.0);
            Check.That(ring.IsVisible).IsFalse();

            // The tag must be the OFF-SCREEN one, judged by the rectangle — never the trusted Opacity tag.
            var handle = new WindowInteropHelper(ring).EnsureHandle();
            var facts = RuntimeWindowMonitor.Read(handle, requireOnMonitor: true);
            Check.WithCustomMessage("the ring must not carry the trusted Opacity tag").That(facts.Prepared).IsFalse();
            Check.WithCustomMessage("the ring must be off every monitor").That(facts.OnMonitor).IsFalse();
        }
        finally { ring.Close(); }
    }

    /// <summary>
    /// D9's runtime half: Prepare refuses the ring before any show (the source pin is the other half).
    /// A refused Prepare must not have applied the Opacity recipe.
    /// </summary>
    [StaFact]
    public void Prepare_RefusesTheCursorRing_SoOpacityZeroCanNeverClaimToHideIt()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        var ring = new CursorCircleWindow();
        try
        {
            InvalidOperationException? ex = null;
            try { InvisibleTestWindow.Prepare(ring); }
            catch (InvalidOperationException e) { ex = e; }

            Check.That(ex).IsNotNull();
            Check.That(ex!.Message).Contains("writes its own Opacity").And.Contains("PrepareRing");
            Check.WithCustomMessage("the refused Prepare must not have set Opacity = 0 (the Opacity recipe)")
                .That(ring.Opacity).IsEqualTo(CursorCircleWindow.FreeLookQuietOpacity);
            Check.That(ring.IsVisible).IsFalse();
        }
        finally { ring.Close(); }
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
    /// Every window type the tests prepare with the Opacity recipe
    /// (<see cref="InvisibleTestWindow.Prepare{T}" />) and whose product code never writes its own
    /// Opacity, with its product path stem (no extension). SettingsWindow is the one outside
    /// <c>Overlays/</c>; NoteWindow is code-built (no XAML). The completeness pin below derives
    /// the types the tests actually hand to Prepare and requires them to be here, so this list
    /// cannot silently miss a type again (D9: CursorCircleWindow was missing).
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
        ("ManualSelectionOverlayWindow", "Overlays/ManualSelectionOverlayWindow"),
        ("BackstageWindow", "Overlays/BackstageWindow"),
        ("SummonCueWindow", "Overlays/SummonCueWindow"),
        ("SettingsWindow", "Views/SettingsWindow"),
        ("BlockedInputBannerWindow", "Overlays/BlockedInputBannerWindow"),
        ("CalibrationWindow", "Overlays/CalibrationWindow"),
        ("CaregiverAlertWindow", "Overlays/CaregiverAlertWindow"),
        ("DriftNoticeWindow", "Overlays/DriftNoticeWindow"),
        ("FirstRunGuideWindow", "Overlays/FirstRunGuideWindow"),
        ("LagMarkWindow", "Overlays/LagMarkWindow"),
        ("ModesMenuWindow", "Overlays/ModesMenuWindow"),
        ("NoteMovePreviewWindow", "Overlays/NoteMovePreviewWindow"),
        ("NoteNoticeWindow", "Overlays/NoteNoticeWindow"),
        ("NotePlaceHereWindow", "Overlays/NotePlaceHereWindow"),
        ("NoteWindow", "Overlays/NoteWindow"),
        ("QuickActionsGridWindow", "Overlays/QuickActionsGridWindow"),
        ("SplashWindow", "Overlays/SplashWindow"),
        ("StatusCardWindow", "Overlays/StatusCardWindow"),
    ];

    /// <summary>
    /// Types the tests hand to Prepare that are NOT in <see cref="OpacityPreparedWindows"/>, each with
    /// the reason and the exact removal trigger. One entry per TYPE, never per site; an entry that is
    /// no longer seen fails the completeness pin, so the table cannot rot. The table must stay EMPTY:
    /// a new exemption needs its own decision.
    /// </summary>
    private static readonly Dictionary<string, string> PrepareExceptions = new(StringComparer.Ordinal);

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
            var code = NoVisibleTestWindowGuardTests.StripCommentsAndStrings(File.ReadAllText(ProductCode(stem)));
            // A window's code also builds INNER elements; `new SolidColorBrush(...) { Opacity = … }`
            // is an element's opacity, not the window's. Blank object-initializer bodies first
            // (NotePlaceHereWindow and NoteWindow have one), then apply the own-write pattern.
            code = StripObjectInitializerBodies(code);
            Check.WithCustomMessage($"{name} writes the window's own Opacity: Opacity = 0 no longer hides it in a test")
                .That(ownWrite.IsMatch(code)).IsFalse();
        }
    }

    /// <summary>
    /// The behavioural half for the note window, which redraws itself on every state change: a prepared
    /// note stays at Opacity 0 through every state. The source pin above sees only a direct write in the
    /// window's own file; this also catches one that reaches a redraw through a base class or a helper.
    /// A write from <c>NoteManager</c> is outside both. The window is never shown.
    /// </summary>
    [StaFact]
    public void APreparedNoteWindow_StaysAtOpacityZero_ThroughEveryState()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        var note = InvisibleTestWindow.Prepare(new NoteWindow("opacity-states"));
        try
        {
            void Step(string name, Action act)
            {
                act();
                Check.WithCustomMessage($"NoteWindow raised its own Opacity on '{name}': Opacity = 0 no longer hides it in a test")
                    .That(note.Opacity).IsEqualTo(0.0);
            }

            Step("loaded", () => note.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent)));
            Step("edit", () => note.SetState(NoteState.Edit));
            Step("text", () => note.SetText("note"));
            Step("text size", () => note.SetTextSize(36));
            Step("display", () => note.SetState(NoteState.Display));
            Step("controls revealed", () => note.SetRevealed(true));
            Step("controls hidden", () => note.SetRevealed(false));
            Step("badge", () => note.SetBadge(2));
            Step("move", () => note.SetState(NoteState.Move));
            Check.WithCustomMessage("the Move redraw did not run, so this test would prove nothing")
                .That(note.CardBorderForTest!.Opacity).IsEqualTo(0.6);
            Step("move left", () => note.SetState(NoteState.Display));
            Step("undo chip", () => note.SetState(NoteState.PendingUndo));
        }
        finally { note.Close(); }
    }

    /// <summary>
    /// The completeness ratchet for D9: every window type the tests hand to the Opacity recipe must be
    /// declared in <see cref="OpacityPreparedWindows"/>. The derived set is a source scan (wrapped
    /// construction, or a same-member <c>Prepare(window)</c>); known limit: a type reached only through another file's helper or a
    /// cross-member field is not followed — the shipped helper calls resolve to declared types.
    /// </summary>
    [Fact]
    public void TheOpacityPreparedWindowsList_CoversEveryTypeTheTestsHandToPrepare()
    {
        var declared = OpacityPreparedWindows.Select(w => w.Name).ToHashSet(StringComparer.Ordinal);
        var seen = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (relative, text) in TestSources())
            foreach (var (type, member, line) in NoVisibleTestWindowGuardTests.OpacityPreparedWindowUses(text))
            {
                if (type == nameof(Window)) continue;      // a plain Window has no product type to classify
                if (!seen.TryGetValue(type, out var sites)) seen[type] = sites = [];
                sites.Add($"{relative}:{line} {member}");
            }

        var unclassified = seen.Keys
            .Where(t => !declared.Contains(t) && !PrepareExceptions.ContainsKey(t))
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToList();
        Check.WithCustomMessage(
                "A test hands a window type to InvisibleTestWindow.Prepare, but the type is not in " +
                "OpacityPreparedWindows. The Opacity = 0 recipe is only safe while " +
                "the product never rewrites the window's Opacity: if it never does, add the type to " +
                "OpacityPreparedWindows (with its stem); if it does, that recipe cannot hide it — switch the " +
                "test to InvisibleTestWindow.PrepareRing (CursorCircleWindow) or PrepareCloaked / an off-screen " +
                "recipe (every other own-Opacity window). PrepareExceptions must stay empty: a new exemption " +
                "needs its own decision. Types: " +
                string.Join("; ", unclassified.Select(t => $"{t} ({string.Join(", ", seen[t])})")))
            .That(unclassified).IsEmpty();

        foreach (var (type, reason) in PrepareExceptions)
        {
            Check.WithCustomMessage($"classification '{type}' needs a reason").That(reason.Length).IsStrictlyGreaterThan(20);
            Check.WithCustomMessage($"classification '{type}' names a type no test hands to Prepare: remove it")
                .That(seen.ContainsKey(type)).IsTrue();
            Check.WithCustomMessage($"classification '{type}': the product no longer writes the window's own Opacity: move it to OpacityPreparedWindows and delete this entry")
                .That(OwnOpacityWrite.IsMatch(StripObjectInitializerBodies(
                    NoVisibleTestWindowGuardTests.StripCommentsAndStrings(File.ReadAllText(ProductCode($"Overlays/{type}")))))).IsTrue();
            Check.WithCustomMessage($"classification '{type}' must be a real App window type")
                .That(WindowTypes()).Contains(type);
        }

        // Any exemption is a deliberate decision, not a bucket: the table must stay empty.
        Check.WithCustomMessage(
                "PrepareExceptions must stay empty: a new Opacity exemption needs its own decision")
            .That(PrepareExceptions.Keys).IsEmpty();
    }

    /// <summary>
    /// The ring-specific half of the ratchet: <c>CursorCircleWindow</c> writes its own Opacity, so no test
    /// may hand it to Prepare. The helper also throws at runtime; this pin fails a source even when the
    /// offending test is filtered out of the run. <c>PrepareRing</c> is the only accepted recipe.
    /// </summary>
    [Fact]
    public void NoTest_PreparesTheCursorRingWithTheOpacityRecipe()
    {
        var sites = new List<string>();
        foreach (var (relative, text) in TestSources())
            foreach (var (type, member, line) in NoVisibleTestWindowGuardTests.OpacityPreparedWindowUses(text))
                if (type == nameof(CursorCircleWindow))
                    sites.Add($"{relative}:{line} {member}");

        Check.WithCustomMessage(
                "A test hands CursorCircleWindow to InvisibleTestWindow.Prepare: the ring writes its own Opacity " +
                "(quiet and pinned), so Opacity = 0 cannot hide it. Use InvisibleTestWindow.PrepareRing(ring): " +
                "off-screen, with no skip. Sites: " + string.Join("; ", sites))
            .That(sites).IsEmpty();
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
    public void TheWindowsPreparedByOpacity_AreDeclaredLayered()
    {
        // NoteMovePreviewWindow, NoteNoticeWindow, NotePlaceHereWindow and NoteWindow are
        // code-built (no .xaml): they declare AllowsTransparency = true in their constructor.
        // Everything else keeps it in XAML.
        foreach (var (name, stem) in OpacityPreparedWindows)
        {
            var xaml = ProductFileOrNull($"{stem}.xaml");
            if (xaml is not null)
            {
                Check.WithCustomMessage($"{name}.xaml must keep AllowsTransparency=\"True\"")
                    .That(File.ReadAllText(xaml)).Contains("AllowsTransparency=\"True\"");
                continue;
            }

            Check.WithCustomMessage($"{name} is code-built: its constructor must keep AllowsTransparency = true")
                .That(File.ReadAllText(ProductCode(stem))).Contains("AllowsTransparency = true");
        }
    }

    [Fact]
    public void TheWindowsPreparedByOpacity_HaveNoWindowOpacityAnimationSetterOrTriggerInXaml()
    {
        // The C# pins cannot see XAML: a Loaded storyboard, a style Setter or a trigger could raise the window's
        // Opacity after the show. A <Setter Property="Opacity"> is rejected outright. An animation is only a
        // window-opacity animation when it has NO Storyboard.TargetName: a named target is an element INSIDE the
        // window (SplashWindow's reveal), which the Opacity = 0 recipe does not care about. Code-built windows
        // have no XAML to scan.
        foreach (var (name, stem) in OpacityPreparedWindows)
        {
            var path = ProductFileOrNull($"{stem}.xaml");
            if (path is null) continue;
            var xaml = Regex.Replace(File.ReadAllText(path), @"<!--.*?-->", "", RegexOptions.Singleline);
            var root = Regex.Match(xaml, @"<(?![?!/])[^>]*>", RegexOptions.Singleline).Value;
            Check.WithCustomMessage($"{name}.xaml: the root element sets Opacity").That(Regex.IsMatch(root, @"\sOpacity\s*=")).IsFalse();
            Check.WithCustomMessage($"{name}.xaml: a Setter targets Opacity")
                .That(Regex.IsMatch(xaml, @"<Setter\b[^>]*\bProperty\s*=\s*""Opacity""")).IsFalse();
            foreach (Match animation in Regex.Matches(xaml, @"<\w[^>]*\bTargetProperty\s*=\s*""[^""]*Opacity[^>]*>", RegexOptions.Singleline))
            {
                var element = animation.Value;
                if (!Regex.IsMatch(element, @"TargetProperty\s*=\s*""[^""]*Opacity")) continue;
                Check.WithCustomMessage($"{name}.xaml: an animation targets the window's own Opacity: {element}")
                    .That(Regex.IsMatch(element, @"Storyboard\.TargetName\s*=")).IsTrue();
            }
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
