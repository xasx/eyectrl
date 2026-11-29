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

    private const long Step = 50_000;   // 50 ms between samples

    /// <summary>Feeds <paramref name="past"/> (px past the docked edge, negative = on screen) one sample per 50 ms from <paramref name="from"/>; returns the next free timestamp.</summary>
    private static long Run(ToolbarAutoHideController sut, string edge, long from, params double[] past)
    {
        foreach (var v in past)
        {
            sut.Feed(Past(edge, v), from);
            from += Step;
        }
        return from;
    }

    /// <summary><paramref name="value"/> repeated <paramref name="count"/> times.</summary>
    private static double[] Hold(double value, int count) => Enumerable.Repeat(value, count).ToArray();

    [Fact]
    public void AWobbleAcrossTheThreshold_InsideAStartedRun_KeepsItsProgress()
    {
        // Mutation: restore the old "any sample short of the threshold resets" rule → the run is
        // thrown away at the -40 sample and the 11 samples cannot finish a fresh one → RED.
        var sut = Hidden(out var vis);

        // 100 px past, 100 px past, then a wobble back across the threshold (still off-screen),
        // then out again. Every interval is off-screen, so each 50 ms is credited: 350 ms after
        // the 8th sample, 400 ms on the 9th.
        Run(sut, "Top", 0, 100, 100, 40, 40, 60, 100, 100, 100);
        Check.That(vis.ShowCalls).IsEqualTo(0);
        Run(sut, "Top", 8 * Step, 100);
        Check.That(vis.ShowCalls).IsEqualTo(1);
    }

    [Fact]
    public void ADipOntoTheScreen_FreezesTheRun_ItsProgressSurvivesButDoesNotGrow()
    {
        // Mutation: let on-screen samples advance the run (progress += dt for every kept sample)
        // → fires 100 ms early → RED; reset the run on the dip (old rule) → never fires → RED.
        var sut = Hidden(out var vis);

        // 5 samples off-screen: 4 intervals = 200 ms. Two samples in the 0-30 px margin: frozen.
        var next = Run(sut, "Top", 0, Hold(100, 5));
        next = Run(sut, "Top", next, -10, -10);
        // Back out: the first out-sample follows a frozen one, so its interval is not credited;
        // the next four are (200 ms) -> 400 ms exactly on the fourth.
        next = Run(sut, "Top", next, 100, 100, 100, 100);   // 150 ms credited: 350
        Check.That(vis.ShowCalls).IsEqualTo(0);
        Run(sut, "Top", next, 100);
        Check.That(vis.ShowCalls).IsEqualTo(1);
    }

    [Fact]
    public void ALookAtTheTopRows_NeverCompletesASummon_AndTheRunDiesAfterTheFreezeCap()
    {
        // The Midas-touch guard: after a dip past the edge the owner reads the top row (tabs,
        // title bars). Mutation: advance on on-screen samples, or drop the freeze cap → the
        // toolbar slides over the tabs (or a stale run completes later) → RED.
        foreach (var edge in new[] { "Top", "Bottom", "Left", "Right" })
        {
            var sut = Hidden(out var vis, edge);
            var next = Run(sut, edge, 0, Hold(100, 4));       // 150 ms of progress
            next = Run(sut, edge, next, Hold(-10, 40));       // 2 s looking 10 px inside the edge
            Check.WithCustomMessage($"{edge}: a look at the edge row completed a summon").That(vis.ShowCalls).IsEqualTo(0);
            Check.WithCustomMessage($"{edge}: the cue must come down when the frozen run ends").That(vis.CueHides).IsGreaterOrEqualThan(1);

            // The run is dead, not merely paused: a glance out afterwards starts from zero.
            Run(sut, edge, next, Hold(100, 4));
            Check.WithCustomMessage($"{edge}: a stale frozen run was completed by a later glance").That(vis.ShowCalls).IsEqualTo(0);
        }
    }

    [Fact]
    public void EachDip_IsMeasuredFromItsOwnStart_NotFromTheFirstOne()
    {
        // A long dwell leaves room for two brief dips more than the freeze cap apart; the second
        // must not inherit the first one's clock. Mutation: never reset the freeze clock → the
        // second dip looks 600+ ms old and ends the run → RED.
        var sut = Hidden(out var vis);
        sut.UpdateTimings(5000, 1500, 50);

        var n = Run(sut, "Top", 0, Hold(100, 3));
        n = Run(sut, "Top", n, -10, -10);                 // dip 1
        n = Run(sut, "Top", n, Hold(100, 14));            // 700 ms out
        n = Run(sut, "Top", n, -10, -10);                 // dip 2, > 400 ms after dip 1
        Run(sut, "Top", n, Hold(100, 3));

        Check.That(vis.CueHides).IsEqualTo(0);            // the run was never ended
        Check.That(vis.ShowCalls).IsEqualTo(0);
    }

    [Fact]
    public void TheClearMargin_EndsTheRun_AndJustInsideItOnlyFreezesIt()
    {
        // Mutation: ClearReturnMarginPx 30 → 10 reddens the "just inside" half; → 60 the "at the
        // margin" half.
        var keep = Hidden(out var keepVis);
        var n = Run(keep, "Top", 0, Hold(100, 3));            // 100 ms of progress
        n = Run(keep, "Top", n, -29);   // 29 px inside: frozen, not ended (a literal, so a mutated constant cannot move it)
        Run(keep, "Top", n, Hold(100, 8));                    // 1 uncredited, then 7 credited: 100 + 350 ms
        Check.That(keepVis.ShowCalls).IsEqualTo(1);

        var end = Hidden(out var endVis);
        n = Run(end, "Top", 0, Hold(100, 3));
        n = Run(end, "Top", n, -30);   // 30 px inside: clearly back, ended
        Run(end, "Top", n, Hold(100, 7));                     // a fresh run: 6 intervals = 300 ms
        Check.That(endVis.ShowCalls).IsEqualTo(0);
    }

    [Theory]
    [InlineData("Top")]
    [InlineData("Bottom")]
    [InlineData("Left")]
    [InlineData("Right")]
    public void AClearReturnToScreen_EndsTheRun_OnEveryEdge(string edge)
    {
        // Mutation: drop the clearly-back test (the run is only frozen and then capped) → the
        // later samples complete the first run's progress → RED, per edge.
        var sut = Hidden(out var vis, edge);

        var n = Run(sut, edge, 0, Hold(100, 4));              // 150 ms of progress
        n = Run(sut, edge, n, -400);                          // 400 px onto the screen: a real look away
        Run(sut, edge, n, Hold(100, 8));                      // a fresh run: 7 intervals = 350 ms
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

        // out, short of the threshold (off-screen), 10 px inside (frozen), out again, long enough.
        Run(sut, edge, 0, 100, 100, 20, -10, 100, 100, 100, 100, 100, 100, 100, 100, 100, 100);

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

        Run(sut, "Top", 0, 100, 100, 30, 100, 100, 100, 100, 100, 100, 100, 100);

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
