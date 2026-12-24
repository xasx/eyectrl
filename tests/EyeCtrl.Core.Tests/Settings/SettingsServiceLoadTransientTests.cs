namespace EyeCtrl.Core.Tests.Settings;

using System.Linq;
using EyeCtrl.Core.Settings;
using Microsoft.Extensions.Logging;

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

    private sealed class RecordingLogger : ILogger<SettingsService>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception), exception));
    }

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
                // Held for the whole bounded retry window (the mutex is uncontended here, so the
                // budget is (attempts-1) x backoff = 2x450ms = ~900ms): File.ReadAllText inside
                // Load() must keep hitting IOException until every attempt is exhausted.
                loaded = new SettingsService(path, SettingsWriter.App, mutexName).Load();
            }

            // A real held lock means Load() never gets to read the real 500 at all — it must come
            // back as the untouched default, proving Load() fell back rather than reading through
            // the lock — AND a later save must THROW rather than claim success.
            Check.That(loaded.Dwell.ActivationButtonDwellMs).IsNotEqualTo(500);

            Check.ThatCode(() => new SettingsService(path, SettingsWriter.App, mutexName).Save(loaded))
                .Throws<InvalidOperationException>();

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
            Check.ThatCode(() => exitSaveService.Save(loaded)).Throws<InvalidOperationException>();

            Check.That(File.ReadAllBytes(path)).IsEqualTo(originalBytes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_AccessDeniedWhileFileExists_IsNotTreatedAsAbsent_TaintsInstead()
    {
        // D13: File.Exists() swallows EVERY exception, including access-denied, and
        // reports false exactly as it would for a genuinely missing file. A bare File.Exists
        // guard would have answered this the same as case (i) —
        // persistable, unmarked defaults, with the owner's real file sitting right there unread.
        var path = TempPath();
        try
        {
            var seed = new EyeCtrlSettings();
            seed.Dwell.ActivationButtonDwellMs = 500;
            new SettingsService(path, SettingsWriter.App, TestMutexName()).Save(seed);
            Check.That(File.Exists(path)).IsTrue();

            var service = new SettingsService(
                path, SettingsWriter.App, TestMutexName(),
                testRawFileReader: null,
                testLoadFileReader: _ => throw new UnauthorizedAccessException("simulated ACL deny"));

            var loaded = service.Load();

            Check.That(loaded.Dwell.ActivationButtonDwellMs).IsNotEqualTo(500); // defaults, not the real value
            Check.That(SettingsService.WasUnreadableAtLoad(loaded)).IsTrue(); // MARKED — never case (i)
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
        // clears well inside the first retry backoff (20ms hold vs. the 450ms backoff) — proving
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
    public void Load_FileLockedFor300ms_StillRecovers_OnlyThe450msBackoffMakesThatPossible()
    {
        // Review-02 N4: a 300ms lock sits strictly BETWEEN the two backoff values — long enough
        // that 50ms-spaced retries (the old value, and N4's mutant) exhaust all 3 attempts while
        // the lock is still held and come back MARKED, but short enough that 450ms-spaced
        // retries clear it and come back with the real value. Unlike the 20ms-lock test above,
        // this one actually depends on the backoff being 450ms, not merely on there being a retry.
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
                Thread.Sleep(300);
            });
            lockThread.Start();
            locked.Wait(TestContext.Current.CancellationToken);

            var loaded = new SettingsService(path, SettingsWriter.App, mutexName).Load();
            lockThread.Join();

            Check.That(SettingsService.WasUnreadableAtLoad(loaded)).IsFalse();
            Check.That(loaded.Dwell.ActivationButtonDwellMs).IsEqualTo(500);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_UnlockedFileNeedingMigration_StillMigrates_NoDeadlockFromTheGuardedRead()
    {
        // Regression guard, post-fixup-#J: the migration write-back now runs INSIDE
        // ReadFileTextGuarded's own mutex-held section (SettingsService.cs's MigrateUnderMutex),
        // not after the mutex was released, so a concurrent Save()/SaveSupervisionEnabled() can
        // never interleave with it. Prove migration + write-back still complete successfully, and
        // that the mutex is still fully released by the time Load() returns — the ordinary Save()
        // right after, which takes the SAME mutex, must not hang.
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

    [Fact]
    public void Load_MigrationWriteBack_HoldsTheMutexThroughout_ConcurrentSaveNeverLosesItsChange()
    {
        // D13 (an older-than-D13 follow-up, probed by the reviewer): before the fix, the
        // migration write-back ran AFTER ReadFileTextGuarded had already released the mutex. A
        // Supervisor Save() landing in that gap — turning supervision on — would then be
        // clobbered by Load()'s write-back, which was computed from the pre-Save() read and knew
        // nothing of the change: supervision ended up false again. The fix holds the SAME mutex
        // continuously from the read through the write-back, so nothing can land in between.
        //
        // Real thread scheduling cannot reliably reproduce the adversarial ordering (Load's
        // write-back landing AFTER a concurrent Save has already fully completed) — under the
        // pre-fix structure the unprotected gap is microseconds wide. The test-only
        // testBeforeMigrationWriteBack hook widens it deterministically: it is invoked from
        // INSIDE MigrateUnderMutex, still holding the mutex under the fix, but — if the mutex
        // were released earlier, as it was before the fix — a concurrent Save() would already
        // be free to run during that pause.
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();
            // A legacy pre-migration cursor filter file; supervision starts off.
            File.WriteAllText(path, """{"cursor":{"oneEuroBeta":0.75}}""");

            var saveService = new SettingsService(path, SettingsWriter.Supervisor, mutexName);
            var saveStarted = new ManualResetEventSlim(false);
            var saveDone = new ManualResetEventSlim(false);

            var loadService = new SettingsService(
                path, SettingsWriter.App, mutexName,
                testRawFileReader: null, testLoadFileReader: null,
                testBeforeMigrationWriteBack: () =>
                {
                    // Start the concurrent Save() now and give it a real chance to run. Under the
                    // fix this call sits inside the held mutex, so Save()'s own WaitOne() blocks
                    // until MigrateUnderMutex (and this method) return; the two Set() calls below
                    // only prove the Save() THREAD started, not that it finished.
                    var saveThread = new Thread(() =>
                    {
                        saveStarted.Set();
                        saveService.Save(new EyeCtrlSettings { Supervision = { Enabled = true } });
                        saveDone.Set();
                    });
                    saveThread.Start();
                    saveStarted.Wait();
                    // Give Save() ample time to complete if (and only if) it could run right now
                    // — i.e. if the mutex had already been released, the fixup-#J bug.
                    Thread.Sleep(300);
                });

            var loaded = loadService.Load();
            saveDone.Wait(TestContext.Current.CancellationToken);

            Check.That(File.ReadAllText(path)).Not.Contains("oneEuroBeta\"");

            var final = new SettingsService(path, SettingsWriter.App, mutexName).Load();
            Check.That(final.Supervision.Enabled).IsTrue();
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_FileLockedForReading_LogsAtErrorLevel_WithTheCause()
    {
        // The log line INSIDE Load()'s own catch (fires whenever this
        // SettingsService instance actually has a logger — unlike the bootstrap call sites in
        // App.xaml.cs/Program.cs, which construct their SettingsService before one exists and are
        // pinned separately in SettingsUnreadableAtLoadLoggingWiringTests.cs) must be at Error,
        // with the real exception attached, not silently dropped to Debug or below.
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();
            new SettingsService(path, SettingsWriter.App, mutexName).Save(new EyeCtrlSettings());

            var logger = new RecordingLogger();
            var service = new SettingsService(path, SettingsWriter.App, mutexName, logger);

            using (var lockHandle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                service.Load();
            }

            var entry = logger.Entries.Single(e => e.Message.Contains("Settings unreadable at start"));
            Check.That(entry.Level).IsEqualTo(LogLevel.Error);
            Check.That(entry.Exception).IsNotNull();
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_WhileACooperatingWriterHoldsTheMutex_WaitsForRelease_NeverReadsATornReplace()
    {
        // Load() must not read the file while a cooperating writer holds the
        // settings writer mutex. This forces the race directly on the mutex itself (not a file
        // lock, which only proves the READ fails with IOException — a different failure mode):
        // hold the SAME named mutex, put the file into a torn state while holding it (what a
        // reader that ignored the mutex could observe mid-replace), then restore the real content
        // and release. Load() must come back with the GOOD content, never the torn one, and never
        // marked (it was never genuinely unreadable — just timed wrong, and the guard exists
        // exactly to make that distinction irrelevant to the caller).
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();
            var original = new EyeCtrlSettings();
            original.Dwell.ActivationButtonDwellMs = 500;
            new SettingsService(path, SettingsWriter.App, mutexName).Save(original);
            var goodBytes = File.ReadAllBytes(path);

            using var mutex = new Mutex(false, mutexName);
            mutex.WaitOne(); // acquired on THIS (main) thread
            var owned = true;
            try
            {
                // Simulate "a writer is mid-replace": the file is torn while the mutex is held.
                File.WriteAllText(path, "not even json");

                EyeCtrlSettings? loaded = null;
                var loadThread = new Thread(() =>
                    loaded = new SettingsService(path, SettingsWriter.App, mutexName).Load());
                loadThread.Start();

                // Release on the SAME thread that acquired it (Mutex is thread-affine —
                // ReleaseMutex from another thread throws ApplicationException).
                Thread.Sleep(150);
                File.WriteAllBytes(path, goodBytes); // "complete" the replace
                mutex.ReleaseMutex();
                owned = false;

                loadThread.Join();

                Check.That(loaded!.Dwell.ActivationButtonDwellMs).IsEqualTo(500);
                Check.That(SettingsService.WasUnreadableAtLoad(loaded)).IsFalse();
            }
            finally
            {
                if (owned) { try { mutex.ReleaseMutex(); } catch { } }
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_WhileACooperatingWriterHoldsTheMutexForTheWholeBudget_NeverReadsAnyway_StaysMarked()
    {
        // The deterministic complement to the test above: that one depends on
        // THIS thread winning a 150ms race against the Load() thread's very first read attempt —
        // fine for a realistic scenario, but not airtight as a mutant proof (a reader that ignored
        // mutex ownership could still, by scheduling luck, happen to run after the restore). Here
        // the holder thread never releases until Load() has already returned, for the WHOLE
        // bounded retry budget — there is no window left for a reader that respects the mutex to
        // ever see the file at all. A mutant that reads regardless of ownership would see the torn
        // text immediately, take the genuinely-corrupt path, and come back UNMARKED instead.
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();
            File.WriteAllText(path, "not even json"); // torn, for the test's whole duration

            var holderReady = new ManualResetEventSlim(false);
            var releaseNow = new ManualResetEventSlim(false);
            var holderThread = new Thread(() =>
            {
                using var mutex = new Mutex(false, mutexName);
                mutex.WaitOne();
                holderReady.Set();
                releaseNow.Wait();
                mutex.ReleaseMutex();
            });
            holderThread.Start();
            holderReady.Wait();

            // Runs on THIS (main) thread while holderThread — a DIFFERENT thread — owns the named
            // mutex throughout: Load() must exhaust its bounded retries without ever reading.
            var loaded = new SettingsService(path, SettingsWriter.App, mutexName).Load();

            releaseNow.Set();
            holderThread.Join();

            Check.That(SettingsService.WasUnreadableAtLoad(loaded)).IsTrue();
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Load_CorruptUnparseableJson_ReturnsPersistableDefaults_NeverMarked()
    {
        // A corrupt/unparseable file must NOT be marked unreadable-at-load —
        // D13 only marks a TRANSIENT read failure (the bytes were never even obtained). A corrupt
        // file WAS read successfully; its defaults are intentionally persistable so the file can
        // still heal on the next organic Save (the #153 contract, unchanged by D13). Marking it
        // here would mean the file could never heal, contradicting the approved design.
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ this is not valid json at all");
            var service = new SettingsService(path, SettingsWriter.App, TestMutexName());

            var loaded = service.Load();

            Check.That(SettingsService.WasUnreadableAtLoad(loaded)).IsFalse();
            service.Save(loaded); // must NOT throw — proves it is not marked
            Check.That(File.Exists(path)).IsTrue();
        }
        finally { File.Delete(path); }
    }
}
