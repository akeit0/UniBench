using System.Text.Json;

namespace UniBench.Cli;

internal static class SavedReports
{
    internal static bool IsPreliminary(JsonElement root)
    {
        static bool Marked(JsonElement header) => header.ValueKind == JsonValueKind.Object &&
            header.TryGetProperty("preliminary", out var flag) && flag.GetBoolean();
        return Marked(root) || root.TryGetProperty("pairing", out var pairing) && Marked(pairing);
    }

    internal static int Print(string[] paths, string format)
    {
        List<(PrecisionReport Report, string Unit)> precision = [];
        IEnumerable<(string Path, JsonElement Root)> Measurements()
        {
            foreach (var (path, root) in paths.SelectMany(SuiteIndex.ReportRuns))
            {
                if (FileFormat.Header(root).Type != FileFormat.AutoRun)
                {
                    if (root.TryGetProperty("automatic", out var flag) && flag.GetBoolean())
                        throw new InvalidDataException("Automatic run is missing its auto.json: " + path);
                    if (IsPreliminary(root))
                    {
                        if (format is "github" or "unity")
                        {
                            Console.Error.WriteLine($"Skipping preliminary measurements: {path}");
                            continue;
                        }
                        if (format == "text") Console.WriteLine("Preliminary measurements (pilot).");
                    }
                    yield return (path, root);
                    continue;
                }
                var summary = root.Deserialize<PrecisionReport>(Program.Json)!;
                string main = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "run.json");
                using var data = File.Exists(main) ? SuiteIndex.Open(main) : null;
                string unit = summary.Validate(path, data?.RootElement);
                precision.Add((summary, unit));
                if (format is "github" or "unity" && summary.Verdict != "precise")
                {
                    if (summary.Verdict == "insufficient" && summary.MainLaunches == 0)
                    {
                        Console.Error.WriteLine($"Skipping preliminary-only case {summary.CaseId}: {summary.Reason}");
                        continue;
                    }
                    throw new InvalidDataException($"{summary.CaseId}: {summary.Verdict}. {summary.Reason}");
                }
                if (summary.Median.HasValue) yield return (main, data!.RootElement);
            }
        }
        var runs = Measurements();
        if (format is "github" or "unity") return Markdown.Export(runs, format);
        if (format == "md") Markdown.Report(runs);
        else foreach (var (path, root) in runs)
        {
            if (paths.Length > 1 || path != paths[0]) Console.WriteLine(path);
            Markdown.ForRun(path, () => Steady.IsMetric(Markdown.Metric(root))
                ? Steady.Summarize(root.Deserialize<SteadyRun>(Program.Json)!)
                : Program.Summarize(root.Deserialize<Run>(Program.Json)!));
        }
        if (precision.Count > 0 && format == "md")
        {
            Console.WriteLine("\n| Case | Precision target | 95% median interval | Pilot / main launches | Verdict | Reason |");
            Console.WriteLine("|---|---:|---|---:|---|---|");
        }
        foreach (var (report, unit) in precision)
        {
            if (format == "md")
                Console.WriteLine($"| {Markdown.Escape(report.CaseId)} | {report.Goal} | {report.Interval(unit)} | {report.PilotLaunches} / {report.MainLaunches} | {report.Verdict} | {Markdown.Escape(report.Reason ?? "—")} |");
            else Console.WriteLine(report.Description(unit));
        }
        return 0;
    }
}
