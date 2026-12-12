using System.Globalization;

namespace UniBench.Cli;

internal sealed class ComparisonOptions
{
    internal string? Baseline, Candidate, Device;
    internal readonly CaseSelection Selection = new();
    internal bool Startup, Headless, Ci, Json, Timeline;
    internal int Blocks = 12, Timeout = 60, Cooldown;
    internal int? Seed;
    internal bool Auto;
    internal int PilotBlocks = 6, MaximumBlocks = 200;
    internal decimal DetectPercent = 7, Power = 0.8m;
    internal MeasurementBudget? Budget;
    internal long? Affinity;
    internal ExperimentPlan? Plan;
    internal CasePair? Cases;
    internal SteadyProfile Profile = new();
    internal string Out = "artifacts";
    internal readonly List<string> Files = [];
    private decimal? threshold, confidence;
    private int? familySize;
    private string? allow;
    private bool? requireQuality;

    internal Gate ResolveGate(Gate? recorded, int caseCount = 1)
    {
        recorded ??= Plan?.Settings.Gate;
        var gate = new Gate(threshold ?? recorded?.ThresholdPercent ?? 5, confidence ?? recorded?.Confidence ?? 0.95m,
            familySize ?? recorded?.FamilySize ?? caseCount, allow ?? recorded?.AllowChange ?? "")
            { CheckMeasurementQuality = requireQuality ?? recorded?.CheckMeasurementQuality ?? true };
        gate.Validate();
        if (gate.FamilySize < caseCount)
            throw new ArgumentException($"Family size {gate.FamilySize} is smaller than the {caseCount} selected cases.");
        if (recorded != null && gate != recorded)
            throw new ArgumentException("Replay must use the threshold, confidence, family size, and allowed changes recorded before collection.");
        return gate;
    }

    internal static ComparisonOptions Parse(string[] args, bool pilot = false)
    {
        var o = new ComparisonOptions();
        int? measurementMs = null;
        string? planPath = null, player = null, baselineCase = null, candidateCase = null;
        HashSet<string> seen = [];
        for (int i = 0; i < args.Length; i++)
        {
            string key = args[i];
            if (!key.StartsWith("--", StringComparison.Ordinal)) { o.Files.Add(key); continue; }
            if (!seen.Add(key) && key is not ("--case" or "--filter")) throw new ArgumentException("Repeated option: " + key);
            string Value() => ++i < args.Length && !args[i].StartsWith("--") ? args[i] : throw new ArgumentException("Missing value for " + key);
            int Integer(int min, int max) => int.TryParse(Value(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) &&
                n >= min && n <= max ? n : throw new ArgumentException($"Expected {min}–{max} for {key}.");
            decimal Number() => decimal.TryParse(Value(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)
                ? n : throw new ArgumentException("Invalid decimal for " + key);
            if (ProfileOptions.TryApply(o.Profile, key, Value)) continue;
            switch (key)
            {
                case "--player": player = Value(); break;
                case "--baseline-case": baselineCase = Value(); break;
                case "--candidate-case": candidateCase = Value(); break;
                case "--plan": planPath = Value(); break;
                case "--device": o.Device = Value(); break;
                case "--baseline-player": o.Baseline = Value(); break;
                case "--candidate-player": o.Candidate = Value(); break;
                case "--case": o.Selection.Ids.Add(Value()); break;
                case "--filter": o.Selection.Filters.Add(Value()); break;
                case "--all": o.Selection.All = true; break;
                case "--startup": o.Startup = true; break;
                case "--auto": o.Auto = true; break;
                case "--short": break;
                case "--budget": o.Budget = new MeasurementBudget(Integer(1, 86400)); break;
                case "--pilot-blocks": o.PilotBlocks = Integer(6, 1000); break;
                case "--max-blocks": o.MaximumBlocks = Integer(1, 1000); break;
                case "--detect-percent": o.DetectPercent = Number(); break;
                case "--power": o.Power = Number(); break;
                case "--blocks": o.Blocks = Integer(1, 10000); break;
                case "--measurement-ms": measurementMs = Integer(1, 10000000); break;
                case "--seed": o.Seed = Integer(0, int.MaxValue); break;
                case "--out": o.Out = Value(); break;
                case "--timeout-seconds": o.Timeout = Integer(1, 86400); break;
                case "--cooldown-ms": o.Cooldown = Integer(0, 600000); break;
                case "--affinity": o.Affinity = LaunchAffinity.Parse(Value()); break;
                case "--headless": o.Headless = true; break;
                case "--quality":
                    o.requireQuality = Value() switch
                    {
                        "require" => true,
                        "warn" => false,
                        _ => throw new ArgumentException("Use --quality require or --quality warn.")
                    };
                    break;
                case "--ci": o.Ci = true; break;
                case "--format":
                    string format = Value();
                    if (format is not ("md" or "json")) throw new ArgumentException("compare --format accepts md or json.");
                    o.Json = format == "json";
                    break;
                case "--timeline": o.Timeline = true; break;
                case "--threshold-percent": o.threshold = Number(); break;
                case "--confidence": o.confidence = Number(); break;
                case "--family-size": o.familySize = Integer(1, 10000); break;
                case "--allow-change": o.allow = string.Join(',', Value().Split(',', StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)); break;
                default: throw new ArgumentException("Unknown comparison option: " + key);
            }
        }
        if ((o.Ci || o.Auto) && o.requireQuality == false) throw new ArgumentException("--ci and --auto require measurement quality checks.");
        if (o.Auto && seen.Overlaps(["--short", "--blocks", "--plan"]))
            throw new ArgumentException("--auto plans main blocks from separate --pilot-blocks. Choose a single length mode.");
        if (!o.Auto && seen.Overlaps(["--pilot-blocks", "--max-blocks", "--detect-percent", "--power"]))
            throw new ArgumentException("Power and pilot settings require --auto.");
        if (o.Power is <= 0.5m or >= 1) throw new ArgumentException("--power must be between 0.5 and 1.");
        if (o.Auto || pilot || seen.Contains("--short")) ProfileOptions.Preset(o.Profile, seen.Contains("--short"), seen);
        ProfileOptions.ApplyMeasurementTime(o.Profile, measurementMs, seen);
        if (player != null)
        {
            if (o.Baseline != null || o.Candidate != null) throw new ArgumentException("Choose --player or two player bindings.");
            o.Baseline = o.Candidate = player;
        }
        if (baselineCase != null || candidateCase != null || (player != null && planPath == null))
        {
            if (player == null || baselineCase == null || candidateCase == null ||
                seen.Overlaps(["--case", "--filter", "--all", "--startup", "--plan"]))
                throw new ArgumentException("Use --player PLAYER --baseline-case A --candidate-case B for a single case pair.");
            o.Cases = new(baselineCase, candidateCase);
            o.Cases.Validate();
            o.Selection.Ids.Add(baselineCase);
        }
        if (planPath != null)
        {
            if (o.Files.Count != 0 || seen.Any(k => k is not ("--plan" or "--player" or "--baseline-player" or "--candidate-player" or "--device" or "--out" or "--ci" or "--format" or "--timeline" or "--budget")))
                throw new ArgumentException("With --plan, specify only player bindings, device, budget, output and reporting options.");
            o.Plan = ExperimentPlan.Read(planPath);
            if (o.Plan.Cases[0].CandidateId is string pairedId)
                o.Cases = new(o.Plan.Cases[0].Id!, pairedId);
            else if (player != null) throw new ArgumentException("Use two player bindings for an ordinary comparison plan.");
            var settings = o.Plan.Settings;
            o.Blocks = settings.Blocks;
            o.Cooldown = settings.CooldownMs;
            o.Timeout = settings.TimeoutSeconds;
            o.Headless = settings.Headless;
            if (settings.Affinity != "unavailable" && settings.Affinity != LaunchAffinity.Observed()) o.Affinity = LaunchAffinity.Parse(settings.Affinity);
            o.Startup = settings.Profile == null;
            if (!o.Startup)
            {
                o.Profile = settings.MeasurementProfile()!;
                o.Selection.Ids.AddRange(o.Plan.Cases.Select(c => c.Id!));
            }
            bool ios = o.Plan.Cases[0].Baseline.Build.Platform == "IPhonePlayer";
            if (ios != (o.Device != null)) throw new ArgumentException("The --device binding must match the experiment plan's platform.");
        }
        if (o.Files.Count != 0)
        {
            if (o.Files.Count != 2 || seen.Any(k => k is not ("--ci" or "--format" or "--timeline" or "--threshold-percent" or "--confidence" or "--family-size" or "--allow-change")))
                throw new ArgumentException("Replay accepts two run files or two suite indexes and comparison options only.");
        }
        else
        {
            if (o.Baseline == null || o.Candidate == null || o.Startup && seen.Overlaps(["--case", "--filter", "--all"]))
                throw new ArgumentException("Supply both players and choose either --startup or a benchmark case selection.");
            if (o.Device != null)
            {
                if (o.Startup || o.Headless || o.Affinity != null) throw new ArgumentException("iOS comparisons support foreground steady-state cases.");
                IosDevice.ValidateBundle(o.Baseline);
                IosDevice.ValidateBundle(o.Candidate);
            }
            if (!o.Startup) o.Selection.Validate();
        }
        if (o.Startup && (seen.Contains("--short") || seen.Overlaps(ProfileOptions.Names)))
            throw new ArgumentException("Batch, frame, operation and warmup settings apply to steady-state cases.");
        return o;
    }
}
