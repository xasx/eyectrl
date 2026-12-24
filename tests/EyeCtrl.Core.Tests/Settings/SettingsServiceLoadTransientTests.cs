namespace EyeCtrl.Core.Tests.Settings;

using EyeCtrl.Core.Settings;

/// <summary>
/// D13: <see cref="SettingsService.Load()"/> must not let a TRANSIENT read failure (a file briefly
/// locked by an antivirus/indexer scan, or caught mid another writer's atomic replace) answer as
/// adoptable defaults. Before this fix, Load()'s blanket catch returned a fresh
/// <see cref="EyeCtrlSettings"/> indistinguishable from "first run", and the very next
/// <see cref="SettingsService.SaveDebounced"/> — or the App's unconditional exit save
/// (ExitSequencePlan.cs:138) — would persist those defaults over the owner's real file.
/// </summary>
public class SettingsServiceLoadTransientTests
{
    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");

    // Box-wide named-kernel-object rule (AGENTS.md): every instance in a test shares a per-test
    // GUID-suffixed writer mutex name, never the production one.
    private static string TestMutexName() =>
        @"Local\EyeCtrl.Settings.Writer.Test." + Guid.NewGuid().ToString("N");

    [Fact]
    public void Load_FileLockedForReading_ReturnsDefaults_ThatSaveRefusesToPersist()
    {
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();
            var seed = new EyeCtrlSettings();
            seed.Dwell.ActivationButtonDwellMs = 500; // the owner's tuned value, never the default (700)
            new SettingsService(path, SettingsWriter.App, mutexName).Save(seed);
            var originalBytes = File.ReadAllBytes(path);

            EyeCtrlSettings loaded;
            using (var lockHandle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                // Held for the whole bounded retry window (~850ms): File.ReadAllText inside
                // Load() must keep hitting IOException until every attempt is exhausted.
                loaded = new SettingsService(path, SettingsWriter.App, mutexName).Load();
            }

            // RED today: this currently comes back as the real 500. After the fix it must be the
            // untouched default — proving Load() fell back rather than silently reading through
            // the lock — AND it must be refused by a later save (asserted below).
            Check.That(loaded.Dwell.ActivationButtonDwellMs).IsNotEqualTo(500);

            new SettingsService(path, SettingsWriter.App, mutexName).Save(loaded);

            Check.That(File.ReadAllBytes(path)).IsEqualTo(originalBytes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Load_FileLockedForReading_ReturnsDefaults_ThatSaveDebouncedRefusesToPersist()
    {
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();
            var seed = new EyeCtrlSettings();
            seed.Dwell.ActivationButtonDwellMs = 500;
            new SettingsService(path, SettingsWriter.App, mutexName).Save(seed);
            var originalBytes = File.ReadAllBytes(path);

            EyeCtrlSettings loaded;
            using (var lockHandle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                loaded = new SettingsService(path, SettingsWriter.App, mutexName).Load();
            }

            new SettingsService(path, SettingsWriter.App, mutexName).SaveDebounced(loaded);

            // Give the 500ms debounce (plus its own I/O) ample time to fire if it were going to.
            await Task.Delay(1500, TestContext.Current.CancellationToken);

            Check.That(File.ReadAllBytes(path)).IsEqualTo(originalBytes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_FileLockedForReading_TaintedModel_RefusedByADifferentSettingsServiceInstance()
    {
        // Mirrors production: the App loads through one SettingsService (App.xaml.cs's
        // tempSettingsService) and the exit save resolves a DIFFERENT one from DI
        // (ExitSequencePlan.cs:138). The refusal must follow the EyeCtrlSettings instance, not the
        // SettingsService instance that happened to load it.
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();
            var seed = new EyeCtrlSettings();
            seed.Dwell.ActivationButtonDwellMs = 500;
            new SettingsService(path, SettingsWriter.App, mutexName).Save(seed);
            var originalBytes = File.ReadAllBytes(path);

            EyeCtrlSettings loaded;
            using (var lockHandle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                loaded = new SettingsService(path, SettingsWriter.App, mutexName).Load();
            }

            // A brand-new SettingsService instance, never involved in the Load() above.
            var exitSaveService = new SettingsService(path, SettingsWriter.App, mutexName);
            exitSaveService.Save(loaded);

            Check.That(File.ReadAllBytes(path)).IsEqualTo(originalBytes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_FileAbsent_ReturnsPersistableDefaults_NotTainted()
    {
        // Regression guard for case (i): a genuinely missing file (first run) must still produce
        // defaults that a later Save() DOES persist — D13 must not turn every first run into a
        // permanently-refused save.
        var path = TempPath();
        Check.That(File.Exists(path)).IsFalse();
        try
        {
            var mutexName = TestMutexName();
            var service = new SettingsService(path, SettingsWriter.App, mutexName);
            var loaded = service.Load();

            service.Save(loaded);

            Check.That(File.Exists(path)).IsTrue();
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_FileBrieflyLocked_RetriesPastTheBlip_ReturnsRealValue_NotTainted()
    {
        // Unlike the other locked-file tests above (locked for the WHOLE Load() call), this lock
        // clears well inside the first retry backoff (20ms hold vs. the 50ms backoff) — proving
        // the retry, not just the taint marker, is what lets a brief AV/indexer blip recover
        // instead of being treated as unreadable.
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();
            var seed = new EyeCtrlSettings();
            seed.Dwell.ActivationButtonDwellMs = 500;
            new SettingsService(path, SettingsWriter.App, mutexName).Save(seed);

            using var locked = new ManualResetEventSlim(false);
            var lockThread = new Thread(() =>
            {
                using var lockHandle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                locked.Set();
                Thread.Sleep(20);
            });
            lockThread.Start();
            locked.Wait(TestContext.Current.CancellationToken);

            var loaded = new SettingsService(path, SettingsWriter.App, mutexName).Load();
            lockThread.Join();

            Check.That(loaded.Dwell.ActivationButtonDwellMs).IsEqualTo(500);

            // Not tainted: an ordinary edit afterwards must still persist.
            loaded.Dwell.ActivationButtonDwellMs = 600;
            new SettingsService(path, SettingsWriter.App, mutexName).Save(loaded);
            var reloaded = new SettingsService(path, SettingsWriter.App, mutexName).Load();
            Check.That(reloaded.Dwell.ActivationButtonDwellMs).IsEqualTo(600);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_UnlockedFileNeedingMigration_StillMigrates_NoDeadlockFromTheGuardedRead()
    {
        // Regression guard for the mutex scoping: ReadFileTextGuarded must fully release the
        // writer mutex before Load()'s own migration write-back (SettingsService.cs ~:268-272)
        // runs, or that write-back — and the ordinary Save() path a real session takes next —
        // would deadlock against itself.
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();
            // A legacy pre-migration cursor filter file (oneEuroBeta, pixel units) — the exact
            // migration MigrateCursorFilterUnits performs inside Load().
            File.WriteAllText(path, """{"cursor":{"oneEuroBeta":0.75}}""");

            var service = new SettingsService(path, SettingsWriter.App, mutexName);
            var loaded = service.Load();

            Check.That(loaded.Cursor.OneEuroBetaPerDiagonal).IsNotEqualTo(new EyeCtrlSettings().Cursor.OneEuroBetaPerDiagonal);

            // The migrated form must have been written back (no "oneEuroBeta" key survives), and
            // an ordinary save afterwards must not hang.
            Check.That(File.ReadAllText(path)).Not.Contains("oneEuroBeta\"");
            service.Save(loaded);
            Check.That(File.Exists(path)).IsTrue();
        }
        finally { File.Delete(path); }
    }
}
