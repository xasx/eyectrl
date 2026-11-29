namespace EyeCtrl.App.Tests.Services;

using System.Linq;
using EyeCtrl.App.Services;
using EyeCtrl.Core.Models;
using NFluent;
using Xunit;

/// <summary>
/// D5's replay (ticket "Done when"; fixup-01 added correlated noise and the inner line): the REAL
/// controller against synthetic summon attempts, next to a reference model of TODAY's rule (a run
/// starts past the threshold and resets on the first sample short of it) and the controller with
/// the inner advance line moved (0 / -10 px, via the replay-only override) so the variant table
/// stays reproducible.
///
/// <para>
/// Why synthetic: the owner's logs (<c>eyectrl-20261112</c> … <c>-21</c>, 12.-21.11) hold ONE line per
/// run start and per reset, with the raw y of the reset sample — not the gaze stream — so the
/// attempts cannot be replayed sample by sample. What the logs give: 93 logged resets, 86 with the
/// reset sample still off-screen (80) or within 13 px of the edge (6), 7 a real look away (43 px or
/// more on screen, up to 1617). That justifies the 30 px clear margin. It does NOT fit the noise:
/// sigma 15 px and the correlation are assumptions. The model is a gaze resting at a mean y with
/// AR(1) tracker noise (stationary sigma 15 px, rho 0 = iid, 0.5, 0.7), 33 Hz (the log's 30 ms
/// cadence). Correlated noise is the pessimistic case: it makes runs of consecutive samples in the
/// strip next to the edge common, and consecutive samples are what credit progress (review F1b).
/// </para>
/// </summary>
public class ToolbarSummonReplayTests
{
    private const double Sigma = 15;
    private const long StepUs = 30_000;       // ~33 Hz, the cadence of the owner's log lines
    private const int Attempts = 2000;
    private const int RestSamples = 34;       // ~1 s
    private const int ReadingSamples = 100;   // 3 s of reading after the glance

    private readonly ITestOutputHelper _output;
    public ToolbarSummonReplayTests(ITestOutputHelper output) => _output = output;

    private static double Gauss(Random rng)
    {
        var u1 = 1.0 - rng.NextDouble();
        var u2 = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    /// <summary>AR(1) noise with stationary sigma <see cref="Sigma"/>; rho 0 is the iid model.</summary>
    private static Func<double> Noise(Random rng, double rho)
    {
        var n = Sigma * Gauss(rng);
        var innovation = Math.Sqrt(1 - rho * rho) * Sigma;
        return () =>
        {
            n = rho * n + innovation * Gauss(rng);
            return n;
        };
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

    /// <summary>The real controller; <paramref name="inset"/> null = the shipped inner line (20 px).</summary>
    private static bool Reached(IReadOnlyList<double> ys, double? inset)
    {
        var sut = new ToolbarAutoHideController(true, "Top", 1920, 1080, new PhysicalRect(810, 0, 300, 50), 5000, 400, 50)
        {
            AdvanceInsetOverridePx = inset,
        };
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

    /// <summary>Percent reached: today / inner line 0 / inner line -10 / SHIPPED (-20).</summary>
    private static (double Today, double Line0, double Line10, double Shipped) Rates(
        Func<Random, double[]> attempt, int seed)
    {
        var rng = new Random(seed);
        int today = 0, l0 = 0, l10 = 0, shipped = 0;
        for (var a = 0; a < Attempts; a++)
        {
            var ys = attempt(rng);
            if (ReachedToday(ys)) today++;
            if (Reached(ys, 0)) l0++;
            if (Reached(ys, 10)) l10++;
            if (Reached(ys, null)) shipped++;
        }
        double P(int n) => 100.0 * n / Attempts;
        return (P(today), P(l0), P(l10), P(shipped));
    }

    private static double[] Rest(Random rng, double rho, double mean, int samples)
    {
        var nz = Noise(rng, rho);
        return Enumerable.Range(0, samples).Select(_ => mean + nz()).ToArray();
    }

    private static double[] GlanceThenRead(Random rng, double rho, int glanceSamples, double row)
    {
        var nz = Noise(rng, rho);
        return Enumerable.Range(0, glanceSamples + ReadingSamples)
            .Select(i => (i < glanceSamples ? -70.0 : row) + nz()).ToArray();
    }

    private void Print(string label, (double Today, double Line0, double Line10, double Shipped) r) =>
        _output.WriteLine(
            $"{label,-44} today {r.Today,5:F1}   y<0 {r.Line0,5:F1}   y<-10 {r.Line10,5:F1}   y<-20 (shipped) {r.Shipped,5:F1}");

    // ── reach ──

    [Theory]
    [InlineData(-45, 0.0)]
    [InlineData(-55, 0.0)]
    [InlineData(-70, 0.0)]
    [InlineData(-45, 0.5)]
    [InlineData(-55, 0.5)]
    [InlineData(-70, 0.5)]
    [InlineData(-45, 0.7)]
    [InlineData(-55, 0.7)]
    [InlineData(-70, 0.7)]
    public void AtTheThreshold_TheShippedRuleReachesAtLeast95Percent_WhereTodayReachesAFraction(double meanY, double rho)
    {
        // The owner's looks cluster here: median logged run start y=-90, resets pinned at -50..-36.
        // Mutation: advance on nothing / a stricter inner line → reach drops below the bar → RED.
        var r = Rates(rng => Rest(rng, rho, meanY, RestSamples), 7);
        Print($"rest at y={meanY}, rho {rho}", r);

        Check.That(r.Shipped >= 95.0).IsTrue();
        Check.That(r.Shipped >= r.Today).IsTrue();
    }

    [Fact]
    public void AGlanceAway_SummonsNothing_UnderAnyRule()
    {
        // 150 ms past the threshold, then a saccade to the middle of the screen.
        foreach (var rho in new[] { 0.0, 0.7 })
        {
            var r = Rates(rng =>
            {
                var nz = Noise(rng, rho);
                return Enumerable.Range(0, RestSamples)
                    .Select(i => (i < 5 ? -70.0 : 300.0) + nz()).ToArray();
            }, 11);
            Print($"glance away, rho {rho}", r);

            Check.That(r.Today).IsEqualTo(0.0);
            Check.That(r.Line0).IsEqualTo(0.0);
            Check.That(r.Shipped).IsEqualTo(0.0);
        }
    }

    // ── reading the top rows after a glance (the Midas-touch case) ──

    [Theory]
    [InlineData(150, 5, 0.7)]
    [InlineData(150, 10, 0.7)]
    [InlineData(150, 20, 0.7)]
    [InlineData(330, 5, 0.7)]
    [InlineData(330, 10, 0.7)]
    [InlineData(330, 20, 0.7)]
    [InlineData(330, 5, 0.5)]
    [InlineData(330, 10, 0.5)]
    [InlineData(150, 5, 0.0)]
    [InlineData(330, 5, 0.0)]
    public void ReadingTheTopRowsAfterAGlance_CompletesNoSummon_UnderTheShippedRule(int glanceMs, double row, double rho)
    {
        // The ruling's bar: under 5 % at rho 0.7. With the inner line at y<0 the same cells give
        // 28.8 / 9.7 / 0.1 / 54.2 / 29.6 / 4.9 % (see AdvanceInsetCapPx); mutation: inset 0 → RED.
        var glanceSamples = glanceMs / 30;
        var r = Rates(rng => GlanceThenRead(rng, rho, glanceSamples, row), 13);
        Print($"{glanceMs} ms glance, read at +{row}, rho {rho}", r);

        Check.That(r.Today).IsEqualTo(0.0);
        Check.That(r.Shipped < 5.0).IsTrue();
    }

    // ── the cost: a shallow hover (review F2) ──

    [Fact]
    public void AShallowHover_UnderNoise_SummonsAsMeasured_NotAsToday()
    {
        // TODAY's rule never summoned from a hover short of -50 (the logged 239 shallow holds).
        // With wobble tolerance, one noise sample past -50 starts a run, and every later sample in
        // the advance zone (past the inner line, -20) advances it, so at the DEFAULT depth a shallow
        // look held for 1 to 3 s now also summons. Measured here, rho 0.7, hover mean y, 3 s; the
        // asserts are BANDS around the measurement (the model is not a promise): hover -25 summons
        // most of the time (80.8 %), -10 almost never (3.2 %), and it never exceeds the same hover under
        // inner line 0 (18.6 %).
        // Mutation: inner line 0 → hover -10 climbs to ~19 % and the < 8 % band REDs.
        foreach (var mean in new[] { -30.0, -25.0, -20.0, -15.0, -10.0, -5.0 })
        {
            var m = mean;
            Print($"hover y={m} for 3 s, rho 0.7", Rates(rng => Rest(rng, 0.7, m, 100), 21));
            Print($"hover y={m} for 1 s, rho 0.7", Rates(rng => Rest(rng, 0.7, m, 33), 21));
        }

        var at25 = Rates(rng => Rest(rng, 0.7, -25, 100), 21);
        var at10 = Rates(rng => Rest(rng, 0.7, -10, 100), 21);
        Check.That(at25.Today).IsEqualTo(0.0);
        Check.That(at25.Shipped >= 70.0 && at25.Shipped <= 90.0).IsTrue();      // measured 80.8 %
        Check.That(at10.Shipped < 8.0).IsTrue();                                // measured 3.2 %
        Check.That(at10.Shipped <= at10.Line0).IsTrue();
    }
}
