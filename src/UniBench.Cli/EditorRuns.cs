using System.Runtime.InteropServices;
using System.Text.Json;

namespace UniBench.Cli;

// run --in-editor and list --in-editor: batch cases measured in a batch-mode Editor on the project itself. Nothing
// is copied or built, so a large project starts as fast as its Editor opens. The project's Editor must
// compile with UNIBENCH, from the active build profile or the Player settings, and must not be open in
// another Editor. Each case runs once, in that one process, after the cases before it.
internal static class EditorRuns
{
    internal const int DefaultTimeoutSeconds = 1800;

    internal static async Task<int> Execute(string command, string project, string? editorVersion, CaseSelection selection,
        SteadyProfile profile, int timeout, string root, CancellationToken cancel)
    {
        var info = await ProjectDoctor.Inspect(project, OperatingSystem.IsWindows() ? "win-x64" : "macos-arm64", null, editorVersion, cancel);
        project = info.Project;
        EnsureClosed(project);
        var source = BuildSource.Capture(project);
        string directory = Path.GetFullPath(Path.Combine(root, $"{command}-editor-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "editor-request.json");
        var request = new EditorBenchRequest
        {
            protocol = SteadyRequest.Version, token = Guid.NewGuid().ToString("N"), command = command,
            ids = selection.Ids.ToArray(), filters = selection.Filters.ToArray(), all = selection.All, profile = profile
        };
        Program.Save(path, request);
        string log = Path.Combine(directory, "editor.log");
        Console.Error.WriteLine($"Running Unity {info.SelectedEditor} in batch mode on {project}. Log: {log}");
        var started = DateTimeOffset.UtcNow;
        int exitCode = await RunEditor(info.EditorPath, project, log, "UniBench.Editor.EditorBench.RunFromCommandLine",
            [], timeout, cancel, new Dictionary<string, string> { ["UNIBENCH_EDITOR_REQUEST"] = path });
        var result = Read(path, log, request);
        if (exitCode != 0) throw new InvalidDataException($"The Unity Editor exited with code {exitCode}. See {log}");

        if (command == "list")
        {
            foreach (var item in result.cases)
                Console.WriteLine(item.kind == "batch"
                    ? $"{item.id}\t{item.parameters}\t{item.operationsPerInvocation} {item.unit}/invocation"
                    : $"{item.id}\t{item.parameters}\t{item.kind}, players only");
            if (result.cases.Count == 0) Console.WriteLine("No benchmark cases registered.");
            return 0;
        }

        // The CLI's own selection of the catalog must name the cases the Editor ran.
        var expected = selection.Select(result.cases.Select(c => c.id), "the Editor")
            .Where(id => result.cases.First(c => c.id == id).kind == "batch").ToArray();
        var ran = result.runs.Select(r => r.cases.Count == 1 ? r.cases[0].id : "").ToArray();
        if (!expected.SequenceEqual(ran, StringComparer.Ordinal))
            throw new InvalidDataException("The Editor ran other cases than the selection names: " + string.Join(", ", ran));
        if (result.skipped.Length > 0)
            Console.Error.WriteLine($"Skipped frame and operation cases, which run in players: {string.Join(", ", result.skipped)}");
        string index = SuiteIndex.Write(directory, ran);
        Console.WriteLine(index);
        var files = new List<string>();
        for (int i = 0; i < ran.Length; i++)
        {
            var response = result.runs[i];
            response.player.provenance.benchmarkCommit = source.BenchmarkCommit;
            response.player.provenance.benchmarkWorktree = source.BenchmarkWorktree;
            response.player.provenance.benchmarkChanges = source.BenchmarkChanges;
            response.player.provenance.packageSources = source.PackageSources;
            if (response.protocol != request.protocol) throw new InvalidDataException("Invalid Editor measurement protocol.");
            if (response.token != request.token) throw new InvalidDataException("Invalid Editor response token.");
            var run = new SteadyRun(FileFormat.Version, Steady.PendingMetric, info.EditorPath, RuntimeInformation.OSDescription,
                RuntimeInformation.ProcessArchitecture.ToString(), started, ran[i], profile, 1, timeout, true, [], Program.Version, 0,
                LaunchAffinity.Observed(), Collector: Program.Collector, EditorBuildTarget: result.activeBuildTarget);
            string location = Directory.CreateDirectory(SuiteIndex.CaseDirectory(directory, i)).FullName;
            string file = Path.Combine(location, "run.json");
            RunArchive.Record(file, run, new SteadyLaunch(1, exitCode, null, response));
            files.Add(file);
        }
        Console.WriteLine();
        return Markdown.Report(files.SelectMany(SuiteIndex.ReportRuns));
    }

    // An open Editor holds Temp/UnityLockfile, and a second Editor on the project exits without saying why.
    internal static void EnsureClosed(string project)
    {
        string lockfile = Path.Combine(project, "Temp", "UnityLockfile");
        if (!File.Exists(lockfile)) return;
        try { using var _ = new FileStream(lockfile, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException)
        {
            throw new InvalidOperationException("The project is open in another Editor. Close it before starting a batch-mode Editor.");
        }
    }

    internal static async Task<int> RunEditor(string editor, string project, string log, string method,
        IEnumerable<string> arguments, int timeout, CancellationToken cancel, IReadOnlyDictionary<string, string>? environment = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
        try
        {
            var result = await ProjectDoctor.Invoke(editor,
                ["-batchmode", "-nographics", "-projectPath", project, "-logFile", log, "-executeMethod", method, .. arguments],
                deadline.Token, environment);
            return result.Code;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new TimeoutException($"The Editor run took longer than {timeout} seconds. Raise --timeout-seconds. See {log}");
        }
    }

    private static EditorBenchResult Read(string request, string log, EditorBenchRequest sent)
    {
        string file = request + ".result";
        if (!File.Exists(file))
        {
            string text = File.Exists(log) ? File.ReadAllText(log) : "";
            if (text.Contains("another Unity instance is running", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("Multiple Unity instances cannot open the same project", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The project is open in another Editor. Close it, or run the cases there from Window > UniBench > Editor Bench.");
            if (text.Contains("Scripts have compiler errors", StringComparison.Ordinal) || text.Contains("error CS", StringComparison.Ordinal))
                throw new InvalidOperationException("The project's scripts did not compile in the Editor. See " + log);
            if (text.Contains("executeMethod", StringComparison.Ordinal) && text.Contains("could not be found", StringComparison.Ordinal))
                throw new InvalidOperationException("The Editor did not compile UniBench's Editor runner, because UNIBENCH is not defined for it. " +
                    "Activate a build profile whose Scripting Defines include UNIBENCH, then run again. See " + log);
            throw new InvalidDataException("The Editor exited without a UniBench result. See " + log);
        }
        string json = File.ReadAllText(file);
        using (var header = JsonDocument.Parse(json))
        {
            int protocol = header.RootElement.TryGetProperty("protocol", out var p) && p.TryGetInt32(out int v) ? v : 0;
            if (protocol != SteadyRequest.Version)
                throw new InvalidDataException($"The Editor's UniBench package uses protocol {protocol}, but this CLI ({Program.Version}) uses {SteadyRequest.Version}.");
        }
        var result = JsonSerializer.Deserialize<EditorBenchResult>(json, Program.Json) ?? throw new InvalidDataException("Empty Editor result.");
        if (result.token != sent.token) throw new InvalidDataException("Invalid Editor response token.");
        if (!string.IsNullOrEmpty(result.error)) throw new InvalidOperationException(result.error + " See " + log);
        return result;
    }
}
