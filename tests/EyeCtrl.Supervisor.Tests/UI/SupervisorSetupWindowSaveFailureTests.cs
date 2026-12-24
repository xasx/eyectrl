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
/// D13 follow-up: a refused Save() must not tell the owner it saved. <c>OnSave</c>'s own
/// try/catch shows "supervisor.setup.save-failed" on any exception from
/// <see cref="SettingsService.Save"/> — these tests pin that a D13 throw actually reaches that
/// catch, from both directions: Save()'s own on-disk baseline read failing, AND the Supervisor's
/// OWN startup <c>_settings</c> — the one <see cref="SupervisorSetupWindow"/> is constructed
/// with — being marked unreadable-at-load (<c>Save</c> now throws on a marked model instead of
/// silently returning). Built on an STA thread and NEVER shown (the fit tests' own rule).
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

    private SupervisorSetupWindow BuildSetupWindow(
        EyeCtrlSettings settings, SettingsService settingsService, StringTable strings,
        Action<EyeCtrlSettings>? saveChanges = null)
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
            saveChanges ?? (_ => { }),
            () => { },
            new StartOnBootSetupRow(startOnBoot, () => false),
            new LanguageSetupRow(language, () => UiLanguage.System, CultureInfo.GetCultureInfo("de-DE")),
            strings,
            statusText: "");
    }

    private static void InvokeOnSave(SupervisorSetupWindow window) =>
        window.GetType().GetMethod("OnSave", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, null);

    [Fact]
    public void OnSave_WhenTheSupervisorsOwnStartupModelIsMarkedUnreadable_ShowsSaveFailed_NotSaved()
    {
        // Mirrors production exactly: Program.cs's `_settings = _settingsService.Load()` can come
        // back marked (a transient startup read failure), and that SAME instance is what
        // Program.cs later hands to `new SupervisorSetupWindow(_settings, ...)`. Before the fix,
        // Save() refused this silently (log + return) and OnSave's try/catch never saw a reason
        // to disagree with "saved".
        var seed = new EyeCtrlSettings();
        seed.Dwell.ActivationButtonDwellMs = 500;
        new SettingsService(_settingsPath, SettingsWriter.App, _mutexName).Save(seed);
        var originalBytes = File.ReadAllBytes(_settingsPath);

        RunSta(() =>
        {
            var settingsService = new SettingsService(_settingsPath, SettingsWriter.Supervisor, _mutexName);

            EyeCtrlSettings settings;
            using (var lockHandle = new FileStream(_settingsPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                settings = settingsService.Load(); // the Supervisor's own startup Load(), tainted
            }
            Check.That(SettingsService.WasUnreadableAtLoad(settings)).IsTrue();

            var strings = StringTable.EmbeddedEnglish;
            var window = BuildSetupWindow(settings, settingsService, strings);

            InvokeOnSave(window);

            Check.That(window.StatusLabel.Text).Not.IsEqualTo(strings.T("supervisor.setup.saved"));
        });

        Check.That(File.ReadAllBytes(_settingsPath)).IsEqualTo(originalBytes);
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
            // The seam is wired through TryReadExistingFile (Save's helper) only — it never
            // touches ReadFileTextGuarded (Load's). So the SAME instance's Load() below, and the
            // window's own startup Load() inside SupervisionSetupEnabledState, both see the real
            // file; only OnSave's later Save() call meets the simulated transient failure.
            var settingsService = new SettingsService(
                _settingsPath, SettingsWriter.Supervisor, _mutexName,
                testRawFileReader: _ => throw new IOException("simulated transient read failure"), testLoadFileReader: null);
            var settings = settingsService.Load();
            var strings = StringTable.EmbeddedEnglish;
            var window = BuildSetupWindow(settings, settingsService, strings);

            InvokeOnSave(window);

            // Must not claim success: the exact failure text is OS/culture-dependent (it embeds
            // ex.Message), so the pin is "not the saved text", not a literal match.
            Check.That(window.StatusLabel.Text).Not.IsEqualTo(strings.T("supervisor.setup.saved"));
        });

        Check.That(File.ReadAllBytes(_settingsPath)).IsEqualTo(originalBytes);
    }

    [Fact]
    public void OnSave_RefreshesTheRunningLoop_OnlyWhenTheSaveActuallySucceeded()
    {
        // Review-02 (N8): _saveChanges must run only after a successful Save() — the earlier
        // shape called it INSIDE the same try the Save() call was in, so a refactor that moved
        // the throwing call below it (or a throw from _saveChanges itself) could still land the
        // "saved" status text. Proven from both directions: a failed save never refreshes, and a
        // successful one always does, exactly once.
        var seed = new EyeCtrlSettings();
        seed.Dwell.ActivationButtonDwellMs = 500;
        new SettingsService(_settingsPath, SettingsWriter.App, _mutexName).Save(seed);

        RunSta(() =>
        {
            var failingService = new SettingsService(
                _settingsPath, SettingsWriter.Supervisor, _mutexName,
                testRawFileReader: _ => throw new IOException("simulated transient read failure"), testLoadFileReader: null);
            var settings = failingService.Load();
            var refreshCount = 0;
            var window = BuildSetupWindow(settings, failingService, StringTable.EmbeddedEnglish, _ => refreshCount++);

            InvokeOnSave(window);

            Check.That(refreshCount).IsEqualTo(0);
        });

        RunSta(() =>
        {
            var settingsService = new SettingsService(_settingsPath, SettingsWriter.Supervisor, _mutexName);
            var settings = settingsService.Load();
            var refreshCount = 0;
            var window = BuildSetupWindow(settings, settingsService, StringTable.EmbeddedEnglish, _ => refreshCount++);

            InvokeOnSave(window);

            Check.That(refreshCount).IsEqualTo(1);
        });
    }
}
