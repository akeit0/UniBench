namespace UniBench.Cli;

// Checks the assumptions behind a paired verdict that the interval itself does not test.
// Neither check changes the verdict. Both are recorded with the comparison and printed as caveats.
//
// Drift: launches later in a session can run slower or faster than early ones, for example as a phone
// warms while its reported thermal state stays nominal. Drift can affect cross-session comparisons of arm medians even
// when adjacent pairs have stable ratios.
//
// Order: when the first launch of a pair affects the second (heat, caches, file system state), the
// candidate/baseline ratio depends on which arm ran first. Randomization balances the orders but cannot
// remove such carryover. Compare the median ratio of AB blocks with that of BA blocks, against the
// spread of pairs within each order.
internal sealed record SessionStability(double? BaselineDriftPercent, double? CandidateDriftPercent,
    double? AbChangePercent, double? BaChangePercent, int AbBlocks, int BaBlocks, string[] Caveats)
{
    // Each half needs two launches for a median that is not a single observation.
    internal const int MinimumBlocksPerHalf = 2;
    // Each order needs three blocks before its median ratio says more than its noisiest pair.
    internal const int MinimumBlocksPerOrder = 3;

    internal static SessionStability Assess(double[] baseline, double[] candidate, string order, Gate gate)
    {
        List<string> caveats = [];
        double threshold = (double)gate.ThresholdPercent;
        var ratios = baseline.Zip(candidate, (a, b) => b / a).ToArray();
        // A constant candidate slowdown shifts the ratio without adding launch-to-launch variation.
        double noise = 2 * Statistics.RelativeMad(ratios);

        double? baselineDrift = null, candidateDrift = null;
        int half = order.Length / 2;
        if (half >= MinimumBlocksPerHalf)
        {
            static double Drift(double[] v, int h) => 100 * (Steady.Median(v[^h..]) / Steady.Median(v[..h]) - 1);
            baselineDrift = Drift(baseline, half);
            candidateDrift = Drift(candidate, half);
            double largest = Math.Max(Math.Abs(baselineDrift.Value), Math.Abs(candidateDrift.Value));
            if (largest > threshold || largest > noise && largest > threshold / 2)
                caveats.Add(FormattableString.Invariant(
                    $"Session drift: arm medians moved {baselineDrift:+0.00;-0.00;0.00}% (baseline) and {candidateDrift:+0.00;-0.00;0.00}% (candidate) from the first to the last {half} blocks. ") +
                    "Adjacent pairing can reduce the impact on the ratio. " +
                    "Inspect --timeline before comparing arm medians across sessions.");
        }

        double[] Ratios(char first) => Enumerable.Range(0, order.Length).Where(i => order[i] == first)
            .Select(i => ratios[i]).ToArray();
        var ab = Ratios('A');
        var ba = Ratios('B');
        double? abChange = null, baChange = null;
        if (ab.Length >= MinimumBlocksPerOrder && ba.Length >= MinimumBlocksPerOrder)
        {
            static double Change(double[] r) => 100 * (Math.Exp(Steady.Median(r.Select(x => Math.Log(x)).ToArray())) - 1);
            abChange = Change(ab);
            baChange = Change(ba);
            double gap = Math.Abs(abChange.Value - baChange.Value);
            // The spread of pairs around their own order's median. An order effect itself would inflate
            // the overall pair spread, so it cannot serve as the noise reference here.
            double[] residuals = ab.Select(r => Math.Abs(100 * (r - 1) - abChange.Value))
                .Concat(ba.Select(r => Math.Abs(100 * (r - 1) - baChange.Value))).ToArray();
            if (gap > 3 * Steady.Median(residuals) && gap > threshold / 2)
                caveats.Add(FormattableString.Invariant(
                    $"Launch order effect: the change is {abChange:+0.00;-0.00;0.00}% when the baseline runs first ({ab.Length} blocks) and {baChange:+0.00;-0.00;0.00}% when the candidate runs first ({ba.Length} blocks). ") +
                    "The first launch of a pair may affect the second. Increase --cooldown-ms and confirm the effect in both orders.");
        }
        return new(baselineDrift, candidateDrift, abChange, baChange, ab.Length, ba.Length, caveats.ToArray());
    }
}
