namespace EyeCtrl.Core.Tests.Settings;

using System.Security.AccessControl;
using System.Security.Principal;
using EyeCtrl.Core.Settings;

/// <summary>
/// D13 review-02 R2: fix #F (dropping the <c>File.Exists</c> guards) had no test that actually
/// made <c>File.Exists</c> lie. Every existing Load/Save transient-failure test uses the internal
/// test-only reader seams, which never call <c>File.Exists</c> at all — so a mutant that restores
/// <c>if (!File.Exists(_filePath)) return null;</c> in <see cref="SettingsService"/>'s readers
/// stayed GREEN (review-02's N5). This denies real OS-level read/list access (an ACL deny, the
/// exact case the fix exists for — unlike a plain file lock, <c>File.Exists</c> genuinely returns
/// <c>false</c> against it) and proves the readers tell that apart from genuine absence.
/// </summary>
public class SettingsServiceFileExistsAclDeniedTests
{
    private static string NewDir() =>
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"eyectrl_acl_{Guid.NewGuid():N}")).FullName;

    private static string TestMutexName() =>
        @"Local\EyeCtrl.Settings.Writer.Test." + Guid.NewGuid().ToString("N");

    private static void WithDenied(string dir, string path, Action action)
    {
        var me = WindowsIdentity.GetCurrent().User!;
        var fileInfo = new FileInfo(path);
        var dirInfo = new DirectoryInfo(dir);
        var fileDeny = new FileSystemAccessRule(
            me, FileSystemRights.ReadAttributes | FileSystemRights.ReadData, AccessControlType.Deny);
        var dirDeny = new FileSystemAccessRule(me, FileSystemRights.ListDirectory, AccessControlType.Deny);

        var fileSecurity = fileInfo.GetAccessControl();
        fileSecurity.AddAccessRule(fileDeny);
        fileInfo.SetAccessControl(fileSecurity);
        var dirSecurity = dirInfo.GetAccessControl();
        dirSecurity.AddAccessRule(dirDeny);
        dirInfo.SetAccessControl(dirSecurity);
        try
        {
            action();
        }
        finally
        {
            dirSecurity = dirInfo.GetAccessControl();
            dirSecurity.RemoveAccessRule(dirDeny);
            dirInfo.SetAccessControl(dirSecurity);
            fileSecurity = fileInfo.GetAccessControl();
            fileSecurity.RemoveAccessRule(fileDeny);
            fileInfo.SetAccessControl(fileSecurity);
        }
    }

    [Fact]
    public void Load_AndSave_WhenFileExistsLiesUnderAnAclDeny_NeverMistakenForAbsent()
    {
        var dir = NewDir();
        var path = Path.Combine(dir, "settings.json");
        var mutexName = TestMutexName();
        try
        {
            var seed = new EyeCtrlSettings();
            seed.Dwell.ActivationButtonDwellMs = 500;
            new SettingsService(path, SettingsWriter.App, mutexName).Save(seed);
            var before = File.ReadAllBytes(path);

            WithDenied(dir, path, () =>
            {
                // The premise this test exists for: File.Exists itself lies under an ACL deny —
                // it swallows the UnauthorizedAccessException and reports "absent", exactly like
                // a genuinely missing file. Any reader that still trusts File.Exists cannot tell
                // the two apart; this failing is the ORIGINAL bug, not what this test asserts.
                Check.That(File.Exists(path)).IsFalse();

                // Load() must still come back MARKED — not a plain, persistable "absent" default.
                var loaded = new SettingsService(path, SettingsWriter.App, mutexName).Load();
                Check.That(SettingsService.WasUnreadableAtLoad(loaded)).IsTrue();

                // Save()'s own baseline read must throw, not silently write a fresh file that
                // discards the owner's real on-disk sections.
                Check.ThatCode(() => new SettingsService(path, SettingsWriter.App, mutexName).Save(new EyeCtrlSettings()))
                    .Throws<UnauthorizedAccessException>();

                // Same for SaveSupervisionEnabled's baseline read.
                Check.ThatCode(() => new SettingsService(path, SettingsWriter.Supervisor, mutexName).SaveSupervisionEnabled(true))
                    .Throws<UnauthorizedAccessException>();
            });

            // Nothing was written at any point: byte-identical to the seeded file.
            Check.That(File.ReadAllBytes(path)).IsEqualTo(before);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
