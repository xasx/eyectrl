namespace EyeCtrl.Supervisor.Tests.Supervision;

using System.IO;
using System.Text.RegularExpressions;
using EyeCtrl.Tests.TestSupport;

/// <summary>
/// D13 fixup #C: the Supervisor's startup <c>_settingsService</c> (Program.cs) is constructed
/// with no <c>ILogger&lt;SettingsService&gt;</c>, same gap as the App's. The call site must log
/// it itself, at Error, right after the startup <c>Load()</c>.
/// </summary>
public class SettingsUnreadableAtLoadLoggingWiringTests
{
    [Fact]
    public void ProgramCs_LogsAtErrorLevel_WhenSettingsWereUnreadableAtLoad()
    {
        var program = File.ReadAllText(
            Path.Combine(GermanDraft.RepoRoot(), "src", "EyeCtrl.Supervisor", "Program.cs"));

        Check.WithCustomMessage(
                "The startup Load() result must be checked and logged at Error right after "
                + "_settings = _settingsService.Load() — _settingsService has no ILogger, so "
                + "Load()'s own LogError call is a no-op here.")
            .That(Regex.IsMatch(program,
                @"if\s*\(\s*SettingsService\s*\.\s*WasUnreadableAtLoad\s*\(\s*_settings\s*\)\s*\)\s*"
                + @"\{\s*Log\s*\.\s*Error\s*\(\s*SettingsService\s*\.\s*UnreadableAtLoadCause\s*\(\s*_settings\s*\)"))
            .IsTrue();

        Check.WithCustomMessage("The level must be Error, never Debug/Information/Warning.")
            .That(program).Not.Contains("Log.Debug(SettingsService.UnreadableAtLoadCause");
        Check.That(program).Not.Contains("Log.Information(SettingsService.UnreadableAtLoadCause");
        Check.That(program).Not.Contains("Log.Warning(SettingsService.UnreadableAtLoadCause");
    }
}
