namespace EyeCtrl.App.Views;

using System.Windows;
using EyeCtrl.Controls;
using EyeCtrl.Controls.Icons;
using EyeCtrl.Core.Models;
using EyeCtrl.ViewModels;

/// <summary>
/// The Settings close face (D6b, owner pick B): the shared bold-X <see cref="DwellArcButton"/> disc,
/// the call every other exit makes. It lives in its own file because the settings window file is
/// scanned by <c>ActionMenuIconRenderTests</c> for direct <c>DwellArcButton.Create</c> calls (the ring
/// miniature there must paint through <c>ActionMenuRingPainter</c>).
///
/// <para>
/// Drawn at the centre of the 100 DIP <c>CloseButton</c> host with the shared r50, neutral, rim arc.
/// The gaze HIT circle is not this size: <c>SettingsWindow</c> registers <c>close</c> at
/// <c>TabBtnRadius</c> (r85), so the face shrank and the hit area did not.
/// </para>
/// </summary>
internal static class SettingsCloseDisc
{
    /// <summary>Builds the disc centred in its host. <paramref name="accessibleName"/> rides the
    /// disc's hidden UIA anchor (the drawn icon has no automation peer).</summary>
    internal static DwellArcButton Create(string accessibleName)
    {
        var centre = new Point(UIConstants.ButtonRadius, UIConstants.ButtonRadius);
        return DwellArcButton.Create(
            centre,
            UIConstants.ButtonRadius,
            symbol: null,
            icon: ActionIcons.For(ActionIcon.Close),
            iconSize: DwellArcButton.IconSize.Solo,
            accessibleName: accessibleName);
    }
}
