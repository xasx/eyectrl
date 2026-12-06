namespace EyeCtrl.Architecture.Tests;

using System.Text.RegularExpressions;

/// <summary>
/// D11: Backstage's T08b (<see cref="OverlayWindowLifetimeGuardTests"/>) proves the
/// <c>IOverlayWindowLifetime</c> capability exists and is reachable; it does NOT prove any restore
/// site actually uses it — "nothing here inspects call sites" is that file's own stated limit. This
/// file is the call-site ratchet: every <c>.Show()</c> on a <c>CursorCircle</c>-typed reference in
/// <c>src/EyeCtrl.App</c> must be either routed through
/// <see cref="EyeCtrl.App.Services.CursorRingRestore.ShowIfOpen"/> or named in the fixed exception
/// list below — anything else fails BY NAME.
/// <para>
/// <b>Method, after four wrong attempts by Backstage got this backwards (coordinator ruling,
/// 06.12):</b> this scan starts from the CALLS — every <c>\bShow\s*\(\s*\)</c> and
/// <c>\bRaiseToTop\s*\(\s*\)</c> in the tree — and resolves each one's RECEIVER, rather than
/// starting from declarations and hoping every call site aliases one it already found.
/// </para>
/// <para>
/// <b>What "resolving the receiver" actually guarantees (review-01, f6a421fa):</b> every call this
/// scan finds is placed into exactly one of three buckets — a confirmed ring call (classified
/// below), a confirmed non-ring call (<see cref="NonRingCalls"/>), or <c>unresolved</c>, which FAILS
/// the test. There is no fourth, silent bucket. A receiver this scan cannot reduce to a simple
/// identifier — a cast, a null-forgiving <c>!</c>, an indexer — is NOT assumed to be an implicit
/// <c>this</c> call; it fails unresolved (finding 1). An identifier's declaration is resolved to the
/// NEAREST one preceding the call, not the first one anywhere in the file (finding 2) — reusing a
/// local name across two methods, one holding the toolbar and the other the ring, resolves each call
/// against ITS OWN nearest declaration.
/// </para>
/// <para>
/// <b>Receiver resolution, in order, per call:</b>
/// </para>
/// <list type="number">
/// <item><description>A receiver expression that is not a bare identifier — the character
/// immediately before <c>.Show(</c>/<c>.RaiseToTop(</c> (skipping whitespace) is <c>.</c>, but
/// <c>CallRegex</c>'s optional identifier group did not capture anything, because the receiver is a
/// cast (<c>((CursorCircleWindow)x).Show()</c>), an indexer, or similar: this scan cannot name its
/// type, so it fails <c>unresolved</c> rather than being mistaken for a bare <c>this.Show()</c> —
/// UNLESS the exact FILE and the exact RECEIVER TEXT (a short substring immediately before the
/// call, e.g. <c>((Window)window)</c>) are both named in <see cref="ConfirmedNonRingCastReceivers"/>,
/// a short, human-read, found-exactly-once list for the one such call this scan found in real
/// production code (<c>SplashThreadLauncher.cs</c>'s <c>((Window)window).Show()</c>, nothing to do
/// with the ring). Keying on the receiver text too (review-02 finding 4) means a SECOND, DIFFERENT
/// cast landing in the same file still fails its own <c>unresolved</c> rather than being silently
/// counted against this entry. A null-forgiving dereference (<c>cursorCircle!.Show()</c>) does NOT
/// hit this path at all — <c>CallRegex</c> matches straight through the <c>!</c> and resolves the
/// identifier normally.</description></item>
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
/// parameter). This scan collects every candidate declaration for that name in the file — an
/// explicit <c>ICursorCircleOverlay</c>/<c>CursorCircleWindow</c> typing, a <c>var x = ….CursorCircle;</c>
/// alias, or any other declaration shape — and picks whichever one sits NEAREST BEFORE the call
/// (<see cref="LastMatchBefore"/>), not the first one anywhere in the file. A ring declaration wins
/// only if it is the nearest; a same-named non-ring declaration closer to the call shadows it, and
/// vice versa. An alias (<c>var y = x;</c>) propagates by resolving <c>x</c> nearest before the alias's
/// OWN declaration, one level. Finding NO declaration at all for a bare identifier used as a receiver
/// is not "assume non-ring" — it fails BY NAME, because it means this scan's declaration patterns no
/// longer cover a shape the production code actually uses.</description></item>
/// </list>
/// <para>
/// <b>Stated gaps, not closed here</b> (review-01 finding 6 + the coordinator's 06.12 ruling on
/// method groups):
/// </para>
/// <list type="bullet">
/// <item><description>A method reached only through a method GROUP, like
/// <c>RestoreStep(_host.ShowRingIfVisible, "show the ring")</c> (<c>SubPixelProbeCoordinator.cs</c>),
/// IS covered: this scan finds the real <c>.Show()</c> call inside <c>ShowRingIfVisible</c>'s own
/// body (<c>ProbeHost.cs</c>). A call reached only through a STORED DELEGATE VALUE that is never
/// written as <c>identifier.Show()</c> in source — <c>Action show = cursorCircle.Show; … show();</c>
/// — would escape this scan entirely: the invocation site has no <c>.Show(</c> text for either the
/// call scan or a declaration lookup to find. Closing that needs type-aware find-references, not a
/// source-text scan.</description></item>
/// <item><description>A ring reference typed as a SUPERTYPE reads as non-ring: e.g.
/// <c>if (cursorCircle is System.Windows.Window w) w.Show();</c> resolves <c>w</c> via the generic
/// "any other declaration" fallback (a pattern-matched variable), never as
/// <c>ICursorCircleOverlay</c>/<c>CursorCircleWindow</c>.</description></item>
/// <item><description>A SUBCLASS of <c>CursorCircleWindow</c> showing itself would not be caught by
/// the enclosing-class check in item 2 above, which is a literal name match against
/// <c>CursorCircleWindow</c> only — not <c>IsAssignableFrom</c>. There is no such subclass today and
/// the class is not sealed.</description></item>
/// <item><description><c>.Visibility = Visible</c> writes on the ring window are not scanned at all
/// — only <c>.Show()</c>/<c>.RaiseToTop()</c> calls are. There are zero such writes on the cursor-ring
/// window today.</description></item>
/// <item><description>The bare-identifier "any other declaration" fallback
/// (<see cref="ResolveBareIdentifier"/>'s last regex) also matches non-declaration shapes that happen
/// to look like one textually — <c>return ring;</c>, <c>out ring)</c> — which would read as a
/// confirmed non-ring declaration rather than correctly failing unresolved. Not engineered around:
/// doing so needs the same kind of declaration-vs-usage disambiguation a full parser would give.</description></item>
/// </list>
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
    /// The ONLY <c>.Show()</c> call sites this scan may find on a ring-typed receiver without going
    /// through <c>ShowIfOpen</c> itself — each keyed by the file and the exact enclosing method name,
    /// not by line number, so a reformat does not silently stop pinning the right call. Every entry
    /// must be found EXACTLY once (<see cref="EveryRingShowCallSite_IsGuardedRoutedOrNamedAsAnException"/>'s
    /// closing check) — zero means the exception no longer applies and should be deleted; more than
    /// one means a second, unclassified call is hiding behind this entry's name.
    /// </summary>
    private sealed record AllowedUnguardedShow(string RelativeFile, string EnclosingMethod, string Reason);

    private static readonly AllowedUnguardedShow[] AllowedUnguardedShows =
    [
        new("App.xaml.cs", "ShowOverlays",
            "startup-only: shows every overlay once, unconditionally, before any Closed/unwind path can run"),
        new("Diagnostics/SubPixel/ProbeHost.cs", "ShowRingIfVisible",
            "contained by RestoreStep: SubPixelProbeCoordinator.cs wraps every restore step, this one " +
            "included, in a try/catch that logs and swallows (T09 scope, ring 38a61b5c). Found EXACTLY " +
            "ONCE is the point: T09's agreed shape is to test IsClosed itself (for its own skip log) " +
            "and then call CursorRingRestore.ShowIfOpen — once it does, this call site stops being a " +
            "bare cursorCircle.Show() at all, this entry finds zero matches, and DELETE it then (review-02: " +
            "an inline IsClosed guard WITHOUT routing through ShowIfOpen is still a bare Show() call " +
            "this scan would find, so the entry must stay — with its reason rewritten — rather than " +
            "being deleted in that case)."),
        new("Services/CursorRingRestore.cs", "ShowIfOpen",
            "review-01 finding 3: this IS the guard. Every other site in this file is reached by " +
            "routing through ShowIfOpen, so ShowIfOpen's OWN body is the one place a bare " +
            "cursorCircle.Show() legitimately follows an IsClosed check — behaviourally pinned by " +
            "CursorRingRestoreTests, not re-verified by this structural scan."),
    ];

    /// <summary>
    /// Review-01 finding 1's fix makes a non-identifier receiver (a cast, a null-forgiving
    /// dereference, an indexer) fail <c>unresolved</c> by default. Discovered while fixing that
    /// finding: exactly one REAL production call has this shape today —
    /// <c>((Window)window).Show()</c> in <c>SplashThreadLauncher.cs</c>, casting the splash window
    /// to its own WPF base type, nothing to do with <c>CursorCircleWindow</c>/<c>ICursorCircleOverlay</c>.
    /// Rather than fail the whole scan on an unrelated, pre-existing, correctly-non-ring call, each
    /// entry here is a human-read confirmation, required to be found EXACTLY once — the same
    /// discipline <see cref="AllowedUnguardedShows"/> uses. Review-02 finding 4/nit 4: keyed by file
    /// AND the receiver's own text (<see cref="ReceiverText"/>), not file alone — a SECOND, DIFFERENT
    /// cast landing in the same file must not be silently counted against this entry (which would
    /// read as "found 2" and point at the wrong site); it fails its own, separate
    /// <c>unresolved</c> instead.
    /// </summary>
    private sealed record ConfirmedNonRingCastReceiver(string RelativeFile, string ReceiverText, string Description);

    private static readonly ConfirmedNonRingCastReceiver[] ConfirmedNonRingCastReceivers =
    [
        new("Overlays/SplashThreadLauncher.cs", "((Window)window)",
            "the splash window cast to Window, its own WPF base type; unrelated to the cursor ring " +
            "entirely"),
    ];

    private enum Receiver { Ring, NonRing, Unresolved }

    private sealed record RingCall(string RelativeFile, int Line, string Member, string Receiver);

    private List<RingCall> GuardedOrAllowedShowCalls { get; } = new();
    private List<RingCall> RaiseToTopCalls { get; } = new();
    private List<(string RelativeFile, int Line, string Receiver)> NonRingCalls { get; } = new();

    // Review-02 nit 3: each entry's hits are the LINES found, not just a count, so a "found N"
    // message can name where — and, for N > 1, whether the extra hit really is a second call
    // inside the SAME method or just shares the method name NearestEnclosingMethodName attributed
    // to it (a modifier-less method mis-attributed to the one before it, say).
    private Dictionary<AllowedUnguardedShow, List<int>> AllowedHitLines { get; } = new();
    private Dictionary<ConfirmedNonRingCastReceiver, List<int>> ConfirmedCastHitLines { get; } = new();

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

                if (!hasRecv)
                {
                    // Review-01 finding 1: a receiver that is not a bare identifier — a cast
                    // ((CursorCircleWindow)x).Show(), a null-forgiving x!.Show(), an indexer — leaves
                    // no identifier for CallRegex's optional `recv` group to capture, even though
                    // there IS a receiver expression immediately before the dot. Telling that apart
                    // from a genuinely bare this.Show() is exactly whether a '.' (skipping whitespace)
                    // precedes the call: a true bare call is never preceded by '.' (it follows ';',
                    // '{', '=>', an operator, or start-of-statement whitespace). Fail UNRESOLVED, not
                    // implicit-this — this is a real gap in CallRegex's capture, not a window showing
                    // itself.
                    if (IsChainedMemberAccess(text, call.Index))
                    {
                        // Review-02 finding 4/nit 4: match on the receiver's own TEXT, not just the
                        // file, so a second, different cast landing in the same file cannot be
                        // silently counted against this entry. The snippet is read backwards from
                        // the call so it covers the receiver expression itself, not the whole
                        // enclosing statement.
                        var snippetStart = Math.Max(0, call.Index - 120);
                        var snippet = text[snippetStart..call.Index];
                        var confirmed = ConfirmedNonRingCastReceivers.FirstOrDefault(c =>
                            file_endswith(file.Relative, c.RelativeFile)
                            && snippet.Contains(c.ReceiverText, StringComparison.Ordinal));
                        if (confirmed is not null)
                        {
                            NonRingCalls.Add((file.Relative, line, "(cast, confirmed non-ring: " + confirmed.Description + ")"));
                            if (!ConfirmedCastHitLines.TryGetValue(confirmed, out var lines))
                                ConfirmedCastHitLines[confirmed] = lines = new List<int>();
                            lines.Add(line);
                            continue;
                        }

                        unresolved.Add($"{file.Relative}:{line}: {member}() is called on a receiver " +
                                        "expression this scan's CallRegex cannot capture as a simple " +
                                        "identifier (a cast, a null-forgiving '!', an indexer, or " +
                                        "similar) — it is NOT a bare this/base call despite having no " +
                                        "recv group. Resolve this site by hand: either it is non-ring " +
                                        "(add it to ConfirmedNonRingCastReceivers with a reason) or it " +
                                        "is a ring call that needs routing through ShowIfOpen.");
                        continue;
                    }

                    // Exclude WPF's own `void Show()`/`void RaiseToTop()` declarations (interface
                    // signatures and overrides) — only a CALL, never a declaration, is census
                    // material.
                    if (IsPrecededByVoid(text, call.Index)) continue;

                    ClassifyByEnclosingClass(file.Relative, line, member, "this", text, call.Index,
                        unguarded, unresolved);
                    continue;
                }

                if (recvText is "this" or "base")
                {
                    ClassifyByEnclosingClass(file.Relative, line, member, recvText, text, call.Index,
                        unguarded, unresolved);
                    continue;
                }

                var recv = recvText!;
                var chained = IsChainedMemberAccess(text, call.Groups["recv"].Index);

                Receiver kind;
                if (recv == "CursorCircle") kind = Receiver.Ring;
                else if (chained) kind = Receiver.NonRing; // some OTHER named overlay property
                else kind = ResolveBareIdentifier(recv, text, call.Index, new HashSet<string>());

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

        // Every violation category is accumulated into ONE list and asserted ONCE, rather than
        // fail-fast per category: an unresolved receiver must not mask an unguarded site (or vice
        // versa) found in the SAME run — a developer fixing one category should see every other
        // one still outstanding, and a single unfiltered run should be able to prove every mutant
        // this file's own comment names has teeth, not just whichever category happens to be
        // checked first.
        var violations = new List<string>();
        violations.AddRange(unresolved.Select(u => "[unresolved] " + u));
        violations.AddRange(unguarded.Select(u => "[unguarded] " + u));

        // Review-01 finding 4: each allow-list entry must be found EXACTLY once, not merely "at
        // least one of the entries was found somewhere" — the old >0 anti-vacuity check let a SECOND,
        // unrelated, unclassified ring Show() hide behind an already-allowed method name (a
        // modifier-less method placed right after ShowOverlays, say) by never checking that the
        // single site attributed to that name really was the ONE expected call.
        foreach (var allowed in AllowedUnguardedShows)
        {
            var lines = AllowedHitLines.GetValueOrDefault(allowed) ?? new List<int>();
            if (lines.Count != 1)
                violations.Add($"[allow-list] {allowed.RelativeFile} / {allowed.EnclosingMethod} must " +
                                $"be found EXACTLY ONCE (found {lines.Count}" +
                                (lines.Count > 0 ? ", at line(s) " + string.Join(", ", lines) : "") +
                                "). Zero means the named exception no longer applies — delete the " +
                                "entry, don't leave it pointing at nothing. More than one means a " +
                                "SECOND Show() call was attributed to this (file, enclosing-method-name) " +
                                "pair — it may sit in a genuinely different method that " +
                                "NearestEnclosingMethodName mis-attributed to this name (a " +
                                "modifier-less method right after it, say); check the line(s) above " +
                                "before assuming it is literally inside the same method body. Route " +
                                "it through ShowIfOpen or give it its own named exception.");
        }

        foreach (var confirmed in ConfirmedNonRingCastReceivers)
        {
            var lines = ConfirmedCastHitLines.GetValueOrDefault(confirmed) ?? new List<int>();
            if (lines.Count != 1)
                violations.Add($"[confirmed-cast] {confirmed.RelativeFile} ({confirmed.ReceiverText}: " +
                                $"{confirmed.Description}) must be found EXACTLY ONCE (found " +
                                $"{lines.Count}" + (lines.Count > 0 ? ", at line(s) " + string.Join(", ", lines) : "") +
                                "). Zero means this confirmed-non-ring cast no longer exists in that " +
                                "shape — delete the entry. More than one means a second occurrence of " +
                                "the SAME receiver text landed at a new line — check the line(s) above.");
        }

        Check.WithCustomMessage(
                "A ring (ICursorCircleOverlay/CursorCircleWindow) Show() call site is neither routed " +
                "through CursorRingRestore.ShowIfOpen nor named in this file's AllowedUnguardedShows " +
                "list, OR a receiver this scan cannot resolve the type of was found, OR an " +
                "allow-list/confirmed-cast entry was found a number of times other than exactly once. " +
                "Show() on an already-closed window throws InvalidOperationException (Backstage's " +
                "2026-11-30 crash, T08):\n" + string.Join("\n", violations))
            .That(violations).IsEmpty();
    }

    /// <summary>
    /// Shared by the bare-call, <c>this.</c> and <c>base.</c> paths: none of the three can be
    /// resolved by declaration lookup (<c>this</c>/<c>base</c> are keywords, never declared; a bare
    /// call has no receiver token at all), so all three are resolved by the nearest enclosing
    /// <c>class</c> instead.
    /// </summary>
    private void ClassifyByEnclosingClass(
        string relativeFile, int line, string member, string receiverLabel, string text, int callIndex,
        List<string> unguarded, List<string> unresolved)
    {
        var enclosingClass = NearestEnclosingClass(text, callIndex);
        if (enclosingClass is null)
        {
            unresolved.Add($"{relativeFile}:{line}: {receiverLabel}.{member}() has no preceding " +
                            "'class' declaration in its own file — this scan cannot name an enclosing " +
                            "type for it.");
            return;
        }

        if (enclosingClass != RingClass)
        {
            NonRingCalls.Add((relativeFile, line, receiverLabel + " (" + enclosingClass + ")"));
            return;
        }

        // this.Show()/base.Show() inside CursorCircleWindow itself — not observed today
        // (CursorCircleWindow never calls either on itself), but if it ever does, treat it exactly
        // like any other ring call below rather than special-casing it.
        ClassifyRingCall(relativeFile, line, member, receiverLabel, text, callIndex, unguarded);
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

        // member == "Show". Review-01 finding 3: the old inline-guard heuristic is deleted — no
        // production site uses one any more (all six route through ShowIfOpen, including ShowIfOpen's
        // OWN body, which is why it is itself a named allow-list entry now). A Show() call on a
        // ring-typed receiver is therefore either an allow-listed exception or unguarded; there is no
        // third "but there's a guard nearby" path left to be fooled by wrong polarity or wrong scope.
        var enclosingMethod = NearestEnclosingMethodName(fileText, callIndex);
        var allowed = AllowedUnguardedShows.FirstOrDefault(a =>
            file_endswith(relativeFile, a.RelativeFile) && enclosingMethod == a.EnclosingMethod);
        if (allowed is not null)
        {
            GuardedOrAllowedShowCalls.Add(new RingCall(relativeFile, line, member, receiverText));
            if (!AllowedHitLines.TryGetValue(allowed, out var lines))
                AllowedHitLines[allowed] = lines = new List<int>();
            lines.Add(line);
            return;
        }

        unguarded.Add($"{relativeFile}:{line}: {receiverText}.Show() — enclosing method " +
                        $"'{enclosingMethod ?? "<unknown>"}' is not routed through " +
                        "CursorRingRestore.ShowIfOpen and is not named in AllowedUnguardedShows.");
    }

    // Separately, the ShowIfOpen-routed census (informational — these are already guarded BY the
    // helper, never asserted unguarded) is built from its own pass so it can run independently of
    // the Show()/RaiseToTop() loop above.
    [Fact]
    public void ShowIfOpenCensus_NamesExactlyTheSixKnownRoutedCallSites()
    {
        // Review-01 nit (finding 7): a bare calls.Count > 0 named nothing. Pin the full expected set
        // instead — one entry per FILE or (file, method) is enough; OverlayMessageCoordinator.cs
        // legitimately carries two (the D7 review-02 alias-traced Active and Idle/Cancelled arms of
        // the calibration switch, :322/:332).
        var files = AppSourceFiles().ToList();
        var byFile = new Dictionary<string, int>();
        foreach (var file in files)
        foreach (Match m in ShowIfOpenRegex.Matches(file.Text))
        {
            var recv = m.Groups["recv"].Value;
            var chained = IsChainedMemberAccess(file.Text, m.Groups["recv"].Index);
            var kind = recv == "CursorCircle" ? Receiver.Ring
                : chained ? Receiver.NonRing
                : ResolveBareIdentifier(recv, file.Text, m.Index, new HashSet<string>());
            if (kind == Receiver.Ring)
                byFile[file.Relative] = byFile.GetValueOrDefault(file.Relative) + 1;
        }

        var expected = new Dictionary<string, int>
        {
            ["Services/Coordinators/OverlayMessageCoordinator.cs"] = 2,
            ["Services/Coordinators/OverlayVmBindingCoordinator.cs"] = 1,
            ["Services/Coordinators/BackstageUiCoordinator.cs"] = 1,
            ["Services/ScrollModeController.cs"] = 1,
            ["Services/Coordinators/SettingsUiCoordinator.cs"] = 1,
        };

        var actual = byFile.Select(kv => $"{kv.Key}={kv.Value}").OrderBy(s => s, StringComparer.Ordinal).ToList();
        var expectedList = expected.Select(kv => $"{kv.Key}={kv.Value}")
            .OrderBy(s => s, StringComparer.Ordinal).ToList();

        Check.WithCustomMessage(
                "The ShowIfOpen-routed census no longer names exactly the six known call sites " +
                "(SettingsUiCoordinator, BackstageUiCoordinator, ScrollModeController, " +
                "OverlayMessageCoordinator x2, OverlayVmBindingCoordinator). Either a site regressed " +
                "back to a bare Show(), a new one was added, or CursorRingRestore.ShowIfOpen itself " +
                "was renamed. Found: " + string.Join(", ", actual))
            .That(actual).ContainsExactly(expectedList);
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

    /// <summary>
    /// Review-01 finding 2: resolves <paramref name="ident"/> to whichever candidate declaration —
    /// an explicit ring type, a <c>var</c> alias, or any other declaration shape — sits NEAREST
    /// BEFORE <paramref name="beforeIndex"/>, rather than the first match anywhere in the file. Two
    /// methods in the same class reusing a local name (the toolbar in one, the ring in the next) now
    /// resolve independently, each against its own nearest declaration. On a tie (the same
    /// declaration matches more than one pattern — e.g. <c>ICursorCircleOverlay cursorCircle;</c>
    /// matches both the explicit-ring pattern and the generic "any other declaration" fallback) the
    /// more specific pattern wins: ring beats var beats generic, in that order, which is also the
    /// order candidates are added below (<see cref="System.Linq.Enumerable.OrderByDescending{TSource,TKey}"/>
    /// is a stable sort).
    /// </summary>
    private static Receiver ResolveBareIdentifier(string ident, string text, int beforeIndex, HashSet<string> visiting)
    {
        if (!visiting.Add(ident)) return Receiver.Unresolved; // circular alias guard, never expected

        var ringMatch = LastMatchBefore(text, beforeIndex,
            $@"\b(?:{RingInterface}|{RingClass})\??\s+{Regex.Escape(ident)}\b");
        var varMatch = LastMatchBefore(text, beforeIndex, $@"\bvar\s+{Regex.Escape(ident)}\s*=\s*([^;]+);");
        // ANY other declaration of this name (field, parameter, or a typed local) confirms it is
        // declared SOMETHING, just not the ring — deliberately not restricted to "obviously a type
        // name" so a declaration this scan was not specifically written for still counts as found.
        var otherMatch = LastMatchBefore(text, beforeIndex,
            $@"\b[A-Za-z_][\w.<>\[\],?]*\s+{Regex.Escape(ident)}\s*(?:[=;,)]|$)");

        var candidates = new List<(int Index, char Kind)>();
        if (ringMatch is { } r) candidates.Add((r.Index, 'R'));
        if (varMatch is { } v) candidates.Add((v.Index, 'V'));
        // Review-02 finding 1 (plant P17, a regression from fixup-01): the generic fallback also
        // matches USAGES of the name, not just declarations — `TrackP17(this, r)`, `return r;`,
        // `out r)` all match "[type-token] r [=;,)]" textually. Letting "nearest wins" include it
        // meant a usage sitting between a real `var r = ….CursorCircle;` alias and `r.Show()` could
        // shadow the genuine ring declaration. The generic candidate is therefore only even
        // considered when NEITHER a ring nor a var declaration was found at all — never picked over
        // one that exists but happens to sit farther back.
        if (otherMatch is { } o && candidates.Count == 0) candidates.Add((o.Index, 'O'));

        if (candidates.Count == 0) return Receiver.Unresolved;

        var nearest = candidates.OrderByDescending(c => c.Index).First();
        switch (nearest.Kind)
        {
            case 'R':
                return Receiver.Ring;
            case 'V':
                var rhs = varMatch!.Groups[1].Value.Trim();
                // Review-02 finding 2 (plant P18, pre-existing, unstated): requiring the RHS to END
                // in ".CursorCircle" missed `….CursorCircle!`, `… as ICursorCircleOverlay`,
                // `… ?? throw …` — the null-forgiving sibling of plant P1, which fixup-01 closed
                // only at the call site, not here. Any RHS that mentions CursorCircle anywhere is
                // now treated as ring — fail-closed, matching this scan's "when in doubt, call it
                // ring" direction everywhere else (a false "ring" only means an extra site to
                // guard/allow-list by hand, never a silent miss).
                if (Regex.IsMatch(rhs, @"\bCursorCircle\b")) return Receiver.Ring;

                var aliasOf = Regex.Match(rhs, @"^(\w+)$");
                if (aliasOf.Success && aliasOf.Groups[1].Value != ident)
                    return ResolveBareIdentifier(aliasOf.Groups[1].Value, text, varMatch.Index, visiting);

                return Receiver.NonRing; // resolved: a var initialized from something else entirely
            default:
                return Receiver.NonRing;
        }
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

    private static string? NearestEnclosingClass(string text, int index) =>
        LastMatchBefore(text, index, @"\bclass\s+(\w+)\b")?.Groups[1].Value;

    private static readonly Regex MethodSignatureRegex = new(
        @"(?:public|private|protected|internal)\s+(?:static\s+)?(?:override\s+|virtual\s+|async\s+)*" +
        @"[\w<>\[\],.\?]+\s+(\w+)\s*\(",
        RegexOptions.Compiled);

    private static string? NearestEnclosingMethodName(string text, int index) =>
        LastMatchBefore(text, index, MethodSignatureRegex)?.Groups[1].Value;

    /// <summary>
    /// The one "nearest match strictly before a position" primitive, shared by every positional
    /// lookup in this file (declaration resolution, enclosing class, enclosing method) — review-01
    /// finding 2's fix generalised rather than duplicated. Matches at or after <paramref name="beforeIndex"/>
    /// are not examined at all (the enumeration stops at the first one), so this is always a prefix
    /// scan, never a nearest-by-distance search in either direction.
    /// </summary>
    private static Match? LastMatchBefore(string text, int beforeIndex, string pattern) =>
        LastMatchBefore(text, beforeIndex, new Regex(pattern));

    private static Match? LastMatchBefore(string text, int beforeIndex, Regex pattern)
    {
        Match? best = null;
        foreach (Match m in pattern.Matches(text))
        {
            if (m.Index >= beforeIndex) break;
            best = m;
        }
        return best;
    }

    private static bool file_endswith(string actual, string expectedSuffix) =>
        actual.Replace('\\', '/').EndsWith(expectedSuffix.Replace('\\', '/'), StringComparison.Ordinal);

    private static int LineOf(string text, int index) =>
        text.AsSpan(0, index).Count('\n') + 1;

    // ── Call & file scanning ────────────────────────────────────────────────────────────────────

    // `!?` between the identifier and the dot catches a null-forgiving receiver
    // (`cursorCircle!.Show()`) through the SAME identifier-based path as `cursorCircle.Show()` —
    // review-01 finding 1's plant P1. There is no live `!.Show()`/`!.RaiseToTop()` call under
    // src/EyeCtrl.App today (checked), so this adds no new match on production code.
    private static readonly Regex CallRegex = new(
        @"(?:(?<recv>[A-Za-z_]\w*)\s*!?\s*\??\.\s*)?\b(?<member>Show|RaiseToTop)\s*\(\s*\)",
        RegexOptions.Compiled);

    private static readonly Regex ShowIfOpenRegex = new(
        @"(?:(?<recv>[A-Za-z_]\w*)\s*!?\s*\??\.\s*)?\bShowIfOpen\s*\(\s*\)",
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
