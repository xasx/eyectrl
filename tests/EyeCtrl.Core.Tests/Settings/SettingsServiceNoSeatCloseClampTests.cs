namespace EyeCtrl.Core.Tests.Settings;

using System.Text.Json.Nodes;
using EyeCtrl.Core.Settings;

/// <summary>
/// The no-seat auto-close knobs (added in #406) are JSON-only, hand-editable values, so they must
/// clamp at load like their targeting neighbours: the clamp repairs a hand-edited value in place,
/// where the #153 repair would otherwise drop it to its default (or, beside a second fault in the
/// same section, revert the section). Two shapes need care — NoSeatCloseMs has a 1–299 hole
/// between "off" (0) and the 300 ms floor, and a NaN margin must take the default 40 because
/// Math.Clamp passes NaN through while Validate (correctly) rejects it; NaN has no JSON spelling,
/// so that one row reaches the clamp through its internal seam (InternalsVisibleTo).
/// Fixtures persist through GUID-suffixed writer mutexes, never the production name.
/// </summary>
public class SettingsServiceNoSeatCloseClampTests
{
    private static string TestMutexName() =>
        @"Local\EyeCtrl.Settings.Writer.Test." + Guid.NewGuid().ToString("N");

    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), $"eyectrl_test_{Guid.NewGuid()}.json");

    /// <summary>Saves a file whose tuned neighbours are all valid and non-default, then hand-edits
    /// manual-selection keys with RAW JSON literals — raw so 1e999 can express ±∞, which no
    /// double.ToString round-trip can write.</summary>
    private static EyeCtrlSettings LoadWithEdits(out string path, params (string Key, string RawValue)[] edits)
    {
        path = TempPath();
        var settings = new EyeCtrlSettings();
        settings.ManualSelection.MagnificationLevel = 3.0;
        settings.ManualSelection.HoldOutlierSkipLimit = 7;
        settings.Dwell.ActivationButtonDwellMs = 500;
        var service = new SettingsService(path, SettingsWriter.App, TestMutexName());
        service.Save(settings);

        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        foreach (var (key, rawValue) in edits)
            root["manualSelection"]![key] = JsonNode.Parse(rawValue);
        File.WriteAllText(path, root.ToJsonString());

        return service.Load();
    }

    private static EyeCtrlSettings LoadWith(string key, string rawValue, out string path) =>
        LoadWithEdits(out path, (key, rawValue));

    /// <summary>The load-level pin's other half: every tuned neighbour still reads back, so the
    /// section was repaired in place and not reverted. Validate() must also be clean, else the
    /// very next Save throws.</summary>
    private static void AssertTunedNeighboursSurvived(EyeCtrlSettings loaded)
    {
        Check.That(loaded.ManualSelection.MagnificationLevel).IsEqualTo(3.0);
        Check.That(loaded.ManualSelection.HoldOutlierSkipLimit).IsEqualTo(7);
        Check.That(loaded.Dwell.ActivationButtonDwellMs).IsEqualTo(500);   // another section, untouched
        Check.That(loaded.Validate()).IsEmpty();
    }

    // ── Load-level pins, one per property ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("-1", 0)]
    [InlineData("0", 0)]
    [InlineData("1", 300)]
    [InlineData("299", 300)]
    [InlineData("300", 300)]
    [InlineData("5000", 5000)]
    [InlineData("5001", 5000)]
    public void Load_ClampsNoSeatCloseMs_AndKeepsTheTunedNeighbours(string raw, int expected)
    {
        var loaded = LoadWith("noSeatCloseMs", raw, out var path);
        try
        {
            Check.That(loaded.ManualSelection.NoSeatCloseMs).IsEqualTo(expected);
            AssertTunedNeighboursSurvived(loaded);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("-0.1", 0.0)]
    [InlineData("0", 0.0)]
    [InlineData("400", 400.0)]
    [InlineData("400.5", 400.0)]
    [InlineData("1e999", 400.0)]      // +∞, reachable from JSON
    [InlineData("-1e999", 0.0)]       // −∞
    public void Load_ClampsNoSeatCloseMargin_AndKeepsTheTunedNeighbours(string raw, double expected)
    {
        var loaded = LoadWith("noSeatCloseMarginLogical", raw, out var path);
        try
        {
            Check.That(loaded.ManualSelection.NoSeatCloseMarginLogical).IsEqualTo(expected);
            AssertTunedNeighboursSurvived(loaded);
        }
        finally { File.Delete(path); }
    }

    // ── Two faults in one section: the case only the clamps save ─────────────────────────────────

    [Fact]
    public void Load_BothNoSeatKeysBad_ClampsBoth_AndTheSectionIsNotReverted()
    {
        // Two faults in one manualSelection section: the #153 drop-one repair cannot rescue the
        // section, so without the clamps the WHOLE SECTION reverts and every tuned neighbour is
        // lost. The neighbour asserts come FIRST, so that mutant (both clamps removed) fails here
        // rather than at the value lines — a single-key row cannot see the difference.
        var loaded = LoadWithEdits(out var path,
            ("noSeatCloseMs", "7000"), ("noSeatCloseMarginLogical", "999"));
        try
        {
            Check.That(loaded.ManualSelection.HoldOutlierSkipLimit).IsEqualTo(7);
            Check.That(loaded.ManualSelection.MagnificationLevel).IsEqualTo(3.0);
            Check.That(loaded.ManualSelection.NoSeatCloseMs).IsEqualTo(5000);
            Check.That(loaded.ManualSelection.NoSeatCloseMarginLogical).IsEqualTo(400.0);
            Check.That(loaded.Validate()).IsEmpty();
        }
        finally { File.Delete(path); }
    }

    // ── The full boundary table, straight on the clamp (NaN has no JSON spelling) ───────────────

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(1, 300)]
    [InlineData(299, 300)]
    [InlineData(300, 300)]
    [InlineData(5000, 5000)]
    [InlineData(5001, 5000)]
    public void Clamp_NoSeatCloseMs_Boundaries_AndTheResultValidates(int raw, int expected)
    {
        var ms = new ManualSelectionSettings { NoSeatCloseMs = raw };

        Clamp(ms);

        Check.WithCustomMessage($"NoSeatCloseMs={raw} must clamp to {expected}.").That(ms.NoSeatCloseMs).IsEqualTo(expected);
        Check.That(ms.Validate()).IsEmpty();
    }

    [Theory]
    [InlineData(-0.1, 0.0)]
    [InlineData(0.0, 0.0)]
    [InlineData(400.0, 400.0)]
    [InlineData(400.5, 400.0)]
    [InlineData(double.PositiveInfinity, 400.0)]
    [InlineData(double.NegativeInfinity, 0.0)]
    public void Clamp_NoSeatCloseMargin_Boundaries_AndTheResultValidates(double raw, double expected)
    {
        var ms = new ManualSelectionSettings { NoSeatCloseMarginLogical = raw };

        Clamp(ms);

        Check.WithCustomMessage($"NoSeatCloseMarginLogical={raw} must clamp to {expected}.")
            .That(ms.NoSeatCloseMarginLogical).IsEqualTo(expected);
        Check.That(ms.Validate()).IsEmpty();
    }

    [Fact]
    public void Clamp_NaNMargin_BecomesTheDefaultForty_AndValidates()
    {
        // Math.Clamp(NaN, 0, 400) returns NaN, which Validate rejects (NaN compares below 0) —
        // leaving it would cost the whole manual-selection section on the next load. The clamp
        // answers the default instead, exactly as a mistyped hand edit deserves.
        var ms = new ManualSelectionSettings { NoSeatCloseMarginLogical = double.NaN };

        Clamp(ms);

        Check.That(ms.NoSeatCloseMarginLogical).IsEqualTo(40.0);
        Check.That(ms.Validate()).IsEmpty();
    }

    private static void Clamp(ManualSelectionSettings ms)
    {
        // The service needs no file for the clamp: it is pure in-memory repair of one section.
        var service = new SettingsService(TempPath(), SettingsWriter.App, TestMutexName());
        service.ClampManualSelectionTargeting(ms);
    }
}
