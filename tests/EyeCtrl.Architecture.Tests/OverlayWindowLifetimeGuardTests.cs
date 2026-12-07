namespace EyeCtrl.Architecture.Tests;

using System.Reflection;
using System.Text.RegularExpressions;
using EyeCtrl.App.Overlays;
using EyeCtrl.App.Services;

/// <summary>
/// Ratchets the lifetime-guard capability T08 introduced for the Backstage ring-restore crash: WPF
/// refuses <c>Show</c>/<c>Hide</c>/visibility writes on a
/// closed window, and the exit teardown can close the overlays before a coordinator's unwind tries to
/// restore one. T08's original guard was an inline negated test
/// (<c>cursorCircle is not IOverlayWindowLifetime { IsClosed: true }</c>) in
/// <c>BackstageUiCoordinator.ReleaseBackstageClaims</c>. ⛔ <b>That inline test NO LONGER EXISTS: D11
/// deleted it.</b> The one implementation today is <c>CursorRingRestore.ShowIfOpen</c>
/// (<c>CursorRingRestore.cs:15</c>), and it is spelled the other way round — a positive
/// <c>is IOverlayWindowLifetime { IsClosed: true }</c> with an early <c>return</c>. ▶ <b>Locate the
/// guard by that type name, never by a line number in a coordinator</b>; this file's own citation of
/// <c>BackstageUiCoordinator.cs:607</c> went stale exactly that way. Roadmap tickets D7 and then D11 extended the protection to every other ring restore:
/// D7 funnelled the six <c>SettingsUiCoordinator</c> sites through one helper and guarded
/// <c>ScrollModeController</c>; <b>D11 then replaced ALL THREE inline checks — D7's two AND T08's own —
/// with a single implementation, <c>CursorRingRestore.ShowIfOpen</c>, which SIX call sites now route
/// through.</b> So this file
/// protects the PATTERN, not just the one call site.
/// <para>
/// <b>Deliberately, this file never scans for the guard's call SHAPE</b> — not the negated pattern match
/// T08 used, not any other idiom. ▶ <b>THREE shapes have now landed in production, which is the whole
/// argument:</b> T08's negated inline condition; D7's early return
/// <c>if (cursorCircle is IOverlayWindowLifetime { IsClosed: true }) return;</c> inside
/// <c>SettingsUiCoordinator.RestoreCursorRing</c>, plus a second inline negated guard in
/// <c>ScrollModeController</c> identical to T08's; and D11's extension method
/// <c>cursorCircle.ShowIfOpen()</c>, which <b>deleted both of D7's</b>. ⛔ <b>A file that scanned for
/// "the" shape would have needed editing three times to stay true, and would have been wrong between
/// each pair.</b> Every assertion below examines
/// only whether the CAPABILITY exists and is reachable (the type implements the interface; the field carries it
/// unwrapped; <c>IsClosed</c> actually flips), never how a specific call site spells the check — so
/// all three shapes needed no change here, and neither would a fourth.
/// 📌 A plain grep for <c>CursorCircle.Show()</c> still finds <b>NOTHING AT ALL</b> in <c>src/</c>
/// (verified at <c>b6f684ea</c>, positive-controlled against <c>CursorCircle.FlashFired()</c>, which
/// the same pattern does find) — every site reaches the ring through a local or field alias first.
/// </para>
/// <para>
/// The guard's correctness rests on three separate, independently breakable facts, so this file makes
/// three independent assertions rather than one combined claim:
/// </para>
/// <list type="number">
/// <item><description><see cref="EveryConcreteGuardedOverlayImplementor_AlsoCarriesWindowLifetime"/> —
/// every concrete type behind a capability interface the guard pattern could be applied to also
/// implements <see cref="IOverlayWindowLifetime"/>. A future wrapper/decorator/adapter that forgets it
/// makes the pattern match permanently false, so the guarded call runs on an already-closed window
/// again.</description></item>
/// <item><description><see cref="OverlayManager_CursorCircleCompositionRoot_IsUnwrapped"/> — the scan
/// above proves every IMPLEMENTOR is safe; it cannot see the COMPOSITION ROOT, because
/// <c>OverlayManager.CursorCircle</c>'s declared return type is <c>ICursorCircleOverlay</c> and always
/// will be. What actually makes the guard live today is the private field's concrete type
/// (<c>OverlayManager.cs:34</c>), so this is a separate source-level pin on that field and the property
/// reading it unwrapped.</description></item>
/// <item><description><see cref="EveryOverlayWindowSubclass_ThatOverridesOnClosed_CallsBaseOnClosed"/> —
/// both assertions above assume <c>IsClosed</c> actually becomes true when a window closes. It is set
/// ONLY from <c>OverlayWindow</c>'s own <c>Closed</c> event handler; an override of <c>OnClosed</c> that
/// forgets <c>base.OnClosed(e)</c> leaves <c>IsClosed</c> false forever, with the type test above still
/// satisfied and the source pin still matching. All eight current overrides call base today (reviewed),
/// so this is a ratchet against a future one, not a bug report.</description></item>
/// </list>
/// <para>
/// <b>Why assertion 3 uses REFLECTION to find the subclasses and overriders, and regex only to read the
/// one method body each already-confirmed override declares.</b> A source-text regex scan that returns
/// an enumerable can shrink silently: a reformat that drops 8 matched overrides to 6 still leaves the
/// "non-empty + named anchor" guard satisfied (as long as the anchor survives), and "zero violations
/// among six files I happened to parse" reads exactly like success. Reflection over the compiled
/// assembly has no such failure mode — it cannot "almost" find a type depending on how its file is
/// formatted — so it decides WHICH types exist and WHICH of those override <c>OnClosed</c>, and the
/// override set is additionally pinned EXACTLY (<see cref="ExpectedOnClosedOverriders"/>), not just
/// non-empty: a dropped or an added override both fail, by name, without needing a mutant to notice.
/// Regex is used only afterwards, to locate the ALREADY-KNOWN-TO-EXIST override's source file and read
/// whether its body calls <c>base.OnClosed</c> — and failing to locate that file or that signature is
/// itself a named violation, never a silently skipped iteration, specifically because the set it is
/// hunting for came from reflection and must be fully accounted for.
/// </para>
/// <para>
/// <b>The per-file signature lookup is not exempt from the same "silently wrong" risk.</b> A file with
/// two classes, or a hand-written partial class split across files, could make the regex grab a
/// signature that is not the located type's own. Two checks close this, in order: more than one
/// matching signature in the located file is a named violation (ambiguous — cannot attribute to a
/// specific class), and — even with exactly one — its index must fall between the located
/// <c>class T</c> declaration and the next <c>class</c> declaration in the same file (or end-of-file,
/// if none), or that too is a named violation. <b>Both checks are index-only</b> — they compare
/// <c>Match.Index</c> integers, nothing more — and the brace walker that reads a method's body is
/// entered exactly once, AFTER attribution is already settled by these two checks, never to decide
/// attribution itself. That ordering is what keeps this safe at scale: a mis-parsed body (the
/// escape-handling risk a full class-body scope would carry) is harmless UNLESS the walker is handed a
/// wrongly-attributed starting point in the first place — and the index-only property is exactly what
/// rules that out. Measured against the current tree: of the eight real overriders, only
/// <c>FirstRunGuideWindow.xaml.cs</c> declares a second class, and its own <c>OnClosed</c> precedes
/// that second declaration, so today's scan is unaffected — this closes a FUTURE cross-file-split
/// failure mode, not a historical bug.
/// </para>
/// <para>
/// <b>Scope: <c>EyeCtrl.App</c> only — deliberately, not tidiness.</b> <c>FakeCursorCircleOverlay</c>
/// (<c>EyeCtrl.App.Tests/Services/TestFakes.cs</c>) implements <see cref="ICursorCircleOverlay"/> and
/// deliberately NOT <see cref="IOverlayWindowLifetime"/> — the same shape <c>IGazeProviderDecorator</c>
/// fakes use, and exactly what lets BackstageUiCoordinatorTests mutate the lifetime guard as a clean,
/// single-assertion test (reviewer's M2). Scanning test assemblies would redden that intentional
/// omission; the next person would then "fix" the fake, which would silently destroy the M2 mutation
/// separation on the very crash-fix test this whole guard exists for. Confirmed directly: a full,
/// unmutated suite run shows no RED anywhere that constructs <c>FakeCursorCircleOverlay</c> — recorded
/// in the Backstage epic's ticket 08b evidence, against the tree merged by PR #414. ⛔ That record
/// lives OUTSIDE this repository: nothing under an <c>artifacts/</c> path is tracked here, so do not
/// look for one in a checkout. The scope is not just declared here, it was checked to actually hold.
/// </para>
/// <para>
/// <b>Deliberately excluded from the guarded set</b> (<see cref="GuardedOverlays"/>), both declared in
/// <c>IOverlayWindows.cs</c>:
/// <list type="bullet">
/// <item><description><see cref="ISummonCueOverlay"/> — <c>OverlayManager.SummonCue</c> legitimately
/// returns <c>NullSummonCue</c> (<c>IOverlayWindows.cs:333</c>), a non-window sentinel, when the manager
/// has none. Including this interface would make the assertion permanently red against intended design —
/// and a permanently-red assertion gets deleted, not fixed.</description></item>
/// <item><description><see cref="IRingQuantizationInstrument"/> — its own doc comment states "an
/// overlay that does not implement this is simply not instrumented": by design, not every real overlay
/// window implements it, so "every implementor carries X" is the wrong claim for it. It is not a window
/// lifetime concern at all.</description></item>
/// </list>
/// </para>
/// <para>
/// <b>What this file does NOT cover, stated rather than worked around:</b>
/// </para>
/// <list type="bullet">
/// <item><description>A type that DOES implement <see cref="IOverlayWindowLifetime"/> but answers
/// dishonestly — a constant <c>IsClosed => false</c>, or an <c>IsClosed</c> that forwards to the WRONG
/// object — satisfies both the interface scan and the composition-root source pin. Nothing here is
/// behavioural; both assertions are structural (does the type exist, is the field's declared type
/// right). Catching a dishonest implementation would need a runtime test that actually closes a real
/// window, which conflicts with this file's own no-window-construction rule — named here as a known gap,
/// not patched over.</description></item>
/// <item><description>The composition-root pin (assertion 2) covers only <c>OverlayManager.CursorCircle</c>
/// — the one property a lifetime guard reads today. It gives NO coverage to the other fifteen
/// properties <see cref="IOverlayManager"/> exposes (<c>Toolbar</c>, <c>PauseIndicator</c>, etc.) even
/// though assertion 1's interface list includes their capability interfaces. If a future guard reads a
/// different property, that property needs its own twin of assertion 2 — this one does not generalise.
/// </description></item>
/// <item><description>Assertion 1 matches on interface identity, not on how a type came to implement it;
/// a type that satisfies <see cref="IOverlayWindowLifetime"/> through an explicit interface
/// implementation that throws, or through a base class unrelated to <c>OverlayWindow</c>, still passes.
/// </description></item>
/// <item><description><b>This file proves the CAPABILITY exists and is reachable — it does not prove any
/// restore site actually USES it.</b> A plain <c>CursorCircle.Show()</c> grep UNDERCOUNTS: a call site
/// that aliases <c>OverlayManager.CursorCircle</c> — to a local, <c>var cursorCircle = ...;</c> then
/// <c>cursorCircle.Show();</c> lines or even methods later, <b>or to a FIELD injected through the
/// constructor</b>, as <c>ProbeHost</c> does — never shows up under that string.
/// That is why the census below was built from every <c>.Show()</c> call on a
/// <c>CursorCircle</c>-typed reference — direct, local-aliased or field-aliased — not from a grep for
/// the member-access text. <b>The reproducible search space, re-measured at <c>b6f684ea</c> after
/// D11: NINE calls on a <c>CursorCircle</c>-typed reference — SIX of them now
/// <c>.ShowIfOpen()</c></b> (<c>BackstageUiCoordinator.cs:613</c>,
/// <c>OverlayMessageCoordinator.cs:322</c> and <c>:332</c>, <c>OverlayVmBindingCoordinator.cs:194</c>,
/// <c>SettingsUiCoordinator.cs:821</c>, <c>ScrollModeController.cs:295</c>) <b>and THREE still bare
/// <c>.Show()</c></b> (<c>CursorRingRestore.cs:16</c> — the guard's own body;
/// <c>App.xaml.cs:1092</c> — on a METHOD PARAMETER declared <c>:1087</c>; <c>ProbeHost.cs:80</c> — on
/// the constructor-injected FIELD <c>_cursorCircle</c>). ⚠️ <b>Those are call counts, not reference
/// counts</b> — the two differ exactly where one alias feeds two calls
/// (<c>OverlayMessageCoordinator.cs:292</c>'s single alias serves both <c>:322</c> and <c>:332</c>),
/// and conflating them is the mistake the paragraph below
/// warns about.
/// <para>
/// ⛔ <b>THE METHOD IS CALL-SITE-FIRST — and NO textual scan is complete, so this one NAMES ITS BLIND
/// SPOT instead of claiming to have none.</b> ▶ <b>Enumerate every <c>\bShow\s*\(</c> in <c>src/</c>
/// and classify each receiver by type, counting a BARE call as a call on <c>this</c></b> — there are
/// <b>26</b> live implicit-<c>this</c> <c>Show()</c> calls in <c>src/</c>, so the narrower
/// <c>.Show(</c> pattern silently drops a whole population. (None is a ring show:
/// <c>CursorCircleWindow.xaml.cs</c> contains the string <c>Show</c> <b>zero</b> times — it inherits
/// <c>Show()</c> and never self-calls it — which is why the NINE above is unaffected.) ⚠️ <b>That is
/// the MOST complete text scan, not a complete one: its known blind spot is the METHOD GROUP</b>, a
/// reference passed without parentheses, which no <c>Show(</c> pattern can match. The live example is
/// two lines apart in the very file D7 edited — <c>SettingsUiCoordinator.cs:273</c> declares a local
/// <c>void Show()</c>, <c>:372</c> calls it bare, and <c>:371</c> passes it as a method group
/// (<c>splash.WhenExited(Show)</c>). ⛔ <b>And this codebase shows the ring exactly that way:</b>
/// <c>RestoreStep(_host.ShowRingIfVisible, "show the ring")</c> (<c>SubPixelProbeCoordinator.cs:1161</c>).
/// <b>Only a type-aware find-references (Roslyn or an IDE) closes that gap.</b> A <c>CursorCircle</c>
/// member grep is a further cross-check, bounding the alias set from above.
/// </para>
/// <para>
/// 💡 <b>FOUR formulations of this census's method have been written and all FOUR had a gap</b>, found
/// across four revisions by TWO readers — three of them by the same reviewer re-deriving after each
/// fix, which is a stronger argument for the practice than four independent discoveries would be:
/// "aliased to a local" missed the FIELD;
/// "local or field" missed the METHOD PARAMETER; "scan for the TYPE" misses EVERY LOCAL (all eight
/// <c>cursorCircle</c> locals are <c>var</c>-declared, so the type name never appears at their
/// declaration — a type grep returns only parameters, fields, properties and doc comments, and not one
/// alias); and "enumerate every <c>.Show(</c>, the only scan that cannot undercount" was a FALSE
/// ABSOLUTE that missed bare calls and method groups. ▶ <b>The lesson is not a fifth rule: it is that a
/// method sentence should state its gap rather than claim completeness</b> — a claim of completeness is
/// the one form a fifth iteration can falsify, and this file exists to hold no false claims.
/// </para>
/// <para>
/// 📌 One reference a reader will meet and should not mistake for an oversight:
/// <c>BlockedInputCoordinator.cs:28</c>, a second constructor-injected <see cref="ICursorCircleOverlay"/>
/// field (parameter <c>:49</c>, constructed at <c>App.xaml.cs:438</c> with the ring passed at
/// <c>:442</c>). It calls only <c>SetBlocked</c> (<c>:103</c>, <c>:177</c>) and never <c>.Show()</c>,
/// so it is correctly absent from a <c>.Show()</c> census. ⚠️ <b>Deliberately named without a count</b>
/// — "N references" conflates units (call sites vs. declarations vs. find-all-references hits) and the
/// two previous attempts at such a number were both wrong. Naming the site does the job a count was
/// reaching for.
/// </para>
/// <b>Re-derived after D11
/// merged, measured at commit <c>b6f684ea</c> — re-derive before trusting these line numbers, and
/// locate each site by its content, not by the number it had here.</b> <b>D11 centralised the guard:
/// SIX call sites now route through the ONE implementation,
/// <c>CursorRingRestore.ShowIfOpen</c></b> (<c>src/EyeCtrl.App/Services/CursorRingRestore.cs</c>) —
/// <c>BackstageUiCoordinator.cs:613</c>, <c>OverlayMessageCoordinator.cs:322</c> and <c>:332</c>,
/// <c>OverlayVmBindingCoordinator.cs:194</c>, <c>SettingsUiCoordinator.cs:821</c> (inside
/// <c>RestoreCursorRing</c>, itself reached from six Settings paths) and
/// <c>ScrollModeController.cs:295</c>. ✅ <b>The three sites this file's own alias-tracing found —
/// <c>OverlayMessageCoordinator.cs:322</c>, <c>:332</c> and <c>OverlayVmBindingCoordinator.cs:194</c>,
/// which D7's sweep, three coordinators and a member-name grep all missed — are GUARDED as of
/// D11.</b> They were the open item this census existed to name.
/// <para>
/// ⛔ <b>AND THE CENTRALISATION SHARPENS THIS FILE'S OWN THESIS RATHER THAN RETIRING IT.</b> Measured
/// at <c>b6f684ea</c>: <c>IOverlayWindowLifetime</c> now appears in just THREE <c>src/</c> files — the
/// property (<c>OverlayWindow.cs</c>), the interface (<c>IOverlayWindows.cs</c>) and its single
/// consumer (<c>CursorRingRestore.cs</c>) — down from five after D7, because D11 replaced all THREE
/// inline checks with the helper (5 − 3 + 1 = 3; "two" would leave four).
/// </para>
/// <para>
/// ⛔ <b>MIND THE POLARITY — the disarm is the pattern yielding FALSE, not true.</b> The guard reads
/// <c>if (cursorCircle is IOverlayWindowLifetime { IsClosed: true }) return;</c>. ⚠️ Yielding
/// <b>true</b> forever would mean the ring never re-shows: a VISIBLE regression, loud and obvious.
/// ⛔ <b>Yielding FALSE is the silent one</b> — a wrapper or decorator that does not implement
/// <see cref="IOverlayWindowLifetime"/> makes the test fail, the early <c>return</c> never happens,
/// and <c>Show()</c> runs on a closed window again: T08's crash, at all six sites, with this suite
/// green. ▶ <b>That wrapper case is ratcheted by assertion 2,
/// <see cref="OverlayManager_CursorCircleCompositionRoot_IsUnwrapped"/></b> — whose own message names
/// the wrapper — not by assertion 1.
/// </para>
/// <para>
/// ⚠️ <b>What centralisation changes is EDIT risk, and only that — be precise, because the obvious
/// stronger claim is false.</b> It is tempting to say "a duplicated check degrades one site at a time,
/// a centralised one degrades all at once". ⛔ <b>Not for the wrapper case:</b> all three pre-D11
/// checks type-tested a reference obtained from the same <c>OverlayManager.CursorCircle</c>, so a
/// wrapper there was ALWAYS a six-site disarm. What is genuinely new is that one careless edit to one
/// method now removes the guard everywhere, where before it would have removed one of three. <b>That
/// is a real reason for the three assertions below; the broader version of it is not.</b>
/// </para>
/// THREE bare <c>Show()</c> calls on a ring reference remain, each listed for a stated MECHANISM
/// rather than for whose ticket it is — ownership is not a
/// reason to leave a site out of a census: <c>CursorRingRestore.cs:16</c> is <b>the guard's own
/// body</b>, the one place a bare <c>Show()</c> legitimately follows an <c>IsClosed</c> check;
/// <c>App.xaml.cs:1092</c> is the unconditional first show at
/// startup, where no window can yet have been closed; and <c>ProbeHost.cs:80</c>
/// (<c>ShowRingIfVisible</c>, the one field-aliased call) is <b>CONTAINED</b> — its only caller is
/// <c>SubPixelProbeCoordinator.cs:1161</c>, <c>RestoreStep(_host.ShowRingIfVisible, "show the ring")</c>,
/// and <c>RestoreStep</c> (<c>:1173</c>) wraps the step in try/catch and logs at Error (<c>:1181</c>),
/// so a show-after-close there is swallowed and logged instead of crashing. ⛔ <b>Contained is not
/// fixed, and the containment is exactly what makes a naive test worthless: a test asserting "no crash"
/// at that site is GREEN BEFORE ANY FIX.</b> It is ticket 09's, which pins the absence of the Error
/// line and the presence of an expected Debug/Information skip instead, and keeps the catch (its
/// per-step isolation is deliberate, <c>:1148-1149</c>). ⏳ Ticket 09 also <b>deletes</b> that site's
/// row from D11's census allow-list, because the row is required to be found exactly once and will
/// find zero once the site routes through <c>ShowIfOpen</c>.
/// <para>
/// ▶ <b>THE LIMIT THIS ITEM USED TO NAME IS NOW CLOSED — by a different test, as predicted, not by
/// anything here.</b> A site could still call <c>Show()</c> on an already-closed overlay with every
/// assertion in THIS file green, because <b>nothing here inspects call sites</b> — that remains true
/// and is still the honest boundary of these three assertions. ✅ But D11 added the other half:
/// <c>tests/EyeCtrl.Architecture.Tests/CursorRingRestoreSiteCensusTests.cs</c> is the call-driven
/// scan, requiring every ring <c>Show()</c> site to be routed through <c>ShowIfOpen</c> or named in an
/// allow-list found <b>exactly once</b>. ⚠️ <b>It names FIVE gaps of its own instead of claiming to
/// have none</b>, and they are not all the same kind. <b>Four are "a site is not found":</b> a show
/// stored in a delegate value; a ring reference typed as a supertype; a <c>CursorCircleWindow</c>
/// subclass (none exists today, and the class is not sealed); and <c>.Visibility = Visible</c> writes,
/// which it does not scan at all (zero such writes on the ring window today). ⛔ <b>The fifth is
/// different in kind and is a FAIL-OPEN:</b> its bare-identifier "any other declaration" fallback
/// also matches non-declaration shapes that merely look like one — <c>return ring;</c>,
/// <c>out ring)</c> — which <b>reads as a confirmed NON-ring declaration rather than correctly failing
/// unresolved.</b> ▶ So a site there is found and silently called safe, where the other four mean a
/// site is never found at all. <b>Do not summarise that list as "all theoretical":</b> the first three
/// are, the fourth is zero-today, and the fifth is explicitly not engineered around.
/// 📌 That file also <b>pins the premise that lets it exempt <c>RaiseToTop</c></b> — that
/// <c>RaiseToTop</c> no-ops once the HWND is zero — directly on <c>OverlayWindow.cs</c>, so removing
/// that HWND check reds there instead of leaving the exemption silently wrong.
/// ▶ <b>Read the two files as the pair they are: this one proves the CAPABILITY
/// exists and is reachable, that one proves the call sites USE it. Neither substitutes for the
/// other, and neither should grow into the other's job.</b>
/// </para></description></item>
/// </list>
/// <para>
/// Every scanning assertion below asserts its own discovered set is non-empty AND contains a named
/// anchor type BEFORE drawing any conclusion from it — a renamed interface, a moved file, or a
/// mis-written filter makes a reflection or regex scan find nothing, and "every discovered item
/// satisfies X" is vacuously true over an empty set. That is this project's single most-repeated ratchet
/// defect shape (see <c>NoVisibleTestWindowGuardTests</c>, <c>DecoratorForwardingTests</c>), so each
/// assertion here fails loudly, by name, before it is allowed to mean anything. The per-file signature
/// lookup above follows an analogous but distinct discipline — it is a one-to-one lookup, not a
/// collection scan, so "non-empty + named anchor" does not apply to it as written; it fails loudly, by
/// name, on ambiguous or misattributed instead, which is the same spirit applied to a different shape.
/// </para>
/// <para>
/// <b>Assertion 2 has no "shrinking enumerable" failure mode at all</b> — unlike assertions 1 and 3, it
/// is not built from a filtered collection, so there is no count to shrink. It is exactly two direct
/// regex matches against one named file: a missing file fails by name
/// ("<c>{relative} not found at the expected path — has OverlayManager moved?</c>"), and each of the two
/// member patterns either matches or fails BY NAME with its own message naming exactly what was
/// expected. A rename or a cross-line reformat of either member reds; there is no "found fewer than
/// expected" state for a single pinned target to fall into.
/// </para>
/// <para>
/// <b>Which <c>Check</c> actually fired in each of the three mutation proofs</b> (full output in the
/// Backstage epic's ticket 08b evidence, against the tree merged by PR #414 — ⛔ that record is outside
/// this repository and there is no tracked <c>artifacts/</c> path to find it under):
/// M1 (a type implementing <see cref="ICursorCircleOverlay"/> without lifetime)
/// fired the LAST check in assertion 1 (the lifetime-violation list) — the two anti-vacuity checks
/// before it passed on real, undisturbed data. M2 (the property wrapped in a cast) fired the SECOND of
/// assertion 2's two regex checks — the first (the field-type pin) passed, confirming the mutation did
/// not also happen to break that one. M3 (<c>base.OnClosed</c> removed from <c>NoteNoticeWindow</c>)
/// fired the LAST check in assertion 3 (the base-call-violation list) — the exact-set pin
/// (<see cref="ExpectedOnClosedOverriders"/>) and the two anti-vacuity checks before it all passed,
/// because M3 does not change WHICH types override <c>OnClosed</c>, only whether one of them calls base.
/// In every case the check that fired is the one the mutant was built to exercise, not an earlier guard
/// coincidentally catching it.
/// </para>
/// </summary>
public class OverlayWindowLifetimeGuardTests
{
    /// <summary>
    /// The guarded set, in one place: an interface paired with the name of ONE concrete type known to
    /// implement it today, used purely as the anti-vacuity anchor (not an exhaustive list). Extending
    /// coverage means adding a line here, not copying this test. (D7 needed no line: it guarded call
    /// sites on types this list already anchors, rather than introducing a newly guarded capability.)
    /// </summary>
    private sealed record GuardedOverlay(Type Interface, string AnchorImplementorName);

    private static readonly GuardedOverlay[] GuardedOverlays =
    [
        new(typeof(ICursorCircleOverlay), "CursorCircleWindow"),   // guarded via CursorRingRestore.ShowIfOpen
        new(typeof(IToolbarOverlay), "ToolbarWindow"),
        new(typeof(IActivationButtonOverlay), "ActivationButtonWindow"),
        new(typeof(IManualSelectionOverlay), "ManualSelectionOverlayWindow"),
        new(typeof(IActionMenuOverlay), "ActionMenuWindow"),
        new(typeof(IPauseIndicatorOverlay), "PauseIndicatorWindow"),
        new(typeof(IManualSelectionIndicatorOverlay), "ManualSelectionGazeIndicatorWindow"),
        new(typeof(IGlassBackdropOverlay), "GlassBackdropWindow"),
        new(typeof(ICalibrationOverlay), "CalibrationWindow"),
        new(typeof(ITargetHighlightOverlay), "TargetHighlightWindow"),
        new(typeof(IEdgeButtonBar), "EdgeButtonBarWindow"),
        new(typeof(ITrackStatusOverlay), "TrackStatusWindow"),
        new(typeof(ITaskSwitcherOverlay), "TaskSwitcherWindow"),
        new(typeof(IModesMenuOverlay), "ModesMenuWindow"),
        new(typeof(IRepeatCursorOverlay), "RepeatCursorWindow"),
        new(typeof(IQuickActionsGridOverlay), "QuickActionsGridWindow"),
    ];

    [Fact]
    public void EveryConcreteGuardedOverlayImplementor_AlsoCarriesWindowLifetime()
    {
        var appAssembly = typeof(IOverlayWindowLifetime).Assembly;
        Check.WithCustomMessage(
                "IOverlayWindowLifetime no longer lives in EyeCtrl.App — this test is scanning the " +
                "wrong assembly entirely.")
            .That(appAssembly.GetName().Name).IsEqualTo("EyeCtrl.App");

        var allTypes = appAssembly.GetTypes();
        var emptyFilters = new List<string>();
        var missingAnchors = new List<string>();
        var violations = new List<string>();

        foreach (var guarded in GuardedOverlays)
        {
            var implementors = allTypes
                .Where(t => t is { IsClass: true, IsAbstract: false })
                .Where(guarded.Interface.IsAssignableFrom)
                .ToList();

            if (implementors.Count == 0)
                emptyFilters.Add(guarded.Interface.Name);
            else if (implementors.All(t => t.Name != guarded.AnchorImplementorName))
                missingAnchors.Add($"{guarded.Interface.Name} (expected {guarded.AnchorImplementorName} " +
                                    $"among [{string.Join(", ", implementors.Select(t => t.Name))}])");

            foreach (var type in implementors.Where(t => !typeof(IOverlayWindowLifetime).IsAssignableFrom(t)))
                violations.Add($"{type.FullName} implements {guarded.Interface.Name} but not {nameof(IOverlayWindowLifetime)}");
        }

        // Anti-vacuity, BEFORE the real assertion is allowed to mean anything: an empty discovered set
        // (renamed interface, wrong namespace) makes every "all implementors satisfy X" below vacuously
        // true, which is this project's most-repeated ratchet failure shape.
        Check.WithCustomMessage(
                "These interface scans found NO implementors at all — the filter itself is broken " +
                "(renamed interface, wrong assembly) and the lifetime check below would have passed " +
                "vacuously: " + string.Join(", ", emptyFilters))
            .That(emptyFilters).IsEmpty();

        Check.WithCustomMessage(
                "These interface scans never found their known concrete window, so the scan is not " +
                "reaching the type it is meant to protect: " + string.Join("; ", missingAnchors))
            .That(missingAnchors).IsEmpty();

        Check.WithCustomMessage(
                "A lifetime guard pattern (`x is not IOverlayWindowLifetime { IsClosed: true }`) " +
                "silently becomes dead code for any of these: the pattern match yields true forever " +
                "and a guarded Show()/Hide()/RaiseToTop() runs on an already-closed window, exactly " +
                "the crash T08 fixed:\n" + string.Join("\n", violations))
            .That(violations).IsEmpty();
    }

    /// <summary>
    /// The scan above proves every concrete <see cref="ICursorCircleOverlay"/> implementor carries
    /// lifetime; it cannot prove the coordinator actually RECEIVES that implementor, because
    /// <c>OverlayManager.CursorCircle</c>'s declared type is <see cref="ICursorCircleOverlay"/> and
    /// always will be. This pins the one thing that does prove it: the private field's concrete type
    /// and the property returning it unwrapped — the shape <c>InvisibleTestWindowTests</c> uses for its
    /// own source-level pins.
    /// <para>
    /// Both checks below are <c>IsTrue()</c> assertions on a positive pattern — they fail CLOSED. A
    /// rename, a reformat across lines, or rewriting the property as a block body
    /// (<c>{ get => _cursorCircle; } </c>) simply stops matching and reds, loudly, by name. There is no
    /// "found fewer than expected" state for either check to fall into, unlike an enumerable scan: each
    /// one target either matches or it does not.
    /// </para>
    /// </summary>
    [Fact]
    public void OverlayManager_CursorCircleCompositionRoot_IsUnwrapped()
    {
        const string relative = "Services/OverlayManager.cs";
        var path = Path.Combine(RepoRoot(), "src", "EyeCtrl.App", relative.Replace('/', Path.DirectorySeparatorChar));

        Check.WithCustomMessage($"{relative} not found at the expected path — has OverlayManager moved?")
            .That(File.Exists(path)).IsTrue();

        var code = StripLineAndBlockComments(File.ReadAllText(path));

        Check.WithCustomMessage(
                $"{relative}: expected a private field 'CursorCircleWindow _cursorCircle'. That field's " +
                "concrete type is what makes BackstageUiCoordinator's lifetime guard live today — if its " +
                "declared type changed (e.g. to a wrapper), the interface-level scan above would keep " +
                "passing while proving nothing about what the coordinator actually receives.")
            .That(Regex.IsMatch(code, @"private\s+CursorCircleWindow\s+_cursorCircle\b")).IsTrue();

        Check.WithCustomMessage(
                $"{relative}: expected 'public ICursorCircleOverlay CursorCircle => _cursorCircle;' — the " +
                "field returned with nothing between it and the property. A decorator/adapter inserted " +
                "here would still satisfy every check above while handing the coordinator a type whose " +
                "IsClosed the lifetime pattern match cannot see through.")
            .That(Regex.IsMatch(code, @"public\s+ICursorCircleOverlay\s+CursorCircle\s*=>\s*_cursorCircle\s*;")).IsTrue();
    }

    /// <summary>
    /// The exact set of <see cref="OverlayWindow"/> subclasses in <c>EyeCtrl.App</c> that declare their
    /// own <c>OnClosed</c> override today, found by reflection (<c>GetMethod(..., DeclaredOnly)</c>) and
    /// reviewed by hand: all eight call <c>base.OnClosed</c>. Pinned EXACTLY, not just non-empty — see
    /// the class doc comment's "Why assertion 3 uses reflection" note for why an exact pin is both safe
    /// and necessary here, unlike the open-ended interface scan in assertion 1.
    /// </summary>
    private static readonly string[] ExpectedOnClosedOverriders =
    [
        "BackstageWindow", "FirstRunGuideWindow", "GlassBackdropWindow", "NoteNoticeWindow",
        "NoteWindow", "QuickActionsGridWindow", "SubPixelProbeWindow", "TaskSwitcherWindow",
    ];

    /// <summary>
    /// <see cref="IOverlayWindowLifetime.IsClosed"/> is set ONLY from <c>OverlayWindow</c>'s own
    /// <c>Closed</c> event handler (<c>OverlayWindow.cs:66</c>: <c>Closed += (_, _) => IsClosed = true;</c>).
    /// An override of <c>Window.OnClosed</c> that forgets <c>base.OnClosed(e)</c> never runs that handler
    /// for the base <c>Closed</c> event path WPF itself relies on being wired — leaving <c>IsClosed</c>
    /// false forever, with both assertions above still green. All eight current overrides call base
    /// (checked by this same scan); this is the ratchet against a future one that does not.
    /// </summary>
    [Fact]
    public void EveryOverlayWindowSubclass_ThatOverridesOnClosed_CallsBaseOnClosed()
    {
        var appAssembly = typeof(OverlayWindow).Assembly;
        Check.WithCustomMessage("OverlayWindow no longer lives in EyeCtrl.App — scanning the wrong assembly.")
            .That(appAssembly.GetName().Name).IsEqualTo("EyeCtrl.App");

        // WHICH types exist, and WHICH of those declare their own OnClosed: both decided by reflection,
        // not regex. Reflection cannot "almost" find a type depending on indentation or line breaks, so
        // this half of the scan has no silent-undercount failure mode the way a source-text regex scan
        // would.
        // Deliberately NOT IsAbstract: false here — an abstract intermediate between a concrete leaf
        // and OverlayWindow is still a link in the chain: if it overrides OnClosed without calling
        // base.OnClosed(e), OverlayWindow.cs:66 never runs even though the concrete leaf below it
        // dutifully calls ITS base.OnClosed, which only reaches the abstract intermediate's override,
        // not OverlayWindow's. (Contrast the GuardedOverlays scan above, where IsAbstract: false is
        // correct: an abstract type can never be what OverlayManager actually hands out.)
        var subclasses = appAssembly.GetTypes()
            .Where(t => t.IsClass && t != typeof(OverlayWindow)
                        && typeof(OverlayWindow).IsAssignableFrom(t))
            .ToList();

        Check.WithCustomMessage(
                "No concrete OverlayWindow subclass was found in EyeCtrl.App — the filter itself is " +
                "broken (OverlayWindow renamed/moved?) and the base-call check below would run against " +
                "an empty set.")
            .That(subclasses.Count).IsStrictlyGreaterThan(0);
        Check.WithCustomMessage(
                "CursorCircleWindow itself was not found as an OverlayWindow subclass — the filter is " +
                "not matching real types.")
            .That(subclasses.Any(t => t.Name == "CursorCircleWindow")).IsTrue();

        var overriders = subclasses
            .Where(t => t.GetMethod("OnClosed",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) is not null)
            .ToList();

        Check.WithCustomMessage(
                "No OverlayWindow subclass was found declaring its own OnClosed override — the filter " +
                "is broken and the base-call check below would run against an empty set.")
            .That(overriders.Count).IsStrictlyGreaterThan(0);
        Check.WithCustomMessage(
                "BackstageWindow was not found among the OnClosed overriders — the filter is not " +
                "matching a real override.")
            .That(overriders.Any(t => t.Name == "BackstageWindow")).IsTrue();

        // The exact pin: reflection is immune to source reformatting, so unlike the regex scans below,
        // an exact-set assertion here is both safe and strictly stronger than non-empty + anchor — a
        // dropped OR an added override fails, by name, without needing a mutant to notice the drop.
        Check.WithCustomMessage(
                "The set of OverlayWindow subclasses that override OnClosed has changed. If this is a " +
                "deliberate new override, update ExpectedOnClosedOverriders; if it is a type that " +
                "stopped overriding OnClosed, same. Found: " +
                string.Join(", ", overriders.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal)))
            .That(overriders.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal))
            .ContainsExactly(ExpectedOnClosedOverriders.OrderBy(n => n, StringComparer.Ordinal));

        // From here on the set is authoritative (from reflection) and already pinned. Regex is used
        // only to read each ALREADY-CONFIRMED override's body — so failing to locate its file or its
        // signature text is itself a named violation below, never a silently skipped type.
        var files = AppSourceFiles().ToList();
        var violations = new List<string>();

        foreach (var type in overriders)
        {
            var file = files.FirstOrDefault(f => Regex.IsMatch(f.Text, $@"class\s+{Regex.Escape(type.Name)}\b"));
            if (file == default)
            {
                violations.Add($"{type.Name}: reflection confirms an OnClosed override but no source " +
                                "file under src/EyeCtrl.App declares 'class " + type.Name + "' — the " +
                                "class-location regex needs to be updated, not silently trusted");
                continue;
            }

            // A file with more than one OnClosed signature cannot be attributed to a specific type by
            // this regex (it is not scoped to the class body — scoping it would need a full brace-aware
            // class-body extraction, which ExtractBracedBody's escape handling cannot do safely for a
            // ~1500-line class without risking the opposite failure mode). Named as its own violation
            // rather than silently matching the first signature in the file, which could belong to a
            // different class entirely.
            //
            // ⚠️ Known false-red, deliberately NOT fixed here. This check runs — and `continue`s —
            // BEFORE the index-bounds check three statements below, so the day the file genuinely
            // contains more than one textual match of the signature regex, every overrider attributed to
            // THAT file is reported unattributable, even where the bounds check right below would in
            // fact attribute each one correctly (a match outside the located class's window is real
            // ambiguity that both orderings catch correctly either way). A second `class` TOKEN is
            // neither necessary nor sufficient for this: it needs either (a) a second `Window`-derived
            // type in the same file whose base declares a virtual `OnClosed(EventArgs)` — zero such
            // types exist across all eight current overrider files today — or (b) a second textual match
            // that is not a declaration at all: a string literal, or — the dangerous one — a
            // `#if false` / preprocessor-disabled block. `StripLineAndBlockComments` strips only `//` and
            // `/* */`; a disabled block carrying the signature is invisible to the compiler and to
            // reflection, fully visible to this regex, trips no OTHER ratchet (a stray string literal
            // would hit `TextLiteralRatchetTests`; a disabled block would not), and is exactly how the
            // original F1 defect was demonstrated. When it fires it names EVERY overrider attributed to
            // that file, not only the newly-ambiguous one. (`Views/SettingsWindow.xaml.cs` carries four
            // nested classes but no exposure here, since it is not an overrider file.)
            //
            // Direction is fail-closed (false RED, never false GREEN) — but fail-closed is not the same
            // as safe: a false red here reads, by its own message, as "ambiguous — split the file", and
            // a reviewer who trusts that message rather than re-deriving it could "fix" a correct
            // assertion by deleting or working around it, which is this file's own repeated warning in
            // a different costume. ⛔ Do NOT hoist the bounds check above this one to fix it: that would
            // send the `> 1` branch's own mutant green and invalidate the non-vacuity proof already on
            // record for this exact check — the ambiguity branch would need an entirely new mutant and a
            // fresh RED→GREEN pair. The remedy, if this is ever hit for real: hoist the bounds check
            // above this one and filter `sigs` to the located window BEFORE counting, so ambiguity is
            // judged only on matches that would actually be attributed to this type — not a reflex
            // reorder of these two checks performed casually, and not "split the file", which is
            // production churn forced by a test's parser.
            var sigs = Regex.Matches(file.Text, @"protected\s+override\s+void\s+OnClosed\s*\(\s*EventArgs\s+\w+\s*\)");
            if (sigs.Count > 1)
            {
                violations.Add($"{type.Name} ({file.Relative}): {sigs.Count} OnClosed signatures in one " +
                                "file, so this body cannot be attributed to " + type.Name + " — split the " +
                                "file or scope the parse to the class. This is NOT a missing base.OnClosed " +
                                "report.");
                continue;
            }

            var signature = sigs.Count == 1 ? sigs[0] : Match.Empty;
            if (!signature.Success)
            {
                violations.Add($"{type.Name} ({file.Relative}): reflection confirms an OnClosed " +
                                "override but the signature-extraction regex found none in its file — " +
                                "the regex needs to be updated, not silently trusted");
                continue;
            }

            // Exactly one signature in the file is not enough: a hand-written partial class whose
            // OnClosed lives in a DIFFERENT file, sharing this file with an unrelated class that has
            // its own (different) OnClosed, would also show exactly one signature here — the WRONG
            // class's. Close it with an index comparison, not a brace walk (a walk would need
            // ExtractBracedBody over whole classes, whose escape handling is unsafe at that scale —
            // see the note on :430 below): the signature must fall between this located "class T"
            // declaration and the next "class" declaration in the same file (or end-of-file, if none).
            //
            // The attribution rule this rests on, stated rather than left implicit: (a) attribution is
            // by simple name in the FIRST matching file — the `files.FirstOrDefault` above examines one
            // file only, and this bounds check then confirms only that the signature sits inside A class
            // of that name IN THAT FILE, never that it is the only file declaring that name; (b) the
            // upper bound is the next `class` token of ANY kind, nested classes included, not the next
            // TOP-LEVEL class — or a STRING LITERAL matching `class <word>` (a log message, say), since
            // `StripLineAndBlockComments` strips `//` and `/* */` but not string literal contents.
            // `FirstRunGuideWindow.xaml.cs`'s nested `InertRegistrar` (:618) is the live example of the
            // first — `FirstRunGuideWindow.OnClosed` (:151) passes only because it is written before
            // `InertRegistrar`'s declaration, not because nesting is irrelevant to the bound. Measured
            // latent, not live: each of the eight current overriders resolves to exactly one file, so
            // (a)'s gap has nothing to exploit today.
            //
            // ⚠️ Coupled to AppSourceFiles' obj/bin path-segment filter, and the two cannot be read in
            // isolation. The degradation direction, stated first because it is the point: if the segment
            // filter is ever called cosmetic and reverted, the failure mode is a FALSE RED, not a silent
            // miss — the generated partial has no OnClosed signature, so the "none found" check three
            // statements above would fire. Measured, by name, confirmed by reading each file: FIVE of
            // the eight current overriders have a live WPF-generated partial declaring their class name
            // under `obj/` — `obj/Debug/net10.0-windows/Overlays/BackstageWindow.g.cs`,
            // `FirstRunGuideWindow.g.cs`, `GlassBackdropWindow.g.cs`, `QuickActionsGridWindow.g.cs`,
            // `TaskSwitcherWindow.g.cs` — every one of the five containing ZERO `OnClosed` occurrences.
            // Under the OLD `Contains("/obj/")` substring filter (a top-level `obj/…` relative path has
            // no leading slash to match), those five were live `FirstOrDefault` candidates alongside the
            // real source file for (a) above; the real file is reported to have won that race only by
            // enumeration order, not by any rule that favours it. If the path-segment filter is ever
            // called cosmetic and reverted, this attribution degrades with it — the two fixes are one
            // fix, not two independent ones.
            // ⛔ Stopping rule, so a fourth trigger does not become a fourth clause: naming the RULE
            // (the bound is the next "class <word>" text after the declaration) is what stops the
            // message drifting as new triggers are found; this comment's own escalation path is what
            // stops the COMMENT drifting. If a fourth trigger for a stray "class <word>" match is ever
            // found, the answer is not another named case — it is making the bound literal-and-nesting
            // aware: hoist the bounds check earlier and have it skip matches inside string literals and
            // disabled blocks, rather than enumerating what produced the match.
            var classDecl = Regex.Match(file.Text, $@"class\s+{Regex.Escape(type.Name)}\b");
            var nextClassDecl = Regex.Matches(file.Text, @"\bclass\s+\w+")
                .Where(m => m.Index > classDecl.Index)
                .FirstOrDefault();
            var classUpperBound = nextClassDecl?.Index ?? file.Text.Length;
            if (signature.Index < classDecl.Index || signature.Index >= classUpperBound)
            {
                violations.Add($"{type.Name} ({file.Relative}): the OnClosed signature is not within " +
                                type.Name + "'s bounds as this scan computes them. The bound is the " +
                                "next text matching `class <word>` after " + type.Name + "'s own " +
                                "declaration: comments are stripped before matching, but nested " +
                                "declarations, string literals and #if-disabled blocks are NOT. If that " +
                                "match is a declaration you can move, move it below the override. If " +
                                "it is inside a string literal or a disabled block, do NOT edit " +
                                "production text to satisfy this scan — fix the bound instead (see the " +
                                "note directly above this check). Only if the signature genuinely " +
                                "belongs to a different class is splitting the file or scoping the " +
                                "parse the right answer. This is NOT a missing base.OnClosed report.");
                continue;
            }

            var openBrace = file.Text.IndexOf('{', signature.Index + signature.Length);
            if (openBrace < 0)
            {
                violations.Add($"{type.Name} ({file.Relative}): found the OnClosed signature but no " +
                                "opening brace after it");
                continue;
            }

            var body = ExtractBracedBody(file.Text, openBrace);
            if (!Regex.IsMatch(body, @"base\s*\.\s*OnClosed"))
                violations.Add($"{type.Name} ({file.Relative}): OnClosed override does not call base.OnClosed");
        }

        Check.WithCustomMessage(
                "IsClosed is set only from OverlayWindow's base Closed event. An override that forgets " +
                "base.OnClosed(e) leaves IsClosed false forever — the lifetime guard keeps matching as " +
                "'not closed' and Show()/Hide() runs on an already-closed window again. Offending " +
                "override(s): " + string.Join(", ", violations))
            .That(violations).IsEmpty();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────

    private static IEnumerable<(string Relative, string Text)> AppSourceFiles()
    {
        var root = Path.Combine(RepoRoot(), "src", "EyeCtrl.App");
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            // Path SEGMENTS, not a substring: "/obj/" never matches a top-level "obj/Debug/..." (no
            // leading slash on a relative path), which let every generated file through unfiltered.
            if (relative.Split('/').Any(segment =>
                    string.Equals(segment, "obj", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(segment, "bin", StringComparison.OrdinalIgnoreCase)))
                continue;

            yield return (relative, StripLineAndBlockComments(File.ReadAllText(file)));
        }
    }

    /// <summary>Strips // and /* */ comments (not preceded by ':', so pack:// and http:// inside string
    /// literals survive), the same rule <c>SourceScanner.StripComments</c> uses in EyeCtrl.App.Tests.
    /// Not shared across test projects — each Architecture.Tests file keeps its own small helpers, the
    /// existing convention here (see each class's own <c>RepoRoot</c>).</summary>
    private static string StripLineAndBlockComments(string text) =>
        Regex.Replace(Regex.Replace(text, @"/\*.*?\*/", " ", RegexOptions.Singleline), @"(?<!:)//[^\n]*", " ");

    /// <summary>
    /// Returns the braced body starting at <paramref name="openBraceIndex"/> (inclusive), balancing
    /// nested braces while treating braces inside string/char literals as inert — a log line like
    /// <c>"Overlay band: {Overlay} band={Band}"</c> contains real '{'/'}' characters that must not be
    /// mistaken for method-body structure.
    /// </summary>
    private static string ExtractBracedBody(string text, int openBraceIndex)
    {
        var depth = 0;
        var inString = false;
        var inChar = false;

        for (var i = openBraceIndex; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (c == '\\') { i++; continue; }
                if (c == '"') inString = false;
                continue;
            }
            if (inChar)
            {
                if (c == '\\') { i++; continue; }
                if (c == '\'') inChar = false;
                continue;
            }
            if (c == '"') { inString = true; continue; }
            if (c == '\'') { inChar = true; continue; }
            if (c == '{') { depth++; continue; }
            if (c == '}')
            {
                depth--;
                if (depth == 0) return text[openBraceIndex..(i + 1)];
            }
        }

        throw new InvalidOperationException("Unbalanced braces starting at index " + openBraceIndex);
    }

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
