using UniBench;
using System.Text.Json;

namespace UniBench.Cli;

internal sealed record SuiteCaseResult(string CaseId, string Verdict, ComparisonResult? Comparison, string? Error);

internal sealed class CaseSelection
{
    internal readonly List<string> Ids = [];
    internal readonly List<string> Filters = [];
    internal bool All;
    internal bool IsSuite => All || Filters.Count != 0 || Ids.Count > 1;

    internal void Validate()
    {
        if (!All && Ids.Count + Filters.Count == 0)
            throw new ArgumentException("Specify --case ID, --filter GLOB, or --all.");
        if (All && Ids.Count + Filters.Count != 0)
            throw new ArgumentException("Use --all by itself.");
        if (Ids.Concat(Filters).Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Case IDs and filters must be nonempty.");
    }

    // Desktop catalog probes run headless. iOS launches the app in the foreground.
    internal async Task<string[]> Discover(PlayerTarget player, string directory, int timeout, CancellationToken cancel, IosDevice? device = null)
    {
        var response = await Steady.Catalog(player, directory, timeout, device == null, cancel, device);
        return Select(response.cases.Select(c => c.id), player.Path);
    }

    // The selected IDs of a catalog, in ordinal order. source names the catalog in errors.
    internal string[] Select(IEnumerable<string> ids, string source)
    {
        var list = ids.ToList();
        var catalog = list.ToHashSet(StringComparer.Ordinal);
        string player = source;
        if (catalog.Count != list.Count || catalog.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Player returned a duplicate or empty catalog ID: " + player);
        HashSet<string> selected = new(Ids, StringComparer.Ordinal);
        foreach (string id in Ids)
            if (!catalog.Contains(id)) throw new ArgumentException($"Missing case '{id}' in {player}.");
        foreach (string filter in Filters)
        {
            var matches = catalog.Where(id => CaseFilter.Matches(filter, id)).ToArray();
            if (matches.Length == 0) throw new ArgumentException($"Filter '{filter}' matched no cases in {player}.");
            selected.UnionWith(matches);
        }
        if (All) selected.UnionWith(catalog);
        if (selected.Count == 0) throw new ArgumentException("No benchmark cases selected in " + player);
        return selected.Order(StringComparer.Ordinal).ToArray();
    }
}

// The ordinal directory keeps arbitrary benchmark IDs (including slashes) out of file paths.
internal sealed record SuiteIndex(int Schema, string Type, string[] Cases, Guid? Experiment, string? Arm, Gate? Gate)
{
    internal const string FileName = "suite.json";
    internal static string CaseDirectory(string directory, int index) => Path.Combine(directory, $"case-{index + 1:D4}");

    internal static string Write(string directory, string[] cases, Guid? experiment = null, string? arm = null, Gate? gate = null)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, FileName);
        Program.Save(path, new SuiteIndex(FileFormat.Version, FileFormat.Suite, cases, experiment, arm, gate));
        return path;
    }

    internal static JsonDocument Open(string path)
    {
        return Markdown.ForRun(path, () => RunArchive.Open(path));
    }

    internal static SuiteIndex? Read(JsonElement root, string path)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) || type.GetString() != FileFormat.Suite) return null;
        var index = root.Deserialize<SuiteIndex>(Program.Json)!;
        FileFormat.Check(index.Type, index.Schema, FileFormat.Suite, path);
        if (index.Cases.Length == 0 || index.Cases.Any(string.IsNullOrWhiteSpace) ||
            index.Cases.Distinct(StringComparer.Ordinal).Count() != index.Cases.Length ||
            (index.Experiment == null ? index.Arm != null || index.Gate != null :
                index.Experiment == Guid.Empty || index.Arm is not ("baseline" or "candidate") ||
                index.Gate == null || index.Gate.FamilySize < index.Cases.Length))
            throw new InvalidDataException("Invalid benchmark suite index: " + path);
        index.Gate?.Validate();
        return index;
    }

    internal Dictionary<string, string> Runs(string indexPath)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(indexPath))!;
        return Cases.Select((id, i) => (id, path: Path.Combine(CaseDirectory(directory, i), "run.json")))
            .ToDictionary(entry => entry.id, entry => entry.path, StringComparer.Ordinal);
    }

    internal void CheckMember(string id, string? recordedId, Pairing? plan, string path)
    {
        if (recordedId != id || plan?.Suite != Experiment || plan?.Arm != Arm || plan?.Gate != Gate ||
            plan?.SuiteCaseCount != (Experiment.HasValue ? Cases.Length : (int?)null))
            throw new InvalidDataException("Run does not match the suite plan: " + path);
    }

    internal Evidence ReadEvidence(string id, string path)
    {
        using var doc = Open(path);
        var evidence = Evidence.Read(path, doc.RootElement);
        CheckMember(id, evidence.Conditions.GetValueOrDefault("case"), evidence.Pairing, path);
        return evidence;
    }

    internal static IEnumerable<(string Path, JsonElement Root)> ReportRuns(string path)
    {
        path = ReportPath(path);
        using var doc = Open(path);
        var index = Read(doc.RootElement, path);
        if (index == null)
        {
            yield return (path, doc.RootElement);
            yield break;
        }
        foreach (var (id, file) in index.Runs(path))
        {
            string member = index.Experiment.HasValue ? file : ReportPath(file);
            using var child = Open(member);
            var root = child.RootElement;
            var plan = root.TryGetProperty("pairing", out var p) ? p.Deserialize<Pairing>(Program.Json) : null;
            index.CheckMember(id, root.GetProperty("caseId").GetString(), plan, file);
            yield return (member, root);
        }
    }

    private static string ReportPath(string path)
    {
        if (Path.GetFileName(path) != "run.json") return path;
        string auto = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "auto.json");
        return File.Exists(auto) ? auto : path;
    }

    internal static void RequireSameCases(IEnumerable<string> baseline, IEnumerable<string> candidate)
    {
        var missing = baseline.Except(candidate, StringComparer.Ordinal).ToArray();
        var added = candidate.Except(baseline, StringComparer.Ordinal).ToArray();
        if (missing.Length + added.Length != 0)
            throw new InvalidDataException($"Selected case sets differ. Baseline only [{string.Join(", ", missing)}], candidate only [{string.Join(", ", added)}].");
    }
}
