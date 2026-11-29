namespace EyeCtrl.App.Tests.Services;

using System.Linq;
using CommunityToolkit.Mvvm.Messaging;
using EyeCtrl.App.Services;
using EyeCtrl.App.Services.Coordinators;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Services;
using EyeCtrl.Core.Settings;
using EyeCtrl.ViewModels;
using EyeCtrl.ViewModels.Messages;
using Xunit;

/// <summary>
/// The manual-selection right-edge buttons. Close is the point of this task: it is the user's
/// gaze-driven way out of the modal magnifier view, and until now it was a bare "✕" glyph with no
/// <c>Icon</c> or <c>Label</c> — unlike its action-menu twin, which has carried both since
/// <see cref="ActionMenuEdgeButtons"/> was introduced.
/// </summary>
[Collection("DpiHelper Tests (App)")]
public class ManualSelectionEdgeButtonsTests
{
    [Fact]
    public void TheBarCarries_CloseAndRecapture()
    {
        var defs = ManualSelectionEdgeButtons.Definitions(dwellMs: 600);

        Check.That(defs.Select(d => d.Id)).ContainsExactly(
            "ManualSelection_close", "ManualSelection_recapture");
    }

    [Fact]
    public void Close_CarriesItsIconAndUiaName()
    {
        // The escape hatch: it must be recognisable without training. Icon-only since
        // 2026-10-06, so its name travels as the UIA name instead of a drawn label.
        var def = ManualSelectionEdgeButtons.Definitions(dwellMs: 600)
            .Single(d => d.Id == ManualSelectionEdgeButtons.CloseId);

        Check.That(def.Icon).IsEqualTo(ActionIcon.Close);
        Check.That(def.Label).IsNull();
        Check.That(def.AccessibleName).IsEqualTo("Close");
    }

    [Fact]
    public void Recapture_CarriesItsIconAndUiaName()
    {
        // The drawn camera replaced the ↻ glyph and the "Retake" label; the name the button had
        // on screen is now only its UIA name.
        var def = ManualSelectionEdgeButtons.Definitions(dwellMs: 600)
            .Single(d => d.Id == ManualSelectionEdgeButtons.RecaptureId);

        Check.That(def.Icon).IsEqualTo(ActionIcon.Recapture);
        Check.That(def.Label).IsNull();
        Check.That(def.AccessibleName).IsEqualTo("Recapture");
        Check.That(def.Symbol).IsEmpty();
    }

    [Fact]
    public void TheyUseTheActionMenuSlots()
    {
        // Same two slots the action-menu Close/Help pair occupies (ActionMenuEdgeButtonsTests
        // pins this from the other side), so the bar's layout is one convention, not one per
        // context.
        var defs = ManualSelectionEdgeButtons.Definitions(dwellMs: 600);

        Check.That(defs[0].VerticalOffset).IsStrictlyLessThan(0);
        Check.That(defs[1].VerticalOffset).IsEqualTo(-defs[0].VerticalOffset);
        Check.That(defs.Select(d => d.RadiusLogical)).ContainsExactly(
            UIConstants.ButtonRadius, UIConstants.ButtonRadius);
    }

    [Fact]
    public void Close_SendsTheCloseMessage()
    {
        var messenger = new WeakReferenceMessenger();
        var closed = 0;
        messenger.Register<ManualSelectionCloseMessage>(this, (_, _) => closed++);

        ManualSelectionEdgeButtons.Definitions(dwellMs: 600)
            .Single(d => d.Id == ManualSelectionEdgeButtons.CloseId).Activate(messenger);

        Check.That(closed).IsEqualTo(1);
    }

    [Fact]
    public void Recapture_SendsTheRecaptureMessage()
    {
        var messenger = new WeakReferenceMessenger();
        var recaptured = 0;
        messenger.Register<ManualSelectionRecaptureMessage>(this, (_, _) => recaptured++);

        ManualSelectionEdgeButtons.Definitions(dwellMs: 600)
            .Single(d => d.Id == ManualSelectionEdgeButtons.RecaptureId).Activate(messenger);

        Check.That(recaptured).IsEqualTo(1);
    }

    /// <summary>
    /// R3: <c>Targets</c> is the bar's geometry, not a second derivation. Build a REAL
    /// <see cref="EdgeButtonBarViewModel"/> with the manual-selection definitions and anchor — the
    /// same call <see cref="OverlayVmBindingCoordinator"/> makes — and require every
    /// <c>Targets()</c> entry to equal the bar's drawn seed AND the detector's <c>DwellTarget</c>
    /// (centre and radius) per id, at DPI 1.0 and 2.0. Mutants N2 (no VerticalOffset), N3 (X − 300),
    /// N4 (radius × 2) and N5 (radius without the DPI conversion) each break one of these.
    /// </summary>
    [Theory]
    [InlineData(1.0)]
    [InlineData(2.0)]
    public void Targets_MatchTheBarsDrawnAndDwelledDiscs(double scale)
    {
        DpiHelper.Initialize(scale, scale);
        try
        {
            var bar = new EdgeButtonBarViewModel(new EyeCtrlSettings(), new WeakReferenceMessenger());
            var definitions = ManualSelectionEdgeButtons.Definitions(dwellMs: 600);
            bar.ShowButtons(
                definitions,
                OverlayVmBindingCoordinator.ManualSelectionExitAnchorPhysical,
                EdgeBarOwner.ManualSelection);

            var targets = ManualSelectionEdgeButtons.Targets(dwellMs: 600);

            Check.That(targets.Select(t => t.Id))
                .ContainsExactly(definitions.Select(d => d.Id));

            foreach (var definition in definitions)
            {
                var drawn = bar.SeedCenters[definition.Id];
                var dwelled = bar.DetectorForTest.Targets.Single(t => t.Id == definition.Id);
                var target = targets.Single(t => t.Id == definition.Id);

                Check.WithCustomMessage(
                        $"{definition.Id} centre must equal the bar's drawn seed at DPI {scale}.")
                    .That(target.Center).IsEqualTo(drawn);
                Check.WithCustomMessage(
                        $"{definition.Id} radius must equal the dwell detector's at DPI {scale}.")
                    .That(target.RadiusPhysical).IsEqualTo(dwelled.Radius);
                Check.WithCustomMessage(
                        $"{definition.Id} dwell target must be drawn at the bar's seed at DPI {scale}.")
                    .That(dwelled.Center).IsEqualTo(drawn);
            }
        }
        finally
        {
            DpiHelper.Initialize(1.0, 1.0);
        }
    }
}
