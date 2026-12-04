namespace EyeCtrl.App.Tests;

using System.IO;
using System.Text.RegularExpressions;
using EyeCtrl.Tests.TestSupport;
using NFluent;
using Xunit;

/// <summary>
/// D8: the Supervisor tells a refused launch from a crash by the process exit code, and the only
/// code that produces it is the refusal branch of <c>App.OnStartup</c>, which no test can run.
/// </summary>
public class RefusedLaunchExitCodeTests
{
    [Fact]
    public void TheRefusedInstanceBranch_ExitsWithTheRefusalCode()
    {
        var source = Regex.Replace(
            SourceScanner.StripComments(File.ReadAllText(Path.Combine(
                SourceScanner.RepoRoot().FullName, "src", "EyeCtrl.App", "App.xaml.cs"))),
            @"\s+", string.Empty);

        Check.WithCustomMessage(
                "The single-instance refusal in App.OnStartup must set Environment.ExitCode and shut "
                + "down with AppExitCodes.SingleInstanceRefused; any other code reads as a crash.")
            .That(source.Contains(
                "Environment.ExitCode=AppExitCodes.SingleInstanceRefused;"
                + "Shutdown(AppExitCodes.SingleInstanceRefused);return;"))
            .IsTrue();
    }
}
