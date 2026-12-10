using System.Globalization;

namespace UniBench.Cli;

internal sealed class ComparisonOptions
{
    internal string? Baseline, Candidate;
    internal readonly CaseSelection Selection = new();
    internal bool Startup, Headless, Ci, Json, Markdown;
    internal int Blocks = 12, Timeout = 60, Cooldown;
    internal int? Seed;
    internal readonly SteadyProfile Profile = new();
    internal string Out = "artifacts";
    internal readonly List<string> Files = [];
    private decimal? threshold, confidence;
    private int? familySize;
    private string? allow, method;

    internal Gate ResolveGate(Gate? recorded, int caseCount = 1)
    {
        var gate = new Gate(threshold ?? recorded?.ThresholdPercent ?? 5, confidence ?? recorded?.Confidence ?? 0.95m,
            familySize ?? recorded?.FamilySize ?? caseCount, allow ?? recorded?.AllowChange ?? "",
            method ?? recorded?.Method ?? "sign");
        gate.Validate();
        if (gate.FamilySize < caseCount)
            throw new ArgumentException($"Family size {gate.FamilySize} is smaller than the {caseCount} selected cases.");
        if (recorded != null && gate != recorded)
            throw new ArgumentException("Replay must use the threshold, confidence, family size, allowed changes and interval method recorded before collection.");
        return gate;
    }

    internal static ComparisonOptions Parse(string[] args)
    {
        var o = new ComparisonOptions();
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
                case "--baseline-player": o.Baseline = Value(); break;
                case "--candidate-player": o.Candidate = Value(); break;
                case "--case": o.Selection.Ids.Add(Value()); break;
                case "--filter": o.Selection.Filters.Add(Value()); break;
                case "--all": o.Selection.All = true; break;
                case "--startup": o.Startup = true; break;
                case "--blocks": o.Blocks = Integer(1, 10000); break;
                case "--seed": o.Seed = Integer(0, int.MaxValue); break;
                case "--out": o.Out = Value(); break;
                case "--timeout": o.Timeout = Integer(1, 86400); break;
                case "--cooldown-ms": o.Cooldown = Integer(0, 600000); break;
                case "--headless": o.Headless = true; break;
                case "--ci": o.Ci = true; break;
                case "--json": o.Json = true; break;
                case "--md": o.Markdown = true; break;
                case "--threshold-percent": o.threshold = Number(); break;
                case "--confidence": o.confidence = Number(); break;
                case "--interval": o.method = Value(); break;
                case "--family-size": o.familySize = Integer(1, 10000); break;
                case "--allow-change": o.allow = string.Join(',', Value().Split(',', StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)); break;
                default: throw new ArgumentException("Unknown comparison option: " + key);
            }
        }
        if (o.Files.Count != 0)
        {
            if (o.Files.Count != 2 || seen.Any(k => k is not ("--ci" or "--json" or "--md" or "--threshold-percent" or "--confidence" or "--family-size" or "--allow-change" or "--interval")))
                throw new ArgumentException("Replay accepts two run files or two suite indexes and comparison options only.");
        }
        else
        {
            if (o.Baseline == null || o.Candidate == null || o.Startup && seen.Overlaps(["--case", "--filter", "--all"]))
                throw new ArgumentException("Supply both players and choose either --startup or a benchmark case selection.");
            if (!o.Startup) o.Selection.Validate();
        }
        if (o.Json && o.Markdown) throw new ArgumentException("Choose --json or --md.");
        if (o.method is not (null or "sign" or "wilcoxon")) throw new ArgumentException("--interval must be sign or wilcoxon.");
        if (o.method == "wilcoxon" && o.Files.Count == 0 && o.Blocks > Gate.MaxWilcoxonBlocks)
            throw new ArgumentException($"--interval wilcoxon supports at most {Gate.MaxWilcoxonBlocks} blocks.");
        if (o.Startup && seen.Overlaps(ProfileOptions.Names))
            throw new ArgumentException("Batch, frame, operation and warmup settings apply to steady-state cases.");
        return o;
    }
}
