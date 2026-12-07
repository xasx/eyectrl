namespace EyeCtrl.Core.Tests.Settings;

using EyeCtrl.Core.Settings;

public class SettingsServiceDebounceTests : IDisposable
{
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

        _service.SaveDebounced(settings);

        // Not saved yet immediately
        Check.That(File.Exists(_tempFile)).IsFalse();

        // Poll until Load() reports the written value, not just that the file exists (D10): on a
        // slow/loaded CI runner the file can exist for an instant before Load() sees the
        // debounced content, which a File.Exists-only wait can't tell apart from a genuine miss.
        var loaded = await WaitForValueAsync(999, TestContext.Current.CancellationToken);

        Check.That(File.Exists(_tempFile)).IsTrue();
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
        settings.Dwell.FixationDetectionMs = 300;
        _service.SaveDebounced(settings);

        // Poll until the LAST debounced save (300) settles. Waiting only for the file to exist is
        // not enough: on a thread-pool-starved CI runner an earlier, not-yet-cancelled save can
        // write an intermediate value first, so we must wait for the final value.
        var loaded = await WaitForValueAsync(300, TestContext.Current.CancellationToken);
        Check.That(loaded.Dwell.FixationDetectionMs).IsEqualTo(300);
    }

    // Polls until the persisted FixationDetectionMs reaches the expected final value (up to ~5s).
    // Requires the file to exist so a default-valued Load() can't produce a false positive.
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
        return _service.Load();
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
