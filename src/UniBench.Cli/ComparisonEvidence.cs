using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace UniBench.Cli;

// Method "sign" is the distribution-free sign interval for the median ratio. "wilcoxon" is the
// Hodges–Lehmann interval from the Wilcoxon signed-rank test, which assumes symmetric log ratios and
// is narrower for the same blocks.
internal sealed record Gate(decimal ThresholdPercent, decimal Confidence, int FamilySize, string AllowChange, string Method)
{
    internal const int MaxWilcoxonBlocks = 2000;

    internal void Validate()
    {
        if (Method is not ("sign" or "wilcoxon"))
            throw new ArgumentException("Interval method must be sign or wilcoxon.");
        if (ThresholdPercent < 0 || Confidence is <= 0 or >= 1 || FamilySize is < 1 or > 10000)
            throw new ArgumentException("Use a nonnegative slowdown percentage, confidence between 0 and 1, and family size 1–10000.");
        foreach (var name in AllowChange.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (name is not ("backend" or "burst" or "unity" or "il2cppCompilerConfiguration" or "il2cppCodeGeneration"
                or "managedStrippingLevel" or "incrementalGc" or "burstSafetyChecks"))
                throw new ArgumentException("Unknown comparison condition for --allow-change: " + name);
    }
}

internal sealed record Pairing(Guid Experiment, string Arm, int Seed, string Order, Gate Gate, Guid? Suite = null, int? SuiteCaseCount = null);
internal sealed record Counts(int Planned, int Attempted, int Failed)
{
    public double? FailureRate => Attempted == 0 ? null : (double)Failed / Attempted;
    internal bool Complete => Planned > 0 && Planned == Attempted && Failed == 0;
}

internal sealed record Evidence(string Path, Counts Counts, Pairing? Pairing, int?[] Sequence,
    Dictionary<string, string> Conditions, string Unit, double[] Values, string[] Warnings)
{
    internal static Evidence Read(string path, JsonElement root)
    {
        path = System.IO.Path.GetFullPath(path);
        string metric;
        try { metric = Markdown.Metric(root); }
        catch (InvalidDataException e) { throw new InvalidDataException($"{path}: {e.Message}"); }
        if (!root.TryGetProperty("schema", out var schema) || !schema.TryGetInt32(out int version) ||
            !(version == Run.CurrentSchema && metric == Program.StartupMetric || version == SteadyRun.CurrentSchema && Steady.IsMetric(metric)))
            throw new InvalidDataException($"Unsupported evidence schema or metric: {path}. This CLI reads startup schema {Run.CurrentSchema} and steady-state schema {SteadyRun.CurrentSchema}.");
        Dictionary<string, string> conditions = new(StringComparer.Ordinal);
        List<string> warnings = [];
        conditions.Add("metric", metric);
        void Metadata(PlayerInfo player, string os, string arch, bool headless, int timeout, int cooldown)
        {
            conditions.Add("cooldownMs", cooldown.ToString(CultureInfo.InvariantCulture));
            conditions.Add("backend", player.Backend);
            conditions.Add("unity", player.Unity);
            conditions.Add("buildGuid", player.BuildGuid);
            conditions.Add("development", player.Development.ToString());
            conditions.Add("scripts", player.Scripts);
            conditions.Add("platform", player.Platform);
            conditions.Add("cpu", player.Cpu);
            conditions.Add("burst", player.Burst);
            var settings = player.BuildSettings;
            conditions.Add("il2cppCompilerConfiguration", settings.Il2cppCompilerConfiguration);
            conditions.Add("il2cppCodeGeneration", settings.Il2cppCodeGeneration);
            conditions.Add("managedStrippingLevel", settings.ManagedStrippingLevel);
            conditions.Add("incrementalGc", settings.IncrementalGc);
            conditions.Add("burstSafetyChecks", settings.BurstSafetyChecks);
            if (player.Development) warnings.Add("Collected from a development player.");
            if (player.Scripts != "release") warnings.Add("Collected from a player whose scripts were compiled without optimizations.");
            conditions.Add("hostOs", os);
            conditions.Add("hostArchitecture", arch);
            conditions.Add("headless", headless.ToString());
            conditions.Add("timeoutSeconds", timeout.ToString(CultureInfo.InvariantCulture));
        }
        if (metric == Program.StartupMetric)
        {
            var run = root.Deserialize<Run>(Program.Json)!;
            var counts = new Counts(run.Launches, run.Trials.Count, run.Trials.Count(t => t.Error != null || t.ExitCode != 0));
            var values = counts.Complete ? Program.StartupObservations(run) : [];
            if (counts.Complete) Metadata(run.Trials[0].Player!, run.HostOs, run.HostArchitecture, run.Headless, run.TimeoutSeconds, run.CooldownMs);
            return new(path, counts, run.Pairing, run.Trials.Select(t => t.Sequence).ToArray(), conditions, "ms", values, warnings.ToArray());
        }
        var steady = root.Deserialize<SteadyRun>(Program.Json)!;
        conditions.Add("case", steady.CaseId);
        var totals = new Counts(steady.Launches, steady.Trials.Count, steady.Trials.Count(t => t.Error != null || t.ExitCode != 0));
        var launches = totals.Complete ? Steady.Observations(steady).ToArray() : [];
        string unit = "";
        if (totals.Complete)
        {
            var first = launches[0];
            conditions["metric"] = Steady.MetricFor(first.Case.kind);
            Metadata(first.Player, steady.HostOs, steady.HostArchitecture, steady.Headless, steady.TimeoutSeconds, steady.CooldownMs);
            conditions.Add("parameters", first.Case.parameters);
            conditions.Add("unit", first.Case.unit);
            conditions.Add("operationsPerInvocation", first.Case.operationsPerInvocation.ToString(CultureInfo.InvariantCulture));
            conditions.Add("kind", first.Case.kind);
            conditions.Add("scope", first.Case.scope);
            if (first.Case.kind == "batch")
                conditions.Add("fixtureMode", first.Case.fixtureMode);
            if (first.Case.kind == "operations")
            {
                conditions.Add("completion", steady.Trials[0].Data!.operations.completion);
                conditions.Add("loadingPriority", steady.Trials[0].Data!.operations.loadingPriority);
            }
            if (first.Case.kind == "frames")
                conditions.Add("simulatedDeltaTime", steady.Trials[0].Data!.frames.simulatedDeltaTime.ToString("R", CultureInfo.InvariantCulture));
            // Only the profile fields this kind of case uses. An unused setting cannot change the measurement.
            string[] used = first.Case.kind switch
            {
                "frames" => ["warmupFrames", "frames"],
                "operations" => ["operations"],
                _ => ["targetMs", "warmupBatches", "warmupMs", "measuredBatches"]
            };
            foreach (var field in JsonSerializer.SerializeToElement(steady.Profile, Program.Json).EnumerateObject())
                if (used.Contains(field.Name)) conditions.Add(field.Name, field.Value.GetRawText());
            var environment = steady.Trials.Select(t => (t.Data!.profilerEnabled, t.Data.jobWorkers)).Distinct().ToArray();
            if (environment.Length != 1) throw new InvalidDataException("Profiler or job worker settings changed within " + path);
            conditions.Add("profilerEnabled", environment[0].profilerEnabled.ToString());
            if (environment[0].profilerEnabled) warnings.Add("Profiler enabled during collection.");
            conditions.Add("jobWorkers", environment[0].jobWorkers.ToString(CultureInfo.InvariantCulture));
            unit = "ns/" + first.Case.unit;
        }
        warnings.AddRange(launches.Where(l => l.Flags.Length > 0).Select(l => $"Launch {l.Index}:{l.Flags}"));
        return new(path, totals, steady.Pairing, steady.Trials.Select(t => t.Sequence).ToArray(), conditions, unit,
            launches.Select(l => l.Median).ToArray(), warnings.ToArray());
    }
}

internal sealed record RatioInterval(double Lower, double Upper, int LowerRank, double Coverage, string Method = "sign");

internal static class PairedStatistics
{
    // Two-sided sign interval. Exclude as many observations at each end as the exact
    // Binomial(n, 1/2) tail budget permits. Integer arithmetic also handles n > 1024.
    internal static RatioInterval? Interval(double[] sortedRatios, Gate gate)
    {
        int n = sortedRatios.Length;
        int[] bits = decimal.GetBits(1 - gate.Confidence);
        BigInteger numerator = (uint)bits[0] + ((BigInteger)(uint)bits[1] << 32) + ((BigInteger)(uint)bits[2] << 64);
        BigInteger scale = BigInteger.Pow(10, (bits[3] >> 16) & 0xff);
        BigInteger limit = ((BigInteger.One << n) * numerator) / (2 * scale * gate.FamilySize);
        BigInteger mass = 1, tail = 0;
        int rank = 0;
        while (rank < n && tail + mass <= limit)
        {
            tail += mass;
            mass = mass * (n - rank) / (rank + 1);
            rank++;
        }
        if (rank == 0) return null;
        double coverage = 1 - 2 * Math.Exp(BigInteger.Log(tail) - n * Math.Log(2));
        return new(sortedRatios[rank - 1], sortedRatios[n - rank], rank, coverage);
    }

    // Hodges–Lehmann estimate and Wilcoxon signed-rank interval on log ratios. The interval runs
    // between Walsh averages k and M−k+1 of the M = n(n+1)/2 sorted pairwise means, where k is the
    // largest rank whose lower null tail P(T ≤ k−1) fits half the error budget. Exact null distribution
    // up to 400 blocks, normal approximation with continuity correction above. Ties make it approximate.
    internal static (double Effect, RatioInterval? Interval) Wilcoxon(double[] logRatios, Gate gate)
    {
        int n = logRatios.Length;
        if (n > Gate.MaxWilcoxonBlocks)
            throw new InvalidDataException($"The Wilcoxon interval supports at most {Gate.MaxWilcoxonBlocks} blocks. Use the sign interval.");
        var walsh = new double[(long)n * (n + 1) / 2];
        int m = 0;
        for (int i = 0; i < n; i++)
            for (int j = i; j < n; j++)
                walsh[m++] = (logRatios[i] + logRatios[j]) / 2;
        Array.Sort(walsh);
        double effect = Math.Exp(Steady.Median(walsh));
        double budget = (double)(1 - gate.Confidence) / (2 * gate.FamilySize);
        var lowerTail = LowerTail(n, m);
        int k = 0;
        while (k < m && lowerTail(k) <= budget) k++;
        if (k == 0) return (effect, null);
        double coverage = 1 - 2 * lowerTail(k - 1);
        return (effect, new RatioInterval(Math.Exp(walsh[k - 1]), Math.Exp(walsh[m - k]), k, coverage, "wilcoxon"));
    }

    // P(T ≤ t) for the signed-rank statistic of n untied observations under the null hypothesis.
    private static Func<int, double> LowerTail(int n, int m)
    {
        if (n > 400)
        {
            double mean = m / 2.0, sd = Math.Sqrt(n * (n + 1.0) * (2 * n + 1) / 24);
            return t => NormalCdf((t + 0.5 - mean) / sd);
        }
        // Probabilities rather than counts: halving at each step keeps every value finite.
        var p = new double[m + 1];
        p[0] = 1;
        int top = 0;
        for (int i = 1; i <= n; i++)
        {
            top += i;
            for (int t = top; t >= 0; t--)
                p[t] = (p[t] + (t >= i ? p[t - i] : 0)) / 2;
        }
        var cumulative = new double[m + 1];
        double sum = 0;
        for (int t = 0; t <= m; t++) cumulative[t] = sum += p[t];
        return t => cumulative[t];
    }

    // Abramowitz and Stegun 7.1.26 through erf. Absolute error below 1.5e-7, ample for a rank choice.
    private static double NormalCdf(double z)
    {
        double x = Math.Abs(z) / Math.Sqrt(2), t = 1 / (1 + 0.3275911 * x);
        double erf = 1 - t * (0.254829592 + t * (-0.284496736 + t * (1.421413741 + t * (-1.453152027 + t * 1.061405429)))) * Math.Exp(-x * x);
        return z >= 0 ? (1 + erf) / 2 : (1 - erf) / 2;
    }
}
