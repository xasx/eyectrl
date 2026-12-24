namespace EyeCtrl.App.Tests.Services;

using System.IO;
using EyeCtrl.App.Services;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Settings;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// D13 fixup #A: before the fix, <c>SettingsService.Save</c>
/// refused a marked model silently (log + return), so <see cref="SupervisorRequestHandler.Handle"/>'s
/// own try/catch never saw anything to disagree with — it acked <c>Saved</c> for a write that
/// never happened, and the Supervisor would drop its parked StartOnBoot choice believing the App
/// had it. <c>Save</c> now throws on a marked model, which this already-catching handler turns
/// into <c>Failed</c> — tested directly against <see cref="SupervisorRequestHandler.Handle"/>,
/// no pipe server needed.
/// </summary>
public class SupervisorRequestHandlerUnreadableSettingsTests
{
    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");

    private static string TestMutexName() =>
        @"Local\EyeCtrl.Settings.Writer.Test." + Guid.NewGuid().ToString("N");

    [Fact]
    public void Handle_SetStartOnBoot_WhenSettingsAreMarkedUnreadable_ReturnsFailed_WritesNothing()
    {
        var path = TempPath();
        try
        {
            var mutexName = TestMutexName();
            var seed = new EyeCtrlSettings();
            seed.General.StartOnBoot = true;
            new SettingsService(path, SettingsWriter.App, mutexName).Save(seed);
            var originalBytes = File.ReadAllBytes(path);

            EyeCtrlSettings settings;
            using (var lockHandle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                settings = new SettingsService(path, SettingsWriter.App, mutexName).Load();
            }
            Check.That(SettingsService.WasUnreadableAtLoad(settings)).IsTrue();

            var settingsService = new SettingsService(path, SettingsWriter.App, mutexName);
            var handler = new SupervisorRequestHandler(settings, settingsService.Save, NullLogger.Instance);

            var outcome = handler.Handle(SettingRequest.SetStartOnBoot(false));

            Check.That(outcome.Status).IsEqualTo(SettingRequestStatus.Failed);
            Check.That(File.ReadAllBytes(path)).IsEqualTo(originalBytes);
        }
        finally { File.Delete(path); }
    }
}
