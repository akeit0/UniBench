namespace UniBench.Cli;

// Quality is assessed per arm, independently of the observed A/B effect.
internal sealed class BatchQuality(int planned)
{
    internal const string InsufficientBatches = "Checking within-launch drift requires at least 4 measured batches. Use --batches 4 or more.";
    private readonly List<double> shares = [];
    private int rising, falling, dominant;
    private bool missed, unstable, tooFew;

    internal void Add(BatchResponse batch, double[] times, double median)
    {
        missed |= !batch.targetReached;
        unstable |= batch.unstable;
        double share = median > 0 ? Steady.Median(batch.harness.Select(batch.NanosecondsPerUnit).ToArray()) / median : 0;
        shares.Add(share);
        if (share >= .8) dominant++;
        int half = times.Length / 2;
        if (half < 2) { tooFew = true; return; }
        double first = Steady.Median(times[..half]), last = Steady.Median(times[^half..]);
        if (last > 1.10 * first) rising++;
        if (first > 1.10 * last) falling++;
    }

    internal string? Issue()
    {
        if (shares.Count == 0) return null;
        if (missed) return "Calibration did not reach the requested batch duration.";
        if (unstable) return "Warmup reached its limit without stabilizing.";
        if (tooFew) return InsufficientBatches;
        if (2 * dominant >= planned)
        {
            // Zero is the lowest possible share of every remaining launch.
            if (2 * dominant > planned || Steady.Median(shares.Concat(Enumerable.Repeat(0d, planned - shares.Count)).ToArray()) >= .8)
                return "The empty harness accounts for at least 80% of the timing.";
        }
        if (2 * Math.Max(rising, falling) > planned)
            return $"Measured batch halves differ by a factor above 1.10 in the same direction in {Math.Max(rising, falling)} of {planned} planned launches.";
        return null;
    }
}
