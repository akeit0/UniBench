namespace UniBench.Cli;

internal sealed record PilotSpread(double? WithinLaunchMadPercent, double BetweenLaunchMadPercent, double? WithinLaunchHalfChangePercent);
internal sealed record BuildObservation(string BaselineGuid, string CandidateGuid, double BaselineMedian, double CandidateMedian, double PairedRatio)
{
    internal static BuildObservation From(ComparisonResult r) => new(r.Baseline.Conditions["buildGuid"],
        r.Candidate.Conditions["buildGuid"], r.Baseline.Median!.Value, r.Candidate.Median!.Value, r.EffectRatio!.Value);
}
internal sealed record PilotCase(string? CaseId, string Unit, int PilotBlocks, int AboveThreshold, double EstimatedSignProbability,
    double PairedMadPercent, PilotSpread Baseline, PilotSpread Candidate, BuildObservation[] BuildPairs, string[] Warnings)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CasePair? Cases { get; init; }
    public double? EstimatedPower { get; set; }
    // Present only with independent rebuild pairs. See PilotSizing.MeasureBuildSpread.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BuildSpread? BuildSpread { get; init; }
}

// For distinct cases or distinct builds, compare the observed paired effects across rebuilds.
// In a same-case, same-build A/A, the range of arm medians also includes session variation.
internal sealed record BuildSpread(string Basis, double Percent, bool ExceedsThreshold);

// Size the same lower sign-interval endpoint used by compare for a regression verdict.
internal static class PilotSizing
{
    internal static PilotCase Describe(Evidence a, Evidence b, Gate gate, decimal detect)
    {
        var result = Comparison.Analyze(a, b, new ComparisonOptions(), 1);
        if (result.PairChanges == null)
            throw new InvalidDataException($"Pilot needs compatible, complete positive paired observations: {result.Verdict}. {result.Reason}");
        double[] ratios = a.Values.Zip(b.Values, (x, y) => y / x).ToArray();
        double center = result.EffectRatio!.Value;
        double target = 1 + (double)(detect / 100);
        double boundary = Comparison.SlowdownBoundary(gate);
        int hits = ratios.Count(r => r / center * target > boundary);
        // One pseudo-observation on each side keeps a short, perfectly quiet pilot from predicting certainty.
        double probability = (hits + 1.0) / (ratios.Length + 2.0);
        return new(result.CaseId, a.Unit, ratios.Length, hits, probability, Statistics.RelativeMad(ratios),
            new(a.WithinLaunchMadPercent, Statistics.RelativeMad(a.Values), a.WithinLaunchHalfChangePercent),
            new(b.WithinLaunchMadPercent, Statistics.RelativeMad(b.Values), b.WithinLaunchHalfChangePercent), [BuildObservation.From(result)],
            a.Warnings.Concat(b.Warnings).Distinct().ToArray()) { Cases = result.Cases };
    }

    internal static BuildSpread? MeasureBuildSpread(PilotCase c, Gate gate)
    {
        if (c.BuildPairs.Length < 2) return null;
        bool sameCaseAa = c.Cases == null && c.BuildPairs.All(p => p.BaselineGuid == p.CandidateGuid);
        double[] values = sameCaseAa
            ? c.BuildPairs.SelectMany(p => new[] { p.BaselineMedian, p.CandidateMedian }).ToArray()
            : c.BuildPairs.Select(p => p.PairedRatio).ToArray();
        double rangeRatio = values.Max() / values.Min();
        double percent = 100 * (rangeRatio - 1);
        return new(sameCaseAa ? "arm medians across builds (includes session drift)" : "paired ratio across build pairs",
            percent, !sameCaseAa && percent > 0 && rangeRatio >= 1 + (double)(gate.ThresholdPercent / 100));
    }

    internal static int? Recommend(List<PilotCase> cases, Gate gate, double targetPower, int maximum)
    {
        // At a fixed n the weakest sign probability determines whether every case meets the target.
        double weakest = cases.Min(c => c.EstimatedSignProbability);
        var count = FirstCount(gate, weakest, targetPower, maximum);
        if (count is int n)
        {
            int rank = PairedStatistics.SignRank(n, gate).Rank;
            foreach (var c in cases) c.EstimatedPower = Power(n, rank, c.EstimatedSignProbability);
        }
        return count;
    }

    internal static int? FirstCount(Gate gate, double probability, double targetPower, int maximum)
    {
        if (probability <= 0.5) return null;
        // The exact rejection rank jumps at discrete sample sizes. Check every n, including for suites.
        for (int n = gate.MinimumBlocksForInterval(); n <= maximum; n++)
        {
            int rank = PairedStatistics.SignRank(n, gate).Rank;
            if (Power(n, rank, probability) >= targetPower) return n;
        }
        return null;
    }

    // The lower endpoint (order statistic rank) exceeds the boundary with at most rank-1 misses.
    // Sum binomial probabilities from zero misses. p >= 1/2 after centering and n <= 1000.
    private static double Power(int n, int rank, double p)
    {
        double mass = Math.Pow(p, n), sum = 0;
        for (int failures = 0; failures < rank; failures++)
        {
            sum += mass;
            mass *= (double)(n - failures) / (failures + 1) * ((1 - p) / p);
        }
        return Math.Min(1, sum);
    }
}
