namespace EyeCtrl.Core.Tests.Settings;

using System.IO;
using EyeCtrl.Core.Settings;

/// <summary>
/// D13 follow-up (install support's review): <see cref="SettingsService.Save"/> itself re-reads the
/// on-disk baseline RAW, for section preservation (<c>MergeForWriter</c>). Before this fix, a
/// transient IOException/UnauthorizedAccessException on THAT read was swallowed into
/// <c>onDiskRaw = null</c> ("treat as absent") — for the Supervisor writer that made
/// <c>MergeForWriter</c> default the WHOLE on-disk baseline, wiping every App section instantly
/// (no Load() involved, so D13's taint marker never catches it); for the App writer it dropped the
/// raw Supervision overlay, letting the in-memory snapshot clobber it. The fix retries, then
/// throws and writes nothing.
///
/// <para>
/// A real file lock cannot isolate this: on Windows, <c>File.Move(tmp, path, overwrite: true)</c>
/// throws <see cref="UnauthorizedAccessException"/> against a destination any other handle has
/// open — even one opened with <see cref="FileShare.Delete"/> — so a locked-file test would catch
/// the Move failing for an unrelated reason, not prove the onDiskRaw read specifically. These
/// tests use the internal test-only raw-read seam instead (a per-instance delegate, not global
/// mutable state).
/// </para>
/// </summary>
public class SettingsServiceSaveBaselineUnreadableTests
{
    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");

    private static string TestMutexName() =>
        @"Local\EyeCtrl.Settings.Writer.Test." + Guid.NewGuid().ToString("N");

    [Fact]
    public void SupervisorWriter_Save_WhenBaselineReadFails_ThrowsAndWritesNothing_AppSectionsSurvive()
    {
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();

            // App section already on disk (the owner's real value).
            var appSettings = new EyeCtrlSettings();
            appSettings.Dwell.ActivationButtonDwellMs = 500;
            new SettingsService(path, SettingsWriter.App, mutexName).Save(appSettings);

            // Supervisor turns supervision on — its Save's own baseline read succeeds normally here.
            var supervisorSettings = new EyeCtrlSettings { Supervision = { Enabled = true } };
            new SettingsService(path, SettingsWriter.Supervisor, mutexName).Save(supervisorSettings);

            var originalBytes = File.ReadAllBytes(path);

            // Now the Supervisor saves again, but its baseline read (onDiskRaw) keeps failing.
            var failingReader = new SettingsService(
                path, SettingsWriter.Supervisor, mutexName,
                testRawFileReader: _ => throw new IOException("simulated transient read failure"), testLoadFileReader: null);

            Check.ThatCode(() => failingReader.Save(supervisorSettings)).Throws<IOException>();

            // Nothing written: the file is byte-identical to before the failed save.
            Check.That(File.ReadAllBytes(path)).IsEqualTo(originalBytes);

            // And an ordinary, unaffected re-read proves the App section was never defaulted.
            var reloaded = new SettingsService(path, SettingsWriter.App, mutexName).Load();
            Check.That(reloaded.Dwell.ActivationButtonDwellMs).IsEqualTo(500);
            Check.That(reloaded.Supervision.Enabled).IsTrue();
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SupervisorWriter_Save_WhenBaselineReadIsAccessDenied_ThrowsAndWritesNothing()
    {
        // M8 (review-01 H6): the sibling of the test above, with UnauthorizedAccessException
        // (an ACL deny) specifically — TryReadExistingFile's catch handles it identically to
        // IOException, but the review found no test had exercised THIS exact exception type
        // against Save()'s own baseline read (only SaveSupervisionEnabled's, below, had one).
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();

            var appSettings = new EyeCtrlSettings();
            appSettings.Dwell.ActivationButtonDwellMs = 500;
            new SettingsService(path, SettingsWriter.App, mutexName).Save(appSettings);
            var originalBytes = File.ReadAllBytes(path);

            var failingReader = new SettingsService(
                path, SettingsWriter.Supervisor, mutexName,
                testRawFileReader: _ => throw new UnauthorizedAccessException("simulated ACL deny"),
                testLoadFileReader: null);

            Check.ThatCode(() => failingReader.Save(new EyeCtrlSettings { Supervision = { Enabled = true } }))
                .Throws<UnauthorizedAccessException>();

            Check.That(File.ReadAllBytes(path)).IsEqualTo(originalBytes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AppWriter_Save_WhenBaselineReadFails_ThrowsAndWritesNothing_SupervisionSurvives()
    {
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();

            var appSettings = new EyeCtrlSettings();
            appSettings.Dwell.ActivationButtonDwellMs = 500;
            new SettingsService(path, SettingsWriter.App, mutexName).Save(appSettings);

            var supervisorSettings = new EyeCtrlSettings { Supervision = { Enabled = true } };
            new SettingsService(path, SettingsWriter.Supervisor, mutexName).Save(supervisorSettings);

            var originalBytes = File.ReadAllBytes(path);

            // App writer re-saves (e.g. a Settings edit) while its own baseline read keeps failing.
            // In-memory, this App instance never saw the Supervisor's on-disk Enabled=true.
            var appInMemory = new EyeCtrlSettings();
            appInMemory.Dwell.ActivationButtonDwellMs = 600;
            var failingReader = new SettingsService(
                path, SettingsWriter.App, mutexName,
                testRawFileReader: _ => throw new IOException("simulated transient read failure"), testLoadFileReader: null);

            Check.ThatCode(() => failingReader.Save(appInMemory)).Throws<IOException>();

            Check.That(File.ReadAllBytes(path)).IsEqualTo(originalBytes);

            var reloaded = new SettingsService(path, SettingsWriter.App, mutexName).Load();
            Check.That(reloaded.Dwell.ActivationButtonDwellMs).IsEqualTo(500); // not clobbered to 600
            Check.That(reloaded.Supervision.Enabled).IsTrue(); // not dropped
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Save_WhenFileAbsent_StillSucceeds_NotTreatedAsAFailure()
    {
        // Regression guard for case (i), post-fixup-#F: Save() no longer File.Exists-guards the
        // baseline read at all (removed with the same bug File.Exists had for Load — it reports
        // "absent" for an access-denied file too) — TryReadExistingFile now ALWAYS attempts the
        // real read and tells genuine absence apart by catching FileNotFoundException itself. A
        // truly missing file (first save ever) must keep succeeding exactly as today.
        var path = TempPath();
        Check.That(File.Exists(path)).IsFalse();
        try
        {
            var mutexName = TestMutexName();
            var service = new SettingsService(path, SettingsWriter.App, mutexName);

            var settings = new EyeCtrlSettings();
            settings.Dwell.ActivationButtonDwellMs = 500;
            service.Save(settings);

            Check.That(File.Exists(path)).IsTrue();
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Save_WhenBaselineReadThrowsFileNotFound_StillSucceeds_TreatedAsAbsentNotFailure()
    {
        // D13 fixup #F, the seam-based complement to the test above: even when something in the
        // read path (not necessarily File.ReadAllText itself) throws FileNotFoundException, that
        // specific exception type must still mean "absent", not "retry then throw" — proven with
        // the seam so the assertion is about the EXCEPTION TYPE's handling, not real filesystem
        // timing.
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();
            var seed = new EyeCtrlSettings();
            seed.Dwell.ActivationButtonDwellMs = 500;
            new SettingsService(path, SettingsWriter.App, mutexName).Save(seed);

            var service = new SettingsService(
                path, SettingsWriter.App, mutexName,
                testRawFileReader: _ => throw new FileNotFoundException("simulated: treated as absent"),
                testLoadFileReader: null);

            var incoming = new EyeCtrlSettings();
            incoming.Dwell.ActivationButtonDwellMs = 700;
            service.Save(incoming); // must NOT throw: FileNotFoundException means "nothing to preserve"

            var reloaded = new SettingsService(path, SettingsWriter.App, mutexName).Load();
            Check.That(reloaded.Dwell.ActivationButtonDwellMs).IsEqualTo(700); // the incoming snapshot won
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SaveSupervisionEnabled_WhenBaselineReadFails_ThrowsAndWritesNothing_AppSectionsSurvive()
    {
        // D13 fixup #F: SaveSupervisionEnabled had the SAME File.Exists bug, with a worse outcome
        // than Save()'s — an access-denied read used to read as "absent" and the method would
        // write a BRAND-NEW file holding only {"supervision":{"enabled":...}}, discarding every
        // App section outright (not merely defaulting them).
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();

            var appSettings = new EyeCtrlSettings();
            appSettings.Dwell.ActivationButtonDwellMs = 500;
            new SettingsService(path, SettingsWriter.App, mutexName).Save(appSettings);
            var originalBytes = File.ReadAllBytes(path);

            var failingReader = new SettingsService(
                path, SettingsWriter.Supervisor, mutexName,
                testRawFileReader: _ => throw new UnauthorizedAccessException("simulated ACL deny"),
                testLoadFileReader: null);

            Check.ThatCode(() => failingReader.SaveSupervisionEnabled(true))
                .Throws<UnauthorizedAccessException>();

            Check.That(File.ReadAllBytes(path)).IsEqualTo(originalBytes);

            var reloaded = new SettingsService(path, SettingsWriter.App, mutexName).Load();
            Check.That(reloaded.Dwell.ActivationButtonDwellMs).IsEqualTo(500);
        }
        finally { File.Delete(path); }
    }
}
