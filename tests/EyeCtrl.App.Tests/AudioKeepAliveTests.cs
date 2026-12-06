namespace EyeCtrl.App.Tests;

using System.Runtime.InteropServices;
using NFluent;
using Xunit;

/// <summary>
/// F22's production keep-alive pieces, driven with managed fakes only: no real endpoint, no real
/// COM, no audio. Two layers:
/// <list type="bullet">
/// <item><see cref="SilentKeepAliveCore"/> — the lifecycle (open on show, 10 s tail, re-show
/// cancels, device-change reopen, fail-once, shutdown) with a fake clock and fake stream.</item>
/// <item><see cref="CoreAudioInterop.WasapiSilentStream"/> — the shared-mode stream's activation
/// role, buffer/silence math and failure containment with a fake enumerator/device/client.</item>
/// </list>
/// </summary>
public class AudioKeepAliveTests
{
    private sealed class FakeClock
    {
        public long Now;
        public long Read() => Now;
        public void Advance(long ms) => Now += ms;
    }

    private sealed class FakeSilentStream(FakeClock? clock = null, long openAdvanceMs = 0) : ISilentStream
    {
        public int OpenCalls, PumpCalls, CloseCalls;
        public bool OpenResult = true, PumpResult = true;
        public int OpenThreadId;
        public Action? OnClose;

        public bool Open()
        {
            OpenCalls++;
            OpenThreadId = Environment.CurrentManagedThreadId;
            clock?.Advance(openAdvanceMs);
            return OpenResult;
        }

        public bool Pump()
        {
            PumpCalls++;
            return PumpResult;
        }

        public void Close()
        {
            CloseCalls++;
            OnClose?.Invoke();
        }
    }

    private static SilentKeepAliveCore Core(
        Func<ISilentStream> factory, FakeClock clock, List<string>? lines = null) =>
        new(factory, clock.Read, line => lines?.Add(line));

    [Fact]
    public void StartTick_OpensOnce_AndRecordsTheOpenTime()
    {
        var clock = new FakeClock();
        var stream = new FakeSilentStream(clock, openAdvanceMs: 25);
        var core = Core(() => stream, clock);

        core.Start();
        core.Tick();

        Check.That(stream.OpenCalls).IsEqualTo(1);
        Check.That(core.TakeState().Status).IsEqualTo(AudioSessionDiagnostics.KeepAliveStatus.On);
        Check.That(core.TakeState().OpenMs).IsEqualTo(25);

        core.Tick();
        Check.WithCustomMessage("a second tick must top the open stream up, not open it again")
            .That(stream.OpenCalls).IsEqualTo(1);
        Check.That(stream.PumpCalls).IsEqualTo(1);
    }

    [Fact]
    public void StopAfterTail_KeepsTheStreamForTheLiteral10s_ThenClosesIt()
    {
        var clock = new FakeClock();
        var stream = new FakeSilentStream(clock, openAdvanceMs: 25);
        var core = Core(() => stream, clock);
        core.Start();
        core.Tick(); // open, clock = 25; the tail is measured from the stop request

        core.StopAfterTail();
        clock.Advance(9_999);
        core.Tick();
        Check.WithCustomMessage("the silent stream closed before the 10 s tail elapsed")
            .That(stream.CloseCalls).IsEqualTo(0);

        clock.Advance(1);
        core.Tick();
        Check.WithCustomMessage("the silent stream was still open after the 10 s tail")
            .That(stream.CloseCalls).IsEqualTo(1);
    }

    [Fact]
    public void ReShowInsideTheTail_CancelsTheStop_AndReusesTheOpenStream()
    {
        var clock = new FakeClock();
        var stream = new FakeSilentStream(clock);
        var core = Core(() => stream, clock);
        core.Start();
        core.Tick();
        core.StopAfterTail();
        clock.Advance(5_000);

        core.Start(); // the owner re-shows the keyboard inside the tail
        clock.Advance(6_000); // past the original stop deadline
        core.Tick();

        Check.WithCustomMessage("a re-show inside the tail restarted the stream instead of reusing it")
            .That(stream.OpenCalls).IsEqualTo(1);
        Check.WithCustomMessage("a re-show inside the tail did not cancel the pending close")
            .That(stream.CloseCalls).IsEqualTo(0);
        Check.That(core.TakeState().Status).IsEqualTo(AudioSessionDiagnostics.KeepAliveStatus.On);
        Check.That(core.TakeState().OpenMs).IsEqualTo(0); // already open: no new open time
    }

    [Fact]
    public void AReShowDuringTheTailClose_KeepsTheShowAlive()
    {
        // Review-02 N1: Start() runs on the UI thread while the worker closes the stream for the
        // tail. Start still sees _streamOpen and requests no open; the worker's stale snapshot
        // then took the status Off. The close must re-check the show state and request the
        // reopen instead of parking with no stream and no pending open.
        var clock = new FakeClock();
        SilentKeepAliveCore? core = null;
        var first = new FakeSilentStream(clock) { OnClose = () => core!.Start() }; // the re-show
        var second = new FakeSilentStream(clock);
        var streams = new Queue<FakeSilentStream>([first, second]);
        core = Core(() => streams.Dequeue(), clock);

        core.Start();
        core.Tick(); // open first
        core.StopAfterTail();
        clock.Advance(AudioSessionDiagnostics.KeepAliveTailMs);
        core.Tick(); // the tail close; Close() re-shows the keyboard
        core.Tick(); // the re-show's requested reopen

        Check.WithCustomMessage("a re-show that landed during the tail close lost the show's keep-alive")
            .That(second.OpenCalls).IsEqualTo(1);
        Check.That(core.TakeState().Status).IsEqualTo(AudioSessionDiagnostics.KeepAliveStatus.On);
        Check.WithCustomMessage("the worker parked with no stream and no pending open")
            .That(core.WaitTimeoutMs()).IsNotEqualTo(Timeout.Infinite);
    }

    [Fact]
    public void AReShowDuringTheDeviceChangeClose_KeepsTheShowAlive()
    {
        // Review-02 N1, device-change site: the keyboard was hidden inside its tail when the
        // default device changed, and a re-show landed while the worker closed the old stream.
        // The stale hidden snapshot must not set Off under the now-visible keyboard.
        var clock = new FakeClock();
        SilentKeepAliveCore? core = null;
        var first = new FakeSilentStream(clock) { OnClose = () => core!.Start() }; // the re-show
        var second = new FakeSilentStream(clock);
        var streams = new Queue<FakeSilentStream>([first, second]);
        core = Core(() => streams.Dequeue(), clock);

        core.Start();
        core.Tick(); // open first
        core.StopAfterTail(); // hidden, inside the tail
        core.OnDefaultDeviceChanged();
        core.Tick(); // close first (the re-show lands inside Close), reopen on the new default

        Check.WithCustomMessage(
                "a re-show that landed during the device-change close lost the show's keep-alive")
            .That(second.OpenCalls).IsEqualTo(1);
        Check.That(core.TakeState().Status).IsEqualTo(AudioSessionDiagnostics.KeepAliveStatus.On);
    }

    [Fact]
    public void AReShowDuringAPumpFailureClose_KeepsTheShowAlive()
    {
        // Review-02 N1, pump-failure site: the keyboard was hidden inside its tail and the stream
        // pump failed; the re-show landed while the worker closed it. The stale hidden snapshot
        // must not set Off under the now-visible keyboard.
        var clock = new FakeClock();
        SilentKeepAliveCore? core = null;
        var first = new FakeSilentStream(clock) { PumpResult = false };
        first.OnClose = () => core!.Start(); // the re-show lands inside the close
        var second = new FakeSilentStream(clock);
        var streams = new Queue<FakeSilentStream>([first, second]);
        core = Core(() => streams.Dequeue(), clock);

        core.Start();
        core.Tick(); // open first
        core.StopAfterTail(); // hidden, inside the tail
        core.Tick(); // pump fails; the close re-shows the keyboard; the show must recover

        Check.WithCustomMessage(
                "a re-show that landed during a pump-failure close lost the show's keep-alive")
            .That(second.OpenCalls).IsEqualTo(1);
        Check.That(core.TakeState().Status).IsEqualTo(AudioSessionDiagnostics.KeepAliveStatus.On);
        Check.WithCustomMessage("the worker parked with no stream and no pending open")
            .That(core.WaitTimeoutMs()).IsNotEqualTo(Timeout.Infinite);
    }

    [Fact]
    public void ReShowsDuringTheTailClose_LoseNoStarts_OnTheRealWorker()
    {
        // Review-02 N1 stress: 200 bounded rounds on the REAL WasapiSilentKeepAlive worker. Each
        // round hides the keyboard, lets the 10 s tail expire (fake clock) and re-shows EXACTLY
        // while the worker is inside the tail close — the window that lost 9 of 200 starts before
        // the re-check. The fake stream's Close waits for the test's Start, so every round hits
        // the window; the loop count and every wait are bounded.
        const int rounds = 200;
        var clock = new FakeClock();
        using var closeEntered = new ManualResetEventSlim(false);
        using var releaseClose = new ManualResetEventSlim(false);
        var racing = new RacingCloseStream(closeEntered, releaseClose);
        var core = Core(() => racing, clock);
        var keepAlive = new WasapiSilentKeepAlive(core);
        var expectedOpens = 0;
        try
        {
            for (var round = 0; round < rounds; round++)
            {
                racing.BlockClose = false;
                if (round == 0) expectedOpens = 1; // the first show's fresh open
                keepAlive.Start();
                Check.WithCustomMessage($"round {round}: the keep-alive never opened")
                    .That(WaitForOpens(racing, expectedOpens, 2_000)).IsTrue();
                Check.That(WaitForStatus(keepAlive, AudioSessionDiagnostics.KeepAliveStatus.On, 2_000))
                    .IsTrue();

                closeEntered.Reset();
                releaseClose.Reset();
                racing.BlockClose = true;
                keepAlive.StopAfterTail();
                clock.Advance(AudioSessionDiagnostics.KeepAliveTailMs);

                Check.WithCustomMessage($"round {round}: the worker never entered the tail close")
                    .That(closeEntered.Wait(2_000)).IsTrue();

                keepAlive.Start(); // the re-show lands inside the tail close
                expectedOpens++;
                releaseClose.Set();

                // The real measure: the re-show's stream actually OPENED. Status alone is stale
                // here (Start saw the old stream and set On before the close took it away).
                Check.WithCustomMessage(
                        $"round {round}: a re-show during the tail close lost its start")
                    .That(WaitForOpens(racing, expectedOpens, 2_000)).IsTrue();
                Check.WithCustomMessage(
                        $"round {round}: a re-show during the tail close did not end On")
                    .That(WaitForStatus(keepAlive, AudioSessionDiagnostics.KeepAliveStatus.On, 2_000))
                    .IsTrue();
            }
        }
        finally
        {
            releaseClose.Set();
            keepAlive.Shutdown();
            keepAlive.WorkerThread?.Join(TimeSpan.FromSeconds(5));
        }
    }

    private static bool WaitForOpens(RacingCloseStream stream, int expected, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (stream.OpenCalls >= expected) return true;
            Thread.Sleep(5);
        }
        return stream.OpenCalls >= expected;
    }

    private sealed class RacingCloseStream(
        ManualResetEventSlim closeEntered, ManualResetEventSlim releaseClose) : ISilentStream
    {
        public int OpenCalls, PumpCalls, CloseCalls;
        public bool BlockClose;

        public bool Open() { OpenCalls++; return true; }
        public bool Pump() { PumpCalls++; return true; }

        public void Close()
        {
            CloseCalls++;
            if (!BlockClose) return;
            closeEntered.Set();
            releaseClose.Wait(TimeSpan.FromSeconds(5)); // hard bound; the test releases it
        }
    }

    private static bool WaitForStatus(
        AudioSessionDiagnostics.IAudioKeepAlive keepAlive,
        AudioSessionDiagnostics.KeepAliveStatus status,
        int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (keepAlive.TakeState().Status == status) return true;
            Thread.Sleep(5);
        }
        return keepAlive.TakeState().Status == status;
    }

    [Fact]
    public void DefaultDeviceChange_ClosesAndReopensOnce_OnTheNewDefault()
    {
        var clock = new FakeClock();
        var first = new FakeSilentStream(clock);
        var second = new FakeSilentStream(clock);
        var streams = new Queue<FakeSilentStream>([first, second]);
        var core = Core(() => streams.Dequeue(), clock);
        core.Start();
        core.Tick();

        core.OnDefaultDeviceChanged();
        core.Tick();

        Check.That(first.CloseCalls).IsEqualTo(1);
        Check.That(second.OpenCalls).IsEqualTo(1);
        Check.That(core.TakeState().Status).IsEqualTo(AudioSessionDiagnostics.KeepAliveStatus.On);
        core.Tick();
        Check.That(second.PumpCalls).IsEqualTo(1);
    }

    [Fact]
    public void ADeviceChangeReopenFailure_MarksFailed_AndNeverRetriesInALoop()
    {
        var clock = new FakeClock();
        var first = new FakeSilentStream(clock);
        var failing = new FakeSilentStream(clock) { OpenResult = false };
        var streams = new Queue<FakeSilentStream>([first, failing, failing]);
        var core = Core(() => streams.Dequeue(), clock);
        core.Start();
        core.Tick();

        core.OnDefaultDeviceChanged();
        core.Tick();
        Check.That(core.TakeState().Status).IsEqualTo(AudioSessionDiagnostics.KeepAliveStatus.Failed);
        Check.That(failing.OpenCalls).IsEqualTo(1);

        core.Tick();
        core.Tick();
        Check.WithCustomMessage("a failed device-change reopen retried in a loop")
            .That(failing.OpenCalls).IsEqualTo(1);

        core.Start(); // a NEW show gets one fresh attempt
        core.Tick();
        Check.That(failing.OpenCalls).IsEqualTo(2);
    }

    [Fact]
    public void ADeviceChangeAfterASpentPumpBudget_GetsAReopenAndAFreshRecovery()
    {
        // Review-02 N3/R2: a new default device is a new stream, so it gets its own single pump
        // budget (review-01 F1). Without the device-branch reset, the first pump failure after
        // the device reopen would mark the show Failed with no recovery: the owner's new device
        // would never get its one reopen.
        var clock = new FakeClock();
        var lines = new List<string>();
        var opened = new List<FakeSilentStream>();
        var core = Core(() =>
        {
            var stream = new FakeSilentStream(clock) { PumpResult = false };
            opened.Add(stream);
            return stream;
        }, clock, lines);

        core.Start();
        for (var i = 0; i < 25; i++) core.Tick(); // show 1 spends its budget: 2 opens, Failed
        Check.That(opened).HasSize(2);

        core.OnDefaultDeviceChanged();
        core.Tick(); // the device-change reopen is never gated by the budget: open 3
        Check.WithCustomMessage("a device change after a spent pump budget did not reopen the stream")
            .That(opened).HasSize(3);

        for (var i = 0; i < 25; i++) core.Tick();
        Check.WithCustomMessage(
                "a device change after a spent pump budget did not get its own fresh recovery "
                + "(R2: the device-branch reset removed)")
            .That(opened).HasSize(4);
        Check.That(opened.ConvertAll(s => s.CloseCalls)).ContainsOnlyElementsThatMatch(c => c == 1);
        Check.That(core.TakeState().Status).IsEqualTo(AudioSessionDiagnostics.KeepAliveStatus.Failed);
        Check.That(lines).ContainsExactly(SilentKeepAliveCore.OpenFailureLine);
    }

    [Fact]
    public void OpenFailure_LogsOnceForTheAppLifetime_AndMarksTheShowFailed()
    {
        var clock = new FakeClock();
        var failing = new FakeSilentStream(clock) { OpenResult = false };
        var lines = new List<string>();
        var core = Core(() => failing, clock, lines);

        core.Start();
        core.Tick();
        Check.That(core.TakeState().Status).IsEqualTo(AudioSessionDiagnostics.KeepAliveStatus.Failed);
        Check.That(lines).ContainsExactly(SilentKeepAliveCore.OpenFailureLine);

        core.Start();
        core.Tick();
        Check.WithCustomMessage("a second failed show wrote a second keep-alive failure line")
            .That(lines).HasSize(1);
        Check.That(failing.OpenCalls).IsEqualTo(2); // one attempt per show, never a loop
    }

    [Fact]
    public void APumpFailure_ClosesAndMakesExactlyOneRecoveryAttempt()
    {
        var clock = new FakeClock();
        var first = new FakeSilentStream(clock) { PumpResult = false };
        var second = new FakeSilentStream(clock);
        var streams = new Queue<FakeSilentStream>([first, second, second]);
        var core = Core(() => streams.Dequeue(), clock);
        core.Start();
        core.Tick(); // open first

        core.Tick(); // pump fails: close first, reopen second once

        Check.That(first.CloseCalls).IsEqualTo(1);
        Check.That(second.OpenCalls).IsEqualTo(1);
        Check.That(core.TakeState().Status).IsEqualTo(AudioSessionDiagnostics.KeepAliveStatus.On);
    }

    [Fact]
    public void RepeatedPumpFailures_AreBoundedToTwoOpensPerShow_ThenFailOnce()
    {
        // Review-01 F1: a stream that opens fine but whose pump keeps failing used to be closed
        // and reopened every 100 ms, forever, with the hide line still claiming "on". One reopen
        // per show is the whole budget; after that the show is Failed and nothing opens until
        // the next real show.
        var clock = new FakeClock();
        var lines = new List<string>();
        var opens = 0;
        var core = Core(() =>
        {
            opens++;
            return new FakeSilentStream(clock) { PumpResult = false };
        }, clock, lines);

        core.Start();
        for (var i = 0; i < 25; i++) core.Tick();

        Check.WithCustomMessage("a failing pump reopened the stream in a loop (10 Hz on the real endpoint)")
            .That(opens).IsEqualTo(2);
        Check.That(core.TakeState().Status).IsEqualTo(AudioSessionDiagnostics.KeepAliveStatus.Failed);
        Check.WithCustomMessage("the pump-budget failure did not write exactly one fail-once line")
            .That(lines).ContainsExactly(SilentKeepAliveCore.OpenFailureLine);

        core.Start(); // a NEW show gets one fresh attempt
        for (var i = 0; i < 25; i++) core.Tick();
        Check.WithCustomMessage(
                "a new show did not get a fresh open AND its own one-reopen pump budget "
                + "(R1: the Start reset removed)")
            .That(opens).IsEqualTo(4); // show 2: its own fresh open + its own single recovery
        Check.That(core.TakeState().Status).IsEqualTo(AudioSessionDiagnostics.KeepAliveStatus.Failed);
    }

    [Fact]
    public void Shutdown_ClosesTheStream_AndASecondShutdownIsANoOp()
    {
        var clock = new FakeClock();
        var stream = new FakeSilentStream(clock);
        var core = Core(() => stream, clock);
        core.Start();
        core.Tick();

        core.Shutdown();
        core.Tick();
        Check.That(stream.CloseCalls).IsEqualTo(1);
        Check.That(core.IsShutdown).IsTrue();

        core.Shutdown();
        core.Tick();
        Check.That(stream.CloseCalls).IsEqualTo(1);
    }

    [Fact]
    public void TheIdleKeepAlive_WaitsWithoutATimer()
    {
        // Review-01 F5 (nit): after the tail closes the stream there is nothing to pump, so the
        // worker must block on its signal with no timeout instead of waking 10×/s for the rest
        // of the App's life.
        var clock = new FakeClock();
        var stream = new FakeSilentStream(clock);
        var core = Core(() => stream, clock);

        Check.That(core.WaitTimeoutMs()).IsEqualTo(Timeout.Infinite); // never started

        core.Start();
        Check.That(core.WaitTimeoutMs()).IsEqualTo(SilentKeepAliveCore.TickIntervalMs); // open pending

        core.Tick();
        Check.That(core.WaitTimeoutMs()).IsEqualTo(SilentKeepAliveCore.TickIntervalMs); // pumping

        core.StopAfterTail();
        clock.Advance(AudioSessionDiagnostics.KeepAliveTailMs);
        core.Tick(); // tail elapsed: close
        Check.WithCustomMessage("the idle keep-alive still arms a 100 ms wake after the tail closed the stream")
            .That(core.WaitTimeoutMs()).IsEqualTo(Timeout.Infinite);
    }

    [Fact]
    public void TheWorkerLoop_UsesTheIdleWaitTimeout()
    {
        // The timeout decision above only matters if Run uses it. The loop is a real thread, so a
        // timing test would be flaky; this pin holds the wiring instead.
        var source = System.IO.File.ReadAllText(System.IO.Path.Combine(
            SourceScanner.RepoRoot().FullName, "src", "EyeCtrl.App", "AudioKeepAlive.cs"));
        Check.WithCustomMessage("the keep-alive worker no longer waits on the idle-aware timeout")
            .That(source).Contains("_wake.Wait(_core.WaitTimeoutMs());");
    }

    [Fact]
    public void TheOpenRunsOffTheCallersThread()
    {
        // F22's no-UI-thread-COM rule, proven without real COM: the wrapper's worker opens the
        // (fake) stream; the caller thread that calls Start must not be the one that runs Open.
        var clock = new FakeClock();
        var stream = new FakeSilentStream(clock);
        var opened = new ManualResetEventSlim(false);
        var openStream = new ThreadRecordingStream(stream, opened);
        var core = Core(() => openStream, clock);
        var keepAlive = new WasapiSilentKeepAlive(core);
        var callerThread = Environment.CurrentManagedThreadId;
        try
        {
            keepAlive.Start();
            Check.WithCustomMessage("the keep-alive stream did not open on its worker")
                .That(opened.Wait(3_000)).IsTrue();
            Check.WithCustomMessage("the keep-alive opened the stream on the caller (UI) thread")
                .That(openStream.OpenThreadId).IsNotEqualTo(callerThread);
            Check.That(keepAlive.TakeState().Status)
                .IsEqualTo(AudioSessionDiagnostics.KeepAliveStatus.On);
        }
        finally
        {
            keepAlive.Shutdown();
            opened.Dispose();
        }
    }

    private sealed class ThreadRecordingStream(FakeSilentStream inner, ManualResetEventSlim opened) : ISilentStream
    {
        public int OpenThreadId;
        public bool Open()
        {
            OpenThreadId = Environment.CurrentManagedThreadId;
            var result = inner.Open();
            opened.Set();
            return result;
        }
        public bool Pump() => inner.Pump();
        public void Close() => inner.Close();
    }

    [Fact]
    public void ShutdownDuringAnInFlightOpen_ClosesTheStreamBeforeTheWorkerExits()
    {
        // Review-01 F2: a shutdown that lands while Open() is running used to leave the stream
        // started with no pump, because the worker returned before its closing tick. The open
        // blocks ON THE PRODUCTION WORKER THREAD (never the test thread), the test thread calls
        // Shutdown mid-open, then releases it and joins the worker.
        var clock = new FakeClock();
        using var openStarted = new ManualResetEventSlim(false);
        using var releaseOpen = new ManualResetEventSlim(false);
        var stream = new BlockingOpenStream(openStarted, releaseOpen);
        var core = Core(() => stream, clock);
        var keepAlive = new WasapiSilentKeepAlive(core);
        try
        {
            keepAlive.Start();
            Check.WithCustomMessage("the keep-alive worker never started the in-flight open")
                .That(openStarted.Wait(3_000)).IsTrue();

            keepAlive.Shutdown();
            releaseOpen.Set();

            var worker = keepAlive.WorkerThread;
            Check.That(worker).IsNotNull();
            Check.WithCustomMessage("the keep-alive worker did not exit after a shutdown that raced its open")
                .That(worker!.Join(TimeSpan.FromSeconds(5))).IsTrue();
            Check.WithCustomMessage("a shutdown during an in-flight open left the stream started (closes != opens)")
                .That(stream.CloseCalls).IsEqualTo(stream.OpenCalls);
            Check.That(stream.OpenCalls).IsEqualTo(1);
        }
        finally
        {
            releaseOpen.Set();
            keepAlive.Shutdown();
            keepAlive.WorkerThread?.Join(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class BlockingOpenStream(
        ManualResetEventSlim openStarted, ManualResetEventSlim releaseOpen) : ISilentStream
    {
        public int OpenCalls, CloseCalls;
        public bool Open()
        {
            OpenCalls++;
            openStarted.Set();
            releaseOpen.Wait(TimeSpan.FromSeconds(10));
            return true;
        }
        public bool Pump() => true;
        public void Close() => CloseCalls++;
    }

    [Fact]
    public void NoStreamCallRunsWhileTheStateLockIsHeld()
    {
        // Review-01 F4 (O1): Tick reads the state under the lock, then does its COM outside it,
        // so the UI thread can never wait behind a stream call. The fake flags any Open/Pump/
        // Close that runs while the core's own state lock is held; a pump moved inside
        // lock (_state) turns this red.
        var clock = new FakeClock();
        var checking = new LockWatchingStream();
        var core = new SilentKeepAliveCore(() => checking, clock.Read);
        checking.IsStateLockHeld = () => core.StateLockHeldForTesting;

        core.Start();
        core.Tick(); // Open
        core.Tick(); // Pump
        core.OnDefaultDeviceChanged();
        core.Tick(); // Close + Open
        core.StopAfterTail();
        clock.Advance(AudioSessionDiagnostics.KeepAliveTailMs);
        core.Tick(); // Close after the tail
        core.Shutdown();
        core.Tick(); // Shutdown close

        Check.That(checking.Calls).IsStrictlyGreaterThan(0); // the probe really ran
        Check.WithCustomMessage(
                "a stream call ran while the keep-alive state lock was held — the UI thread would block behind COM")
            .That(checking.Violations).IsEqualTo(0);
    }

    private sealed class LockWatchingStream : ISilentStream
    {
        public Func<bool>? IsStateLockHeld;
        public int Calls, Violations;
        public bool Open() { Record(); return true; }
        public bool Pump() { Record(); return true; }
        public void Close() => Record();
        private void Record()
        {
            Calls++;
            if (IsStateLockHeld?.Invoke() == true) Violations++;
        }
    }

    // ---- WasapiSilentStream with a fake endpoint/client graph ----

    private sealed class FakeEnumerator(FakeDevice device) : CoreAudioInterop.IMMDeviceEnumerator
    {
        public int DataFlow = -1, Role = -1;
        public bool EndpointMissing;

        public int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices)
        {
            devices = IntPtr.Zero;
            return ENotImpl;
        }

        public int GetDefaultAudioEndpoint(int dataFlow, int role, out CoreAudioInterop.IMMDevice endpoint)
        {
            DataFlow = dataFlow;
            Role = role;
            endpoint = EndpointMissing ? null! : device;
            return EndpointMissing ? EFail : 0;
        }

        public int GetDevice(string deviceId, out CoreAudioInterop.IMMDevice endpoint)
        {
            endpoint = null!;
            return ENotImpl;
        }

        public int RegisterEndpointNotificationCallback(CoreAudioInterop.IMMNotificationClient client) => ENotImpl;
        public int UnregisterEndpointNotificationCallback(CoreAudioInterop.IMMNotificationClient client) => ENotImpl;
    }

    private sealed class FakeDevice(FakeAudioClient client) : CoreAudioInterop.IMMDevice
    {
        public Guid ActivatedIid;
        public int ActivateCalls;

        public int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, out object iface)
        {
            ActivateCalls++;
            ActivatedIid = iid;
            iface = client;
            return 0;
        }

        public int OpenPropertyStore(int stgmAccess, out CoreAudioInterop.IPropertyStore properties)
        {
            properties = null!;
            return ENotImpl;
        }

        public int GetId([MarshalAs(UnmanagedType.LPWStr)] out string deviceId)
        {
            deviceId = string.Empty;
            return ENotImpl;
        }

        public int GetState(out int state)
        {
            state = 0;
            return 0;
        }
    }

    private sealed class FakeAudioClient(FakeRenderClient render) : CoreAudioInterop.IAudioClient
    {
        public int BufferFrames = 9600;
        public int Padding;
        public int InitializeResult, ShareMode, StreamFlags, StartCalls, StopCalls, ResetCalls, ServiceResult;
        public long BufferDuration, Periodicity;
        public IntPtr FormatPointer, SessionGuid, LastFormat;

        public int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity,
            IntPtr format, IntPtr audioSessionGuid)
        {
            ShareMode = shareMode;
            StreamFlags = streamFlags;
            BufferDuration = bufferDuration;
            Periodicity = periodicity;
            FormatPointer = format;
            SessionGuid = audioSessionGuid;
            return InitializeResult;
        }

        public int GetBufferSize(out int bufferFrames)
        {
            bufferFrames = BufferFrames;
            return 0;
        }

        public int GetStreamLatency(out long latency)
        {
            latency = 0;
            return 0;
        }

        public int GetCurrentPadding(out int paddingFrames)
        {
            paddingFrames = Padding;
            return 0;
        }

        public int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch)
        {
            closestMatch = IntPtr.Zero;
            return ENotImpl;
        }

        public int GetMixFormat(out IntPtr format)
        {
            format = Marshal.AllocCoTaskMem(Marshal.SizeOf<CoreAudioInterop.WaveFormatEx>());
            LastFormat = format;
            Marshal.StructureToPtr(new CoreAudioInterop.WaveFormatEx
            {
                FormatTag = 0xFFFE, // WAVE_FORMAT_EXTENSIBLE
                Channels = 2,
                SamplesPerSec = 48_000,
                AvgBytesPerSec = 48_000 * 8,
                BlockAlign = 8,
                BitsPerSample = 32,
            }, format, false);
            return 0;
        }

        public int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod)
        {
            defaultPeriod = 100_000;
            minimumPeriod = 100_000;
            return 0;
        }

        public int Start() { StartCalls++; return 0; }
        public int Stop() { StopCalls++; return 0; }
        public int Reset() { ResetCalls++; return 0; }

        public int SetEventHandle(IntPtr eventHandle) => 0;

        public int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service)
        {
            service = render;
            return ServiceResult;
        }
    }

    private sealed class FakeRenderClient : CoreAudioInterop.IAudioRenderClient
    {
        public int GetBufferCalls, ReleasedFrames, LastFrames;
        public bool AllZero = true;
        private IntPtr _data;
        private int _bytes;

        public int GetBuffer(int numFramesRequested, out IntPtr data)
        {
            GetBufferCalls++;
            LastFrames = numFramesRequested;
            _bytes = numFramesRequested * 8;
            _data = Marshal.AllocHGlobal(_bytes);
            data = _data;
            return 0;
        }

        public int ReleaseBuffer(int numFramesWritten, int flags)
        {
            ReleasedFrames = numFramesWritten;
            var bytes = new byte[_bytes];
            Marshal.Copy(_data, bytes, 0, _bytes);
            foreach (var b in bytes)
                if (b != 0) AllZero = false;
            Marshal.FreeHGlobal(_data);
            _data = IntPtr.Zero;
            _bytes = 0;
            return 0;
        }
    }

    private const int EFail = unchecked((int)0x80004005);
    private const int ENotImpl = unchecked((int)0x80004001);

    [Fact]
    public void StreamOpen_UsesRenderMultimedia_SharedMode_AndWritesOnlyZeros()
    {
        var render = new FakeRenderClient();
        var client = new FakeAudioClient(render);
        var device = new FakeDevice(client);
        var enumerator = new FakeEnumerator(device);
        var stream = new CoreAudioInterop.WasapiSilentStream(enumerator);

        Check.That(stream.Open()).IsTrue();

        Check.WithCustomMessage("the keep-alive did not request the render data flow")
            .That(enumerator.DataFlow).IsEqualTo(CoreAudioInterop.DataFlowRender);
        Check.WithCustomMessage("the keep-alive requested a non-multimedia role (eCommunications = 2 is forbidden)")
            .That(enumerator.Role).IsEqualTo(CoreAudioInterop.RoleMultimedia);
        Check.That(enumerator.Role).IsNotEqualTo(2); // eCommunications — never
        Check.That(device.ActivateCalls).IsEqualTo(1);
        Check.That(device.ActivatedIid).IsEqualTo(CoreAudioInterop.IidIAudioClient);
        Check.That(client.ShareMode).IsEqualTo(CoreAudioInterop.AudClntShareModeShared);
        Check.That(client.StreamFlags).IsEqualTo(0);
        Check.That(client.BufferDuration).IsEqualTo(200L * 10_000L);
        Check.That(client.Periodicity).IsEqualTo(0);
        Check.That(client.SessionGuid).IsEqualTo(IntPtr.Zero);
        Check.That(client.StartCalls).IsEqualTo(1);
        Check.That(render.ReleasedFrames).IsEqualTo(9600);
        Check.WithCustomMessage("the silent stream wrote a non-zero sample")
            .That(render.AllZero).IsTrue();

        stream.Close();
        Check.That(client.StopCalls).IsEqualTo(1);
        Check.That(client.ResetCalls).IsEqualTo(1);
        stream.Close();
        Check.That(client.StopCalls).IsEqualTo(1); // idempotent
    }

    [Fact]
    public void StreamPump_UsesOnlyTheFreeSpace_AndWritesOnlyZeros()
    {
        var render = new FakeRenderClient();
        var client = new FakeAudioClient(render);
        var stream = new CoreAudioInterop.WasapiSilentStream(
            new FakeEnumerator(new FakeDevice(client)));
        Check.That(stream.Open()).IsTrue();
        var buffersAfterOpen = render.GetBufferCalls;

        client.Padding = 9_600;
        Check.That(stream.Pump()).IsTrue();
        Check.WithCustomMessage("a full shared buffer still asked for more frames")
            .That(render.GetBufferCalls).IsEqualTo(buffersAfterOpen);

        client.Padding = 5_000;
        Check.That(stream.Pump()).IsTrue();
        Check.That(render.LastFrames).IsEqualTo(4_600);
        Check.WithCustomMessage("a pumped buffer contained a non-zero sample")
            .That(render.AllZero).IsTrue();
    }

    [Fact]
    public void StreamOpen_WhenTheEndpointIsMissing_ReturnsFalse_WithoutThrowing()
    {
        var enumerator = new FakeEnumerator(new FakeDevice(new FakeAudioClient(new FakeRenderClient())))
        {
            EndpointMissing = true,
        };
        var stream = new CoreAudioInterop.WasapiSilentStream(enumerator);
        var opened = true;
        Check.ThatCode(() => opened = stream.Open()).DoesNotThrow();
        Check.That(opened).IsFalse();
    }

    [Fact]
    public void StreamOpen_WhenInitializeFails_ReturnsFalse_WithoutThrowing()
    {
        var client = new FakeAudioClient(new FakeRenderClient()) { InitializeResult = EFail };
        var stream = new CoreAudioInterop.WasapiSilentStream(
            new FakeEnumerator(new FakeDevice(client)));
        var opened = true;
        Check.ThatCode(() => opened = stream.Open()).DoesNotThrow();
        Check.That(opened).IsFalse();
        Check.That(client.StartCalls).IsEqualTo(0);
    }

    [Fact]
    public void TheMixFormatPointer_IsFreedOnEveryOpenPath()
    {
        // Review-01 F4 (O2): GetMixFormat returns CoTaskMemAlloc memory that must be freed on
        // the success path and on both early failures; removing the free leaks on every open.
        // The fake free really frees the fake pointer, so nothing is leaked by the test either.
        var freed = new List<IntPtr>();
        void FreeAndCount(IntPtr p)
        {
            freed.Add(p);
            Marshal.FreeCoTaskMem(p);
        }

        var render = new FakeRenderClient();
        var client = new FakeAudioClient(render);
        var enumerator = new FakeEnumerator(new FakeDevice(client));

        var success = new CoreAudioInterop.WasapiSilentStream(enumerator, FreeAndCount);
        Check.That(success.Open()).IsTrue();
        Check.WithCustomMessage("the mix-format pointer was not freed on the success path")
            .That(freed).ContainsExactly(client.LastFormat);

        freed.Clear();
        client.InitializeResult = EFail;
        var initializeFailure = new CoreAudioInterop.WasapiSilentStream(enumerator, FreeAndCount);
        Check.That(initializeFailure.Open()).IsFalse();
        Check.WithCustomMessage("the mix-format pointer was not freed when Initialize failed")
            .That(freed).ContainsExactly(client.LastFormat);

        freed.Clear();
        client.InitializeResult = 0;
        client.ServiceResult = EFail;
        var serviceFailure = new CoreAudioInterop.WasapiSilentStream(enumerator, FreeAndCount);
        Check.That(serviceFailure.Open()).IsFalse();
        Check.WithCustomMessage("the mix-format pointer was not freed when GetService failed")
            .That(freed).ContainsExactly(client.LastFormat);
    }

    [Fact]
    public void TheSilenceBuffer_IsNeverFlaggedSilent()
    {
        // Ticket item 6: AUDCLNT_BUFFERFLAGS_SILENT may let some drivers treat the stream as
        // idle, which would defeat the keep-alive. The zeros are the payload; the flag stays 0.
        var code = SourceScanner.StripComments(System.IO.File.ReadAllText(System.IO.Path.Combine(
            SourceScanner.RepoRoot().FullName, "src", "EyeCtrl.App", "CoreAudioInterop.cs")));
        Check.WithCustomMessage("the silent buffer is flagged AUDCLNT_BUFFERFLAGS_SILENT, which can "
                + "let a driver idle the stream and defeat the keep-alive")
            .That(code).Contains("render.ReleaseBuffer(frames, 0)");
    }
}
