namespace EyeCtrl.App.Tests.Services;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using EyeCtrl.App.Tests;

/// <summary>
/// W3(b) of crash-dialog-off-per-process: the production wiring is three entry points and no unit
/// test can run them (each is a real process start), so these source ratchets fail when the call is
/// dropped, is not the first statement, runs after anything a static constructor or field
/// initializer puts in front of it, or the line's level wiring is lost. Fixup 01 (review-01 F1)
/// moved the App's call into its constructor - before the generated Main loads App.xaml - and F3
/// pins that success goes to Information and failure to Warning in all three processes. Each is a
/// required mutant kill from the ticket or the review.
/// </summary>
public class CrashDialogWiringRatchetTests
{
    private const string Disable = "CrashDialogPolicy.Disable()";

    private static string RepoFile(params string[] parts) =>
        File.ReadAllText(Path.Combine(
            new[] { SourceScanner.RepoRoot().FullName }.Concat(parts).ToArray()));

    /// <summary>The text between the method's opening brace and the call must be blank, i.e. it
    /// is the method's FIRST statement.</summary>
    private static void AssertFirstStatement(
        string source, string methodSignature, string call, string message)
    {
        int method = source.IndexOf(methodSignature, StringComparison.Ordinal);
        Check.WithCustomMessage($"{message}: the entry method is gone").That(method).IsStrictlyGreaterThan(-1);

        int brace = source.IndexOf('{', method);
        int callIndex = source.IndexOf(call, brace, StringComparison.Ordinal);
        Check.WithCustomMessage(message).That(callIndex).IsStrictlyGreaterThan(brace);

        // The call's own line must be the first line after the brace: everything before it can be
        // blank (the comment was stripped), so "var crashDialog =" is fine but any prior statement
        // is not.
        int lineStart = Math.Max(brace + 1, source.LastIndexOf('\n', callIndex) + 1);
        Check.WithCustomMessage(message + ": it must be on the method's first statement line")
            .That(source[(brace + 1)..lineStart].Trim()).IsEmpty();
    }

    /// <summary>
    /// The level wiring: success must be written at Information and failure at Warning, in that
    /// order. Review-01 r6 (the App's info lambda → <c>Log.Warning</c>) survived without this; the
    /// production Report path runs inside the real startup, so the order is pinned in source.
    /// </summary>
    private static void AssertInfoThenWarning(string source, int report, string message)
    {
        int length = Math.Min(source.Length - report, 240);
        string window = source.Substring(report, length);
        int info = window.IndexOf("line => Log.Information(", StringComparison.Ordinal);
        int warning = window.IndexOf("line => Log.Warning(", StringComparison.Ordinal);

        Check.WithCustomMessage(message + ": the success line must be logged at Information (INF)")
            .That(info).IsStrictlyGreaterThan(-1);
        Check.WithCustomMessage(message + ": the failure line must be logged at Warning (WRN)")
            .That(warning).IsStrictlyGreaterThan(-1);
        Check.WithCustomMessage(message + ": Information must be the first sink (the success line)")
            .That(info).IsStrictlyLessThan(warning);
    }

    [Fact]
    public void App_DisablesTheDialog_FirstInItsConstructor_AndLogsItAtInformation()
    {
        string source = SourceScanner.StripComments(RepoFile("src", "EyeCtrl.App", "App.xaml.cs"));

        // F1: the generated Main runs new App(), then InitializeComponent() (App.xaml, which merges
        // EyeCtrl.Controls' OverlayStyles.xaml), then Run() - so OnStartup is too late for a broken
        // Controls dll or a XAML parse error.
        AssertFirstStatement(
            source,
            "public App()",
            Disable,
            "App's parameterless constructor no longer sets WER no-UI as its first statement: the "
            + "generated Main loads App.xaml (and the merged Controls dictionaries) before OnStartup, "
            + "so a broken Controls dll or a XAML parse error would crash with the dialog on");

        int logging = source.IndexOf("LoggingInitializer.Initialize(logsDir);", StringComparison.Ordinal);
        int report = source.IndexOf("crashDialog.Report(", logging, StringComparison.Ordinal);
        Check.WithCustomMessage("App never reports the WER outcome once logging exists")
            .That(logging).IsStrictlyGreaterThan(-1);
        Check.WithCustomMessage("App never reports the WER outcome once logging exists")
            .That(report).IsStrictlyGreaterThan(logging);

        AssertInfoThenWarning(source, report, "App's Report call");
    }

    [Fact]
    public void Supervisor_DisablesTheDialog_FirstInMain_AndLogsIt()
    {
        string source = SourceScanner.StripComments(RepoFile("src", "EyeCtrl.Supervisor", "Program.cs"));

        AssertFirstStatement(
            source,
            "private static int Main(string[] args)",
            Disable,
            "Supervisor Program.Main no longer sets WER no-UI as its first statement");

        int disable = source.IndexOf(Disable, StringComparison.Ordinal);
        int guard = source.IndexOf("new SingleInstanceGuard(", StringComparison.Ordinal);
        Check.WithCustomMessage(
                "the Supervisor sets WER no-UI after its single-instance guard: a duplicate start "
                + "can exit/FailFast before the flag is on.")
            .That(guard).IsStrictlyGreaterThan(disable);

        int logging = source.IndexOf("SupervisorLoggingInitializer.Initialize(logsDir);", StringComparison.Ordinal);
        int report = source.IndexOf("_crashDialog.Report(", logging, StringComparison.Ordinal);
        Check.WithCustomMessage("the Supervisor never reports the WER outcome once logging exists")
            .That(logging).IsStrictlyGreaterThan(-1);
        Check.WithCustomMessage("the Supervisor never reports the WER outcome once logging exists")
            .That(report).IsStrictlyGreaterThan(logging);

        AssertInfoThenWarning(source, report, "the Supervisor's Report call");
    }

    [Fact]
    public void Setup_DisablesTheDialog_FirstInMain_BeforeTheWorkingDirectoryMove_AndLogsIt()
    {
        string source = SourceScanner.StripComments(RepoFile("src", "EyeCtrl.Setup", "Program.cs"));

        AssertFirstStatement(
            source,
            "public static int Main(string[] args)",
            Disable,
            "Setup Program.Main no longer sets WER no-UI as its first statement");

        int disable = source.IndexOf(Disable, StringComparison.Ordinal);
        int enter = source.IndexOf("SetupWorkingDirectory.Enter();", StringComparison.Ordinal);
        Check.WithCustomMessage(
                "Setup sets WER no-UI after SetupWorkingDirectory.Enter: a crash in the move can "
                + "still show the dialog.")
            .That(enter).IsStrictlyGreaterThan(disable);

        int logging = source.IndexOf("new CompositeSetupLog(", StringComparison.Ordinal);
        int report = source.IndexOf("crashDialog.Report(", logging, StringComparison.Ordinal);
        Check.WithCustomMessage("Setup never reports the WER outcome once its log exists")
            .That(logging).IsStrictlyGreaterThan(-1);
        Check.WithCustomMessage("Setup never reports the WER outcome once its log exists")
            .That(report).IsStrictlyGreaterThan(logging);

        Check.WithCustomMessage(
                "Setup's success line must go to log.Info and the failure to log.Warn (review-01 F3)")
            .That(source[report..Math.Min(source.Length, report + 80)])
            .Contains("crashDialog.Report(log.Info, log.Warn)");
    }

    /// <summary>
    /// Review-02 n2 of #380, review-01 F1c of D2: the constructor-body ratchet only sees what
    /// runs in that body — a <c>static App()</c> constructor would run BEFORE it, with every
    /// static field initializer running before the static constructor in turn — and App is
    /// partial, so the construct can hide in ANY of its files, not just App.xaml.cs (#380
    /// review-02's "single partial file" is now pinned by the scan itself). Fail on the
    /// construct itself: no App partial may declare a static constructor.
    /// </summary>
    [Fact]
    public void App_HasNoStaticConstructor_BeforeTheDialogIsDisabled()
    {
        var offenders = AppPartialSources()
            .Where(f => Regex.IsMatch(
                SourceScanner.StripComments(File.ReadAllText(f)), @"\bstatic\s+App\s*\("))
            .Select(Path.GetFileName)
            .ToList();

        Check.WithCustomMessage(
                $"a static App constructor exists (in: {string.Join(", ", offenders)}): it (and "
                + "every static field initializer) runs BEFORE the instance constructor body the "
                + "Disable() ratchet pins, so user code would run while the WER crash dialog is "
                + "still on. (H3: whitespace-tolerant — 'static App ()' evaded the literal match.)")
            .That(offenders).IsEmpty();
    }

    /// <summary>
    /// Review-01 F1 of D2, seen-by-reading: a constructor initializer runs before the body —
    /// <c>public App() : this(Early())</c> executes while the WER crash dialog is still on —
    /// and <see cref="AssertFirstStatement"/> starts at the brace, so it cannot see it. No App
    /// constructor may carry a <c>: this(...)</c> / <c>: base(...)</c> chain.
    /// </summary>
    [Fact]
    public void App_ConstructorInitializers_DoNotRunCode_BeforeTheConstructorBody()
    {
        var offenders = AppPartialSources()
            .Select(f => (File: f, Text: SourceScanner.StripComments(File.ReadAllText(f))))
            .SelectMany(p => CtorInitializerUses(p.File, p.Text))
            .ToList();

        Check.WithCustomMessage(
                $"an App constructor initializer runs code before the constructor body the "
                + $"Disable() ratchet pins: {string.Join("; ", offenders)} — remove the chain or "
                + "move its work below the constructor's first statement.")
            .That(offenders).IsEmpty();
    }

    /// <summary>
    /// Review-02 n1 of #380, review-01 F1a/F1b/F1c and review-02 G1 of D2: every field
    /// initializer on the class level — instance or static, in ANY <c>partial class App</c>
    /// file — runs BEFORE the constructor body, so the first-statement ratchet is blind to them
    /// (its own mutant, <c>Assembly.Load</c> in an initializer, survived the whole review). The
    /// triviality rule is INVERTED (G1): only a literal — or a parameterless <c>() =&gt;</c>
    /// lambda over one — is trivial; EVERYTHING else is flagged and must equal EXACTLY the one
    /// known initializer statement, so no shape the scan never anticipated can pass (the
    /// per-feature rules — '(', '.', 'new' — missed the unqualified getter read
    /// <c>_e4 = EarlyProbe</c>). The flagged set must equal EXACTLY that statement, so any
    /// addition is a deliberate edit of the equality, like moving the statement below the
    /// Disable call. The one known statement: <see cref="RollingFaultBudget"/>'s budget — a
    /// sealed class holding an int, a long, a <c>Func&lt;long&gt;</c> and a
    /// <c>Queue&lt;long&gt;</c> it allocates; its constructor only assigns those fields, does
    /// no I/O, and lives in EyeCtrl.Core, the same assembly <c>CrashDialogPolicy</c> needs
    /// anyway (review-02 of #380 under F1; D2 review-01 F2). The scan reads comment-stripped
    /// source as text — a false flag (a string literal that looks like a call) fails visibly
    /// here and is a prompt to refine, never a silent pass.
    /// </summary>
    [Fact]
    public void App_FieldInitializers_ThatRunBeforeTheConstructorBody_StayTrivial()
    {
        var flagged = AppPartialSources()
            .Select(f => SourceScanner.StripComments(File.ReadAllText(f)))
            .SelectMany(source => ClassLevelStatements(source, "partial class App"))
            .Where(IsSideEffectingInitializer)
            .Select(Normalize)
            .ToList();

        Check.WithCustomMessage(
                $"the class-level initializers that run before the WER no-UI flag are not exactly "
                + $"the one known trivial statement — got [{string.Join("; ", flagged)}] — move "
                + "anything else below the constructor's first statement, or edit this equality "
                + "deliberately.")
            .That(flagged).ContainsExactly(KnownTrivialInitializer);
    }

    /// <summary>
    /// The only class-level initializer with side effects today, normalized whitespace and
    /// WITHOUT the trailing semicolon (the scan captures up to it): the dispatcher-fault budget.
    /// The ratchet asserts the flagged set equals exactly this.
    /// </summary>
    private const string KnownTrivialInitializer =
        "private readonly RollingFaultBudget _dispatcherFaultBudget = new(10, TimeSpan.FromSeconds(60))";

    /// <summary>
    /// Every .cs file under src/EyeCtrl.App (obj/ and bin/ excluded) that declares
    /// <c>partial class App</c> as a whole word — 'partial class AppShell' must not match
    /// (review-02 G4) — today exactly App.xaml.cs. This scan is what pins "App is a single
    /// partial file" instead of assuming it (review-01 F1c).
    /// </summary>
    private static List<string> AppPartialSources()
    {
        string root = Path.Combine(SourceScanner.RepoRoot().FullName, "src", "EyeCtrl.App");
        var files = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(f => (Path: f, Text: SourceScanner.StripComments(File.ReadAllText(f))))
            .Where(p => Regex.IsMatch(p.Text, @"\bpartial\s+class\s+App\b"))
            .Select(p => p.Path)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        Check.WithCustomMessage(
                "no .cs file under src/EyeCtrl.App declares 'partial class App' — the ratchet's "
                + "anchor (class shape or project layout) has moved; refine the scan.")
            .That(files).Not.IsEmpty();
        return files;
    }

    /// <summary>Collapses every whitespace run to one space, trims both ends.</summary>
    private static string Normalize(string statement) =>
        string.Join(' ', statement.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// The ': this(...)' / ': base(...)' chains of any App constructor in the file, with the
    /// file name — each one runs code before the body the first-statement ratchet pins.
    /// </summary>
    private static List<string> CtorInitializerUses(string file, string source)
    {
        var offenders = new List<string>();
        int index = 0;
        while ((index = source.IndexOf("App(", index, StringComparison.Ordinal)) >= 0)
        {
            if (index == 0 || !char.IsLetterOrDigit(source[index - 1]))
            {
                int openParen = index + "App(".Length - 1;
                int closeParen = source.IndexOf(')', openParen);
                int brace = source.IndexOf('{', openParen);
                if (closeParen >= 0 && brace >= 0 && closeParen < brace)
                {
                    string between = source[closeParen..brace];
                    // G2: whitespace-tolerant — ':this(' / ': this (' evade a literal Contains.
                    if (Regex.IsMatch(between, @"^\)\s*:\s*(this|base)\s*\("))
                    {
                        offenders.Add($"{Path.GetFileName(file)}: {Normalize(between)}");
                    }
                }
            }

            index += "App(".Length;
        }

        return offenders;
    }

    /// <summary>
    /// One source statement that lives directly on the class level (brace depth 1): a field
    /// declaration, an expression-bodied member, or an extern declaration. These run before or
    /// regardless of the constructor body.
    /// </summary>
    private static List<string> ClassLevelStatements(string source, string classDeclaration)
    {
        int classIndex = source.IndexOf(classDeclaration, StringComparison.Ordinal);
        Check.WithCustomMessage(
                "a partial App file no longer declares the class this ratchet scans (or lost the "
                + "declaration's opening brace).")
            .That(classIndex).IsStrictlyGreaterThan(-1);

        int brace = source.IndexOf('{', classIndex);
        var statements = new List<string>();
        var depth = 0;
        int start = -1;
        for (int i = brace; i < source.Length; i++)
        {
            char c = source[i];
            if (c == '{')
            {
                if (depth == 1 && start >= 0)
                {
                    // A brace directly on the class level while a statement is pending: a member
                    // body's brace just resets the scan, but a brace INSIDE an initializer (the
                    // pending statement already assigns) is a shape this textual scan cannot
                    // parse — fail visibly here rather than let the scan miss a side effect.
                    if (AssignmentIndex(source[start..i]) >= 0)
                    {
                        Check.WithCustomMessage(
                                $"a class-level initializer carries a brace, which this textual "
                                + $"scan cannot parse: << {source[start..Math.Min(i + 40, source.Length)]} "
                                + "… >> — refine the scan before trusting its result.")
                            .That(false).IsTrue();
                    }

                    start = -1;
                }

                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 1)
                    start = -1;
            }
            else if (depth == 1)
            {
                if (c == ';')
                {
                    if (start >= 0)
                        statements.Add(source[start..i]);
                    start = -1;
                }
                else if (start < 0 && !char.IsWhiteSpace(c))
                {
                    start = i;
                }
            }
        }

        return statements;
    }

    /// <summary>
    /// True for a class-level statement whose initializer is NOT provably trivial (review-02 G1
    /// of D2: the rule is INVERTED — list the trivial shapes, flag everything else — so a shape
    /// the scan never anticipated cannot slip through, e.g. an unqualified same-class property
    /// getter <c>_e4 = EarlyProbe</c>, which has no '(', '.' or 'new'). Trivial: a literal
    /// (<c>true</c>/<c>false</c>/<c>null</c>/<c>default</c>, numeric, string, char — with a
    /// trailing null-forgiving '<c>!</c>' allowed) or a parameterless <c>() =&gt;</c> lambda
    /// over a literal. Skipped outright: <c>extern</c> declarations (an attribute's named
    /// arguments are not runtime code) and expression-bodied members (<c>=&gt;</c> before the
    /// assignment). The <c>const</c> skip looks only at the declaration part (review-02 G3: a
    /// string literal holding "const " in the INITIALIZER must not suppress the scan).
    /// </summary>
    private static bool IsSideEffectingInitializer(string statement)
    {
        // H2: 'extern' must be a token of the DECLARATION region, not a substring — the old
        // Contains matched 'private readonly int _externalProbe = ...' as if it were a
        // P/Invoke. The region skips leading attribute blocks first, because a named argument
        // inside [DllImport(.., CharSet = CharSet.Unicode)] would otherwise truncate the
        // declaration part at its own '='.
        if (IsExternDeclaration(statement))
            return false;

        int assignment = AssignmentIndex(statement);
        if (assignment < 0)
            return false;

        int arrow = statement.IndexOf("=>", StringComparison.Ordinal);
        if (arrow >= 0 && arrow < assignment)
            return false;

        // G3: 'const' must be a token of the DECLARATION part; its initializer is compile-time.
        if (statement[..assignment]
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Any(token => token == "const"))
        {
            return false;
        }

        return !IsTrivialLiteral(statement[(assignment + 1)..]);
    }

    /// <summary>
    /// True if the statement declares an <c>extern</c> member: 'extern' is a whole token of the
    /// declaration region — the statement with leading attribute blocks skipped, up to the
    /// assignment — so '_externalProbe' is NOT one (review-03 H2) while a P/Invoke is.
    /// </summary>
    private static bool IsExternDeclaration(string statement)
    {
        int i = 0;
        while (i < statement.Length)
        {
            while (i < statement.Length && char.IsWhiteSpace(statement[i]))
                i++;

            if (i < statement.Length && statement[i] == '[')
            {
                int close = statement.IndexOf(']', i);
                if (close < 0)
                    return false;

                i = close + 1;
            }
            else
            {
                break;
            }
        }

        string declaration = statement[i..];
        int assignment = AssignmentIndex(declaration);
        string region = assignment >= 0 ? declaration[..assignment] : declaration;
        return region
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Any(token => token == "extern");
    }

    /// <summary>
    /// True if the whole initializer expression is a literal — the only shapes that cannot run
    /// code while the WER crash dialog is still on (review-02 G1). A parameterless
    /// <c>() =&gt;</c> lambda is trivial when its BODY is (creating it invokes nothing);
    /// <c>() =&gt; SomeGetter()</c> is not.
    /// </summary>
    private static bool IsTrivialLiteral(string initializer)
    {
        string t = initializer.Trim();

        // A trailing null-forgiving operator stays trivial: '= null!' is today's common form.
        t = t.TrimEnd('!').TrimEnd();

        if (t is "true" or "false" or "null" or "default")
            return true;

        if (NumericLiteral.IsMatch(t) || CharLiteral.IsMatch(t))
            return true;

        // A plain or verbatim string literal, FULLY ANCHORED (review-03 H1: '"" + .. + ""'
        // starts and ends with a quote but is a concatenation). '$"-{interp}"' and raw
        // strings stay flagged.
        if (StringLiteral.IsMatch(t) || VerbatimStringLiteral.IsMatch(t))
            return true;

        if (t.StartsWith("("))
        {
            int arrow = t.IndexOf("=>", StringComparison.Ordinal);
            if (arrow >= 0 && t[..arrow].Trim() == "()")
                return IsTrivialLiteral(t[(arrow + 2)..]);
        }

        return false;
    }

    /// <summary>The first '=' that is an assignment: not '=>' and not part of '==', '+=', … .</summary>
    private static int AssignmentIndex(string statement)
    {
        for (int i = 0; i < statement.Length; i++)
        {
            if (statement[i] != '=')
                continue;

            if (i + 1 < statement.Length && statement[i + 1] == '>')
                continue;

            if (i > 0 && "=!<>+-*/%&|?:^".Contains(statement[i - 1]))
                continue;

            return i;
        }

        return -1;
    }

    private static readonly Regex NumericLiteral = new(
        @"^[+-]?(\d[\d_]*|0[xX][0-9a-fA-F_]+)(\.\d[\d_]*)?([eE][+-]?\d+)?(u|U|l|L|ul|UL|f|F|d|D|m|M)?$",
        RegexOptions.Compiled);

    private static readonly Regex CharLiteral = new(@"^'(\\.|[^\\'])'$", RegexOptions.Compiled);

    // H1: a string literal must be fully anchored — '"" + expr + ""' is a concatenation, not a
    // literal. Regular form allows escapes; the verbatim form's only escape is the doubled quote.
    private static readonly Regex StringLiteral = new("^\"([^\"\\\\\\r\\n]|\\\\.)*\"$", RegexOptions.Compiled);

    private static readonly Regex VerbatimStringLiteral = new("^@\"([^\"]|\"\")*\"$", RegexOptions.Compiled);
}
