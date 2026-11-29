namespace EyeCtrl.App.Tests.Settings;

using System;
using System.Collections.Generic;
using EyeCtrl.App.Tests.Fixtures;
using EyeCtrl.App.Tests.Overlays;
using EyeCtrl.App.Views;
using EyeCtrl.Controls.Theme;
using EyeCtrl.ViewModels;

/// <summary>
/// D4 fixup-02 R2: the tab-progress INSTANCE path on the real Settings window. The channel tests
/// drive the statics the window calls; this one sets the view model's <c>TabProgress</c> and lets
/// the window's own property handler (<c>SettingsWindow.xaml.cs:751</c>) run
/// <c>UpdateTabVisuals()</c> with the window's own dictionaries. A wrapper that re-blends
/// <c>_tabBrushes</c> after the call — review-02 mutant W — therefore turns RED here instead of
/// staying green on the whole suite.
///
/// <para>
/// The window is real and shown once, through <see cref="InvisibleTestWindow.Prepare"/> (layered,
/// <c>Opacity = 0</c>, no activation), so nothing is painted on the owner's screen; it is not a
/// waiver-list entry.
/// </para>
/// </summary>
[Collection("WpfApplication")]
public class SettingsTabProgressWindowPathTests
{
    [StaFact]
    public void DwellingATab_MovesOnlyThatTabsBar_AndNeverItsFill()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();
        var cleanups = new List<Action>();
        SettingsWindow? window = null;
        try
        {
            window = InvisibleTestWindow.Prepare(OverlayClientOriginTests.BuildSettingsWindow(cleanups));
            window.Show();

            var viewModel = (SettingsWindowViewModel)window.DataContext;

            // A state the dwell path really produces: one selected tab, the rest inactive. The
            // fill is the "selected" channel, so it starts at the two steady values.
            viewModel.ActiveTabId = "Cursor";
            var dwellFace = window.TabFaceOf("Dwell");
            var cursorFace = window.TabFaceOf("Cursor");
            var dwellFillBefore = SettingsWindow.TabBackgroundColor(dwellFace);
            var cursorFillBefore = SettingsWindow.TabBackgroundColor(cursorFace);

            Check.WithCustomMessage("the selected tab did not carry the selected fill before the dwell")
                .That(cursorFillBefore).IsEqualTo(Tokens.SurfaceKeySwitch);
            Check.WithCustomMessage("an inactive tab did not carry the inactive fill before the dwell")
                .That(dwellFillBefore).IsEqualTo(Tokens.SurfaceKey);

            // The instance handler path: the view model raises TabProgress and the window's own
            // handler paints the window's own tab faces.
            viewModel.TabProgress = new Dictionary<string, double> { ["Dwell"] = 0.8 };

            Check.WithCustomMessage("the window's TabProgress handler did not move the dwelled tab's bar")
                .That(SettingsWindow.TabProgressScale(dwellFace).ScaleX).IsCloseTo(0.8, 1e-9);
            Check.WithCustomMessage("dwelling one tab moved another tab's bar")
                .That(SettingsWindow.TabProgressScale(cursorFace).ScaleX).IsEqualTo(0);
            Check.WithCustomMessage("an 80 % dwell repainted the tab's fill, so it can read as selected")
                .That(SettingsWindow.TabBackgroundColor(dwellFace)).IsEqualTo(dwellFillBefore);
            Check.WithCustomMessage("dwelling one tab repainted the selected tab's fill")
                .That(SettingsWindow.TabBackgroundColor(cursorFace)).IsEqualTo(cursorFillBefore);

            // A full dwell still says only "filling": the bar is full, the fill never moves.
            viewModel.TabProgress = new Dictionary<string, double> { ["Dwell"] = 1.0 };

            Check.WithCustomMessage("a full dwell did not fill the bar")
                .That(SettingsWindow.TabProgressScale(dwellFace).ScaleX).IsCloseTo(1.0, 1e-9);
            Check.WithCustomMessage("a full dwell repainted the tab's fill to the selected one")
                .That(SettingsWindow.TabBackgroundColor(dwellFace)).IsEqualTo(Tokens.SurfaceKey);
        }
        finally
        {
            if (window is not null)
            {
                try { window.Close(); } catch { /* best effort */ }
            }

            foreach (var cleanup in cleanups)
            {
                try { cleanup(); } catch { /* best effort */ }
            }
        }
    }
}
