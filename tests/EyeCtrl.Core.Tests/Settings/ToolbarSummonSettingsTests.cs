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

    // ── D5b: the side rule's margin and depth ──

    [Fact]
    public void TheSideDefaults_AreTheOwnersPick_AndValidate()
    {
        var dwell = new DwellSettings();

        Check.That(dwell.ToolbarSummonSideMarginPx).IsEqualTo(300);
        Check.That(dwell.ToolbarSummonSideDepthPx).IsEqualTo(100);
        Check.That(dwell.Validate()).IsEmpty();
    }

    [Theory]
    [InlineData(0, 20)]
    [InlineData(4000, 200)]
    public void TheSideRangeEnds_AreAccepted(int margin, int depth)
    {
        var s = new DwellSettings { ToolbarSummonSideMarginPx = margin, ToolbarSummonSideDepthPx = depth };

        Check.That(s.Validate()).IsEmpty();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4001)]
    public void SideMargin_OutOfRange_IsRejected_AndLeavesTheDefault(int value)
    {
        var s = new DwellSettings();

        Check.ThatCode(() => s.ToolbarSummonSideMarginPx = value).Throws<ArgumentOutOfRangeException>();
        Check.That(s.ToolbarSummonSideMarginPx).IsEqualTo(300);
    }

    [Theory]
    [InlineData(19)]
    [InlineData(201)]
    public void SideDepth_OutOfRange_IsRejected_AndLeavesTheDefault(int value)
    {
        var s = new DwellSettings();

        Check.ThatCode(() => s.ToolbarSummonSideDepthPx = value).Throws<ArgumentOutOfRangeException>();
        Check.That(s.ToolbarSummonSideDepthPx).IsEqualTo(100);
    }

    [Theory]
    [InlineData("_toolbarSummonSideMarginPx", nameof(DwellSettings.ToolbarSummonSideMarginPx))]
    [InlineData("_toolbarSummonSideDepthPx", nameof(DwellSettings.ToolbarSummonSideDepthPx))]
    public void Validate_FlagsASideValueLoadedAroundTheGuard(string field, string property)
    {
        var s = new DwellSettings();
        typeof(DwellSettings).GetField(field,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(s, -5);

        Check.That(s.Validate()).HasElementThatMatches(e => e.Contains(property));
    }

    [Fact]
    public void AnOldFileWithoutTheSideKeys_LoadsTheDefaults_AndKeepsTunedSummonValues()
    {
        var (loaded, path) = LoadFile("\"toolbarSummonDepthPx\": 70, \"toolbarButtonDwellMs\": 650");
        try
        {
            Check.That(loaded.Dwell.ToolbarSummonDepthPx).IsEqualTo(70);
            Check.That(loaded.Dwell.ToolbarButtonDwellMs).IsEqualTo(650);
            Check.That(loaded.Dwell.ToolbarSummonSideMarginPx).IsEqualTo(300);
            Check.That(loaded.Dwell.ToolbarSummonSideDepthPx).IsEqualTo(100);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("toolbarSummonSideMarginPx", -50, 0)]
    [InlineData("toolbarSummonSideMarginPx", 99999, 4000)]
    [InlineData("toolbarSummonSideDepthPx", 5, 20)]
    [InlineData("toolbarSummonSideDepthPx", 5000, 200)]
    public void AnOutOfRangeSideValue_LoadsClamped(string key, int fileValue, int expected)
    {
        var (loaded, path) = LoadFile($"\"{key}\": {fileValue}, \"toolbarButtonDwellMs\": 650");
        try
        {
            var actual = key == "toolbarSummonSideMarginPx"
                ? loaded.Dwell.ToolbarSummonSideMarginPx
                : loaded.Dwell.ToolbarSummonSideDepthPx;
            Check.That(actual).IsEqualTo(expected);
            Check.That(loaded.Dwell.ToolbarButtonDwellMs).IsEqualTo(650);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TwoOutOfRangeSideKeys_ClampWithoutCostingTheSectionsOtherTunedValues()
    {
        // Two faults in one section, so the per-setting repair cannot hide a missing clamp (the D5
        // R2-1 shape). 650 / 1200 are non-default sentinels, asserted FIRST. Mutation: drop either
        // side key from ToolbarSummonKeys → RED.
        var (loaded, path) = LoadFile(
            "\"toolbarSummonSideMarginPx\": 99999, \"toolbarSummonSideDepthPx\": 5, \"toolbarButtonDwellMs\": 650, \"resumeDwellMs\": 1200");
        try
        {
            Check.WithCustomMessage("NEIGHBOUR toolbarButtonDwellMs lost: the dwell section reverted to defaults")
                .That(loaded.Dwell.ToolbarButtonDwellMs).IsEqualTo(650);
            Check.WithCustomMessage("NEIGHBOUR resumeDwellMs lost: the dwell section reverted to defaults")
                .That(loaded.Dwell.ResumeDwellMs).IsEqualTo(1200);
            Check.WithCustomMessage("NEIGHBOUR toolbar.size lost: the whole file reverted to defaults")
                .That(loaded.Toolbar.Size).IsEqualTo(90.0);

            Check.That(loaded.Dwell.ToolbarSummonSideMarginPx).IsEqualTo(4000);
            Check.That(loaded.Dwell.ToolbarSummonSideDepthPx).IsEqualTo(20);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TheSideValues_RoundTripThroughTheFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"eyectrl_summon_side_rt_{Guid.NewGuid()}.json");
        try
        {
            var settings = new EyeCtrlSettings();
            settings.Dwell.ToolbarSummonSideMarginPx = 450;
            settings.Dwell.ToolbarSummonSideDepthPx = 130;
            new SettingsService(path).Save(settings);

            var loaded = new SettingsService(path).Load();

            Check.That(loaded.Dwell.ToolbarSummonSideMarginPx).IsEqualTo(450);
            Check.That(loaded.Dwell.ToolbarSummonSideDepthPx).IsEqualTo(130);
        }
        finally { File.Delete(path); }
    }

    // ── Clamp on load (D5 fixup-01; install support's #406 finding applied to D5) ──
    //
    // The three properties have throwing setter guards; without a raw-JSON clamp an out-of-range
    // file value would throw during deserialisation and cost the property (or the file). Each
    // theory row loads a file holding ONE out-of-range value next to other tuned values and
    // expects the nearest legal value AND every tuned sibling kept. Mutation per property: drop its
    // entry from SettingsService.ToolbarSummonKeys → the matching theory REDs.

    private static (EyeCtrlSettings Loaded, string Path) LoadFile(string dwellJson)
    {
        var path = Path.Combine(Path.GetTempPath(), $"eyectrl_summon_clamp_{Guid.NewGuid()}.json");
        File.WriteAllText(path, "{ \"dwell\": { " + dwellJson + " }, \"toolbar\": { \"size\": 90 } }");
        return (new SettingsService(path).Load(), path);
    }

    [Theory]
    [InlineData("toolbarAutoHideMs", 100, 2000)]
    [InlineData("toolbarAutoHideMs", 999999, 30000)]
    [InlineData("toolbarSummonDwellMs", 50, 200)]
    [InlineData("toolbarSummonDwellMs", 9000, 1500)]
    [InlineData("toolbarSummonDepthPx", 5, 20)]
    [InlineData("toolbarSummonDepthPx", 5000, 200)]
    public void AnOutOfRangeValue_LoadsClamped_AndEveryTunedValueIsKept(string key, int fileValue, int expected)
    {
        var (loaded, path) = LoadFile($"\"{key}\": {fileValue}, \"toolbarButtonDwellMs\": 650, \"resumeDwellMs\": 1200");
        try
        {
            var actual = key switch
            {
                "toolbarAutoHideMs" => loaded.Dwell.ToolbarAutoHideMs,
                "toolbarSummonDwellMs" => loaded.Dwell.ToolbarSummonDwellMs,
                _ => loaded.Dwell.ToolbarSummonDepthPx,
            };
            Check.That(actual).IsEqualTo(expected);
            Check.That(loaded.Dwell.ToolbarButtonDwellMs).IsEqualTo(650);
            Check.That(loaded.Dwell.ResumeDwellMs).IsEqualTo(1200);
            Check.That(loaded.Toolbar.Size).IsEqualTo(90.0);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TwoOutOfRangeKeysInTheDwellSection_ClampWithoutCostingTheSectionsOtherTunedValues()
    {
        // Review-02 R2-1. The one-fault rows above cannot see the harm the clamp prevents: with ONE bad
        // key, the #153 drop-one repair keeps the neighbours with or without the clamp, so their
        // "every tuned value kept" asserts have no teeth. With TWO faults in the SAME section the
        // repair cannot rescue the section: it reverts to defaults, and the owner loses every tuned
        // dwell. 650 / 1200 are NON-default sentinels (defaults: 700 / 1000), asserted FIRST, so a
        // revert fails on the neighbour line, not on a value that happens to equal a default.
        // Mutation: drop the ClampToolbarSummonSettings step from SettingsService → RED here at
        // "NEIGHBOUR toolbarButtonDwellMs lost".
        var (loaded, path) = LoadFile(
            "\"toolbarAutoHideMs\": 100, \"toolbarSummonDepthPx\": 5000, \"toolbarButtonDwellMs\": 650, \"resumeDwellMs\": 1200");
        try
        {
            Check.WithCustomMessage("NEIGHBOUR toolbarButtonDwellMs lost: the dwell section reverted to defaults")
                .That(loaded.Dwell.ToolbarButtonDwellMs).IsEqualTo(650);
            Check.WithCustomMessage("NEIGHBOUR resumeDwellMs lost: the dwell section reverted to defaults")
                .That(loaded.Dwell.ResumeDwellMs).IsEqualTo(1200);
            Check.WithCustomMessage("NEIGHBOUR toolbar.size lost: the whole file reverted to defaults")
                .That(loaded.Toolbar.Size).IsEqualTo(90.0);

            Check.That(loaded.Dwell.ToolbarAutoHideMs).IsEqualTo(2000);
            Check.That(loaded.Dwell.ToolbarSummonDepthPx).IsEqualTo(200);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AFractionalValue_RoundsToTheNearestLegalInteger_AndSiblingsSurvive()
    {
        // Two faults (a fraction is not an int), so the neighbour line has teeth; it comes FIRST.
        // 33.4 rounds to 33, which is NOT the depth default (50): a section revert cannot pass the
        // depth line by accident (review-02 R2-1; the 49.6 → 50 sentinel was vacuous).
        var (loaded, path) = LoadFile("\"toolbarSummonDepthPx\": 33.4, \"toolbarSummonDwellMs\": 450.4, \"toolbarButtonDwellMs\": 650");
        try
        {
            Check.WithCustomMessage("NEIGHBOUR toolbarButtonDwellMs lost: the dwell section reverted to defaults")
                .That(loaded.Dwell.ToolbarButtonDwellMs).IsEqualTo(650);
            Check.That(loaded.Dwell.ToolbarSummonDwellMs).IsEqualTo(450);
            Check.That(loaded.Dwell.ToolbarSummonDepthPx).IsEqualTo(33);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ALegalValue_IsLeftExactlyAsWritten()
    {
        var (loaded, path) = LoadFile("\"toolbarAutoHideMs\": 8000, \"toolbarSummonDwellMs\": 700, \"toolbarSummonDepthPx\": 30");
        try
        {
            Check.That(loaded.Dwell.ToolbarAutoHideMs).IsEqualTo(8000);
            Check.That(loaded.Dwell.ToolbarSummonDwellMs).IsEqualTo(700);
            Check.That(loaded.Dwell.ToolbarSummonDepthPx).IsEqualTo(30);
        }
        finally { File.Delete(path); }
    }
}
