namespace EyeCtrl.ViewModels.Tests;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using EyeCtrl.Core.Interfaces;
using EyeCtrl.Core.Settings;
using Microsoft.Extensions.Logging;

/// <summary>
/// D4's wiring into the keyboard: the show/hide check logs the EVENT-DRIVEN verdict beside the one-shot
/// poll, reads the foreground process name and runs off the caller's thread. D3 turned the poll from evidence
/// into the DECIDER: it can raise the sensitive state, and it can never be cleared by the event path (see
/// <c>KeyboardPollDecidesTests</c>).
/// </summary>
public class KeyboardSensitiveCheckWiringTests
{
    private sealed class Capture : ILogger<KeyboardViewModel>
    {
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, string Message)> _lines = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_gate) _lines.Add((logLevel, formatter(state, exception)));
        }

        public (LogLevel Level, string Message)[] Snapshot() { lock (_gate) return _lines.ToArray(); }

        public string[] Messages() => Snapshot().Select(e => e.Message).ToArray();
    }

    private sealed class FakeSensitive : ISensitiveContextDetector, IFocusEventDiagnostics
    {
        public bool IsSensitiveActive { get; set; }
        public FocusEventCounts Counts { get; set; } = new(7, 1, 0, 3);
        public FocusEventCounts GetFocusEventCounts() => Counts;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class FakePoll : IFocusedPasswordPoll
    {
        public Func<bool?> Read = () => null;
        public int Reads;

        public bool? ReadIsPassword()
        {
            Interlocked.Increment(ref Reads);
            return Read();
        }
    }

    private sealed class FakeProbe : IKeyboardContextProbe
    {
        public string? GetForegroundProcessName() => "WINWORD.exe";
        public string? ReadFocusedTextTail(int maxChars) => null;
    }

    private static KeyboardViewModel New(Capture log, ISensitiveContextDetector sensitive,
        IFocusedPasswordPoll poll) =>
        new(new EyeCtrlSettings(), new WeakReferenceMessenger(), logger: log, contextProbe: new FakeProbe(),
            sensitiveContext: sensitive, sensitivePoll: poll);

    [Fact]
    public async Task AShowCheck_LogsTheEventVerdictThePollTheProcessAndTheLiveCounts()
    {
        var log = new Capture();
        var vm = New(log, new FakeSensitive { IsSensitiveActive = true }, new FakePoll { Read = () => false });

        await vm.BeginSensitiveCheck("show").WaitAsync(TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken);

        Check.That(log.Messages()).ContainsExactly(
            "Sensitive check at show: event=true poll=false proc=WINWORD.exe events=7 password=1 failures=0 own=3");
        Check.WithCustomMessage("The day file starts at Information: a Debug line is a no-show at the sitting.")
            .That(log.Snapshot().All(l => l.Level == LogLevel.Information)).IsTrue();
    }

    [Fact]
    public async Task ThePollRaisesTheVerdict_AndTheEventPathStillRaisesIt()
    {
        // D3 replaced "the poll never changes the verdict": the poll now DECIDES the password case. The
        // event path can still raise (event says password, poll says not: still sensitive).
        var sensitive = new FakeSensitive { IsSensitiveActive = true };
        var vm = New(new Capture(), sensitive, new FakePoll { Read = () => false });
        await vm.BeginSensitiveCheck("show").WaitAsync(TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken);
        Check.That(vm.IsSensitiveContext).IsTrue();      // event said password, poll said not: raised

        var notSensitive = new FakeSensitive { IsSensitiveActive = false };
        var vm2 = New(new Capture(), notSensitive, new FakePoll { Read = () => true });
        await vm2.BeginSensitiveCheck("hide").WaitAsync(TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken);
        Check.That(vm2.IsSensitiveContext).IsTrue();     // event said not, poll said password: the poll decides
    }

    [Fact]
    public async Task TheShowAndHideLines_EventField_IsTheDetectorAlone_NotThePollsVerdict()
    {
        // MUTANT PIN: the sitting reads "event=false poll=true" as "the event path missed it". A combined value
        // would print event=true after the first poll and hide exactly that.
        var log = new Capture();
        var vm = New(log, new FakeSensitive { IsSensitiveActive = false }, new FakePoll { Read = () => true });

        await vm.BeginSensitiveCheck("show").WaitAsync(TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken);
        await vm.BeginSensitiveCheck("hide").WaitAsync(TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken);

        var lines = log.Messages().Where(m => m.StartsWith("Sensitive check at", StringComparison.Ordinal)).ToArray();
        Check.That(lines.Length).IsEqualTo(2);
        Check.WithCustomMessage(string.Join(" | ", lines))
            .That(lines.All(l => l.Contains("event=false poll=true", StringComparison.Ordinal))).IsTrue();
    }

    [Fact]
    public async Task TheCheck_DoesNotPollOnTheCallersThread()
    {
        using var release = new ManualResetEventSlim(false);
        using var started = new ManualResetEventSlim(false);
        var poll = new FakePoll
        {
            Read = () =>
            {
                started.Set();
                release.Wait(TimeSpan.FromSeconds(60));
                return true;
            },
        };
        var vm = New(new Capture(), new FakeSensitive(), poll);

        try
        {
            var call = Task.Run<Task>(() => vm.BeginSensitiveCheck("show"));
            Check.That(started.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).IsTrue();
            var check = await call.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            // CAUSAL: the read cannot end while `release` is unset, so a Begin that already returned did not
            // wait for it, and the check's own task is still outstanding.
            Check.WithCustomMessage("BeginSensitiveCheck must return before the poll answers")
                .That(check.IsCompleted).IsFalse();
        }
        finally
        {
            release.Set();
        }
    }
}
