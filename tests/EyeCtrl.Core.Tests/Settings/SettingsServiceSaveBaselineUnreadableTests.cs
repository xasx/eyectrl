namespace EyeCtrl.Core.Tests.Settings;

using System.IO;
using EyeCtrl.Core.Settings;

/// <summary>
/// D13 follow-up (install support 599632b6): <see cref="SettingsService.Save"/> itself re-reads the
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
                testRawFileReader: _ => throw new IOException("simulated transient read failure"));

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
                testRawFileReader: _ => throw new IOException("simulated transient read failure"));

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
        // Regression guard: the seam only replaces the READ of an EXISTING file. A genuinely
        // absent file (first save ever) must keep working exactly as today — Save() never calls
        // the reader at all in that case.
        var path = TempPath();
        Check.That(File.Exists(path)).IsFalse();
        try
        {
            var mutexName = TestMutexName();
            var service = new SettingsService(
                path, SettingsWriter.App, mutexName,
                testRawFileReader: _ => throw new IOException("must never be called: file is absent"));

            var settings = new EyeCtrlSettings();
            settings.Dwell.ActivationButtonDwellMs = 500;
            service.Save(settings);

            Check.That(File.Exists(path)).IsTrue();
        }
        finally { File.Delete(path); }
    }
}
