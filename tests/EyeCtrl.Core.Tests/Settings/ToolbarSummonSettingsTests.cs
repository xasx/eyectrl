namespace EyeCtrl.Core.Tests.Settings;

using EyeCtrl.Core.Settings;

/// <summary>
/// D5's three new <see cref="DwellSettings"/> properties: the toolbar's auto-hide delay, summon
/// dwell and summon depth. They replace three literals (5000 ms, 400 ms, 50 px) in the toolbar
/// lifecycle coordinator, so the defaults MUST equal those literals — the owner's behaviour does
/// not change — and an existing settings file without the keys must load them untouched.
/// </summary>
public class ToolbarSummonSettingsTests
{
    [Fact]
    public void TheDefaults_AreTodaysLiterals_AndValidate()
    {
        // Mutation: change any default (e.g. summon dwell 400 → 500) → RED.
        var dwell = new DwellSettings();

        Check.That(dwell.ToolbarAutoHideMs).IsEqualTo(5000);
        Check.That(dwell.ToolbarSummonDwellMs).IsEqualTo(400);
        Check.That(dwell.ToolbarSummonDepthPx).IsEqualTo(50);
        Check.That(dwell.Validate()).IsEmpty();
    }

    [Theory]
    [InlineData(2000, 200, 20)]
    [InlineData(30000, 1500, 200)]
    public void TheRangeEnds_AreAccepted(int hide, int dwell, int depth)
    {
        var s = new DwellSettings { ToolbarAutoHideMs = hide, ToolbarSummonDwellMs = dwell, ToolbarSummonDepthPx = depth };

        Check.That(s.Validate()).IsEmpty();
    }

    [Theory]
    [InlineData(1999)]
    [InlineData(30001)]
    public void AutoHide_OutOfRange_IsRejected_AndLeavesTheDefault(int value)
    {
        var s = new DwellSettings();

        Check.ThatCode(() => s.ToolbarAutoHideMs = value).Throws<ArgumentOutOfRangeException>();
        Check.That(s.ToolbarAutoHideMs).IsEqualTo(5000);
    }

    [Theory]
    [InlineData(199)]
    [InlineData(1501)]
    public void SummonDwell_OutOfRange_IsRejected_AndLeavesTheDefault(int value)
    {
        var s = new DwellSettings();

        Check.ThatCode(() => s.ToolbarSummonDwellMs = value).Throws<ArgumentOutOfRangeException>();
        Check.That(s.ToolbarSummonDwellMs).IsEqualTo(400);
    }

    [Theory]
    [InlineData(19)]
    [InlineData(201)]
    public void SummonDepth_OutOfRange_IsRejected_AndLeavesTheDefault(int value)
    {
        var s = new DwellSettings();

        Check.ThatCode(() => s.ToolbarSummonDepthPx = value).Throws<ArgumentOutOfRangeException>();
        Check.That(s.ToolbarSummonDepthPx).IsEqualTo(50);
    }

    [Fact]
    public void Validate_FlagsAValueLoadedAroundTheGuard()
    {
        var s = new DwellSettings();
        typeof(DwellSettings).GetField("_toolbarSummonDepthPx",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(s, 5);

        Check.That(s.Validate()).HasElementThatMatches(e => e.Contains(nameof(DwellSettings.ToolbarSummonDepthPx)));
    }

    [Fact]
    public void AnOldSettingsFileWithoutTheKeys_LoadsTodaysValues_AndKeepsEveryOtherValue()
    {
        // Mutation: validation that rejects the missing keys → Load falls back to defaults and the
        // 600 / 900 are lost → RED.
        var path = Path.Combine(Path.GetTempPath(), $"eyectrl_summon_{Guid.NewGuid()}.json");
        try
        {
            File.WriteAllText(path, """
            { "dwell": { "toolbarButtonDwellMs": 600, "resumeDwellMs": 900 } }
            """);

            var loaded = new SettingsService(path).Load();

            Check.That(loaded.Dwell.ToolbarAutoHideMs).IsEqualTo(5000);
            Check.That(loaded.Dwell.ToolbarSummonDwellMs).IsEqualTo(400);
            Check.That(loaded.Dwell.ToolbarSummonDepthPx).IsEqualTo(50);
            Check.That(loaded.Dwell.ToolbarButtonDwellMs).IsEqualTo(600);
            Check.That(loaded.Dwell.ResumeDwellMs).IsEqualTo(900);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TheValues_RoundTripThroughTheFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"eyectrl_summon_rt_{Guid.NewGuid()}.json");
        try
        {
            var service = new SettingsService(path);
            var settings = new EyeCtrlSettings();
            settings.Dwell.ToolbarAutoHideMs = 9000;
            settings.Dwell.ToolbarSummonDwellMs = 700;
            settings.Dwell.ToolbarSummonDepthPx = 30;
            service.Save(settings);

            var loaded = new SettingsService(path).Load();

            Check.That(loaded.Dwell.ToolbarAutoHideMs).IsEqualTo(9000);
            Check.That(loaded.Dwell.ToolbarSummonDwellMs).IsEqualTo(700);
            Check.That(loaded.Dwell.ToolbarSummonDepthPx).IsEqualTo(30);
        }
        finally { File.Delete(path); }
    }
}
