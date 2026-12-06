namespace EyeCtrl.App.Tests.Settings.Pages;

using EyeCtrl.App.Tests;
using EyeCtrl.App.Views;
using EyeCtrl.App.Views.Settings;
using EyeCtrl.Core.Localization;

/// <summary>
/// Wave D D4: every dwell or look-time row lives on one tab („Verweilzeiten"), grouped by where
/// the owner meets it. The eight rows that used to sit on „Erweitert", the restart notice on
/// „Allgemein" and the break banner on the eye-care page moved here; each row's description names
/// every surface it moves, including the couplings that were previously invisible (the toolbar
/// row also sets three ✕ discs, and the manual-selection action-menu row also sets the Lupe's own
/// dwell). This is the source-level half of the sitting's two find tasks.
/// </summary>
public class LookTimeRowsOnTheDwellPageTests
{
    /// <summary>
    /// Every row whose value is a look time — the audit's 19 plus the timers that already lived on
    /// the Dwell tab. A row that leaves this list must be a deliberate product decision.
    /// </summary>
    private static readonly string[] LookTimeRowIds =
    [
        // Activation, menus and the magnifier
        "d_act", "d_act_show", "d_menu", "d_ManualSelection", "d_manual_side",
        // Bars and windows
        "d_tool", "g_restart_notice", "av_backdrop_hide", "d_ts_tile",
        // Typing
        "d_key", "d_pred", "d_comp",
        // Detection and timing
        "d_fix", "d_rad", "d_cooldown",
        // Drag, scroll and repeat
        "av_drag_settle", "av_drag_release", "av_drag_right_edge", "av_scroll_stop",
        "av_repeat_dwell", "av_repeat_stop",
        // Pause, eye care and external apps
        "d_resume", "d_pause_grace", "ec_banner_dwell", "av_ext_dwell",
    ];

    [Fact]
    public void EveryLookTimeRow_IsOnTheDwellPage_ExactlyOnce()
    {
        var ids = IdsOn(new DwellPageSource(TestSettingsPageContext.Build()));

        Check.That(ids).Contains(LookTimeRowIds);
        Check.WithCustomMessage("a look-time row is registered twice on the Dwell page")
            .That(ids.Length).IsEqualTo(ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void NoLookTimeRow_IsStillOnAnotherTab()
    {
        ISettingsPageSource[] others =
        [
            new AdvancedPageSource(TestSettingsPageContext.Build()),
            new GeneralPageSource(TestSettingsPageContext.Build()),
            new EyeCarePageSource(TestSettingsPageContext.Build()),
        ];

        foreach (var source in others)
        {
            var ids = IdsOn(source);
            foreach (var id in LookTimeRowIds)
                Check.WithCustomMessage($"{id} still lives on {source.GetType().Name}")
                    .That(ids).Not.Contains(id);
        }
    }

    [Fact]
    public void EveryMovedRow_NamesItsSurfacesInItsDescription()
    {
        var rows = new DwellPageSource(TestSettingsPageContext.Build()).Build()
            .SelectMany(p => p.Rows)
            .Where(r => r.Id.Length > 0)
            .ToDictionary(r => r.Id, StringComparer.Ordinal);

        var required = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["d_tool"] = ["task switcher", "Quick Actions", "Manage EyeCtrl"],
            ["d_ManualSelection"] = ["magnifier", "manual selection"],
            ["d_menu"] = ["keyboard"],
            ["d_act"] = ["restart notice", "break banner"],
            ["d_pause_grace"] = ["toolbar", "menu"],
            ["d_resume"] = ["Resume"],
            ["av_drag_settle"] = ["drag"],
            ["av_drag_release"] = ["drag"],
            ["av_drag_right_edge"] = ["drag"],
            ["av_scroll_stop"] = ["scroll"],
            ["av_repeat_dwell"] = ["repeat"],
            ["av_repeat_stop"] = ["repeat"],
            ["av_backdrop_hide"] = ["backdrop"],
            ["g_restart_notice"] = ["restart"],
            ["ec_banner_dwell"] = ["banner"],
            ["av_ext_dwell"] = ["external"],
            ["d_ts_tile"] = ["task-switcher", "toolbar"],
        };

        foreach (var (id, needles) in required)
        {
            var row = rows[id];
            Check.WithCustomMessage($"{id} has no description").That(row.Description).IsNotNull();
            foreach (var needle in needles)
                Check.WithCustomMessage(
                        $"{id}'s description does not name \"{needle}\": \"{row.Description}\"")
                    .That(row.Description!.Contains(needle, StringComparison.OrdinalIgnoreCase)).IsTrue();
        }
    }

    private static string[] IdsOn(ISettingsPageSource source) =>
        source.Build().SelectMany(p => p.Rows)
            .Select(r => r.Id)
            .Where(id => id.Length > 0)
            .ToArray();

    /// <summary>
    /// Fixup-01 F3: the sitting's two find targets are pinned by their GROUP and their place in the
    /// first SOURCE page — not by the English golden's order, which is regenerated whenever a row
    /// moves (mutant J failed only the golden before this). The Lupe row belongs to „Menus and
    /// magnifier" and the toolbar row to „Bars and windows"; both precede the Typing group.
    /// </summary>
    [Fact]
    public void TheTwoFindTargets_SitInTheirGroups_InTheFirstSourcePage_BeforeTyping()
    {
        var rows = new DwellPageSource(TestSettingsPageContext.Build()).Build()[0].Rows.ToList();
        var labels = rows.Select(r => r is LabelSpec l ? l.Text() : null).ToList();

        var menus = labels.IndexOf(StringTable.Current.T("settings.dwell.group.menus.label"));
        var bars = labels.IndexOf(StringTable.Current.T("settings.dwell.group.bars.label"));
        var typing = labels.IndexOf(StringTable.Current.T("settings.dwell.group.typing.label"));
        var lupe = rows.FindIndex(r => r.Id == "d_ManualSelection");
        var toolbar = rows.FindIndex(r => r.Id == "d_tool");

        Check.That(menus).IsStrictlyGreaterThan(-1);
        Check.That(bars).IsStrictlyGreaterThan(menus);
        Check.That(typing).IsStrictlyGreaterThan(bars);

        Check.WithCustomMessage("the Lupe row left the 'Menus and magnifier' group on source page 1")
            .That(lupe).IsStrictlyGreaterThan(menus);
        Check.That(lupe).IsStrictlyLessThan(bars);

        Check.WithCustomMessage("the toolbar row left the 'Bars and windows' group on source page 1")
            .That(toolbar).IsStrictlyGreaterThan(bars);
        Check.That(toolbar).IsStrictlyLessThan(typing);
    }

    /// <summary>
    /// Fixup-01 F3, rendered half: at the owner's 200 % display (1920×1200 DIP, budget 796 DIP)
    /// the Lupe row must land on page 1 and the toolbar row on page 2, both before the Typing
    /// group. The golden does not pin this; the production chunker does.
    /// </summary>
    [StaFact]
    public void TheTwoFindTargets_RenderOnPagesOneAndTwo_AtTheOwners200PercentDisplay()
    {
        var root = SettingsContentFitTests.Xml();
        var budget = HandChunkedPageFitTests.ContentHeightBudget(root, 1200);
        var width = HandChunkedPageFitTests.ContentColumnWidth(root, 1920);
        var rows = new DwellPageSource(TestSettingsPageContext.Build()).Build()
            .SelectMany(p => p.Rows).ToList();
        var pages = SettingsAutoPagination.Repaginate(
            rows, width, budget, SettingsWindow.ControlBtnRadius, 800);

        int PageOf(string id) => pages
            .Select((p, i) => (p, i))
            .Single(x => x.p.Rows.Any(r => r.Id == id))
            .i;

        var typingPage = pages
            .Select((p, i) => (p, i))
            .Single(x => x.p.Rows.Any(r => r is LabelSpec l
                && l.Text() == StringTable.Current.T("settings.dwell.group.typing.label")))
            .i;

        Check.WithCustomMessage("the Lupe row is not on rendered page 1 at 200 %")
            .That(PageOf("d_ManualSelection")).IsEqualTo(0);
        Check.WithCustomMessage("the toolbar row is not on rendered page 2 at 200 %")
            .That(PageOf("d_tool")).IsEqualTo(1);
        Check.That(PageOf("d_ManualSelection")).IsStrictlyLessThan(typingPage);
        Check.That(PageOf("d_tool")).IsStrictlyLessThan(typingPage);
    }
}
