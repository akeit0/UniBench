using System.Text.Json;
using System.Text.Json.Serialization;

namespace UniBench.Cli;

internal sealed record PlannedBuild(string BuildGuid, string Unity, string Backend, string Platform, bool Development,
    string Scripts, string Burst, BuildSettings Settings,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BuildSource? Provenance = null)
{
    internal static PlannedBuild From(PlayerInfo p) => new(p.BuildGuid, p.Unity, p.Backend, p.Platform,
        p.Development, p.Scripts, p.Burst, p.BuildSettings, p.Provenance);
}

internal sealed record PlannedWork(string Parameters, string Kind, string Scope, string Unit, int OperationsPerInvocation,
    string FixtureMode, string InputId, string ValidationRule, bool ProfilerEnabled, int JobWorkers,
    float? SimulatedDeltaTime, string[]? FramePhases, string? Completion, string? LoadingPriority)
{
    internal static PlannedWork From(SteadyResponse data)
    {
        var c = data.cases.Single();
        return new(c.parameters, c.kind, c.scope, c.unit, c.operationsPerInvocation, c.fixtureMode, c.inputId,
            c.validationRule, data.profilerEnabled, data.jobWorkers, (data as FrameResponse)?.frames.simulatedDeltaTime,
            (data as FrameResponse)?.frames.phases,
            (data as OperationResponse)?.operations.completion, (data as OperationResponse)?.operations.loadingPriority);
    }
}

internal sealed record PlannedArm(PlannedBuild Build, PlannedWork? Work)
{
    internal string? Check(PlayerInfo player, SteadyResponse? data)
    {
        var observed = new PlannedArm(PlannedBuild.From(player), data == null ? null : PlannedWork.From(data));
        if (Build.Provenance == null) observed = observed with { Build = observed.Build with { Provenance = null } };
        else if (observed.Build.Provenance == null) return "Experiment plan mismatch: missing build.provenance.";
        var expected = JsonSerializer.SerializeToElement(this, Program.Json);
        var actual = JsonSerializer.SerializeToElement(observed, Program.Json);
        if (JsonElement.DeepEquals(expected, actual)) return null;
        return "Experiment plan mismatch: " + string.Join(", ", Differences(expected, actual, ""));

        static IEnumerable<string> Differences(JsonElement a, JsonElement b, string path)
        {
            if (JsonElement.DeepEquals(a, b)) yield break;
            if (a.ValueKind == JsonValueKind.Object && b.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in a.EnumerateObject().Concat(b.EnumerateObject()).Select(p => p.Name).Distinct(StringComparer.Ordinal))
                {
                    bool expectedField = a.TryGetProperty(name, out var left);
                    bool observedField = b.TryGetProperty(name, out var right);
                    if (!expectedField || !observedField)
                        yield return $"{path}{name} expected {(expectedField ? left.GetRawText() : "<missing>")}, observed {(observedField ? right.GetRawText() : "<missing>")}";
                    else
                        foreach (string difference in Differences(left, right, path + name + ".")) yield return difference;
                }
            }
            else yield return $"{path.TrimEnd('.')} expected {a.GetRawText()}, observed {b.GetRawText()}";
        }
    }
}

// Order keeps the exact schedule, including the per-case randomization of a suite.
internal sealed record PlannedCase(string? Id, int Seed, string Order, PlannedArm Baseline, PlannedArm Candidate,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CandidateId = null);
internal sealed record ExperimentSettings(int Blocks, int TimeoutSeconds, int CooldownMs, bool Headless, string Affinity,
    Dictionary<string, int>? Profile, Gate Gate)
{
    internal SteadyProfile? MeasurementProfile()
    {
        if (Profile == null) return null;
        // Supply defaults only for case kinds absent from this experiment.
        var fields = JsonSerializer.SerializeToNode(new SteadyProfile(), Program.Json)!;
        foreach (var (key, value) in Profile) fields[key] = value;
        return fields.Deserialize<SteadyProfile>(Program.Json);
    }
}

internal sealed record ExperimentPlan(int Schema, bool Suite, string? BaselineRevision, string? CandidateRevision,
    ExperimentSettings Settings, PlannedCase[] Cases)
{
    [System.Text.Json.Serialization.JsonPropertyOrder(-1), System.Text.Json.Serialization.JsonRequired]
    public string Type { get; init; } = FileFormat.Plan;
    internal static ExperimentPlan Read(string path)
    {
        using var stream = File.OpenRead(path);
        var plan = JsonSerializer.Deserialize<ExperimentPlan>(stream, Program.Json) ?? throw new InvalidDataException("Empty experiment plan.");
        FileFormat.Check(plan.Type, plan.Schema, FileFormat.Plan, path);
        plan.Validate();
        return plan;
    }

    private void Validate()
    {
        var s = Settings;
        var profile = s.MeasurementProfile();
        bool startup = profile == null;
        if (Cases.Length == 0 || Cases.Any(c => c == null) || (!Suite && Cases.Length != 1) ||
            Cases.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != Cases.Length ||
            (startup && Suite) || s.Blocks is < 1 or > 10000 || s.TimeoutSeconds is < 1 or > 86400 ||
            s.CooldownMs is < 0 or > 600000 || (profile != null && !profile.IsValid()) ||
            s.Gate.FamilySize < Cases.Length)
            throw new InvalidDataException("Invalid experiment plan schema, cases or measurement settings.");
        s.Gate.Validate();
        var usedFields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in Cases)
        {
            foreach (var work in new[] { c.Baseline.Work, c.Candidate.Work })
            {
                if (work == null) continue;
                if (profile == null) throw new InvalidDataException("Startup plans cannot include steady-state work.");
                usedFields.UnionWith(ProfileOptions.MeasuredFields(profile, work.Kind).Keys);
                if (work.Kind == "frame" ? !Steady.ValidFramePhases(work.FramePhases, work.Scope) : work.FramePhases != null)
                    throw new InvalidDataException("Invalid frame phases in experiment plan.");
            }
            if (c.CandidateId is string candidateId)
            {
                new CasePair(c.Id!, candidateId).Validate();
                if (Suite || startup || c.Baseline.Build != c.Candidate.Build || !SameValues(c.Baseline.Work, c.Candidate.Work) ||
                    string.IsNullOrWhiteSpace(c.Baseline.Work?.InputId) || string.IsNullOrWhiteSpace(c.Baseline.Work?.ValidationRule))
                    throw new InvalidDataException("A case-pair plan requires one build and matching declared workloads.");
            }
            if (c.Seed < 0 || c.Order.Length != s.Blocks || c.Order != BlockSchedule.Create(s.Blocks, c.Seed) ||
                (startup ? c.Id != null : string.IsNullOrWhiteSpace(c.Id)) ||
                (c.Baseline.Work == null) != startup || (c.Candidate.Work == null) != startup)
                throw new InvalidDataException("Invalid case or block schedule in experiment plan.");
        }
        if (s.Profile != null && !usedFields.SetEquals(s.Profile.Keys))
            throw new InvalidDataException("Experiment plan profile must contain exactly the settings used by its cases.");
    }

    internal static int Export(string[] args)
    {
        const string usage = "unibench plan BASELINE.json CANDIDATE.json [--baseline-revision REF] [--candidate-revision REF]";
        if (args is ["--help"] or ["-h"]) { Console.WriteLine(usage); return 0; }
        if (args.Length < 2) throw new ArgumentException(usage);
        Dictionary<string, string> revisions = [];
        for (int i = 2; i < args.Length; i += 2)
        {
            if (args[i] is not ("--baseline-revision" or "--candidate-revision") || i + 1 >= args.Length ||
                string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--") || !revisions.TryAdd(args[i], args[i + 1]))
                throw new ArgumentException(usage);
        }
        var plan = FromRuns(args[0], args[1], revisions.GetValueOrDefault("--baseline-revision"),
            revisions.GetValueOrDefault("--candidate-revision"));
        Console.WriteLine(JsonSerializer.Serialize(plan, Program.Json));
        return 0;
    }

    internal static ExperimentPlan FromRuns(string baselinePath, string candidatePath, string? baselineRevision = null,
        string? candidateRevision = null, Action<Evidence, Evidence>? inspect = null)
    {
        var baseline = ReadArm(baselinePath, "baseline", inspect != null);
        var candidate = ReadArm(candidatePath, "candidate", inspect != null);
        if (baseline.Suite != candidate.Suite || !baseline.Cases.Keys.ToHashSet().SetEquals(candidate.Cases.Keys))
            throw new InvalidDataException("The two inputs must cover the same paired cases.");
        List<PlannedCase> cases = [];
        ExperimentSettings? settings = null;
        foreach (var (id, left) in baseline.Cases)
        {
            var right = candidate.Cases[id];
            if (right.Pair != (left.Pair with { Arm = "candidate" }))
                throw new InvalidDataException("Mismatched paired experiments or schedules for " + id);
            left.Evidence.RequireDistinctLaunches(right.Evidence);
            foreach (var arm in new[] { left, right })
            {
                settings ??= arm.Settings with { Profile = arm.Settings.Profile == null ? null : [] };
                if ((arm.Settings with { Profile = settings.Profile }) != settings ||
                    (arm.Settings.Profile == null) != (settings.Profile == null))
                    throw new InvalidDataException("Inconsistent measurement settings across cases or arms.");
                if (arm.Settings.Profile == null) continue;
                foreach (var (key, value) in arm.Settings.Profile)
                    if (!settings.Profile!.TryAdd(key, value) && settings.Profile[key] != value)
                        throw new InvalidDataException($"Inconsistent measurement setting {key} across cases or arms.");
            }
            inspect?.Invoke(left.Evidence, right.Evidence);
            cases.Add(new(left.Settings.Profile == null ? null : id, left.Pair.Seed, left.Pair.Order, left.Arm, right.Arm, left.Pair.Cases?.Candidate));
        }
        static string? Revision(string option, string? supplied, IEnumerable<string?> recorded)
        {
            string?[] values = recorded.Distinct(StringComparer.Ordinal).ToArray();
            if (values.Length != 1 || (values[0] != null && supplied != null && values[0] != supplied))
                throw new InvalidDataException($"Inconsistent source revision for {option}.");
            return values[0] ?? supplied;
        }
        // Explicit labels also support tags and dirty checkouts. Only auto-label a clean commit.
        static string? CleanCommit(Member m) =>
            m.Arm.Build.Provenance is { BenchmarkWorktree: "clean", BenchmarkCommit.Length: > 0 } p ? p.BenchmarkCommit : null;
        var plan = new ExperimentPlan(FileFormat.Version, baseline.Suite,
            Revision("--baseline-revision", baselineRevision, baseline.Cases.Values.Select(m => m.Pair.BaselineRevision ?? baselineRevision ?? CleanCommit(m))),
            Revision("--candidate-revision", candidateRevision, candidate.Cases.Values.Select(m => m.Pair.CandidateRevision ?? candidateRevision ?? CleanCommit(m))), settings!, cases.ToArray());
        plan.Validate();
        return plan;
    }

    private static bool SameValues<T>(T a, T b) =>
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(a, Program.Json), JsonSerializer.SerializeToElement(b, Program.Json));

    private sealed record Member(ExperimentSettings Settings, Evidence Evidence, PlannedArm Arm)
    {
        internal Pairing Pair => Evidence.Pairing!;
    }

    private static (bool Suite, Dictionary<string, Member> Cases) ReadArm(string path, string arm, bool measureSpread)
    {
        using var indexDoc = SuiteIndex.Open(path);
        var suite = SuiteIndex.Read(indexDoc.RootElement, path);
        Dictionary<string, Member> cases = new(StringComparer.Ordinal);
        void Add(JsonElement root, string file, string? suiteId)
        {
            var e = Evidence.Read(file, root, measureSpread);
            Comparison.ValidateAssignments(e);
            if (!e.Counts.Complete || e.Pairing is not { } pair || pair.Arm != arm)
                throw new InvalidDataException("Export requires complete randomized pairs in baseline, candidate order: " + file);
            string? id = e.Conditions.GetValueOrDefault("case");
            if (suiteId != null) suite!.CheckMember(suiteId, id, pair, file);
            Dictionary<string, int>? profile = null;
            PlannedWork? work = null;
            PlayerInfo player;
            var first = root.GetProperty("trials")[0];
            if (id != null)
            {
                var data = first.GetProperty("data").Deserialize<SteadyResponse>(Program.Json)!;
                player = Steady.VerifyPlayer(data.player);
                work = PlannedWork.From(data);
                var collected = root.GetProperty("profile").Deserialize<SteadyProfile>(Program.Json)!;
                profile = ProfileOptions.MeasuredFields(collected, work.Kind);
            }
            else player = first.GetProperty("player").Deserialize<PlayerInfo>(Program.Json)!;
            var settings = new ExperimentSettings(pair.Order.Length, root.GetProperty("timeoutSeconds").GetInt32(),
                root.GetProperty("cooldownMs").GetInt32(), root.GetProperty("headless").GetBoolean(),
                root.GetProperty("affinity").GetString()!, profile, pair.Gate);
            cases.Add(pair.Cases?.Baseline ?? id ?? "", new(settings, e, new(PlannedBuild.From(player), work)));
        }
        if (suite == null) Add(indexDoc.RootElement, path, null);
        else
            foreach (var (id, memberPath) in suite.Runs(path))
            {
                using var member = SuiteIndex.Open(memberPath);
                Add(member.RootElement, memberPath, id);
            }
        return (suite != null, cases);
    }
}
