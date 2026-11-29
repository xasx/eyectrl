namespace EyeCtrl.App.Tests.Services;

using System.Linq;
using EyeCtrl.App.Services;
using EyeCtrl.Core.Models;
using NFluent;
using Xunit;

/// <summary>
/// D5's replay (ticket "Done when"): the REAL controller (the shipped FREEZE rule) against
/// synthetic summon attempts, side by side with two reference models:
/// <list type="bullet">
/// <item><b>today</b> — a run starts past the threshold and resets on the first sample short of it;</item>
/// <item><b>wall-clock</b> — the first variant tried: a started run ends only 30 px clearly back on
/// screen and completes 400 ms after its START, whatever the gaze did in between.</item>
/// </list>
///
/// <para>
/// Why synthetic: the owner's logs (<c>eyectrl-20261112</c> … <c>-21</c>, 12.-21.11) hold ONE line per
/// run start and per reset, with the raw y of the reset sample — not the gaze stream — so the
/// attempts cannot be replayed sample by sample. What the logs do give is the shape to calibrate
/// against: 93 logged resets, 86 of them with the reset sample still off-screen (80) or within 13 px
/// of the edge (6) — the gaze hovering AT the threshold — and 7 a real look away (43 px or more on
/// screen, up to 1617). The model is therefore a gaze that rests at a mean depth with tracker noise,
/// 33 Hz (the log's 30 ms cadence), for a one-second attempt.
/// </para>
/// </summary>
public class ToolbarSummonReplayTests
{
    private const double Sigma = 15;          // px of tracker noise at the screen edge
    private const long StepUs = 30_000;       // ~33 Hz, the cadence of the owner's log lines
    private const int Attempts = 2000;
    private const int AttemptSamples = 34;    // ~1 s

    private readonly ITestOutputHelper _output;
    public ToolbarSummonReplayTests(ITestOutputHelper output) => _output = output;

    private static double Gauss(Random rng)
    {
        var u1 = 1.0 - rng.NextDouble();
        var u2 = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    /// <summary>Today's rule, restated: start past -50, reset on any sample short of it.</summary>
    private static bool ReachedToday(IReadOnlyList<double> ys)
    {
        long? run = null;
        for (var i = 0; i < ys.Count; i++)
        {
            long t = i * StepUs;
            if (ys[i] < -50)
            {
                run ??= t;
                if (t - run.Value >= 400_000) return true;
            }
            else run = null;
        }
        return false;
    }

    /// <summary>The first variant: ends only at y &gt;= 30, completes 400 ms after the START.</summary>
    private static bool ReachedWallClock(IReadOnlyList<double> ys)
    {
        long? run = null;
        for (var i = 0; i < ys.Count; i++)
        {
            long t = i * StepUs;
            if (ys[i] < -50) run ??= t;
            else if (run is not null && ys[i] >= ToolbarAutoHideController.ClearReturnMarginPx) run = null;
            if (run is not null && t - run.Value >= 400_000) return true;
        }
        return false;
    }

    private static bool ReachedFreeze(IReadOnlyList<double> ys)
    {
        var sut = new ToolbarAutoHideController(true, "Top", 1920, 1080, new PhysicalRect(810, 0, 300, 50), 5000, 400, 50);
        var vis = new Probe();
        sut.Attach(vis);
        sut.HideForTest(vis);
        for (var i = 0; i < ys.Count; i++)
        {
            sut.Feed(new GazePoint(960, ys[i], 0, true), i * StepUs);
            if (vis.Shows > 0) return true;
        }
        return false;
    }

    private static List<double> Rest(Random rng, double mean) =>
        Enumerable.Range(0, AttemptSamples).Select(_ => mean + Sigma * Gauss(rng)).ToList();

    private (double Today, double WallClock, double Freeze) Rates(Func<Random, List<double>> attempt, int seed)
    {
        var rng = new Random(seed);
        int today = 0, wall = 0, freeze = 0;
        for (var a = 0; a < Attempts; a++)
        {
            var ys = attempt(rng);
            if (ReachedToday(ys)) today++;
            if (ReachedWallClock(ys)) wall++;
            if (ReachedFreeze(ys)) freeze++;
        }
        return (100.0 * today / Attempts, 100.0 * wall / Attempts, 100.0 * freeze / Attempts);
    }

    [Theory]
    [InlineData(-35)]
    [InlineData(-45)]
    [InlineData(-55)]
    [InlineData(-70)]
    [InlineData(-100)]
    public void ARestingGaze_NeverReachesLess_ThanToday(double meanY)
    {
        var r = Rates(rng => Rest(rng, meanY), 20261129);
        _output.WriteLine($"rest at y={meanY}: today {r.Today:F1} %  wall-clock {r.WallClock:F1} %  freeze {r.Freeze:F1} %");

        Check.That(r.Freeze).IsGreaterOrEqualThan(r.Today);
    }

    [Theory]
    [InlineData(-45)]
    [InlineData(-55)]
    [InlineData(-70)]
    public void AtTheThreshold_TheShippedRuleReachesAtLeast95Percent_WhereTodayReachesAFraction(double meanY)
    {
        // The owner's looks cluster here: median logged run start y=-90, resets pinned at -50..-36.
        var r = Rates(rng => Rest(rng, meanY), 7);
        _output.WriteLine($"headline y={meanY}: today {r.Today:F1} %  wall-clock {r.WallClock:F1} %  freeze {r.Freeze:F1} %");

        Check.That(r.Freeze).IsGreaterOrEqualThan(95.0);
        Check.That(r.Freeze).IsStrictlyGreaterThan(r.Today);
    }

    [Fact]
    public void ADeliberateGlanceAway_SummonsNothing_UnderAnyRule()
    {
        // 150 ms past the threshold, then a saccade to the middle of the screen: the wobble rule
        // must not turn a look AWAY into a summon.
        var r = Rates(rng => Enumerable.Range(0, AttemptSamples)
            .Select(i => i < 5 ? -70 + Sigma * Gauss(rng) : 300 + Sigma * Gauss(rng)).ToList(), 11);
        _output.WriteLine($"glance away: today {r.Today:F1} %  wall-clock {r.WallClock:F1} %  freeze {r.Freeze:F1} %");

        Check.That(r.Today).IsEqualTo(0.0);
        Check.That(r.WallClock).IsEqualTo(0.0);
        Check.That(r.Freeze).IsEqualTo(0.0);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(20)]
    public void ALookAtTheTopRowsAfterADip_CompletesNoSummon_UnderTheShippedRule(double rowY)
    {
        // The Midas-touch case: 150 ms past the threshold, then a deliberate look at the top rows
        // of the screen (tabs, title bars: +10 / +20 px). The wall-clock variant summons in a large
        // share of these; the freeze rule's progress stops at the dip and the run ends after the
        // freeze cap, so it summons only when noise throws stray samples back off-screen. Measured
        // below, asserted to stay under 5 %.
        var r = Rates(rng => Enumerable.Range(0, AttemptSamples)
            .Select(i => i < 5 ? -70 + Sigma * Gauss(rng) : rowY + Sigma * Gauss(rng)).ToList(), 13);
        _output.WriteLine($"look at y=+{rowY}: today {r.Today:F1} %  wall-clock {r.WallClock:F1} %  freeze {r.Freeze:F1} %");

        Check.That(r.Today).IsEqualTo(0.0);
        Check.That(r.Freeze < 5.0).IsTrue();
    }

    private sealed class Probe : IToolbarVisibility
    {
        public int Shows;
        public void ShowToolbar() => Shows++;
        public void HideToolbar(bool paused) { }
        public void ForceShow() { }
        public void PositionIndicator(string edge) { }
        public void SetPauseIndicator(bool visible) { }
        public void SetActive(bool active) { }
    }
}
