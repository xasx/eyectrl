namespace EyeCtrl.Core.Tests.Settings;

using EyeCtrl.Core.Settings;

/// <summary>
/// Fixup-01 F1 (review): the model must have NO K→M side effect. A lift ratchets the owner's
/// row-less sample window: raise K past 7 and bring it back, and M stays at the raised value —
/// permanently loosening the Lupe's onset ("5 of 10" accepts a sparser rest than "5 of 7") with no
/// row, reset or visible trace. The Settings row is bounded by M instead
/// (<c>SelectionMagnifierRowsTests</c>); a direct property write, as a future code path might make,
/// must leave M untouched. The runtime itself takes <c>Max(M, K)</c>
/// (<c>ManualSelectionDwellService.cs:317</c>), so no onset is "impossible" without the lift.
/// </summary>
public class ManualSelectionStabilityTests
{
    [Fact]
    public void RaisingSamples_DoesNotChangeTheWindow()
    {
        var settings = new ManualSelectionSettings
        {
            StabilityWindowSize = 7,
            StabilitySampleCount = 5,
        };

        settings.StabilitySampleCount = 10;

        Check.WithCustomMessage("raising K lifted the row-less window M — the ratchet is back")
            .That(settings.StabilityWindowSize).IsEqualTo(7);
    }

    [Fact]
    public void LoweringSamples_DoesNotChangeTheWindow()
    {
        var settings = new ManualSelectionSettings
        {
            StabilityWindowSize = 7,
            StabilitySampleCount = 5,
        };

        settings.StabilitySampleCount = 2;

        Check.That(settings.StabilityWindowSize).IsEqualTo(7);
    }
}
