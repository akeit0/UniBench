using System.Text.Json;

namespace UniBench.Cli;

internal sealed record PrecisionReport(string Type, int Schema, string CaseId, string Verdict, string? Reason,
    int PilotLaunches, int MainLaunches, int? PlannedLaunches, double RelativePrecision, double Confidence,
    double? ForecastSeconds, double ElapsedSeconds, SteadyProfile Profile, double? Median, double? Lower, double? Upper)
{
    internal static void Pending(string directory, string id, SteadyProfile profile, double precision)
    {
        Directory.CreateDirectory(directory);
        Program.Save(Path.Combine(directory, "auto.json"), new PrecisionReport(FileFormat.AutoRun, FileFormat.Version, id,
            "not-started", "Collection has not started.", 0, 0, null, precision, .95, null, 0, profile, null, null, null));
    }

    internal string Goal => FormattableString.Invariant($"{RelativePrecision * 100:G5}%");
    internal string Interval(string unit) => Lower.HasValue
        ? FormattableString.Invariant($"[{Lower:G7}, {Upper:G7}] {unit}") : "—";

    internal string Description(string unit) =>
        $"{CaseId}: {Verdict}, target {Goal}, 95% median interval {Interval(unit)}, pilot {PilotLaunches}, main {MainLaunches}. {Reason}".TrimEnd();

    internal string Validate(string path, JsonElement? raw)
    {
        FileFormat.Check(Type, Schema, FileFormat.AutoRun, path);
        if (string.IsNullOrWhiteSpace(CaseId) || Confidence != .95 || RelativePrecision is <= 0 or >= 1 ||
            PilotLaunches is < 0 or > 3 || MainLaunches < 0 || PlannedLaunches < MainLaunches ||
            Verdict is not ("precise" or "insufficient" or "planned" or "incomplete" or "not-started") ||
            (Verdict is "precise" or "planned") != (Reason == null))
            throw new InvalidDataException("Invalid automatic measurement report: " + path);
        if (raw is { } run && (run.GetProperty("caseId").GetString() != CaseId ||
            run.GetProperty("type").GetString() != FileFormat.SteadyRun ||
            run.GetProperty("pairing").ValueKind != JsonValueKind.Null ||
            run.GetProperty("launches").GetInt32() != PlannedLaunches ||
            !JsonElement.DeepEquals(run.GetProperty("profile"), JsonSerializer.SerializeToElement(Profile, Program.Json))))
            throw new InvalidDataException("Automatic measurement report and main run do not match: " + path);
        if (Verdict == "precise" || Median.HasValue || Lower.HasValue || Upper.HasValue)
        {
            if (raw == null || MainLaunches != PlannedLaunches || MainLaunches is < 6 or > 200 || PilotLaunches != 3)
                throw new InvalidDataException("Automatic result requires its completed main run: " + path);
            var evidence = Evidence.Read(path, raw.Value, measureSpread: true);
            if (evidence.Values.Length != MainLaunches) throw new InvalidDataException("Incomplete main evidence: " + path);
            var result = AutoRun.Assess(evidence, RelativePrecision);
            if (Median != result.Median || Lower != result.Lower || Upper != result.Upper || Reason != result.Reason ||
                Verdict != (result.Reason == null ? "precise" : "insufficient"))
                throw new InvalidDataException("Recorded precision result disagrees with main launch observations: " + path);
            return evidence.Unit;
        }
        if (Verdict == "insufficient")
        {
            if (raw.HasValue || MainLaunches != 0 || PilotLaunches != 3)
                throw new InvalidDataException("Missing interval for a measured automatic result: " + path);
            string pilot = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "preliminary", "run.json");
            using var data = SuiteIndex.Open(pilot);
            var evidence = Evidence.Read(pilot, data.RootElement, measureSpread: true);
            if (data.RootElement.GetProperty("caseId").GetString() != CaseId || evidence.Values.Length != PilotLaunches)
                throw new InvalidDataException("Automatic result and preliminary run do not match: " + path);
            if (evidence.PilotQualityIssue is { } issue && Reason != issue)
                throw new InvalidDataException("Recorded stop reason disagrees with preliminary observations: " + path);
        }
        return "";
    }
}
