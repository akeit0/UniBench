using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UniBench.Cli;

internal sealed record Gate(decimal ThresholdPercent, decimal Confidence, int FamilySize, string AllowChange)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CheckMeasurementQuality { get; init; }

    // Exact one-sided error budget after adjusting for the number of cases.
    internal (BigInteger Numerator, BigInteger Denominator) TailBudget()
    {
        int[] bits = decimal.GetBits(1 - Confidence);
        BigInteger numerator = (uint)bits[0] + ((BigInteger)(uint)bits[1] << 32) + ((BigInteger)(uint)bits[2] << 64);
        BigInteger scale = BigInteger.Pow(10, (bits[3] >> 16) & 0xff);
        return (numerator, 2 * scale * FamilySize);
    }

    internal int MinimumBlocksForInterval()
    {
        var (numerator, denominator) = TailBudget();
        // Counts for 2m-1 and 2m are equal. One extreme schedule is the smallest tail.
        for (int n = 1; ; n += 2)
            if (PairedStatistics.OrderCount(n) * numerator >= denominator) return n;
    }

    internal void Validate()
    {
        if (ThresholdPercent < 0 || Confidence is <= 0 or >= 1 || FamilySize is < 1 or > 10000)
            throw new ArgumentException("Use a nonnegative slowdown percentage, confidence between 0 and 1, and family size 1–10000.");
        foreach (var name in AllowChange.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (name is not ("backend" or "burst" or "unity" or "il2cppCompilerConfiguration" or "il2cppCodeGeneration"
                or "managedCodeVariant" or "managedStrippingLevel" or "incrementalGc" or "burstSafetyChecks"))
                throw new ArgumentException("Unknown comparison condition for --allow-change: " + name);
    }
}

internal sealed record Pairing(Guid Experiment, string Arm, int Seed, string Order, Gate Gate, Guid? Suite = null, int? SuiteCaseCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BaselineRevision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CandidateRevision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CasePair? Cases = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Preliminary { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StopAtUndecidableInterval { get; init; }
}

internal sealed record CasePair(string Baseline, string Candidate)
{
    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Baseline) || string.IsNullOrWhiteSpace(Candidate) || Baseline == Candidate)
            throw new ArgumentException("Supply two distinct, nonempty benchmark case IDs.");
    }
}

internal sealed record Counts(int Planned, int Attempted, int Failed)
{
    public double? FailureRate => Attempted == 0 ? null : (double)Failed / Attempted;
    internal bool Complete => Planned > 0 && Planned == Attempted && Failed == 0;
}

internal sealed record Evidence(string Path, Counts Counts, Pairing? Pairing, int?[] Sequence,
    Dictionary<string, string> Conditions, string Unit, double[] Values, string[] Warnings)
{
    private HashSet<string>? LaunchTokens { get; init; }

    internal static void CheckLaunchToken(string token, HashSet<string>? tokens)
    {
        if (token is not { Length: 32 } || !Guid.TryParseExact(token, "N", out var id) || id == Guid.Empty)
            throw new InvalidDataException("Invalid launch token.");
        if (tokens != null && !tokens.Add(token))
            throw new InvalidDataException("Duplicate launch token.");
    }

    internal string? PairedQualityIssue { get; init; }
    internal bool Preliminary { get; private init; }

    internal void RequireDistinctLaunches(Evidence other)
    {
        if (LaunchTokens != null && other.LaunchTokens != null && LaunchTokens.Overlaps(other.LaunchTokens))
            throw new InvalidDataException("Duplicate launch token across paired arms.");
    }

    internal CliIdentity? Collector { get; init; }
    internal BuildSource? Provenance { get; init; }
    internal bool HarnessDominated { get; init; }
    internal bool UnstableWarmup { get; init; }
    internal bool MissedBatchTarget { get; init; }
    internal string? PilotQualityIssue => HarnessDominated ? "The empty harness accounts for at least 80% of the timing."
        : MissedBatchTarget ? "Calibration did not reach the requested batch duration."
        : Conditions.GetValueOrDefault("kind") == "batch" && WithinLaunchHalfChangePercent == null ? BatchQuality.InsufficientBatches : null;
    internal string? TimingQualityIssue => PilotQualityIssue ?? (UnstableWarmup ? "Warmup reached its limit without stabilizing." : null);
    internal double? WithinLaunchMadPercent { get; init; }
    internal double? WithinLaunchHalfChangePercent { get; init; }

    internal static Dictionary<string, string> LaunchTiming(int timeout, int cooldown) => new()
    {
        ["timeoutSeconds"] = timeout.ToString(CultureInfo.InvariantCulture),
        ["cooldownMs"] = cooldown.ToString(CultureInfo.InvariantCulture)
    };

    internal static Evidence Read(string path, JsonElement root, bool measureSpread = false)
    {
        path = System.IO.Path.GetFullPath(path);
        string metric;
        try { metric = Markdown.Metric(root); }
        catch (InvalidDataException e) { throw new InvalidDataException($"{path}: {e.Message}"); }
        var (type, version) = FileFormat.Header(root);
        FileFormat.Check(type, version, metric == Program.StartupMetric ? FileFormat.StartupRun : FileFormat.SteadyRun, path);
        if (metric != Program.StartupMetric && !Steady.IsMetric(metric))
            throw new InvalidDataException($"Unsupported evidence metric {metric}: {path}.");
        Dictionary<string, string> conditions = new(StringComparer.Ordinal);
        List<string> warnings = [];
        bool preliminary = SavedReports.IsPreliminary(root);
        if (preliminary) warnings.Add("Preliminary measurements for sizing the main run.");
        conditions.Add("metric", metric);
        void Metadata(PlayerInfo player, string os, string arch, bool headless, int timeout, int cooldown, string affinity)
        {
            foreach (var timing in LaunchTiming(timeout, cooldown)) conditions.Add(timing.Key, timing.Value);
            conditions.Add("affinity", affinity);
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
            conditions.Add("managedCodeVariant", settings.ManagedCodeVariant);
            conditions.Add("managedStrippingLevel", settings.ManagedStrippingLevel);
            conditions.Add("incrementalGc", settings.IncrementalGc);
            conditions.Add("burstSafetyChecks", settings.BurstSafetyChecks);
            if (player.Development) warnings.Add("Collected from a development player.");
            if (player.Scripts != "release") warnings.Add("Collected from a player whose scripts were compiled without optimizations.");
            conditions.Add("hostOs", os);
            conditions.Add("hostArchitecture", arch);
            conditions.Add("headless", headless.ToString());
        }
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (metric == Program.StartupMetric)
        {
            var run = root.Deserialize<Run>(Program.Json)!;
            var counts = new Counts(run.Launches, run.Trials.Count, run.Trials.Count(t => t.Error != null || t.ExitCode != 0));
            var values = counts.Failed == 0 && counts.Attempted > 0 && counts.Attempted <= counts.Planned && (counts.Complete || run.Pairing != null)
                ? Program.StartupObservations(run with { Launches = counts.Attempted }, tokens) : [];
            if (values.Length > 0) Metadata(run.Trials[0].Player!, run.HostOs, run.HostArchitecture, run.Headless, run.TimeoutSeconds, run.CooldownMs, run.Affinity);
            return new(path, counts, run.Pairing, run.Trials.Select(t => t.Sequence).ToArray(), conditions, "ms", values, warnings.ToArray())
                { Preliminary = preliminary, LaunchTokens = tokens, Collector = run.Collector, Provenance = run.Trials.FirstOrDefault(t => t.Player != null)?.Player?.Provenance };
        }
        var steady = root.Deserialize<SteadyRun>(Program.Json)!;
        conditions.Add("case", steady.CaseId);
        if (steady.EditorBuildTarget != null) conditions.Add("editorBuildTarget", steady.EditorBuildTarget);
        if (steady.DeviceModel != null) conditions.Add("deviceModel", steady.DeviceModel);
        var totals = new Counts(steady.Launches, steady.Trials.Count, steady.Trials.Count(t => t.Error != null || t.ExitCode != 0));
        var launches = totals.Failed == 0 && totals.Attempted > 0 && totals.Attempted <= totals.Planned && (totals.Complete || steady.Pairing != null)
            ? Steady.Observations(steady with { Launches = totals.Attempted }, tokens).ToArray() : [];
        string unit = "";
        if (launches.Length > 0)
        {
            var first = launches[0];
            conditions["metric"] = Steady.MetricFor(first.Case.kind);
            Metadata(first.Player, steady.HostOs, steady.HostArchitecture, steady.Headless, steady.TimeoutSeconds, steady.CooldownMs, steady.Affinity);
            conditions.Add("parameters", first.Case.parameters);
            if (first.Case.inputId.Length > 0) conditions.Add("inputId", first.Case.inputId);
            if (first.Case.validationRule.Length > 0) conditions.Add("validationRule", first.Case.validationRule);
            conditions.Add("unit", first.Case.unit);
            conditions.Add("operationsPerInvocation", first.Case.operationsPerInvocation.ToString(CultureInfo.InvariantCulture));
            conditions.Add("kind", first.Case.kind);
            conditions.Add("scope", first.Case.scope);
            if (first.Case.kind == "batch")
                conditions.Add("fixtureMode", first.Case.fixtureMode);
            if (first.Case.kind == "operation")
            {
                conditions.Add("completion", ((OperationResponse)steady.Trials[0].Data!).operations.completion);
                conditions.Add("loadingPriority", ((OperationResponse)steady.Trials[0].Data!).operations.loadingPriority);
            }
            if (first.Case.kind == "frame")
            {
                var frames = ((FrameResponse)steady.Trials[0].Data!).frames;
                conditions.Add("simulatedDeltaTime", frames.simulatedDeltaTime.ToString("R", CultureInfo.InvariantCulture));
                conditions.Add("framePhases", JsonSerializer.Serialize(frames.phases));
            }
            foreach (var (name, value) in ProfileOptions.MeasuredFields(steady.Profile, first.Case.kind))
                conditions.Add(name, value.ToString(CultureInfo.InvariantCulture));
            var settings = steady.Trials[0].Data!;
            conditions.Add("profilerEnabled", settings.profilerEnabled.ToString());
            if (settings.profilerEnabled) warnings.Add("Profiler enabled during collection.");
            conditions.Add("jobWorkers", settings.jobWorkers.ToString(CultureInfo.InvariantCulture));
            unit = "ns/" + first.Case.unit;
        }
        var quality = new BatchQuality(steady.Launches);
        if (steady.Pairing != null && launches.Length > 0)
            foreach (var launch in launches)
                if (steady.Trials[launch.Index - 1].Data is BatchResponse batch)
                    quality.Add(batch, launch.Values, launch.Median);
        string? qualityIssue = quality.Issue();
        if (qualityIssue != null) warnings.Add(qualityIssue);
        warnings.AddRange(launches.Where(l => l.Flags.Length > 0).Select(l => $"Launch {l.Index}:{l.Flags}"));
        return new(path, totals, steady.Pairing, steady.Trials.Select(t => t.Sequence).ToArray(), conditions, unit,
            launches.Select(l => l.Median).ToArray(), warnings.ToArray())
        {
            Preliminary = preliminary,
            LaunchTokens = tokens,
            Collector = steady.Collector,
            Provenance = launches.FirstOrDefault()?.Player.Provenance,
            HarnessDominated = measureSpread &&
                launches.Length > 0 && launches.All(l => l.EmptyHarnessShare.HasValue) &&
                Steady.Median(launches.Select(l => l.EmptyHarnessShare!.Value).ToArray()) >= 0.8,
            PairedQualityIssue = qualityIssue,
            MissedBatchTarget = steady.Trials.Any(t => t.Data is BatchResponse { targetReached: false }),
            UnstableWarmup = steady.Trials.Any(t => t.Data is BatchResponse { unstable: true }),
            WithinLaunchMadPercent = measureSpread && launches.Length > 0 && launches.All(l => l.Values.Length > 1 && l.Median > 0)
                ? Steady.Median(launches.Select(l => Statistics.RelativeMad(l.Values)).ToArray()) : null,
            WithinLaunchHalfChangePercent = measureSpread ? TypicalHalfChange(launches) : null
        };
    }

    // Test whether a launch median is stable across the measurement window. Each half needs two samples.
    private static double? TypicalHalfChange(Steady.Observation[] launches)
    {
        if (launches.Length == 0) return null;
        List<double> changes = [];
        foreach (var launch in launches)
        {
            var values = launch.Values;
            int half = values.Length / 2;
            if (half < 2) return null;
            double first = Steady.Median(values[..half]);
            if (first <= 0) return null;
            changes.Add(100 * Math.Abs(Steady.Median(values[^half..]) / first - 1));
        }
        return Statistics.Quantile(changes, 0.5);
    }
}

internal sealed record RatioInterval(double Lower, double Upper, int LowerRank, double Coverage)
{
    public string Method => "balanced-order-sign";
}

internal static class PairedStatistics
{
    internal static RatioInterval? Interval(double[] sortedRatios, Gate gate)
    {
        var (rank, coverage) = SignRank(sortedRatios.Length, gate);
        return rank == 0 ? null : new(sortedRatios[rank - 1], sortedRatios[^rank], rank, coverage);
    }

    internal static BigInteger OrderCount(int n)
    {
        int half = n / 2;
        BigInteger choose = 1;
        for (int j = 1; j <= half; j++) choose = choose * (n - j + 1) / j;
        return n % 2 == 0 ? choose : 2 * choose;
    }

    // Count balanced orders within d mismatches of the slot pattern most favorable
    // to a false verdict. See docs/design.md for the central patterns and proof.
    internal static (int Rank, double Coverage) SignRank(int n, Gate gate)
    {
        var (numerator, denominator) = gate.TailBudget();
        BigInteger total = OrderCount(n);
        BigInteger limit = total * numerator / denominator;
        int m = n / 2, rank = 0;
        BigInteger choose = 1, centralTail = 0, adjacentTail = 0, admitted = 0;
        for (int d = 0; d < n; d++)
        {
            int i = d / 2;
            BigInteger square = choose * choose; // C(m, i)^2
            BigInteger worst;
            if (n % 2 == 0)
            {
                // Centers with m and m-1 ones admit even and odd distances respectively.
                if (d % 2 == 0) centralTail += square;
                else adjacentTail += square * (m - i) * (m + 1) / ((BigInteger)m * (i + 1));
                worst = BigInteger.Max(centralTail, adjacentTail);
            }
            else
            {
                // The central pattern has m ones; both allowed order totals contribute.
                centralTail += square * (m + 1) / (d % 2 == 0 ? m + 1 - i : i + 1);
                worst = centralTail;
            }
            if (worst > limit) break;
            admitted = worst;
            rank = d + 1;
            if (d % 2 == 1) choose = choose * (m - i) / (i + 1);
        }
        return rank == 0 ? (0, 0) : (rank, 1 - 2 * Math.Exp(BigInteger.Log(admitted) - BigInteger.Log(total)));
    }
}
