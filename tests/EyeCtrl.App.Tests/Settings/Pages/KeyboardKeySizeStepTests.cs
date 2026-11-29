namespace EyeCtrl.App.Tests.Settings.Pages;

using EyeCtrl.App.Views.Settings;
using EyeCtrl.Controls;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Processing;
using EyeCtrl.Core.Settings;

/// <summary>
/// Wave D D4: the owner's stored 1.75× key size fell between the old 0.1 steps and the stepper
/// rounded to one decimal, so one − press wrote 1.7 and the chosen value could never come back by
/// gaze. The row now steps by 0.05 with two decimals; this pins that the stored value survives
/// − then + exactly, driven through the REAL stepper buttons (fixup-01 F5) rather than a copy of
/// <c>DwellSlider.Adjust</c>. The two-decimal display is pinned by
/// <c>DwellSliderFormatTests.Format_DecimalFormat_UsesFixedPlaces</c>.
/// </summary>
public class KeyboardKeySizeStepTests
{
    [Fact]
    public void KeySize_StepsByFiveHundredths_AndShowsTwoDecimals()
    {
        var slider = Slider(new EyeCtrlSettings());

        Check.That(slider.Step).IsEqualTo(0.05);
        Check.That(slider.Decimals).IsEqualTo(2);
        // The span is unchanged: this is a step/format change, not a range change.
        Check.That(slider.Min).IsEqualTo(0.5);
        Check.That(slider.Max).IsEqualTo(2.0);
    }

    [StaFact]
    public void StoredOnePointSevenFive_SurvivesMinusThenPlus_ThroughTheRealStepper()
    {
        var settings = new EyeCtrlSettings();
        settings.Keyboard.KeySizeMultiplier = 1.75;
        var spec = Slider(settings);
        var registrar = new RecordingRegistrar();
        var slider = new DwellSlider(
            registrar, spec.Id, spec.Label, spec.Min, spec.Max, spec.Step, spec.Decimals,
            spec.Get, spec.Set, DwellCategory.Control, 50, 800);
        // Registration happens in Attach, exactly as the settings renderer does it.
        slider.Attach(new System.Windows.Controls.StackPanel());

        // Exactly what the (−) then (+) buttons do when the gaze fires them.
        registrar.Activate("k_size_dn");
        Check.WithCustomMessage("one − press lost the owner's 1.75")
            .That(settings.Keyboard.KeySizeMultiplier).IsEqualTo(1.70);

        registrar.Activate("k_size_up");
        Check.WithCustomMessage("one + press after one − did not return to 1.75")
            .That(settings.Keyboard.KeySizeMultiplier).IsEqualTo(1.75);
    }

    private static SliderSpec Slider(EyeCtrlSettings settings) =>
        new KeyboardPageSource(TestSettingsPageContext.Build(settings)).Build()
            .SelectMany(p => p.Rows).OfType<SliderSpec>().Single(s => s.Id == "k_size");

    /// <summary>The smallest registrar that can fire a dwell button's action by id.</summary>
    private sealed class RecordingRegistrar : IDwellRegistrar
    {
        private readonly Dictionary<string, Action> _actions = new(StringComparer.Ordinal);

        public void Register(
            string id, DwellCategory category, double radiusPhysical, int dwellMs, Action onActivated) =>
            _actions[id] = onActivated;

        public void Unregister(string id, DwellCategory category) => _actions.Remove(id);

        public void UpdatePosition(string id, DwellCategory category, PhysicalPoint center) { }

        public double GetProgress(string id, DwellCategory category) => 0;

        public void Activate(string id) => _actions[id]();
    }
}
