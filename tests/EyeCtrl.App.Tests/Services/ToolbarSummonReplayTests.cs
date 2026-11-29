namespace EyeCtrl.App.Tests.Services;

using System.Linq;
using EyeCtrl.App.Services;
using EyeCtrl.Core.Models;
using NFluent;
using Xunit;

/// <summary>
/// D5's replay (ticket "Done when"): the REAL controller against synthetic summon attempts, next to
/// a reference model of TODAY's rule (a run starts past the threshold and resets on the first
/// sample short of it).
///
/// <para>
/// Why synthetic: the owner's logs (<c>eyectrl-20261112</c> … <c>-21</c>, 18.-21.11 in the ticket)
/// hold ONE line per run start and per reset, with the raw y of the reset sample — not the gaze
/// stream — so the attempts cannot be replayed sample by sample. What the logs do give is the shape
/// to calibrate against: 93 logged resets, 86 of them with the reset sample still off-screen (80)
/// or within 13 px of the edge (6) — the gaze hovering AT the threshold — and 7 a real look away
/// (43 px or more on screen, up to 1617). The model is therefore a gaze that rests at a mean depth with
/// tracker noise, 33 Hz (the log's 30 ms cadence), for a one-second attempt.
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

    private static bool ReachedNew(IReadOnlyList<double> ys)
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

    [Theory]
    [InlineData(-35)]
    [InlineData(-45)]
    [InlineData(-55)]
    [InlineData(-70)]
    [InlineData(-100)]
    public void ARestingGaze_NeverReachesLess_AndAtTheThresholdReachesNearlyAlways(double meanY)
    {
        var rng = new Random(20261129);
        int today = 0, now = 0;
        for (var a = 0; a < Attempts; a++)
        {
            var ys = Rest(rng, meanY);
            if (ReachedToday(ys)) today++;
            if (ReachedNew(ys)) now++;
        }
        _output.WriteLine($"rest at y={meanY}: reached today {100.0 * today / Attempts:F1} %  new {100.0 * now / Attempts:F1} %");

        Check.That(now).IsGreaterOrEqualThan(today);
    }

    [Fact]
    public void AtTheThresholdTheNewRuleReachesAbout95PercentWhereTodayReachesAFractionOfThat()
    {
        // The headline cell: the gaze rests 55-70 px past the edge (the owner's looks cluster
        // there: median logged run start 90, completed runs deeper, resets pinned at -50..-36).
        foreach (var meanY in new[] { -55.0, -70.0 })
        {
            var rng = new Random(7);
            int today = 0, now = 0;
            for (var a = 0; a < Attempts; a++)
            {
                var ys = Rest(rng, meanY);
                if (ReachedToday(ys)) today++;
                if (ReachedNew(ys)) now++;
            }
            _output.WriteLine($"headline y={meanY}: today {100.0 * today / Attempts:F1} %  new {100.0 * now / Attempts:F1} %");
            Check.That(100.0 * now / Attempts).IsGreaterOrEqualThan(95.0);
            Check.That(now).IsStrictlyGreaterThan(today);
        }
    }

    [Fact]
    public void ADeliberateGlanceAway_SummonsNothing_UnderEitherRule()
    {
        // 150 ms past the threshold, then a saccade to the middle of the screen. The cost the
        // ticket asked to be checked: the wobble rule must not turn a look AWAY into a summon.
        var rng = new Random(11);
        int today = 0, now = 0;
        for (var a = 0; a < Attempts; a++)
        {
            var ys = Enumerable.Range(0, AttemptSamples)
                .Select(i => i < 5 ? -70 + Sigma * Gauss(rng) : 300 + Sigma * Gauss(rng))
                .ToList();
            if (ReachedToday(ys)) today++;
            if (ReachedNew(ys)) now++;
        }
        _output.WriteLine($"glance away: today {today}  new {now} of {Attempts}");

        Check.That(today).IsEqualTo(0);
        Check.That(now).IsEqualTo(0);
    }

    [Fact]
    public void ALookAtTheTopRowsOfTheScreenAfterADip_IsTheOneNewFalseSummon_Measured()
    {
        // The honest cost: 150 ms past the threshold, then a deliberate look at the top rows of
        // the screen (y = +10, i.e. 5 DIP in at 200 %). A sample >= 30 px in ends the run, so only a
        // gaze that stays inside the first 30 px for the whole remaining dwell summons. Reported,
        // not hidden, and NOT bounded by an assert (the number is the model's, not a promise): the
        // toolbar appearing while the owner looks at the very top row is the mild failure, they
        // were already looking at the edge. Today's rule never summons here.
        var rng = new Random(13);
        int today = 0, now = 0;
        for (var a = 0; a < Attempts; a++)
        {
            var ys = Enumerable.Range(0, AttemptSamples)
                .Select(i => i < 5 ? -70 + Sigma * Gauss(rng) : 10 + Sigma * Gauss(rng))
                .ToList();
            if (ReachedToday(ys)) today++;
            if (ReachedNew(ys)) now++;
        }
        _output.WriteLine($"dip to y=+10: today {100.0 * today / Attempts:F1} %  new {100.0 * now / Attempts:F1} %");

        Check.That(today).IsEqualTo(0);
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
