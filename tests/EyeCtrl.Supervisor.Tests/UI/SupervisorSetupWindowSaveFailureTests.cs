namespace EyeCtrl.Supervisor.Tests.UI;

using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using EyeCtrl.Core.Enums;
using EyeCtrl.Core.Localization;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Settings;
using EyeCtrl.Supervisor.Ipc;
using EyeCtrl.Supervisor.Supervision;
using EyeCtrl.Supervisor.UI;

/// <summary>
/// D13 follow-up (#2, install support 599632b6): a refused Save() must not tell the owner it
/// saved. <c>OnSave</c>'s own try/catch already shows "supervisor.setup.save-failed" on any
/// exception from <see cref="SettingsService.Save"/> — this pins that the new D13 throw (the
/// on-disk baseline being unreadable, #1) actually reaches that existing catch, rather than being
/// swallowed anywhere between. Built on an STA thread and NEVER shown (the fit tests' own rule).
/// </summary>
[Collection(SupervisorXamlCollection.Name)]
public sealed class SupervisorSetupWindowSaveFailureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eyectrl-d13-setup-" + Guid.NewGuid().ToString("N"));
    private readonly string _settingsPath;
    private readonly string _mutexName = @"Local\EyeCtrl.Settings.Writer.Test." + Guid.NewGuid().ToString("N");

    public SupervisorSetupWindowSaveFailureTests()
    {
        Directory.CreateDirectory(_root);
        _settingsPath = Path.Combine(_root, "settings.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static void RunSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    private SupervisorSetupWindow BuildSetupWindow(EyeCtrlSettings settings, SettingsService settingsService, StringTable strings)
    {
        var language = new SettingDelivery<UiLanguage>(
            "UiLanguage",
            (value, restart) => SettingRequest.SetUiLanguage(value, restart),
            _ => new TaskCompletionSource<AppRequestResult>().Task,
            work => work(),
            readDisk: () => UiLanguage.System,
            runInBackground: work => work(),
            utcNow: () => DateTime.UtcNow,
            confirmSaveByReRead: true);
        var startOnBoot = new SettingDelivery<bool>(
            "StartOnBoot", (value, _) => SettingRequest.SetStartOnBoot(value),
            _ => new TaskCompletionSource<AppRequestResult>().Task,
            work => work());
        return new SupervisorSetupWindow(
            settings,
            settingsService,
            _ => { },
            () => { },
            new StartOnBootSetupRow(startOnBoot, () => false),
            new LanguageSetupRow(language, () => UiLanguage.System, CultureInfo.GetCultureInfo("de-DE")),
            strings,
            statusText: "");
    }

    [Fact]
    public void OnSave_WhenOnDiskBaselineUnreadable_ShowsSaveFailed_NotSaved_AndFileUntouched()
    {
        var seed = new EyeCtrlSettings();
        seed.Dwell.ActivationButtonDwellMs = 500;
        new SettingsService(_settingsPath, SettingsWriter.App, _mutexName).Save(seed);
        var originalBytes = File.ReadAllBytes(_settingsPath);

        RunSta(() =>
        {
            // The seam is wired through ReadExistingFileWithRetry (Save's helper) only — it never
            // touches ReadFileTextGuarded (Load's). So the SAME instance's Load() below, and the
            // window's own startup Load() inside SupervisionSetupEnabledState, both see the real
            // file; only OnSave's later Save() call meets the simulated transient failure.
            var settingsService = new SettingsService(
                _settingsPath, SettingsWriter.Supervisor, _mutexName,
                testRawFileReader: _ => throw new IOException("simulated transient read failure"));
            var settings = settingsService.Load();
            var strings = StringTable.EmbeddedEnglish;
            var window = BuildSetupWindow(settings, settingsService, strings);

            var onSave = window.GetType().GetMethod("OnSave", BindingFlags.NonPublic | BindingFlags.Instance)!;
            onSave.Invoke(window, null);

            // Must not claim success: the exact failure text is OS/culture-dependent (it embeds
            // ex.Message), so the pin is "not the saved text", not a literal match.
            Check.That(window.StatusLabel.Text).Not.IsEqualTo(strings.T("supervisor.setup.saved"));
        });

        Check.That(File.ReadAllBytes(_settingsPath)).IsEqualTo(originalBytes);
    }
}
