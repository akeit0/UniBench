namespace UniBench.Cli;

// The archive schema is independent of the live player protocol.
internal static class FileFormat
{
    internal const int Version = 14;

    internal const string StartupRun = "startup-run";
    internal const string SteadyRun = "steady-state-run";
    internal const string Suite = "benchmark-suite";
    internal const string Build = "player-build";
    internal const string SourceChanges = "source-changes";
    internal const string Plan = "experiment-plan";
    internal const string Pilot = "pilot-report";
    internal const string AutoRun = "auto-run-report";
    internal const string Comparison = "comparison";
    internal const string SuiteComparison = "suite-comparison";

    // Checks a file's type and schema before its content is interpreted.
    internal static void Check(string? type, int schema, string expected, string path)
    {
        if (type != expected)
            throw new InvalidDataException($"Expected a {expected} file, but {path} is {(type == null ? "not a UniBench file of this format" : "a " + type + " file")}.");
        if (schema > Version)
            throw new InvalidDataException($"{path} uses file format {schema}, written by a later UniBench. This CLI ({Program.Version}) reads file format {Version}.");
        if (schema < Version)
            throw new InvalidDataException($"{path} uses file format {schema}, which predates the supported format {Version}. Collect it again.");
    }

    // The type and schema of a parsed file, when present.
    internal static (string? Type, int Schema) Header(System.Text.Json.JsonElement root) =>
        root.ValueKind != System.Text.Json.JsonValueKind.Object ? (null, 0) :
        (root.TryGetProperty("type", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString() : null,
         root.TryGetProperty("schema", out var s) && s.TryGetInt32(out int v) ? v : 0);
}

// Process exit codes, the same for every command. Scripts and CI read them, so a code keeps its meaning.
// Codes 4 to 63 are reserved for later outcomes. Callers treat an unknown nonzero code as a failure.
internal static class ExitCodes
{
    internal const int Success = 0;
    // Invalid input, incompatible or incomplete evidence, a failed launch or build, or any other error.
    internal const int Failure = 1;
    // With --ci: a regression beyond the threshold.
    internal const int Regression = 2;
    // With --ci: no decision. The interval crosses the threshold, blocks are too few, or a pilot cannot
    // plan or does not start the main collection.
    internal const int Undecided = 3;
    // Interrupted with Ctrl+C, as shells report SIGINT.
    internal const int Interrupted = 130;
}
