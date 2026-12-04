namespace EyeCtrl.App.Tests.Services;

using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using EyeCtrl.App.Services;
using EyeCtrl.App.Services.Coordinators;
using EyeCtrl.Core.Models;
using EyeCtrl.Core.Settings;
using NFluent;
using Xunit;

/// <summary>
/// D5b (owner's pick I1): beside the toolbar's span along the docked edge a summon run starts only
/// past the deeper side depth; inside the span nothing changes. The span is the toolbar rectangle
/// plus a margin at each end. The 12th sitting's false summons came from reading the browser tab row,
/// which the tracker reports 25-45 px above the screen.
///
/// <para>
/// Screen 3840x2400, summon depth 50, dwell 400 ms, side margin 300, side depth 100 (the shipped
/// defaults). Docked Top the rectangle is x 988-2852, so the span is x 688-3152.
/// </para>
/// </summary>
public class ToolbarSummonSideDepthTests
{
    private const double ScreenW = 3840;
    private const double ScreenH = 2400;
    private const double Margin = 300;
    private const double SideDepth = 100;

    private const double InsideX = 2400;
    private const double BesideX = 3500;

    private static readonly PhysicalRect TopRect = new(988, 0, 1864, 280);

    private static PhysicalRect RectFor(string edge) => edge switch
    {
        "Top" => TopRect,
        "Bottom" => new PhysicalRect(988, ScreenH - 280, 1864, 280),
        "Left" => new PhysicalRect(0, 600, 280, 1200),
        _ => new PhysicalRect(ScreenW - 280, 600, 280, 1200),
    };

    /// <summary>A sample <paramref name="past"/> px past the docked edge (negative = on screen), at
    /// <paramref name="along"/> measured along that edge.</summary>
    private static GazePoint At(string edge, double along, double past) => edge switch
    {
        "Top" => new GazePoint(along, -past, 0, true),
        "Bottom" => new GazePoint(along, ScreenH + past, 0, true),
        "Left" => new GazePoint(-past, along, 0, true),
        _ => new GazePoint(ScreenW + past, along, 0, true),
    };

    private sealed class Fake : IToolbarVisibility
    {
        public int Shows;
        public void ShowToolbar() => Shows++;
        public void HideToolbar(bool paused) { }
        public void ForceShow() { }
        public void PositionIndicator(string edge) { }
        public void SetPauseIndicator(bool visible) { }
        public void SetActive(bool active) { }
    }

    private static ToolbarAutoHideController Hidden(
        out Fake vis, string edge = "Top", PhysicalRect? rect = null,
        double depth = 50, double margin = Margin, double sideDepth = SideDepth)
    {
        var sut = new ToolbarAutoHideController(true, edge, ScreenW, ScreenH, rect ?? RectFor(edge),
            5000, 400, depth, sideMarginPx: margin, sideDepthPx: sideDepth);
        vis = new Fake();
        sut.Attach(vis);
        sut.HideForTest(vis);
        return sut;
    }

    /// <summary>One second of samples at 30 ms, all at the same point; true when it summoned.</summary>
    private static bool Look(ToolbarAutoHideController sut, Fake vis, GazePoint point)
    {
        var before = vis.Shows;
        for (var i = 0; i < 34; i++)
            sut.Feed(point, i * 30_000L);
        return vis.Shows > before;
    }

    private static bool Summons(string edge, double along, double past,
        PhysicalRect? rect = null, double depth = 50, double margin = Margin, double sideDepth = SideDepth)
    {
        var sut = Hidden(out var vis, edge, rect, depth, margin, sideDepth);
        return Look(sut, vis, At(edge, along, past));
    }

    // ── inside / beside, on every docked edge ──

    // Span along the edge: Top/Bottom x 688-3152; Left/Right y 300-2100.
    [Theory]
    [InlineData("Top", 2400, 3500)]
    [InlineData("Bottom", 2400, 3500)]
    [InlineData("Left", 1200, 2250)]
    [InlineData("Right", 1200, 2250)]
    public void BesideTheSpan_ARunNeedsTheDeeperLine_InsideItNothingChanges(string edge, double inside, double beside)
    {
        // Mutation: ignore the side depth → beside/-70 summons → RED. Apply it everywhere → inside/-70
        // does not summon → RED.
        Check.WithCustomMessage("inside the span a 70 px look must summon, as before")
            .That(Summons(edge, inside, 70)).IsTrue();
        Check.WithCustomMessage("beside the span a 70 px look must not summon")
            .That(Summons(edge, beside, 70)).IsFalse();
        Check.WithCustomMessage("beside the span a look past the side depth must still summon (whole-edge band)")
            .That(Summons(edge, beside, 101)).IsTrue();
    }

    [Theory]
    [InlineData("Top", 688, 3152)]
    [InlineData("Bottom", 688, 3152)]
    [InlineData("Left", 300, 2100)]
    [InlineData("Right", 300, 2100)]
    public void TheSpan_IsTheRectPlusTheMargin_AtBothEnds_Inclusive(string edge, double low, double high)
    {
        // Mutation: ignore the margin (span = rect) → the two inside rows RED.
        Check.That(Summons(edge, low, 70)).IsTrue();
        Check.That(Summons(edge, high, 70)).IsTrue();
        Check.That(Summons(edge, low - 1, 70)).IsFalse();
        Check.That(Summons(edge, high + 1, 70)).IsFalse();
    }

    [Fact]
    public void TheSideDepth_IsAStrictLine()
    {
        Check.That(Summons("Top", BesideX, 100)).IsFalse();
        Check.That(Summons("Top", BesideX, 100.5)).IsTrue();
    }

    [Fact]
    public void ARunStartedBesideTheSpan_ContinuesLikeAnyOtherRun()
    {
        // The rule decides where a run STARTS. Once started, a sample short of the side depth keeps
        // advancing past the 20 px inner line. Mutation: judge a live run against the side depth →
        // RED.
        var sut = Hidden(out var vis);
        sut.Feed(At("Top", BesideX, 120), 0);
        for (var i = 1; i <= 14; i++)
            sut.Feed(At("Top", BesideX, 30), i * 30_000L);

        Check.That(vis.Shows).IsEqualTo(1);
    }

    [Fact]
    public void AStartIsJudgedAtItsOwnSample()
    {
        // A shallow look that begins beside the span and slides into it starts its run there.
        var sut = Hidden(out var vis);
        sut.Feed(At("Top", BesideX, 70), 0);
        for (var i = 1; i <= 13; i++)
            sut.Feed(At("Top", InsideX, 70), i * 30_000L);
        Check.WithCustomMessage("the run started at the first inside sample (t=30), not at t=0")
            .That(vis.Shows).IsEqualTo(0);
        for (var i = 14; i <= 15; i++)
            sut.Feed(At("Top", InsideX, 70), i * 30_000L);
        Check.That(vis.Shows).IsEqualTo(1);
    }

    [Fact]
    public void ADeeperSummonDepth_IsNeverMadeShallowerBesideTheSpan()
    {
        // The owner's own depth slider goes to 200. Mutation: use the side depth unconditionally
        // beside the span → a 120 px look summons beside but not inside → RED.
        Check.That(Summons("Top", InsideX, 120, depth: 150)).IsFalse();
        Check.That(Summons("Top", BesideX, 120, depth: 150)).IsFalse();
        Check.That(Summons("Top", BesideX, 151, depth: 150)).IsTrue();
    }

    [Theory]
    [InlineData(0, 280)]
    [InlineData(1864, 0)]
    public void AnUnmeasuredToolbarRect_LeavesTodaysRuleEverywhere(double width, double height)
    {
        // Before the first layout pass the rect is 0x0. Reading it as "everything is beside" would
        // make the toolbar harder to reach exactly when its place is unknown. Mutation: drop the
        // empty-rect guard → RED.
        Check.That(Summons("Top", BesideX, 70, rect: new PhysicalRect(0, 0, width, height))).IsTrue();
    }

    [Fact]
    public void UpdateGeometry_MovesTheSpan()
    {
        var sut = Hidden(out var vis);
        sut.UpdateGeometry(ScreenW, ScreenH, new PhysicalRect(3200, 0, 500, 280));

        Check.That(Look(sut, vis, At("Top", BesideX, 70))).IsTrue();
    }

    [Fact]
    public void UpdateSideSummon_AppliesLive_AndUpdateTimingsKeepsIt()
    {
        // Mutation: UpdateSideSummon ignored → the first half REDs; UpdateTimings drops the side
        // values → the second half REDs.
        var sut = Hidden(out var vis, margin: 0, sideDepth: 0);
        sut.UpdateSideSummon(Margin, SideDepth);
        Check.That(Look(sut, vis, At("Top", BesideX, 70))).IsFalse();

        sut.HideForTest(vis);
        sut.UpdateTimings(5000, 400, 50);
        Check.That(Look(sut, vis, At("Top", BesideX, 70))).IsFalse();
    }

    // ── paused: the way out is never made harder (fixup-01) ──

    [Theory]
    [InlineData("Top", 3500)]
    [InlineData("Bottom", 3500)]
    [InlineData("Left", 2250)]
    [InlineData("Right", 2250)]
    public void WhilePaused_TheWholeEdgeKeepsTheSummonDepth(string edge, double beside)
    {
        // The edge summon is a gaze way out of Paused and the pause strip marks the whole edge. A
        // false summon while paused costs nothing; a missed one can strand the owner.
        // Mutation: drop the paused exemption → the paused side look does not summon → RED.
        var active = Hidden(out var activeVis, edge);
        Check.WithCustomMessage("active: a 60 px look beside the toolbar must not summon")
            .That(Look(active, activeVis, At(edge, beside, 60))).IsFalse();

        var paused = Hidden(out var pausedVis, edge);
        paused.SetPaused(true);
        Check.WithCustomMessage("paused: a 60 px look beside the toolbar must summon")
            .That(Look(paused, pausedVis, At(edge, beside, 60))).IsTrue();
    }

    [Fact]
    public void LeavingPause_BringsTheSideRuleBack()
    {
        var sut = Hidden(out var vis);
        sut.SetPaused(true);
        sut.SetPaused(false);

        Check.That(Look(sut, vis, At("Top", BesideX, 60))).IsFalse();
    }

    [Fact]
    public void WhilePaused_ASideRunIsLoggedAtTheSummonDepth_NotAsBesideTheToolbar()
    {
        var sut = Hidden(out _);
        var log = new List<string>();
        sut.AttachDiagnostics(log.Add);
        sut.SetPaused(true);
        for (var i = 0; i < 6; i++)
            sut.Feed(At("Top", BesideX, 60), i * 30_000L);

        var line = log.Single(l => l.StartsWith("summon run started", StringComparison.Ordinal));
        Check.That(line).Contains("margin=50");
        Check.That(line).Not.Contains("beside the toolbar");
    }

    [Fact]
    public void TheCoordinator_MirrorsPauseIntoTheController()
    {
        // The exemption is only as good as this mirror; pinned at the source like the other wiring.
        var source = Regex.Replace(
            SourceScanner.StripComments(File.ReadAllText(Path.Combine(SourceScanner.RepoRoot().FullName,
                "src", "EyeCtrl.App", "Services", "Coordinators", "ToolbarLifecycleCoordinator.cs"))),
            @"\s+", string.Empty);

        Check.That(source.Contains(
            "varpaused=msg.NewState==InteractionState.Paused;_autoHide?.SetPaused(paused);")).IsTrue();
    }

    // ── the log lines ──

    [Fact]
    public void TheRunStartLine_NamesTheSideDepth_AndSaysBesideTheToolbar()
    {
        // The next sitting counts side summons from these lines.
        var sut = Hidden(out _);
        var log = new List<string>();
        sut.AttachDiagnostics(log.Add);
        for (var i = 0; i < 6; i++)
            sut.Feed(At("Top", BesideX, 120), i * 30_000L);

        var line = log.Single(l => l.StartsWith("summon run started", StringComparison.Ordinal));
        Check.That(line).Contains("margin=100", "beside the toolbar");

        var inner = Hidden(out _);
        var innerLog = new List<string>();
        inner.AttachDiagnostics(innerLog.Add);
        for (var i = 0; i < 6; i++)
            inner.Feed(At("Top", InsideX, 120), i * 30_000L);

        var innerLine = innerLog.Single(l => l.StartsWith("summon run started", StringComparison.Ordinal));
        Check.That(innerLine).Contains("margin=50");
        Check.That(innerLine).Not.Contains("beside the toolbar");
    }

    [Fact]
    public void TheRunStartLine_ReportsTheStartSample_NotWhereTheGazeIsNow()
    {
        var sut = Hidden(out _);
        var log = new List<string>();
        sut.AttachDiagnostics(log.Add);
        sut.Feed(At("Top", BesideX, 120), 0);
        for (var i = 1; i < 6; i++)
            sut.Feed(At("Top", InsideX, 60), i * 30_000L);

        var line = log.Single(l => l.StartsWith("summon run started", StringComparison.Ordinal));
        Check.That(line).Contains("margin=100", "beside the toolbar");
    }

    [Fact]
    public void TheMarginBandLine_ReachesDownToTheSideDepth_BesideTheToolbar()
    {
        // A side look that now falls short must not be silent.
        var sut = Hidden(out _);
        var log = new List<string>();
        sut.AttachDiagnostics(log.Add);
        for (var i = 0; i < 6; i++)
            sut.Feed(At("Top", BesideX, 70), i * 30_000L);

        var line = log.Single(l => l.Contains("inside the summon margin band"));
        Check.That(line).Contains("margin=100");
    }

    // ── the production wiring ──

    [Fact]
    public void TheShippedDefaults_AreTheMarginAndDepthThisFileTests()
    {
        var dwell = new DwellSettings();

        Check.That(dwell.ToolbarSummonSideMarginPx).IsEqualTo((int)Margin);
        Check.That(dwell.ToolbarSummonSideDepthPx).IsEqualTo((int)SideDepth);
    }

    [Fact]
    public void TheCoordinator_ForwardsTheSideSettings_OnALiveChange()
    {
        // Mutation: drop the UpdateSideSummon forward, or swap its arguments → RED.
        var sut = Hidden(out var vis, margin: 0, sideDepth: 0);
        var coordinator = new ToolbarLifecycleCoordinator(new ModalInteractionState());
        coordinator.InjectAutoHideForTesting(sut);

        coordinator.UpdateTimings(new DwellSettings { ToolbarSummonSideMarginPx = 700, ToolbarSummonSideDepthPx = 120 });

        // Span x 288-3552 with a 700 margin: 3500 is inside, 3600 is beside and needs 120.
        Check.That(Look(sut, vis, At("Top", BesideX, 70))).IsTrue();
        sut.HideForTest(vis);
        Check.That(Look(sut, vis, At("Top", 3600, 110))).IsFalse();
        sut.HideForTest(vis);
        Check.That(Look(sut, vis, At("Top", 3600, 121))).IsTrue();
    }

    [Fact]
    public void TheSideSettings_AreWiredAtConstruction()
    {
        // SetupToolbarAutoHide needs the live window, so the source is pinned (as for the D5 timings).
        var source = Regex.Replace(
            SourceScanner.StripComments(File.ReadAllText(Path.Combine(SourceScanner.RepoRoot().FullName,
                "src", "EyeCtrl.App", "Services", "Coordinators", "ToolbarLifecycleCoordinator.cs"))),
            @"\s+", string.Empty);

        Check.That(source.Contains("sideMarginPx:Context.Settings.Dwell.ToolbarSummonSideMarginPx,")).IsTrue();
        Check.That(source.Contains("sideDepthPx:Context.Settings.Dwell.ToolbarSummonSideDepthPx);")).IsTrue();
    }
}
