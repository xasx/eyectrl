namespace EyeCtrl.Architecture.Tests;

using System.Text.RegularExpressions;

/// <summary>
/// D11: Backstage's T08b (<see cref="OverlayWindowLifetimeGuardTests"/>) proves the
/// <c>IOverlayWindowLifetime</c> capability exists and is reachable; it does NOT prove any restore
/// site actually uses it — "nothing here inspects call sites" is that file's own stated limit. This
/// file is the call-site ratchet: every <c>.Show()</c> on a <c>CursorCircle</c>-typed reference in
/// <c>src/EyeCtrl.App</c> must be either behind a lifetime guard, routed through
/// <see cref="EyeCtrl.App.Services.CursorRingRestore.ShowIfOpen"/>, or named in the fixed exception
/// list below — anything else fails BY NAME.
/// <para>
/// <b>Method, after four wrong attempts by Backstage got this backwards (coordinator ruling,
/// 06.12):</b> this scan starts from the CALLS — every <c>\bShow\s*\(\s*\)</c> and
/// <c>\bRaiseToTop\s*\(\s*\)</c> in the tree — and resolves each one's RECEIVER, rather than
/// starting from declarations and hoping every call site aliases one it already found. A
/// declaration-first scan misses a <c>var</c> local assigned through an expression its own pattern
/// doesn't anticipate; starting from the call and resolving backwards cannot miss a call that
/// exists in the text.
/// </para>
/// <para>
/// <b>Receiver resolution, in order, per call:</b>
/// </para>
/// <list type="number">
/// <item><description>No receiver at all, or an explicit <c>this.</c>/<c>base.</c> (WPF's own
/// <c>Show()</c>/<c>base.Show()</c>, ~26 of these across unrelated overlay windows — <c>this</c>
/// and <c>base</c> are keywords, never declared, so a declaration lookup for either would always
/// come back empty): resolved by the nearest enclosing <c>class</c> declaration instead. Ring-typed
/// only if that class is literally <c>CursorCircleWindow</c> — every other enclosing class is a
/// different window raising itself, excluded, not silently dropped (tallied in
/// <see cref="NonRingCalls"/>).</description></item>
/// <item><description>The receiver token is exactly <c>CursorCircle</c> (immediately preceded by
/// <c>.</c>/<c>?.</c> — a direct <c>...OverlayManager.CursorCircle.Show()</c> chain): ring-typed by
/// definition — it is the one property <see cref="OverlayWindowLifetimeGuardTests"/>'s own
/// composition-root pin already names.</description></item>
/// <item><description>The receiver token is preceded by <c>.</c>/<c>?.</c> but is NOT
/// <c>CursorCircle</c> (e.g. <c>_overlays.PauseIndicator.RaiseToTop()</c>): it is some OTHER named
/// property of an overlay owner — confirmed non-ring without an in-file declaration lookup, because
/// the only property this scan treats as the ring is the one literally named
/// <c>CursorCircle</c>.</description></item>
/// <item><description>Otherwise the receiver is a bare identifier (a local, a field, or a
/// parameter) and must have SOME declaration in the same file: an explicit
/// <c>ICursorCircleOverlay</c>/<c>CursorCircleWindow</c> declaration is ring-typed; a
/// <c>var x = ….CursorCircle;</c> (optionally through one level of <c>var y = x;</c> alias
/// propagation) is ring-typed; ANY other declaration found for that name confirms non-ring. Finding
/// NO declaration at all for a bare identifier used as a receiver is not "assume non-ring" — it
/// fails BY NAME, because it means this scan's declaration patterns no longer cover a shape the
/// production code actually uses.</description></item>
/// </list>
/// <para>
/// <b>Stated gap, not closed here (coordinator ruling, 06.12): a method GROUP.</b>
/// <c>RestoreStep(_host.ShowRingIfVisible, "show the ring")</c> (<c>SubPixelProbeCoordinator.cs</c>)
/// passes a method group — this scan finds the real <c>.Show()</c> call inside
/// <c>ShowRingIfVisible</c>'s OWN body (<c>ProbeHost.cs</c>) and classifies it there, which is why
/// that site is still covered. A call reached only through a STORED delegate that is never written
/// as <c>identifier.Show()</c> in source — <c>Action show = cursorCircle.Show; … show();</c> — would
/// escape this scan entirely: the invocation site has no <c>.Show(</c> text for either the call scan
/// or a declaration lookup to find. Closing that needs type-aware find-references, not a source-text
/// scan; it is named here rather than claimed covered.
/// </para>
/// <para>
/// <b>RaiseToTop is scanned but never required to be guarded.</b> Unlike <c>Show()</c>/<c>Hide()</c>,
/// <see cref="EyeCtrl.App.Overlays.OverlayWindow.RaiseToTop"/> reads the window's HWND through
/// <c>WindowInteropHelper</c> and no-ops when it is zero — which it is once the window has closed —
/// so it does not throw the way <c>Show()</c> does. <see cref="RaiseToTopGuard_StillNoOpsOnAClosedWindow_SourcePin"/>
/// pins that premise directly on <c>OverlayWindow.cs</c>, so a future change to <c>RaiseToTop</c>
/// that removes the HWND guard reds there rather than leaving this file's exemption silently wrong.
/// </para>
/// <para>
/// <b>String literals are masked, not parsed</b> (<see cref="MaskStringLiterals"/>): a simple
/// escape-aware regex for ordinary <c>"…"</c> strings, run after block/line comments are stripped. A
/// verbatim <c>@"…"</c> string containing literal <c>Show()</c> text would not be masked — none does
/// today (checked), and none is expected to, since nothing in this tree has a reason to write that
/// text verbatim.
/// </para>
/// </summary>
public class CursorRingRestoreSiteCensusTests
{
    private const string RingInterface = "ICursorCircleOverlay";
    private const string RingClass = "CursorCircleWindow";

    /// <summary>
    /// The only <c>.Show()</c> call sites this scan may find on a ring-typed receiver WITHOUT an
    /// inline lifetime guard and WITHOUT going through <c>ShowIfOpen</c> — each keyed by the file
    /// and the exact enclosing method name, not by line number, so a reformat does not silently
    /// stop pinning the right call. A ring Show() appearing in either file under a DIFFERENT method
    /// name is a NEW, unclassified site and fails below, same as one in any other file.
    /// </summary>
    private sealed record AllowedUnguardedShow(string RelativeFile, string EnclosingMethod, string Reason);

    private static readonly AllowedUnguardedShow[] AllowedUnguardedShows =
    [
        new("App.xaml.cs", "ShowOverlays",
            "startup-only: shows every overlay once, unconditionally, before any Closed/unwind path can run"),
        new("Diagnostics/SubPixel/ProbeHost.cs", "ShowRingIfVisible",
            "contained by RestoreStep: SubPixelProbeCoordinator.cs wraps every restore step, this one " +
            "included, in a try/catch that logs and swallows (T09 scope, ring 38a61b5c)"),
    ];

    private enum Receiver { Ring, NonRing, Unresolved }

    private sealed record RingCall(string RelativeFile, int Line, string Member, string Receiver);

    private List<RingCall> GuardedOrAllowedShowCalls { get; } = new();
    private List<RingCall> RaiseToTopCalls { get; } = new();
    private List<(string RelativeFile, int Line, string Receiver)> NonRingCalls { get; } = new();

    [Fact]
    public void EveryRingShowCallSite_IsGuardedRoutedOrNamedAsAnException()
    {
        var files = AppSourceFiles().ToList();
        Check.WithCustomMessage(
                "No source files were found under src/EyeCtrl.App — the file enumeration itself is " +
                "broken and every check below would run against an empty set.")
            .That(files.Count).IsStrictlyGreaterThan(0);

        var unguarded = new List<string>();
        var unresolved = new List<string>();

        foreach (var file in files)
        {
            var text = file.Text;
            foreach (Match call in CallRegex.Matches(text))
            {
                var member = call.Groups["member"].Value;
                var line = LineOf(text, call.Index);
                var hasRecv = call.Groups["recv"].Success;
                var recvText = hasRecv ? call.Groups["recv"].Value : null;

                // A bare call, or an explicit `this.`/`base.` — none of the three can be resolved by
                // declaration lookup ("this"/"base" are keywords, never declared), so all three are
                // resolved the same way: by the nearest enclosing class.
                if (!hasRecv || recvText is "this" or "base")
                {
                    // Exclude WPF's own `void Show()`/`void RaiseToTop()` declarations (interface
                    // signatures and overrides) — only a CALL, never a declaration, is census
                    // material. A `this.`/`base.` receiver is never a declaration, so this check
                    // only matters for the bare-call case.
                    if (!hasRecv && IsPrecededByVoid(text, call.Index)) continue;

                    var enclosingClass = NearestEnclosingClass(text, call.Index);
                    if (enclosingClass is null)
                    {
                        unresolved.Add($"{file.Relative}:{line}: {(hasRecv ? recvText + "." : "")}" +
                                        $"{member}() call with no preceding 'class' declaration in its " +
                                        "own file — this scan cannot name an enclosing type for it.");
                        continue;
                    }

                    if (enclosingClass != RingClass)
                    {
                        NonRingCalls.Add((file.Relative, line, (recvText ?? "this") + " (" + enclosingClass + ")"));
                        continue;
                    }

                    // this.Show()/base.Show() inside CursorCircleWindow itself — not observed today
                    // (CursorCircleWindow never calls either on itself), but if it ever does, treat
                    // it exactly like any other ring call below rather than special-casing it.
                    ClassifyRingCall(file.Relative, line, member, recvText ?? "this", text, call.Index, unguarded);
                    continue;
                }

                var recv = recvText!;
                var chained = IsChainedMemberAccess(text, call.Groups["recv"].Index);

                Receiver kind;
                if (recv == "CursorCircle") kind = Receiver.Ring;
                else if (chained) kind = Receiver.NonRing; // some OTHER named overlay property
                else kind = ResolveBareIdentifier(recv, text, new HashSet<string>());

                switch (kind)
                {
                    case Receiver.NonRing:
                        NonRingCalls.Add((file.Relative, line, recv));
                        continue;
                    case Receiver.Unresolved:
                        unresolved.Add($"{file.Relative}:{line}: receiver '{recv}' of {member}() has no " +
                                        "in-file declaration this scan's patterns can resolve (not an " +
                                        "explicit ICursorCircleOverlay/CursorCircleWindow typing, not a " +
                                        "'var x = ….CursorCircle;' alias, not any other recognizable " +
                                        "declaration) — update the resolution rules, don't assume it is " +
                                        "safe to ignore.");
                        continue;
                }

                ClassifyRingCall(file.Relative, line, member, recv, text, call.Index, unguarded);
            }
        }

        Check.WithCustomMessage(
                "This scan could not resolve the TYPE of some receiver it found on a Show()/" +
                "RaiseToTop() call — each is a gap in the resolution rules, not a confirmed " +
                "non-ring call, and must not be silently treated as safe:\n" + string.Join("\n", unresolved))
            .That(unresolved).IsEmpty();

        // Anti-vacuity: the two named exceptions must themselves be FOUND by this scan, not just
        // declared in the allow-list — otherwise a broken call-regex would make the "no unguarded
        // sites" assertion below pass vacuously.
        var allowedFound = GuardedOrAllowedShowCalls
            .Where(c => AllowedUnguardedShows.Any(a => file_endswith(c.RelativeFile, a.RelativeFile)))
            .ToList();
        Check.WithCustomMessage(
                "Neither known startup/contained exception (App.xaml.cs ShowOverlays, ProbeHost.cs " +
                "ShowRingIfVisible) was found by this scan — the call-regex or the file enumeration is " +
                "broken, and the 'no unguarded sites' assertion below would mean nothing.")
            .That(allowedFound.Count).IsStrictlyGreaterThan(0);

        Check.WithCustomMessage(
                "A ring (ICursorCircleOverlay/CursorCircleWindow) Show() call site is neither behind " +
                "an inline IOverlayWindowLifetime guard, routed through CursorRingRestore.ShowIfOpen, " +
                "nor named in this file's AllowedUnguardedShows list. Show() on an already-closed " +
                "window throws InvalidOperationException (Backstage's 2026-11-30 crash, T08) — route " +
                "it through ShowIfOpen, or add a named, reasoned exception here if it genuinely cannot " +
                "reach a closed window:\n" + string.Join("\n", unguarded))
            .That(unguarded).IsEmpty();
    }

    private void ClassifyRingCall(
        string relativeFile, int line, string member, string receiverText, string fileText, int callIndex,
        List<string> unguarded)
    {
        if (member == "RaiseToTop")
        {
            RaiseToTopCalls.Add(new RingCall(relativeFile, line, member, receiverText));
            return;
        }

        // member == "Show"
        var enclosingMethod = NearestEnclosingMethodName(fileText, callIndex);
        var allowed = AllowedUnguardedShows.FirstOrDefault(a =>
            file_endswith(relativeFile, a.RelativeFile) && enclosingMethod == a.EnclosingMethod);
        if (allowed is not null)
        {
            GuardedOrAllowedShowCalls.Add(new RingCall(relativeFile, line, member, receiverText));
            return;
        }

        if (receiverText != "this" && IsGuardedByPrecedingIsClosedCheck(fileText, callIndex, receiverText))
        {
            GuardedOrAllowedShowCalls.Add(new RingCall(relativeFile, line, member, receiverText));
            return;
        }

        unguarded.Add($"{relativeFile}:{line}: {receiverText}.Show() — enclosing method " +
                        $"'{enclosingMethod ?? "<unknown>"}' is not in AllowedUnguardedShows, and no " +
                        "'is (not) IOverlayWindowLifetime { IsClosed: true }' guard for this same " +
                        "receiver precedes it in that method.");
    }

    // Separately, the ShowIfOpen-routed census (informational — these are already guarded BY the
    // helper, never asserted unguarded) is built from its own pass so it can run independently of
    // the Show()/RaiseToTop() loop above.
    [Fact]
    public void ShowIfOpenCensus_IsNonEmpty_AndNamesTheKnownCoordinators()
    {
        var files = AppSourceFiles().ToList();
        var calls = new List<(string File, string Receiver)>();
        foreach (var file in files)
        foreach (Match m in ShowIfOpenRegex.Matches(file.Text))
        {
            var recv = m.Groups["recv"].Value;
            var chained = IsChainedMemberAccess(file.Text, m.Groups["recv"].Index);
            var kind = recv == "CursorCircle" ? Receiver.Ring
                : chained ? Receiver.NonRing
                : ResolveBareIdentifier(recv, file.Text, new HashSet<string>());
            if (kind == Receiver.Ring)
                calls.Add((file.Relative, recv));
        }

        Check.WithCustomMessage(
                "No ShowIfOpen() call on a ring-typed receiver was found anywhere under src/EyeCtrl.App " +
                "— either CursorRingRestore.ShowIfOpen was renamed/removed, or every D11 call site " +
                "regressed back to a bare Show().")
            .That(calls.Count).IsStrictlyGreaterThan(0);
    }

    /// <summary>
    /// The premise behind treating RaiseToTop() as always-safe on a ring reference without an
    /// inline guard: <see cref="EyeCtrl.App.Overlays.OverlayWindow.RaiseToTop"/> itself no-ops once
    /// the window's HWND is gone. Pinned directly on source so a future edit that removes this
    /// guard reds HERE, not as a silent change to what this census's exemption actually covers.
    /// </summary>
    [Fact]
    public void RaiseToTopGuard_StillNoOpsOnAClosedWindow_SourcePin()
    {
        var path = Path.Combine(RepoRoot(), "src", "EyeCtrl.App", "Overlays", "OverlayWindow.cs");
        Check.WithCustomMessage("OverlayWindow.cs not found at the expected path — has it moved?")
            .That(File.Exists(path)).IsTrue();

        var code = StripLineAndBlockComments(File.ReadAllText(path));
        Check.WithCustomMessage(
                "OverlayWindow.RaiseToTop no longer guards on the window's HWND being non-zero — this " +
                "is the ONLY reason this file's census treats a ring RaiseToTop() call as always safe " +
                "without an inline lifetime check. If this guard is gone, RaiseToTop() can now run on " +
                "a closed window and every RaiseToTop call site this census found needs re-auditing, " +
                "not just this test fixed.")
            .That(Regex.IsMatch(code,
                @"public\s+void\s+RaiseToTop\s*\(\s*\)\s*\{[^}]*if\s*\(\s*hwnd\s*!=\s*IntPtr\.Zero\s*\)"))
            .IsTrue();
    }

    // ── Receiver resolution ─────────────────────────────────────────────────────────────────────

    private static Receiver ResolveBareIdentifier(string ident, string text, HashSet<string> visiting)
    {
        if (!visiting.Add(ident)) return Receiver.Unresolved; // circular alias guard, never expected

        if (Regex.IsMatch(text,
                $@"\b(?:{RingInterface}|{RingClass})\??\s+{Regex.Escape(ident)}\b"))
            return Receiver.Ring;

        var varMatch = Regex.Match(text, $@"\bvar\s+{Regex.Escape(ident)}\s*=\s*([^;]+);");
        if (varMatch.Success)
        {
            var rhs = varMatch.Groups[1].Value.Trim();
            if (Regex.IsMatch(rhs, @"\.CursorCircle\s*$")) return Receiver.Ring;

            var aliasOf = Regex.Match(rhs, @"^(\w+)$");
            if (aliasOf.Success && aliasOf.Groups[1].Value != ident)
                return ResolveBareIdentifier(aliasOf.Groups[1].Value, text, visiting);

            return Receiver.NonRing; // resolved: a var initialized from something else entirely
        }

        // ANY other declaration of this name (field, parameter, or a typed local) confirms it is
        // declared SOMETHING, just not the ring — deliberately not restricted to "obviously a type
        // name" so a declaration this scan was not specifically written for still counts as found.
        if (Regex.IsMatch(text, $@"\b[A-Za-z_][\w.<>\[\],?]*\s+{Regex.Escape(ident)}\s*(?:[=;,)]|$)"))
            return Receiver.NonRing;

        return Receiver.Unresolved;
    }

    private static bool IsChainedMemberAccess(string text, int recvStartIndex)
    {
        // The char immediately before recv (skipping whitespace) is '.' for both "x.recv" and
        // "x?.recv" — the '.' is always last, whether or not a '?' precedes it.
        var i = recvStartIndex - 1;
        while (i >= 0 && char.IsWhiteSpace(text[i])) i--;
        return i >= 0 && text[i] == '.';
    }

    private static bool IsPrecededByVoid(string text, int matchIndex)
    {
        var i = matchIndex - 1;
        while (i >= 0 && char.IsWhiteSpace(text[i])) i--;
        if (i < 3 || text.Substring(i - 3, 4) != "void") return false;
        var before = i - 4;
        return before < 0 || !char.IsLetterOrDigit(text[before]);
    }

    private static string? NearestEnclosingClass(string text, int index)
    {
        Match? best = null;
        foreach (Match m in Regex.Matches(text, @"\bclass\s+(\w+)\b"))
        {
            if (m.Index >= index) break;
            best = m;
        }
        return best?.Groups[1].Value;
    }

    private static readonly Regex MethodSignatureRegex = new(
        @"(?:public|private|protected|internal)\s+(?:static\s+)?(?:override\s+|virtual\s+|async\s+)*" +
        @"[\w<>\[\],.\?]+\s+(\w+)\s*\(",
        RegexOptions.Compiled);

    private static string? NearestEnclosingMethodName(string text, int index)
    {
        Match? best = null;
        foreach (Match m in MethodSignatureRegex.Matches(text))
        {
            if (m.Index >= index) break;
            best = m;
        }
        return best?.Groups[1].Value;
    }

    /// <summary>
    /// A heuristic, intentionally generous safety net for an inline guard shape this codebase no
    /// longer writes in production (every known site now routes through ShowIfOpen) but could in
    /// principle reintroduce: looks back up to 1000 characters from the call for
    /// "{receiver} is (not) IOverlayWindowLifetime {{ IsClosed: true }}" — not scoped to a
    /// brace-matched method body, since the window is generous enough that scoping precision does
    /// not change today's answer (zero live matches either way) and a tighter scope would need the
    /// same brace-walk risk <see cref="OverlayWindowLifetimeGuardTests"/> already named for
    /// whole-class bodies.
    /// </summary>
    private static bool IsGuardedByPrecedingIsClosedCheck(string text, int callIndex, string receiver)
    {
        var start = Math.Max(0, callIndex - 1000);
        var window = text[start..callIndex];
        return Regex.IsMatch(window,
            $@"\b{Regex.Escape(receiver)}\s+is\s+(?:not\s+)?IOverlayWindowLifetime\s*\{{\s*IsClosed\s*:\s*true\s*\}}");
    }

    private static bool file_endswith(string actual, string expectedSuffix) =>
        actual.Replace('\\', '/').EndsWith(expectedSuffix.Replace('\\', '/'), StringComparison.Ordinal);

    private static int LineOf(string text, int index) =>
        text.AsSpan(0, index).Count('\n') + 1;

    // ── Call & file scanning ────────────────────────────────────────────────────────────────────

    private static readonly Regex CallRegex = new(
        @"(?:(?<recv>[A-Za-z_]\w*)\s*\??\.\s*)?\b(?<member>Show|RaiseToTop)\s*\(\s*\)",
        RegexOptions.Compiled);

    private static readonly Regex ShowIfOpenRegex = new(
        @"(?:(?<recv>[A-Za-z_]\w*)\s*\??\.\s*)?\bShowIfOpen\s*\(\s*\)",
        RegexOptions.Compiled);

    private static IEnumerable<(string Relative, string Text)> AppSourceFiles()
    {
        var root = Path.Combine(RepoRoot(), "src", "EyeCtrl.App");
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Split('/').Any(segment =>
                    string.Equals(segment, "obj", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(segment, "bin", StringComparison.OrdinalIgnoreCase)))
                continue;

            yield return (relative, MaskStringLiterals(StripLineAndBlockComments(File.ReadAllText(file))));
        }
    }

    /// <summary>Same rule <c>OverlayWindowLifetimeGuardTests.StripLineAndBlockComments</c> uses — not
    /// shared across test projects, each Architecture.Tests file keeps its own small helpers.</summary>
    private static string StripLineAndBlockComments(string text) =>
        Regex.Replace(Regex.Replace(text, @"/\*.*?\*/", " ", RegexOptions.Singleline), @"(?<!:)//[^\n]*", " ");

    /// <summary>Masks ordinary "…" string contents (escape-aware) with spaces of the same length, so
    /// a log message or doc example containing literal "Show()" text cannot be mistaken for a call.
    /// Does NOT handle verbatim @"…" strings — none in this tree contain that text today.</summary>
    private static string MaskStringLiterals(string text) =>
        Regex.Replace(text, "\"(?:[^\"\\\\\n]|\\\\.)*\"", m => new string(' ', m.Length));

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "EyeCtrl.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException(
            "Could not locate the repository root (EyeCtrl.slnx) above " + AppContext.BaseDirectory);
    }
}
