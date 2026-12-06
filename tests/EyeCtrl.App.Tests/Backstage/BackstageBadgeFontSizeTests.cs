namespace EyeCtrl.App.Tests.Backstage;

using System.Windows.Controls;
using EyeCtrl.App.Overlays;
using EyeCtrl.App.Tests.Fixtures;

/// <summary>
/// Ticket 10: pins <see cref="BackstageWindow.BuildStatusBadge"/> — the production control the
/// <c>backstageBadge</c> fit class measures — at the owner's chosen 20 DIP.
///
/// <para>
/// Asserted against the LITERAL 20.0, never against <c>Tokens.FontSizeStatusBadge</c> or
/// <c>Tokens.FontSizeBody</c>: a token-vs-token comparison would go constant-true the moment the
/// usage site regressed to read the wrong token, because both sides of the comparison would then
/// read the SAME value. This is the usage-site half of the pin; <see
/// cref="EyeCtrl.Controls.Tests.Theme.ThemeShapeTests.AllThemes_DeclareIdenticalGeometryAndType"/>
/// is the per-theme half (a theme's <c>FontSizeStatusBadge</c> override drifting back to 12.0).
/// </para>
/// </summary>
[Collection("WpfApplication")]
public class BackstageBadgeFontSizeTests
{
    [StaFact]
    public void BuildStatusBadge_RendersAtTwentyDip_NotTheOldBodySize()
    {
        WpfApplicationGate.EnsureApplicationWithTokens();

        var badge = BackstageWindow.BuildStatusBadge("probe");
        var label = (TextBlock)badge.Child;

        Check.WithCustomMessage(
                $"BackstageWindow.BuildStatusBadge renders its label at {label.FontSize} DIP, not "
                + "the owner's chosen 20 (ticket 10, 12th-sitting feedback: \"Information badges "
                + "too small\"). If this reverted to Tokens.FontSizeBody it would read 12 — the "
                + "easiest wrong answer the ticket warns against, because it still passes "
                + "RawGeometryLiteralTests.")
            .That(label.FontSize).IsEqualTo(20.0);
    }
}
