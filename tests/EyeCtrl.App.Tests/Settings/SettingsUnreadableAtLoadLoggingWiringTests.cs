namespace EyeCtrl.App.Tests.Settings;

using System.IO;
using System.Text.RegularExpressions;

/// <summary>
/// D13 fixup #C: App.xaml.cs's startup <c>tempSettingsService</c> is constructed with no
/// <c>ILogger&lt;SettingsService&gt;</c> (before <c>LoggingInitializer.Initialize</c> runs), so
/// <c>Load()</c>'s own <c>LogError</c> call is a no-op whenever this actually happens — the one
/// line install support greps for after the first start of the next install was never written.
/// The call site must log it itself, at Error (never Debug — install's post-install check needs
/// this line, and Debug never reaches a production log).
/// </summary>
public class SettingsUnreadableAtLoadLoggingWiringTests
{
    private static string Read(params string[] relative)
    {
        var parts = new List<string> { SourceScanner.RepoRoot().FullName };
        parts.AddRange(relative);
        return File.ReadAllText(Path.Combine(parts.ToArray())).Replace("\r\n", "\n");
    }

    [Fact]
    public void AppXamlCs_LogsAtErrorLevel_WhenSettingsWereUnreadableAtLoad()
    {
        var app = SourceScanner.StripComments(Read("src", "EyeCtrl.App", "App.xaml.cs"));

        Check.WithCustomMessage(
                "The startup Load() result must be checked and logged at Error right after "
                + "tempSettingsService.Load() — tempSettingsService has no ILogger, so Load()'s "
                + "own LogError call is a no-op here.")
            .That(Regex.IsMatch(app,
                @"if\s*\(\s*SettingsService\s*\.\s*WasUnreadableAtLoad\s*\(\s*settings\s*\)\s*\)\s*"
                + @"\{\s*Log\s*\.\s*Error\s*\(\s*SettingsService\s*\.\s*UnreadableAtLoadCause\s*\(\s*settings\s*\)"))
            .IsTrue();

        Check.WithCustomMessage("The level must be Error, never Debug/Information/Warning.")
            .That(app).Not.Contains("Log.Debug(SettingsService.UnreadableAtLoadCause");
        Check.That(app).Not.Contains("Log.Information(SettingsService.UnreadableAtLoadCause");
        Check.That(app).Not.Contains("Log.Warning(SettingsService.UnreadableAtLoadCause");
    }
}
