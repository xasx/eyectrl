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
/// fed straight to the real controller; a fake records the seam calls. The synthetic replay (iid and
/// AR(1) noise) lives in <see cref="ToolbarSummonReplayTests"/>.
/// <para>
/// Zones for a LIVE run, along the docked axis: past the inner line (20 px past the edge) it
/// ADVANCES; from the inner line to 30 px on screen it FREEZES; 30 px or more on screen it ENDS.
/// </para>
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

    [Theory]
    [InlineData("Top")]
    [InlineData("Bottom")]
    [InlineData("Left")]
    [InlineData("Right")]
    public void TheClearMargin_IsThirtyPx_OnEveryEdge_JustInsideItOnlyFreezes(string edge)
    {
        // Review F9: pinned on EVERY edge (the right-edge mutant 30 → 300 px was green when only a
        // 400 px return was fed). Values are literals, so a mutated constant cannot move them.
        // Mutation: ClearReturnMarginPx 30 → 10 reddens the "just inside" half; → 60 / 300 the
        // "at the margin" half.
        var keep = Hidden(out var keepVis, edge);
        var n = Run(keep, edge, 0, Hold(100, 3));             // 100 ms of progress
        n = Run(keep, edge, n, -29);                          // 29 px inside: frozen, not ended
        Run(keep, edge, n, Hold(100, 8));                     // 1 uncredited, then 7 credited: 100 + 350 ms
        Check.That(keepVis.ShowCalls).IsEqualTo(1);

        var end = Hidden(out var endVis, edge);
        n = Run(end, edge, 0, Hold(100, 3));
        n = Run(end, edge, n, -30);                           // 30 px inside: clearly back, ended
        Run(end, edge, n, Hold(100, 7));                      // a fresh run: 6 intervals = 300 ms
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

        // out, short of the threshold but past the inner line (still advancing), 10 px inside
        // (frozen), out again, long enough.
        Run(sut, edge, 0, 100, 100, 25, -10, 100, 100, 100, 100, 100, 100, 100, 100, 100, 100);

        Check.That(vis.ShowCalls).IsEqualTo(1);
    }

    [Fact]
    public void AShallowHold_WithoutNoise_NeverStartsARun_SoNothingSummons()
    {
        // WITHOUT noise a hold short of the threshold never starts a run, exactly as today. Real
        // tracker input is NOT noiseless: one sample past -50 starts a run, so at the default depth a
        // shallow hover can now summon (review F2; the measured rates are in the replay and in the
        // comment at ToolbarAutoHideController.AdvanceInsetCapPx: hover -25 held 3 s summons 80.8 %,
        // -10 only 3.2 %, today's rule 0). The noisy pins below hold that behaviour.
        var sut = Hidden(out var vis);
        var cue = vis.CueCalls;

        for (long t = 0; t <= 2_000_000; t += 33_000)
            sut.Feed(At(-45), t);

        Check.That(vis.ShowCalls).IsEqualTo(0);
        Check.That(cue).IsEmpty();
    }

    [Fact]
    public void ANoisyShallowHover_ThatTouchesTheThresholdOnce_NowSummons()
    {
        // The honest counterpart of the pin above: one sample past -50 (the noise touching the
        // threshold) starts a run, and the later samples in the strip past the inner line (-20)
        // advance it. Today's rule summoned none of this. Mutation: restore the old reset rule → RED.
        var sut = Hidden(out var vis);

        Run(sut, "Top", 0, Hold(40, 2));              // y=-40, short of the threshold: no run
        Check.That(vis.CueCalls).IsEmpty();
        var n = Run(sut, "Top", 2 * Step, 55);        // one touch of -55 starts the run
        Run(sut, "Top", n, Hold(40, 12));             // 12 more samples at y=-40: 600 ms, past the inner line

        Check.That(vis.ShowCalls).IsEqualTo(1);
    }

    [Fact]
    public void ANoisyHoverThatNeverTouchesTheThreshold_StillNeverSummons()
    {
        var sut = Hidden(out var vis);

        Run(sut, "Top", 0, Enumerable.Range(0, 60).Select(i => i % 2 == 0 ? 35.0 : 49.0).ToArray());   // -35 / -49, never past -50

        Check.That(vis.ShowCalls).IsEqualTo(0);
    }

    [Fact]
    public void AHoverInTheStripBetweenTheInnerLineAndTheEdge_CompletesNothing()
    {
        // After one touch of the threshold the gaze sits 10 px past the edge: inside the freeze zone
        // (not past the inner line), so nothing advances and the run dies at the freeze cap.
        var sut = Hidden(out var vis);

        var n = Run(sut, "Top", 0, 55);
        Run(sut, "Top", n, Hold(10, 40));

        Check.That(vis.ShowCalls).IsEqualTo(0);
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

    // ── the inner advance line (D5 fixup-01) ──

    [Theory]
    [InlineData("Top")]
    [InlineData("Bottom")]
    [InlineData("Left")]
    [InlineData("Right")]
    public void OnlyASamplePastTheInnerLine_AdvancesARun_OnEveryEdge(string edge)
    {
        // The inner line is 20 px past the edge. A sample exactly ON it freezes (never summons,
        // the run dies at the freeze cap); one px beyond advances. Literal values, so a mutated
        // constant cannot move them. Mutation: line 20 → 10 reddens the first half, → 30 the second.
        var onTheLine = Hidden(out var lineVis, edge);
        var n = Run(onTheLine, edge, 0, Hold(100, 3));
        Run(onTheLine, edge, n, Hold(20, 30));
        Check.WithCustomMessage($"{edge}: samples ON the inner line advanced the run").That(lineVis.ShowCalls).IsEqualTo(0);

        var beyond = Hidden(out var beyondVis, edge);
        n = Run(beyond, edge, 0, Hold(100, 3));
        Run(beyond, edge, n, Hold(21, 30));
        Check.WithCustomMessage($"{edge}: samples past the inner line did not advance the run").That(beyondVis.ShowCalls).IsEqualTo(1);
    }

    [Fact]
    public void TheInnerLine_FollowsTheDepth_WhenTheDepthIsBelowTwenty()
    {
        // The inner line is min(20, depth): it can never lie beyond the depth that starts a run. The
        // setting's floor is 20 px today, but the controller accepts any depth. Depth 10: samples
        // at y=-15 are past the depth AND past the (10 px) inner line, so they advance. Mutation:
        // inner line fixed at 20 → y=-15 only freezes → never summons → RED.
        var sut = Hidden(out var vis, depth: 10);

        Run(sut, "Top", 0, Hold(15, 14));

        Check.That(vis.ShowCalls).IsEqualTo(1);
    }

    // ── the stale run (review F1a) ──

    [Fact]
    public void AStaleRun_KeptAliveByLoneAdvancingSamples_CannotBeCompletedByAShortLook()
    {
        // Review F1a: ONE lone advancing sample between frozen ones used to restart the freeze
        // clock, so a stream alternating "past the inner line" / "the first 30 px" kept a run alive
        // for 20 s and a short look then completed it. A lone sample credits nothing (its
        // neighbours are frozen), so it must not restart the clock; the run dies at the cap and the
        // short look starts from zero. ONE assertion, on the summon itself.
        // Mutation: restart the freeze clock on ANY advancing sample → RED.
        var sut = Hidden(out var vis);

        var n = Run(sut, "Top", 0, Hold(100, 7));                                            // 300 ms of progress
        n = Run(sut, "Top", n, Enumerable.Range(0, 400).Select(i => i % 2 == 0 ? -15.0 : 25.0).ToArray());   // 20 s alternating
        Run(sut, "Top", n, Hold(25, 4));                                                     // a 150 ms look past the line

        Check.That(vis.ShowCalls).IsEqualTo(0);
    }

    [Fact]
    public void AStaleRun_TakesTheCueDownWhenItEnds()
    {
        var sut = Hidden(out var vis);

        var n = Run(sut, "Top", 0, Hold(100, 7));
        Run(sut, "Top", n, Enumerable.Range(0, 40).Select(i => i % 2 == 0 ? -15.0 : 25.0).ToArray());

        Check.That(vis.CueHides).IsGreaterOrEqualThan(1);
    }

    // ── the cue heartbeat (review F5) ──

    [Fact]
    public void ALiveRunThatGainsNothingForAWhile_StillRefreshesItsCue_SoTheWatchdogDoesNotHideIt()
    {
        // The cue window hides itself 600 ms after its last update. A run can legitimately go
        // several hundred ms without a step change (frozen stretches, a long dwell with small
        // steps), so the controller re-sends the cue at least every 200 ms while the run lives.
        // Cycle: 2 advancing samples (one credited interval), 4 frozen: a stall of ~250 ms, under
        // the freeze cap. Dwell 1500 ms makes a step 60 ms of progress, i.e. a step change only every
        // ~1.2 cycles. Mutation: drop the refresh → gaps of 400+ ms between cue calls → RED.
        var sut = Hidden(out var vis);
        sut.UpdateTimings(5000, 1500, 50);

        var t = 0L;
        foreach (var v in Hold(100, 4))                       // 150 ms of progress: the cue is up
        {
            vis.Now = t;
            sut.Feed(Past("Top", v), t);
            t += Step;
        }
        for (var cycle = 0; cycle < 8; cycle++)
        foreach (var v in new double[] { 25, 25, -15, -15, -15, -15 })
        {
            vis.Now = t;
            sut.Feed(Past("Top", v), t);
            t += Step;
        }

        Check.WithCustomMessage("the run died; the test needs a live run").That(vis.CueHides).IsEqualTo(0);
        Check.That(vis.CueTimes.Count > 3).IsTrue();
        var maxGap = vis.CueTimes.Zip(vis.CueTimes.Skip(1), (a, b) => b - a).Max();
        Check.WithCustomMessage($"the cue went {maxGap / 1000} ms without an update; the window's watchdog is 600 ms")
            .That(maxGap <= 300_000).IsTrue();
    }

    // ── the margin-band log line (review F3) ──

    [Fact]
    public void TheMarginBandLine_IsNotLoggedInsideALiveRun_ButStillLoggedForAShallowHover()
    {
        // A live run's gaze sits in the band all the time now, and its summon is a success: the
        // "short of the summon threshold" line (the ticket's shallow-hold metric) must not count it.
        // Mutation: drop the live-run gate on the entry line → RED on the first half.
        var sut = Hidden(out var vis);
        var log = new List<string>();
        sut.AttachDiagnostics(log.Add);

        var n = Run(sut, "Top", 0, 100, 100);                  // a run starts
        Run(sut, "Top", n, Hold(40, 12));                      // 600 ms in the band: the run summons
        Check.That(vis.ShowCalls).IsEqualTo(1);
        Check.That(log.Count(l => l.Contains("inside the summon margin band"))).IsEqualTo(0);

        var shallow = Hidden(out _);
        var shallowLog = new List<string>();
        shallow.AttachDiagnostics(shallowLog.Add);
        Run(shallow, "Top", 0, Hold(40, 12));                  // a hold in the band, no run
        Check.That(shallowLog.Count(l => l.Contains("inside the summon margin band"))).IsEqualTo(1);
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
        public List<long> CueTimes { get; } = new();
        public long Now;

        public void ShowToolbar() => ShowCalls++;
        public void HideToolbar(bool paused) => HideCalls++;
        public void ForceShow() { }
        public void PositionIndicator(string edge) { }
        public void SetPauseIndicator(bool visible) { }
        public void SetActive(bool active) { }
        public void SetSummonCue(double progress) { CueCalls.Add(progress); CueTimes.Add(Now); }
        public void HideSummonCue() => CueHides++;
    }
}
