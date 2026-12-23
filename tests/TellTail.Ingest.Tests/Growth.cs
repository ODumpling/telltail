using System.Diagnostics;

namespace TellTail.Ingest.Tests;

/// <summary>
/// Checks that work grows linearly with its input by how much longer a larger input takes, not by how long either
/// takes: a slow or busy machine slows both sizes alike, so the check is much less sensitive to load than a time limit
/// (a pause on every round of one size can still tip it, hence the tries), while superlinear work (a matcher
/// that reads the rest of the text again at each position) takes about 256 times as long for 16 times the input.
/// </summary>
/// <remarks>
/// Give sizes from small up: work that stops early (at a limit on its output, or a cut part) grows no further past
/// that point, so superlinear work shows only between sizes below it. The larger the step, the smaller the share of
/// superlinear work that shows: at 16 times the input with a bound of twice linear, about a 7% share at the small size.
/// </remarks>
internal static class Growth
{
    private const int Tries = 3;
    private const int Rounds = 12;
    private const double SampleMilliseconds = 4;

    /// <summary>
    /// Fails unless <paramref name="input"/> at <paramref name="large"/> takes at most twice <c>large / small</c> times as
    /// long as at <paramref name="small"/>: linear work takes at most that many times as long (less, with a fixed cost
    /// or past a limit), quadratic work its square.
    /// </summary>
    public static void AssertLinear(string name, Action<string> work, Func<int, string> input, int small, int large) =>
        AssertAtMost(name, work, input(small), input(large), 2.0 * large / small);

    /// <summary>
    /// Fails unless <paramref name="large"/> takes at most <paramref name="maxRatio"/> times as long as
    /// <paramref name="small"/>. A pause (another test, a collection, the JIT) can fall on one size's every round, but
    /// superlinear work fails every try, so it gets a few.
    /// </summary>
    public static void AssertAtMost(string name, Action<string> work, string small, string large, double maxRatio)
    {
        var ratios = new List<double>();
        for (var attempt = 0; attempt < Tries; attempt++)
        {
            var ratio = Ratio(work, small, large);
            if (ratio <= maxRatio)
            {
                return;
            }

            ratios.Add(ratio);
        }

        Assert.Fail(
            $"{name}: {large.Length} characters took {string.Join(", ", ratios.Select(r => $"{r:0.0}x"))} as long as {small.Length} "
            + $"(at most {maxRatio:0.#}x)");
    }

    /// <summary>
    /// How many times as long a run on <paramref name="large"/> takes as one on <paramref name="small"/>: the best of
    /// several samples of each, warm and alternating, so a slow spell slows both and the best sample of each is one it
    /// missed.
    /// </summary>
    /// <remarks>
    /// A sample of either size runs about as long (<see cref="SampleMilliseconds"/>, more runs of the small input), so
    /// both are as likely to miss what the machine does meanwhile. With the same number of runs, the large input's
    /// samples ran 4 or 16 times as long as the small's: among frequent collections (other threads allocating), the
    /// small input's best sample missed them and the large input's could not, so linear work measured 10.5x for 4 times
    /// the input on every try (#367).
    /// </remarks>
    public static double Ratio(Action<string> work, string small, string large)
    {
        // Warm (the JIT, caches).
        for (var i = 0; i < 3; i++)
        {
            work(small);
            work(large);
        }

        var smallRuns = Runs(work, small);
        var largeRuns = Runs(work, large);
        double bestSmall = double.MaxValue, bestLarge = double.MaxValue;
        for (var round = 0; round < Rounds; round++)
        {
            bestSmall = Math.Min(bestSmall, Time(work, small, smallRuns) / smallRuns);
            bestLarge = Math.Min(bestLarge, Time(work, large, largeRuns) / largeRuns);
        }

        return bestLarge / Math.Max(bestSmall, 1e-9);
    }

    /// <summary>
    /// How many runs of <paramref name="work"/> on <paramref name="input"/> take about <see cref="SampleMilliseconds"/>:
    /// by the quickest of a few timings, so one stall can't leave a single run per sample.
    /// </summary>
    private static int Runs(Action<string> work, string input)
    {
        var single = double.MaxValue;
        for (var i = 0; i < 5; i++)
        {
            single = Math.Min(single, Time(work, input, 1));
        }

        return (int)Math.Clamp(Math.Ceiling(SampleMilliseconds / Math.Max(single, 1e-6)), 1, 100_000);
    }

    /// <summary>Milliseconds for <paramref name="runs"/> runs of <paramref name="work"/>.</summary>
    private static double Time(Action<string> work, string input, int runs)
    {
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < runs; i++)
        {
            work(input);
        }

        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }
}
