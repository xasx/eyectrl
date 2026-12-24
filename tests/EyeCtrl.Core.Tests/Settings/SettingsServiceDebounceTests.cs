namespace EyeCtrl.Core.Tests.Settings;

using System.Diagnostics;
using EyeCtrl.Core.Settings;

public class SettingsServiceDebounceTests : IDisposable
{
    // Task.Delay cannot complete early, so the first appearance of the saved content must be at
    // least this long after SaveDebounced — a floor well under the 500ms debounce, to absorb
    // scheduling jitter without passing a debounce that was accidentally shortened.
    private const int DebounceFloorMs = 400;

    private readonly string _tempFile;
    private readonly SettingsService _service;

    public SettingsServiceDebounceTests()
    {
        _tempFile = Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");
        // Box-wide named-kernel-object rule (AGENTS.md): SaveDebounced reaches Save, which takes
        // the writer mutex — use a GUID-suffixed name so this never contends with a live EyeCtrl.
        _service = new SettingsService(
            _tempFile, SettingsWriter.App,
            @"Local\EyeCtrl.Settings.Writer.Test." + Guid.NewGuid().ToString("N"));
    }

    [Fact]
    public async Task SaveDebounced_SingleCall_SavesAfterDelay()
    {
        var settings = new EyeCtrlSettings();
        settings.Dwell.FixationDetectionMs = 999;

        var stopwatch = Stopwatch.StartNew();
        _service.SaveDebounced(settings);

        // Not saved yet immediately
        Check.That(File.Exists(_tempFile)).IsFalse();

        // Poll until Load() reports the written value, not just that the file exists: the poll
        // retries past a transient defaults-returning Load() (its own catch-all) rather than
        // treating that as proof of a bad save — that risk belongs to D13, not this test.
        var loaded = await WaitForValueAsync(999, TestContext.Current.CancellationToken);
        stopwatch.Stop();

        Check.WithCustomMessage(
                $"The debounced save landed after {stopwatch.ElapsedMilliseconds} ms, under the " +
                $"{DebounceFloorMs} ms floor a 500ms debounce guarantees (Task.Delay cannot complete early).")
            .That(stopwatch.ElapsedMilliseconds).IsStrictlyGreaterThan(DebounceFloorMs);
        Check.That(loaded.Dwell.FixationDetectionMs).IsEqualTo(999);
    }

    [Fact]
    public async Task SaveDebounced_RapidCalls_OnlySavesLast()
    {
        var settings = new EyeCtrlSettings();

        settings.Dwell.FixationDetectionMs = 100;
        _service.SaveDebounced(settings);

        await Task.Delay(100, TestContext.Current.CancellationToken);
        settings.Dwell.FixationDetectionMs = 200;
        _service.SaveDebounced(settings);

        await Task.Delay(100, TestContext.Current.CancellationToken);
        // 350, not the FixationDetectionMs default (300): a default value here would let the test
        // stay green even if no save — or a defaults-only save — ever happened.
        settings.Dwell.FixationDetectionMs = 350;
        _service.SaveDebounced(settings);

        // Poll until the LAST debounced save (350) settles. Waiting only for the file to exist is
        // not enough: on a thread-pool-starved CI runner an earlier, not-yet-cancelled save can
        // write an intermediate value first, so we must wait for the final value.
        var loaded = await WaitForValueAsync(350, TestContext.Current.CancellationToken);
        Check.That(loaded.Dwell.FixationDetectionMs).IsEqualTo(350);
    }

    // Polls until the persisted FixationDetectionMs reaches the expected final value (up to ~5s).
    // Fails EXPLICITLY on timeout, naming whether the file was never written or exists with the
    // wrong value, rather than falling through to the caller's own assert on a fresh Load(): a
    // genuine regression and the CI flake's own "wrong number" signature must read differently.
    // The File.Exists check must run first and on its own: a caller whose expected value happens
    // to equal a settings default must not pass when the file was never written at all.
    // Same shape as SettingsServiceResourceLeakTests.WaitForValueAsync.
    private async Task<EyeCtrlSettings> WaitForValueAsync(int expected, CancellationToken ct)
    {
        for (var i = 0; i < 100; i++)
        {
            if (File.Exists(_tempFile))
            {
                var loaded = _service.Load();
                if (loaded.Dwell.FixationDetectionMs == expected)
                    return loaded;
            }
            await Task.Delay(50, ct);
        }
        Check.WithCustomMessage($"The debounced save never settled: expected FixationDetectionMs {expected} within ~5s, " + "and the file was never written.").That(File.Exists(_tempFile)).IsTrue();
        var last = _service.Load();
        Check.WithCustomMessage($"The debounced save never settled: expected FixationDetectionMs {expected} within ~5s, " + $"but the file exists and Load() still returns {last.Dwell.FixationDetectionMs}.").That(last.Dwell.FixationDetectionMs).IsEqualTo(expected);
        return last;
    }

    public void Dispose()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (File.Exists(_tempFile)) File.Delete(_tempFile);
                break;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(50);
            }
        }
    }
}
