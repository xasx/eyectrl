namespace EyeCtrl.App.Tests.Services;

using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using EyeCtrl.App.Services;
using EyeCtrl.Core.Models;
using NFluent;

/// <summary>
/// D5 (toolbar summon): a started summon run is not reset by wobble, the three summon/hide
/// timings are settable, and a live run drives the filling edge cue.
///
/// <para>
/// Screen 1920x1080, docked Top, summon depth 50 px, dwell 400 ms (today's literals). Samples are
/// fed straight to the real controller; a fake records the seam calls. The headless replay over the
/// owner's logged runs lives in <see cref="ToolbarSummonReplayTests"/>.
/// </para>
/// </summary>
public class ToolbarSummonWobbleTests
{
    private const double ScreenW = 1920;
    private const double ScreenH = 1080;
    private static readonly PhysicalRect ToolbarRect = new(810, 0, 300, 50);

    private static ToolbarAutoHideController New(string edge = "Top", int hideMs = 5000, int summonMs = 400, double depth = 50)
        => new(true, edge, ScreenW, ScreenH, ToolbarRect, hideMs, summonMs, depth);

    private static GazePoint At(double y) => new(960, y, 0, true);

    private static ToolbarAutoHideController Hidden(out Fake vis, string edge = "Top", int summonMs = 400, double depth = 50)
    {
        var sut = New(edge, summonMs: summonMs, depth: depth);
        vis = new Fake();
        sut.Attach(vis);
        sut.HideForTest(vis);
        return sut;
    }

    /// <summary>A sample on the docked edge's axis: <paramref name="past"/> px past the edge (negative = on screen).</summary>
    private static GazePoint Past(string edge, double past) => edge switch
    {
        "Top" => new GazePoint(960, -past, 0, true),
        "Bottom" => new GazePoint(960, ScreenH + past, 0, true),
        "Left" => new GazePoint(-past, 540, 0, true),
        _ => new GazePoint(ScreenW + past, 540, 0, true),
    };

    // ── (b) wobble ──

    [Fact]
    public void AWobbleAcrossTheThreshold_InsideAStartedRun_KeepsItsProgress()
    {
        // Mutation: restore the old "any sample short of the threshold resets" rule → the run is
        // thrown away at 100 ms, restarts at 300 ms and cannot finish by 401 ms → RED.
        var sut = Hidden(out var vis);

        sut.Feed(At(-100), 0);          // run starts
        sut.Feed(At(-40), 100_000);     // wobble: back across the threshold, still off-screen
        sut.Feed(At(10), 200_000);      // wobble: onto the first pixels of the screen
        sut.Feed(At(-60), 300_000);
        Check.That(vis.ShowCalls).IsEqualTo(0);
        sut.Feed(At(-60), 401_000);     // 401 ms after the START, not after the last dip

        Check.That(vis.ShowCalls).IsEqualTo(1);
    }

    [Fact]
    public void ADipToJustInsideTheClearMargin_StillKeepsTheRun_AndTheMarginItselfEndsIt()
    {
        // Mutation: ClearReturnMarginPx 30 → 10 reddens the first half; → 60 the second.
        var keep = Hidden(out var keepVis);
        keep.Feed(At(-100), 0);
        keep.Feed(At(ToolbarAutoHideController.ClearReturnMarginPx - 1), 200_000);
        keep.Feed(At(-100), 401_000);
        Check.That(keepVis.ShowCalls).IsEqualTo(1);

        var end = Hidden(out var endVis);
        end.Feed(At(-100), 0);
        end.Feed(At(ToolbarAutoHideController.ClearReturnMarginPx), 200_000);  // clearly back
        end.Feed(At(-100), 300_000);                                           // a NEW run starts here
        end.Feed(At(-100), 401_000);                                           // only 101 ms old
        Check.That(endVis.ShowCalls).IsEqualTo(0);
    }

    [Theory]
    [InlineData("Top")]
    [InlineData("Bottom")]
    [InlineData("Left")]
    [InlineData("Right")]
    public void AClearReturnToScreen_EndsTheRun_OnEveryEdge(string edge)
    {
        // Mutation: drop the clearly-back test (a run that never ends) → the 401 ms sample fires
        // the summon from the run that began at 0 → RED, per edge.
        var sut = Hidden(out var vis, edge);

        sut.Feed(Past(edge, 100), 0);
        sut.Feed(Past(edge, 100), 100_000);
        sut.Feed(Past(edge, -400), 200_000);   // 400 px onto the screen: a real look away
        sut.Feed(Past(edge, 100), 300_000);    // a fresh run starts
        sut.Feed(Past(edge, 100), 401_000);

        Check.That(vis.ShowCalls).IsEqualTo(0);
    }

    [Theory]
    [InlineData("Top")]
    [InlineData("Bottom")]
    [InlineData("Left")]
    [InlineData("Right")]
    public void AWobbleKeepsTheRun_OnEveryEdge(string edge)
    {
        var sut = Hidden(out var vis, edge);

        sut.Feed(Past(edge, 100), 0);
        sut.Feed(Past(edge, 20), 100_000);     // short of the threshold, off-screen
        sut.Feed(Past(edge, -10), 200_000);    // 10 px on screen
        sut.Feed(Past(edge, 100), 401_000);

        Check.That(vis.ShowCalls).IsEqualTo(1);
    }

    [Fact]
    public void AShallowHold_NeverStartsARun_SoNothingSummons()
    {
        // The wobble rule must not loosen the START: a hold short of the threshold stays a
        // shallow hold, exactly as today (depth is what the new setting changes).
        var sut = Hidden(out var vis);
        var cue = vis.CueCalls;

        for (long t = 0; t <= 2_000_000; t += 33_000)
            sut.Feed(At(-45), t);

        Check.That(vis.ShowCalls).IsEqualTo(0);
        Check.That(cue).IsEmpty();
    }

    [Fact]
    public void ABlinkInsideARun_DoesNotEndIt_AndALongGapStillDoes()
    {
        var sut = Hidden(out var vis);
        sut.Feed(At(-100), 0);
        sut.Feed(new GazePoint(0, 0, 0, false), 100_000);
        sut.Feed(At(-100), 200_000);
        sut.Feed(At(-100), 401_000);
        Check.That(vis.ShowCalls).IsEqualTo(1);

        // The existing gap rule is untouched: a 500 ms silence kills the run.
        var gap = Hidden(out var gapVis);
        gap.Feed(At(-100), 0);
        gap.Feed(At(-100), 500_000);   // 500 ms after the last valid sample: the old run is dead
        Check.That(gapVis.ShowCalls).IsEqualTo(0);
    }

    [Fact]
    public void WhilePaused_AWobblingRunStillSummons_ExactlyAsBefore()
    {
        // The summon behaviour while paused stays as today (owner decision 26.09): the same
        // controller path, no pause gate. The wobble rule rides the same path.
        var sut = Hidden(out var vis);
        sut.SetPaused(true);

        sut.Feed(At(-100), 0);
        sut.Feed(At(-30), 150_000);
        sut.Feed(At(-100), 401_000);

        Check.That(vis.ShowCalls).IsEqualTo(1);
    }

    // ── (c) the three timings ──

    [Fact]
    public void UpdateTimings_AppliesTheSummonDwell()
    {
        // Mutation: ignore the new dwell (read the constructor's) → fires at 401 ms → RED.
        var sut = Hidden(out var vis);
        sut.UpdateTimings(5000, 800, 50);

        sut.Feed(At(-100), 0);
        sut.Feed(At(-100), 200_000);
        sut.Feed(At(-100), 401_000);
        Check.That(vis.ShowCalls).IsEqualTo(0);
        sut.Feed(At(-100), 601_000);
        sut.Feed(At(-100), 801_000);
        Check.That(vis.ShowCalls).IsEqualTo(1);
    }

    [Fact]
    public void UpdateTimings_AppliesTheSummonDepth()
    {
        var sut = Hidden(out var vis);
        sut.UpdateTimings(5000, 400, 30);

        // -40 is short of today's 50 px but past a 30 px depth.
        sut.Feed(At(-40), 0);
        sut.Feed(At(-40), 200_000);
        sut.Feed(At(-40), 401_000);
        Check.That(vis.ShowCalls).IsEqualTo(1);
    }

    [Fact]
    public void UpdateTimings_AppliesTheHideDelay()
    {
        var sut = New();
        var vis = new Fake();
        sut.Attach(vis);
        sut.UpdateTimings(8000, 400, 50);

        for (long t = 0; t <= 5_100_000; t += 100_000)
            sut.Feed(At(500), t);
        Check.That(vis.HideCalls).IsEqualTo(0);
        for (long t = 5_200_000; t <= 8_100_000; t += 100_000)
            sut.Feed(At(500), t);
        Check.That(vis.HideCalls).IsEqualTo(1);
    }

    // ── (c) the wiring, pinned at the source ──
    //
    // SetupToolbarAutoHide needs the live window and geometry, so no headless test reaches it (the
    // same reason ProbeGateWiring_IsPinnedAtTheSource exists). Comment-stripped, whitespace-collapsed
    // source, the same discipline.

    private static string Source(params string[] path) =>
        Regex.Replace(
            SourceScanner.StripComments(File.ReadAllText(Path.Combine(
                new[] { SourceScanner.RepoRoot().FullName, "src", "EyeCtrl.App" }.Concat(path).ToArray()))),
            @"\s+", string.Empty);

    [Fact]
    public void TheThreeTimings_AreWiredFromSettings_NotLiterals()
    {
        // Mutation: put a literal back (hideDelayMs: 5000 / summonDelayMs: 400 / offScreenMarginPx: 50)
        // → RED.
        var source = Source("Services", "Coordinators", "ToolbarLifecycleCoordinator.cs");

        Check.That(source.Contains("hideDelayMs:Context.Settings.Dwell.ToolbarAutoHideMs,")).IsTrue();
        Check.That(source.Contains("summonDelayMs:Context.Settings.Dwell.ToolbarSummonDwellMs,")).IsTrue();
        Check.That(source.Contains("offScreenMarginPx:Context.Settings.Dwell.ToolbarSummonDepthPx,")).IsTrue();
    }

    [Fact]
    public void TheTimings_AreAppliedLive_WhenSettingsChange()
    {
        // Mutation: drop the UpdateTimings call from OnSettingsChanged → RED.
        var source = Source("Services", "Coordinators", "SettingsUiCoordinator.cs");

        Check.That(source.Contains("_toolbar.UpdateTimings(s.Dwell);")).IsTrue();
    }

    [Fact]
    public void TheCoordinator_ForwardsAllThreeTimings_ToTheController()
    {
        // Mutation: swap two arguments / drop one in the coordinator's forward → RED.
        var source = Source("Services", "Coordinators", "ToolbarLifecycleCoordinator.cs");

        Check.That(source.Contains(
            "_autoHide?.UpdateTimings(dwell.ToolbarAutoHideMs,dwell.ToolbarSummonDwellMs,dwell.ToolbarSummonDepthPx);")).IsTrue();
    }

    // ── (a) the cue ──

    [Fact]
    public void TheCue_ShowsOnceTheRunIs100msOld_AndFillsWithProgress()
    {
        // Mutation: never call SetSummonCue → RED; report a constant → the monotone check REDs.
        var sut = Hidden(out var vis);

        sut.Feed(At(-100), 0);
        sut.Feed(At(-100), 50_000);
        Check.WithCustomMessage("a run younger than 100 ms must not flash the cue").That(vis.CueCalls).IsEmpty();

        sut.Feed(At(-100), 100_000);
        sut.Feed(At(-100), 200_000);
        sut.Feed(At(-100), 300_000);

        Check.That(vis.CueCalls).Not.IsEmpty();
        Check.That(vis.CueCalls.First()).IsCloseTo(0.25, 0.05);
        Check.That(vis.CueCalls.Last()).IsCloseTo(0.75, 0.05);
        Check.That(vis.CueCalls.Zip(vis.CueCalls.Skip(1), (a, b) => b >= a).All(x => x)).IsTrue();
        Check.That(vis.CueHides).IsEqualTo(0);
    }

    [Fact]
    public void TheCue_FollowsTheDwellSetting()
    {
        var sut = Hidden(out var vis);
        sut.UpdateTimings(5000, 800, 50);
        sut.Feed(At(-100), 0);
        sut.Feed(At(-100), 400_000);

        // Half-way through an 800 ms dwell.
        Check.That(vis.CueCalls.Last()).IsCloseTo(0.5, 0.05);
    }

    [Fact]
    public void TheCue_HidesWhenTheRunIsGivenUp()
    {
        // Mutation: skip HideSummonCue on the clear-return reset → RED.
        var sut = Hidden(out var vis);
        sut.Feed(At(-100), 0);
        sut.Feed(At(-100), 200_000);
        Check.That(vis.CueCalls).Not.IsEmpty();

        sut.Feed(At(400), 300_000);

        Check.That(vis.CueHides).IsEqualTo(1);
    }

    [Fact]
    public void TheCue_StaysUpThroughAWobble()
    {
        var sut = Hidden(out var vis);
        sut.Feed(At(-100), 0);
        sut.Feed(At(-100), 150_000);
        sut.Feed(At(-30), 200_000);
        sut.Feed(At(5), 250_000);

        Check.That(vis.CueHides).IsEqualTo(0);
    }

    [Fact]
    public void TheCue_HidesWhenTheBarAppears()
    {
        // Mutation: skip the hide on the fire path → RED.
        var sut = Hidden(out var vis);
        sut.Feed(At(-100), 0);
        sut.Feed(At(-100), 200_000);
        sut.Feed(At(-100), 401_000);

        Check.That(vis.ShowCalls).IsEqualTo(1);
        Check.That(vis.CueHides).IsEqualTo(1);
    }

    [Fact]
    public void TheCue_HidesWhenTheRunIsEndedFromOutside()
    {
        // The UI-thread resets (suspend, force-show, disable) clear the run; the cue must go too.
        foreach (var reset in new Action<ToolbarAutoHideController>[]
                 {
                     c => c.SetSuspended(true),
                     c => c.ResetToVisible(),
                     c => c.ResetToHidden(),
                     c => c.UpdateEnabled(false),
                     c => c.SetGuideHiddenHold(true),
                 })
        {
            var sut = Hidden(out var vis);
            sut.Feed(At(-100), 0);
            sut.Feed(At(-100), 200_000);
            Check.That(vis.CueCalls).Not.IsEmpty();

            reset(sut);

            Check.That(vis.CueHides).IsEqualTo(1);
        }
    }

    [Fact]
    public void TheCue_HidesWhenTheGazeWentAway_BeyondTheGapCap()
    {
        var sut = Hidden(out var vis);
        sut.Feed(At(-100), 0);
        sut.Feed(At(-100), 200_000);
        Check.That(vis.CueCalls).Not.IsEmpty();

        // 500 ms of silence, then a sample short of the threshold: the old run is dead.
        sut.Feed(At(-20), 700_000);

        Check.That(vis.CueHides).IsEqualTo(1);
    }

    private sealed class Fake : IToolbarVisibility
    {
        public int ShowCalls;
        public int HideCalls;
        public int CueHides;
        public List<double> CueCalls { get; } = new();

        public void ShowToolbar() => ShowCalls++;
        public void HideToolbar(bool paused) => HideCalls++;
        public void ForceShow() { }
        public void PositionIndicator(string edge) { }
        public void SetPauseIndicator(bool visible) { }
        public void SetActive(bool active) { }
        public void SetSummonCue(double progress) => CueCalls.Add(progress);
        public void HideSummonCue() => CueHides++;
    }
}
