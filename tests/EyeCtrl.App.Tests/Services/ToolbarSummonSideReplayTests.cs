namespace EyeCtrl.App.Tests.Services;

using System.Linq;
using EyeCtrl.App.Services;
using EyeCtrl.Core.Models;
using NFluent;
using Xunit;

/// <summary>
/// D5b's replay: the REAL controller with and without the side rule, against SYNTHETIC traces.
///
/// <para>
/// <b>No recorded gaze is in this file</b> (the repository is public). Each case is rebuilt from a
/// few summary numbers of one 30.11 summon (where the look started, when it first passed -100, its
/// deepest point, the last moment of its unbroken stretch past the -20 inner line, where it ended and
/// how long it lasted), joined by straight lines at 33 Hz with
/// seeded AR(1) noise. The real samples were replayed locally only; see the ticket's report.
/// </para>
/// <para>
/// Screen 3840x2400, docked Top, toolbar x 988-2852, depth 50, dwell 400 ms; side margin 300 and
/// side depth 100 when the rule is on.
/// </para>
/// </summary>
public class ToolbarSummonSideReplayTests
{
    private const long StepUs = 30_000;
    private static readonly PhysicalRect Toolbar = new(988, 0, 1864, 280);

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

    private static ToolbarAutoHideController Hidden(out Fake vis, bool sideRule)
    {
        var sut = new ToolbarAutoHideController(true, "Top", 3840, 2400, Toolbar, 5000, 400, 50,
            sideMarginPx: sideRule ? 300 : 0, sideDepthPx: sideRule ? 100 : 0);
        vis = new Fake();
        sut.Attach(vis);
        sut.HideForTest(vis);
        return sut;
    }

    private static double Gauss(Random rng)
    {
        var u1 = 1.0 - rng.NextDouble();
        var u2 = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
    }

    private static Func<double> Noise(Random rng, double sigma, double rho)
    {
        var n = sigma * Gauss(rng);
        var innovation = Math.Sqrt(1 - rho * rho) * sigma;
        return () => n = rho * n + innovation * Gauss(rng);
    }

    // ── the sitting's looks, as summaries ──

    /// <summary>One look: times in ms from its first sample, x/y in physical px (negative y = above
    /// the screen). <paramref name="DeepMs"/> -1 = it never passed -100.</summary>
    public sealed record Look(
        string Id, int StartX, int StartY, int DeepMs, int DeepX,
        int PeakMs, int PeakX, int PeakY, int HeldMs, int HeldX, int HeldY,
        int EndMs, int EndX, int EndY, int LookMs)
    {
        public override string ToString() => Id;
    }

    /// <summary>The summon x10 (the eight the log holds).</summary>
    private static readonly Look[] SummonDrill =
    [
        new("x10 20:46:37", 2646, -73, 61, 2741, 181, 2810, -141, 484, 2033, -29, 544, 1924, 0, 574),
        new("x10 20:46:45", 3001, -56, 91, 3113, 242, 3172, -144, 453, 2279, -22, 514, 2164, -1, 544),
        new("x10 20:46:56", 2530, -60, -1, 0, 121, 2628, -105, 665, 2655, -25, 695, 2628, -17, 725),
        new("x10 20:47:21", 2700, -106, -1, 0, 725, 2222, -310, 1360, 2421, -28, 1360, 2421, -28, 1390),
        new("x10 20:47:36", 2846, -52, 151, 2853, 725, 2881, -287, 1208, 2294, -39, 1208, 2294, -39, 1239),
        new("x10 20:47:43", 2935, -61, 60, 2998, 302, 3052, -130, 483, 2777, -20, 483, 2777, -20, 514),
        new("x10 20:47:52", 2743, -51, 272, 2837, 665, 2930, -177, 1088, 2218, -57, 1088, 2218, -57, 1118),
        new("x10 20:48:04", 2687, -59, 91, 2910, 332, 2980, -145, 574, 1904, -22, 695, 1878, -2, 725),
    ];

    /// <summary>The 25 summons the owner then used (20:46:45 is also one of the x10).</summary>
    private static readonly Look[] Used =
    [
        SummonDrill[1],
        new("used 20:50:31", 3088, -56, -1, 0, 393, 3201, -92, 634, 3008, -45, 634, 3008, -45, 665),
        new("used 20:52:19", 2221, -52, 60, 2371, 242, 2499, -180, 453, 2197, -39, 453, 2197, -39, 483),
        new("used 20:56:38", 2819, -51, -1, 0, 151, 2839, -77, 423, 3138, -46, 453, 2932, -12, 483),
        new("used 20:58:21", 2916, -64, 121, 2948, 423, 2887, -143, 1057, 2500, -21, 1118, 2486, 0, 1148),
        new("used 20:58:35", 2777, -61, 91, 2729, 121, 2736, -150, 423, 2309, -21, 1420, 2200, -37, 1450),
        new("used 21:02:10", 2927, -57, 151, 2949, 665, 2952, -160, 997, 2539, -37, 1058, 2451, -5, 1088),
        new("used 21:02:47", 2803, -60, 121, 2817, 362, 2818, -140, 2024, 2214, -21, 2296, 2190, -11, 2326),
        new("used 21:05:37", 1998, -63, 91, 2083, 876, 2110, -175, 1238, 1844, -25, 1389, 1820, 0, 1420),
        new("used 21:21:16", 2682, -56, -1, 0, 151, 2665, -74, 725, 2498, -24, 755, 2365, -8, 785),
        new("used 21:22:10", 2798, -63, 121, 2779, 332, 2736, -136, 876, 2237, -24, 937, 2261, -2, 967),
        new("used 21:27:41", 3487, -58, 91, 3583, 151, 3629, -115, 1239, 3610, -22, 1420, 3593, 0, 1450),
        new("used 21:28:19", 2554, -60, 60, 2544, 574, 2531, -126, 816, 1865, -22, 816, 1865, -22, 846),
        new("used 21:29:11", 2801, -59, -1, 0, 362, 2532, -94, 816, 2438, -29, 846, 2410, -16, 876),
        new("used 21:30:10", 2344, -68, 241, 2511, 423, 2571, -233, 846, 1956, -41, 876, 1929, -14, 906),
        new("used 21:30:51", 2297, -58, 242, 2326, 362, 2314, -120, 816, 1985, -39, 816, 1985, -39, 846),
        new("used 21:34:11", 2636, -57, -1, 0, 60, 2641, -94, 423, 2568, -28, 423, 2568, -28, 453),
        new("used 21:36:48", 2343, -58, 91, 2357, 302, 2402, -160, 936, 1702, -27, 967, 1711, -5, 997),
        new("used 21:38:45", 2300, -55, 60, 2288, 121, 2282, -116, 664, 2266, -45, 695, 2185, -18, 725),
        new("used 21:41:04", 2684, -54, 90, 2735, 211, 2750, -121, 574, 2065, -36, 604, 1974, -11, 634),
        new("used 21:42:02", 1624, -51, -1, 0, 121, 1616, -69, 513, 1612, -23, 604, 1611, -1, 634),
        new("used 21:43:06", 2767, -67, 30, 2747, 785, 2616, -220, 1450, 2234, -21, 1812, 2222, 0, 1842),
        new("used 21:45:06", 2552, -52, 211, 2545, 241, 2546, -102, 634, 2487, -28, 634, 2487, -28, 664),
        new("used 21:48:39", 2970, -53, -1, 0, 363, 2499, -71, 423, 2268, -37, 514, 2039, 0, 544),
        new("used 21:50:36", 3206, -60, 60, 3288, 181, 3332, -142, 876, 2575, -29, 937, 2625, 0, 967),
    ];

    /// <summary>Reading the tab row: the one clear false summon I1 removes.</summary>
    private static readonly Look TabRowReading =
        new("false 20:49:42", 3305, -54, -1, 0, 393, 3702, -86, 906, 3716, -22, 1752, 3694, -3, 1782);

    /// <summary>The two other false summons: real looks past -100 during top-row work. No position
    /// rule tells them from a summon, and I1 does not claim to.</summary>
    private static readonly Look[] DeepSideLooks =
    [
        new("false 20:49:57", 3313, -55, 91, 3405, 392, 3500, -230, 695, 2536, -38, 725, 2528, -19, 755),
        new("false 20:51:35", 3562, -57, 151, 3579, 211, 3620, -129, 1027, 3175, -25, 1027, 3175, -25, 1058),
    ];

    /// <summary>The look's samples: straight lines between the summary points, then 10 samples back
    /// on screen. The noise is small (sigma 3) because the shape already is the signal.</summary>
    private static IEnumerable<GazePoint> Trace(Look look, int seed)
    {
        var points = new List<(double T, double X, double Y)> { (0, look.StartX, look.StartY) };
        if (look.DeepMs > 0 && look.DeepMs < look.PeakMs)
            points.Add((look.DeepMs, look.DeepX, -101));
        points.Add((look.PeakMs, look.PeakX, look.PeakY));
        if (look.HeldMs > look.PeakMs && look.HeldMs < look.EndMs)
            points.Add((look.HeldMs, look.HeldX, look.HeldY));
        points.Add((look.EndMs, look.EndX, look.EndY));

        var noise = Noise(new Random(seed), 3, 0.7);
        for (var t = 0.0; t < look.LookMs; t += 30)
        {
            var (x, y) = Interpolate(points, t);
            // The first sample is the logged run start, taken exactly.
            yield return new GazePoint(x, t == 0 ? y : y + noise(), 0, true);
        }

        for (var i = 0; i < 10; i++)
            yield return new GazePoint(look.EndX, 60 + noise(), 0, true);
    }

    private static (double X, double Y) Interpolate(List<(double T, double X, double Y)> points, double t)
    {
        for (var i = 1; i < points.Count; i++)
        {
            var (a, b) = (points[i - 1], points[i]);
            if (t > b.T) continue;
            var f = b.T <= a.T ? 1 : (t - a.T) / (b.T - a.T);
            return (a.X + f * (b.X - a.X), a.Y + f * (b.Y - a.Y));
        }

        var last = points[^1];
        return (last.X, last.Y);
    }

    private static bool Fires(Look look, bool sideRule, int seed)
    {
        var sut = Hidden(out var vis, sideRule);
        long t = 0;
        foreach (var sample in Trace(look, seed))
        {
            sut.Feed(sample, t);
            t += StepUs;
        }

        return vis.Shows > 0;
    }

    private const int Seeds = 20;

    /// <summary>The looks that summoned under every seed, and those that summoned under none.</summary>
    private static (List<string> Always, List<string> Never) Replay(IEnumerable<Look> looks, bool sideRule)
    {
        var always = new List<string>();
        var never = new List<string>();
        foreach (var look in looks)
        {
            var hits = Enumerable.Range(1, Seeds).Count(seed => Fires(look, sideRule, seed));
            if (hits == Seeds) always.Add(look.Id);
            if (hits == 0) never.Add(look.Id);
        }

        return (always, never);
    }

    [Fact]
    public void WithoutTheRule_EveryOneOfTheLooksSummons_AsInTheSitting()
    {
        // The control: the synthetic traces reproduce what the sitting's build did.
        Check.That(Used.Length).IsEqualTo(25);
        var all = SummonDrill.Concat(Used.Skip(1)).Append(TabRowReading).Concat(DeepSideLooks).ToList();

        Check.That(Replay(all, sideRule: false).Always).ContainsExactly(all.Select(l => l.Id));
    }

    [Fact]
    public void WithTheRule_TheSummonDrillAndEveryUsedSummonAreKept()
    {
        // Mutations: apply the side depth inside the span too → shallow used summons RED; ignore the
        // margin → x10 20:46:45 / used 21:.. near the span's ends RED.
        Check.That(Replay(SummonDrill, sideRule: true).Always).ContainsExactly(SummonDrill.Select(l => l.Id));
        Check.That(Replay(Used, sideRule: true).Always).ContainsExactly(Used.Select(l => l.Id));
    }

    [Fact]
    public void WithTheRule_TheTabRowReadingNoLongerSummons_ButTheTwoDeepSideLooksStillDo()
    {
        // Mutation: ignore the side depth → the tab-row reading summons again → RED.
        Check.That(Replay([TabRowReading], sideRule: true).Never).ContainsExactly(TabRowReading.Id);
        Check.That(Replay(DeepSideLooks, sideRule: true).Always).ContainsExactly(DeepSideLooks.Select(l => l.Id));
    }

    // ── AR(1) rho 0.7 cells (sigma 15 px, 33 Hz), the study's model ──

    private const double CellSigma = 15;
    private const double CellRho = 0.7;
    private const int Attempts = 2000;
    private const double InsideX = 2400;
    private const double BesideX = 3500;

    /// <summary>Percent of attempts that summon: on screen, a ~1 s look resting
    /// <paramref name="past"/> px above it, back on screen.</summary>
    private static double ReachPercent(double x, double past, bool sideRule)
    {
        var rng = new Random(1234);
        var means = new[] { 300.0, 150.0 }
            .Concat(Enumerable.Repeat(-past, 34))
            .Concat(Enumerable.Repeat(150.0, 5))
            .ToArray();
        var hits = 0;
        for (var a = 0; a < Attempts; a++)
        {
            var noise = Noise(rng, CellSigma, CellRho);
            var sut = Hidden(out var vis, sideRule);
            for (var i = 0; i < means.Length && vis.Shows == 0; i++)
                sut.Feed(new GazePoint(x, means[i] + noise(), 0, true), i * StepUs);
            if (vis.Shows > 0) hits++;
        }

        return 100.0 * hits / Attempts;
    }

    /// <summary>False summons per minute over an hour of reading at mean y <paramref name="mean"/>;
    /// after a summon the toolbar stays 5 s and hides again.</summary>
    private static double SummonsPerMinute(double x, double mean, bool sideRule)
    {
        const int Minutes = 60;
        var noise = Noise(new Random(1234), CellSigma, CellRho);
        var sut = Hidden(out var vis, sideRule);
        var summons = 0;
        var skip = 0;
        for (long i = 0; i < Minutes * 60_000_000L / StepUs; i++)
        {
            var sample = new GazePoint(x, mean + noise(), 0, true);
            if (skip > 0)
            {
                if (--skip == 0) sut.HideForTest(vis);
                continue;
            }

            var before = vis.Shows;
            sut.Feed(sample, i * StepUs);
            if (vis.Shows == before) continue;
            summons++;
            skip = (int)(5_000_000 / StepUs);
        }

        return (double)summons / Minutes;
    }

    [Fact]
    public void ReadingTheTopRowBesideTheToolbar_SummonsNothing()
    {
        // The cell nearest the sitting's rate. The control shows the cell has something to remove.
        var without = SummonsPerMinute(BesideX, -20, sideRule: false);
        var with = SummonsPerMinute(BesideX, -20, sideRule: true);
        TestContext.Current.TestOutputHelper!.WriteLine($"read -20 beside: {without:F2}/min -> {with:F2}/min");

        Check.That(without).IsStrictlyGreaterThan(3);
        Check.That(with).IsEqualTo(0.0);
    }

    [Fact]
    public void ADeliberateReach_StillSummons_InsideAndBeside()
    {
        var inside70 = ReachPercent(InsideX, 70, sideRule: true);
        var beside90 = ReachPercent(BesideX, 90, sideRule: true);
        var beside120 = ReachPercent(BesideX, 120, sideRule: true);
        TestContext.Current.TestOutputHelper!.WriteLine(
            $"reach inside -70: {inside70:F1} %, beside -90: {beside90:F1} %, beside -120: {beside120:F1} %");

        Check.That(inside70).IsEqualTo(100.0);
        Check.That(beside90).IsStrictlyGreaterThan(85);   // the study measured about 93 %
        Check.That(beside120).IsEqualTo(100.0);
    }
}
