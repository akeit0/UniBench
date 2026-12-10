using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace UniBench.Cli;

internal static class Program
{
    private const string Help = """
        UniBench — Unity standalone Player benchmarks

        unibench doctor --project PROJECT [--target win-x64|macos-arm64] [--backend BACKEND] [--editor-version VERSION]
        unibench build --project PROJECT --target TARGET --backend mono|il2cpp|coreclr [--allocations] [PLAYER SETTINGS]
                       [--editor-version VERSION] [--out DIRECTORY] [--timeout SECONDS] [--cache-dir DIRECTORY | --no-cache]
        unibench startup PLAYER [--launches N] [--timeout SECONDS] [--cooldown-ms N] [--headless] [--out DIRECTORY]
        unibench list (--player PLAYER | --project PROJECT [--backend BACKEND] [PLAYER SETTINGS]) [--timeout SECONDS] [--out DIRECTORY]
        unibench run (--player PLAYER | --project PROJECT [--backend BACKEND] [--editor-version VERSION] [PLAYER SETTINGS])
                     [--allocations | --allocation-player PLAYER] [--tracked-memory]
                     (--case ID | --filter GLOB | --all) [--quick] [--launches N] [--batches N] [--target-ms N]
                     [--warmup-batches N] [--warmup-ms N] [--frames N] [--warmup-frames N] [--operations N]
                     [--timeout SECONDS] [--cooldown-ms N] [--headless] [--out DIRECTORY]
        unibench report RUN.json|SUITE.json [FILE ...] [--md]
        unibench --version
        unibench compare BASELINE.json CANDIDATE.json [--ci] [--json | --md]
        unibench compare --baseline-player A --candidate-player B (--case ID | --filter GLOB | --all | --startup)
                         [--blocks N] [--seed N] [--threshold-percent P] [--confidence 0.95]
                         [--family-size N] [--allow-change NAME[,NAME...]] [--interval sign|wilcoxon]
                         [--cooldown-ms N] [--headless] [--out DIR] [--ci] [--json | --md]

        PLAYER is a Windows .exe, a macOS .app, its Contents/MacOS executable, or the build.json from unibench build.
        PLAYER SETTINGS are options for the player that build or --project makes:
          --il2cpp-config debug|release|master   IL2CPP C++ compiler configuration. Master adds link-time optimization.
          --il2cpp-codegen speed|size            IL2CPP code generation: OptimizeSpeed or OptimizeSize.
          --stripping disabled|minimal|low|medium|high   Managed stripping level.
          --incremental-gc on|off                Mono and IL2CPP incremental garbage collection.
        They change only UniBench's private copy of the project. Unset ones keep the project's values. Every run
        prints the settings its player was built with, and reports flag those that make timings unrepresentative.
        --project builds a player for this machine first, with the Library cache, then runs it. BACKEND defaults to mono.
        --quick runs 1 launch with 5 batches after a short warmup, to check code quickly. Use the defaults for evidence.
        CoreCLR players count allocations themselves. Mono and IL2CPP release players cannot: build --allocations
        makes an allocation player (a development player with release-compiled scripts), and run adds one short
        launch of it per batch case for the Allocated column. run --project --allocations builds both players.
        run --tracked-memory adds Unity's tracked memory delta in B/batch. With --project it builds the
        Mono or IL2CPP allocation player. With --player, supply --allocation-player.
        Repeat --case and --filter to select a suite. Compare sets the family size to the number of selected cases.
        The build command enables UNIBENCH for the benchmark player. Manual benchmark builds need the same define.
        Startup defaults to 10 fresh processes. Steady state defaults to 5 launches with a
        10 ms batch target, at least 8 warmup batches spanning 500 ms (budget 2 seconds)
        and 20 measured batches per launch. Frame cases default to 120 warmup and
        600 measured frames per launch. Operation cases default to 10 operations per launch.
        Both default to 60 seconds per process and normal graphics. --headless adds
        -batchmode -nographics. list and catalog probes always run headless.
        --cooldown-ms idles before each measured launch so the machine settles between processes.
        Each command writes evidence under ./artifacts by default.
        Reports pick ns, µs, ms or s per group of values. report --md prints a Markdown summary
        table with one row per run, in the style of BenchmarkDotNet.
        """;

    internal static readonly JsonSerializerOptions Json = CreateJsonOptions();

    // Recorded in evidence so a raw run can be traced to the CLI and estimator that collected it.
    internal static readonly string Version = typeof(Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            // Every protocol field is required. A missing tick count must never deserialize as a valid
            // zero-duration batch, and a file from another version must fail rather than read defaults.
            if (info.Kind == JsonTypeInfoKind.Object && info.Type.Namespace == typeof(SteadyResponse).Namespace)
                foreach (var field in info.Properties)
                    field.IsRequired = true;
        });
        return new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true, IncludeFields = true,
            RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
            TypeInfoResolver = resolver
        };
    }

    private static async Task<int> Main(string[] args)
    {
        // Reports contain µs, ×, → and en dashes. Without this, Windows encodes redirected output with the
        // legacy code page and they arrive garbled in files, pipes and CI logs.
        Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        try
        {
            if (args.Length == 0 || args[0] is "--help" or "-h")
            {
                Console.WriteLine(Help);
                return 0;
            }
            if (args is ["--version"])
            {
                Console.WriteLine(Version);
                return 0;
            }
            if (args is ["report", .. var reportArgs] && reportArgs.Length > 0)
            {
                bool markdown = reportArgs.Contains("--md");
                var paths = reportArgs.Where(a => a != "--md").ToArray();
                if (paths.Length == 0 || paths.Any(p => p.StartsWith("--", StringComparison.Ordinal)))
                    throw new ArgumentException("Usage: unibench report RUN.json [RUN.json ...] [--md]");
                var runs = paths.SelectMany(SuiteIndex.ReportRuns);
                if (markdown) return Markdown.Report(runs);
                foreach (var (path, rootElement) in runs)
                {
                    if (paths.Length > 1 || path != paths[0]) Console.WriteLine(path);
                    Markdown.ForRun(path, () =>
                    {
                        if (Steady.IsMetric(Markdown.Metric(rootElement)))
                            Steady.Summarize(rootElement.Deserialize<SteadyRun>(Json)!);
                        else
                            Summarize(rootElement.Deserialize<Run>(Json) ?? throw new InvalidDataException("Empty run."));
                        return 0;
                    });
                }
                return 0;
            }
            string command = args[0];
            if (command == "compare") return await Comparison.Command(args[1..]);
            if (command is "doctor" or "build") return await ProjectBuild.Command(args);
            if (args.Length < 2 || command is not ("startup" or "run" or "list"))
                throw new ArgumentException(Help);

            int launches = command == "startup" ? 10 : 5, timeout = 60;
            bool headless = false;
            int cooldown = 0;
            string root = "artifacts";
            string? executable = command == "startup" ? args[1] : null;
            string? project = null, backend = null, editorVersion = null, allocationPlayer = null;
            bool quick = false, allocations = false, trackedMemory = false;
            var selection = new CaseSelection();
            var profile = new SteadyProfile();
            var playerSettings = new PlayerSettingsOptions();
            HashSet<string> seen = [];
            for (int i = command == "startup" ? 2 : 1; i < args.Length; i++)
            {
                // Like compare: a repeated option is an error rather than a silent override.
                if (args[i] is not ("--case" or "--filter") && !seen.Add(args[i]))
                    throw new ArgumentException($"Repeated option: {args[i]}");
                string key = args[i];
                string Value() => ++i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal) ? args[i] : throw new ArgumentException("Missing value for " + key);
                if (command == "run" && ProfileOptions.TryApply(profile, key, Value)) continue;
                if (command != "startup" && playerSettings.TryApply(key, Value)) continue;
                switch (key)
                {
                    case "--launches" when command != "list": launches = Positive(Value(), 10000); break;
                    case "--player" when command != "startup": executable = Value(); break;
                    case "--project" when command != "startup": project = Value(); break;
                    case "--backend" when command != "startup": backend = Value(); break;
                    case "--editor-version" when command != "startup": editorVersion = Value(); break;
                    case "--quick" when command == "run": quick = true; break;
                    case "--allocations" when command == "run": allocations = true; break;
                    case "--tracked-memory" when command == "run": trackedMemory = true; break;
                    case "--allocation-player" when command == "run": allocationPlayer = Value(); break;
                    case "--case" when command == "run": selection.Ids.Add(Value()); break;
                    case "--filter" when command == "run": selection.Filters.Add(Value()); break;
                    case "--all" when command == "run" && !selection.All: selection.All = true; break;
                    case "--timeout": timeout = Positive(Value(), 86400); break;
                    case "--cooldown-ms" when command != "list":
                        cooldown = int.TryParse(Value(), out int c) && c is >= 0 and <= 600000 ? c :
                            throw new ArgumentException("Expected an integer from 0 to 600000 for --cooldown-ms.");
                        break;
                    case "--headless": headless = true; break;
                    case "--out": root = Value(); break;
                    default: throw new ArgumentException($"Unknown option '{key}'.");
                }
            }
            // Listing never needs graphics.
            if (command == "list") headless = true;
            // A short run for iterating on code, like BenchmarkDotNet's ShortRun. Explicit options still win.
            if (quick)
            {
                if (!seen.Contains("--launches")) launches = 1;
                if (!seen.Contains("--batches")) profile.measuredBatches = 5;
                if (!seen.Contains("--warmup-batches")) profile.warmupBatches = 6;
                if (!seen.Contains("--warmup-ms")) profile.warmupMs = 100;
                if (!seen.Contains("--frames")) profile.frames = 120;
                if (!seen.Contains("--warmup-frames")) profile.warmupFrames = 30;
                if (!seen.Contains("--operations")) profile.operations = 4;
            }
            if (project != null && executable != null) throw new ArgumentException("Choose either --player or --project.");
            if (project == null && (backend != null || editorVersion != null))
                throw new ArgumentException("--backend and --editor-version select a build with --project.");
            if (!playerSettings.IsEmpty && project == null)
                throw new ArgumentException("Player settings options apply to the build that --project makes. Rebuild the player with them.");
            if (allocations && project == null)
                throw new ArgumentException("--allocations builds an allocation player with --project. With --player, pass --allocation-player.");
            if (allocationPlayer != null && project != null)
                throw new ArgumentException("--allocation-player goes with --player. With --project, pass --allocations.");
            if (trackedMemory && project == null && allocationPlayer == null)
                throw new ArgumentException("--tracked-memory with --player requires --allocation-player.");
            if (trackedMemory && backend == "coreclr")
                throw new ArgumentException("--tracked-memory requires a Mono or IL2CPP allocation player.");
            if (!profile.IsValid()) throw new ArgumentException("Invalid measurement profile.");
            if (command == "run") selection.Validate();
            if (executable == null && project == null) throw new ArgumentException("Specify --player PATH or --project PROJECT.");
            using var cancel = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
            // Build first, so one command goes from source to results. Build progress goes to stderr.
            if (project != null)
            {
                executable = await ProjectBuild.PlayerFor(project, backend, editorVersion, root, 1800, playerSettings, cancel.Token);
                if ((allocations || trackedMemory) && backend != "coreclr")
                    allocationPlayer = await ProjectBuild.PlayerFor(project, backend, editorVersion, root, 1800, playerSettings, cancel.Token, allocations: true);
            }
            var player = await ResolvePlayer(executable!);
            if (allocationPlayer != null) allocationPlayer = await ResolvePlayer(allocationPlayer);
            string directory = Path.GetFullPath(Path.Combine(root, $"{command}-{Guid.NewGuid():N}"));
            Directory.CreateDirectory(directory);
            if (selection.IsSuite)
            {
                var cases = await selection.Discover(player, Path.Combine(directory, "catalog"), timeout, cancel.Token);
                string index = SuiteIndex.Write(directory, cases);
                Console.WriteLine(index);
                int status = 0;
                var completed = new List<int>();
                for (int i = 0; i < cases.Length; i++)
                {
                    var location = Directory.CreateDirectory(SuiteIndex.CaseDirectory(directory, i)).FullName;
                    try
                    {
                        int code = await Steady.Execute("run", player, cases[i], profile, launches, timeout, headless, location, cancel.Token, cooldown, allocationPlayer, trackedMemory);
                        if (code != 0) status = code;
                        else completed.Add(i);
                    }
                    // One failed case must not hide the others. Only cancellation stops the suite.
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        Console.Error.WriteLine($"{cases[i]}: {error.Message}");
                        status = 1;
                    }
                    if (cancel.IsCancellationRequested) return 130;
                }
                // A BenchmarkDotNet-style summary of the suite, with ratios for grouped cases. Failed cases
                // are left out and named, so one failure does not hide the other results.
                if (completed.Count > 0)
                {
                    Console.WriteLine();
                    Markdown.Report(completed.Select(i => Path.Combine(SuiteIndex.CaseDirectory(directory, i), "run.json"))
                        .SelectMany(SuiteIndex.ReportRuns));
                    if (completed.Count < cases.Length)
                        Console.WriteLine($"Failed and left out: {string.Join(", ", cases.Where((_, i) => !completed.Contains(i)))}");
                }
                return status;
            }
            if (command != "startup")
                return await Steady.Execute(command, player, selection.Ids.FirstOrDefault() ?? "", profile, launches, timeout, headless, directory, cancel.Token, cooldown,
                    allocationPlayer, trackedMemory);
            string file = Path.Combine(directory, "run.json");
            var run = new Run(Run.CurrentSchema, StartupMetric, Stopwatch.Frequency,
                player, RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString(),
                DateTimeOffset.UtcNow, launches, timeout, headless, [], Version, cooldown);
            Save(file, run);
            Console.WriteLine(file);
            for (int i = 1; i <= launches; i++)
            {
                var trial = await Startup.Measure(run, i, directory, cancel.Token);
                run.Trials.Add(trial);
                Save(file, run);
                if (trial.Error != null)
                {
                    Console.Error.WriteLine($"Launch {i}: {trial.Error}");
                    return cancel.IsCancellationRequested ? 130 : 1;
                }
            }
            return Summarize(run);
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static int Positive(string value, int maximum) =>
        int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int n) && n >= 1 && n <= maximum ? n :
            throw new ArgumentException($"Expected an integer from 1 to {maximum}, got '{value}'.");

    internal static async Task<string> ResolvePlayer(string path)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Player launches currently target Windows and macOS.");
        path = Path.GetFullPath(path);
        // The build.json that unibench build prints.
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, ProjectBuild.ReadPlayer(path)));
        if (OperatingSystem.IsMacOS() && Directory.Exists(path) && path.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            var start = new ProcessStartInfo("/usr/bin/plutil") { UseShellExecute = false, RedirectStandardOutput = true };
            foreach (var arg in new[] { "-extract", "CFBundleExecutable", "raw", "-o", "-", Path.Combine(path, "Contents/Info.plist") })
                start.ArgumentList.Add(arg);
            using var plist = Process.Start(start)!;
            string name = (await plist.StandardOutput.ReadToEndAsync()).TrimEnd('\r', '\n');
            await plist.WaitForExitAsync();
            if (plist.ExitCode != 0 || name.Length == 0 || name != Path.GetFileName(name) || name is "." or "..")
                throw new InvalidDataException("Cannot resolve the bundle's CFBundleExecutable.");
            path = Path.Combine(path, "Contents/MacOS", name);
        }
        return File.Exists(path) ? path : throw new FileNotFoundException($"Player does not exist: {path}");
    }

    internal static void Save<T>(string file, T data)
    {
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(data, Json));
        File.Move(file + ".tmp", file, true);
    }

    internal static ProcessStartInfo PlayerStart(string executable, string directory, int index, bool headless)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)! };
        start.Environment.Remove("UNIBENCH_STEADY_REQUEST");
        start.Environment.Remove("UNIBENCH_STARTUP_TOKEN");
        start.ArgumentList.Add("-logFile");
        start.ArgumentList.Add(Path.Combine(directory, $"player-{index:D4}.log"));
        if (headless)
        {
            start.ArgumentList.Add("-batchmode");
            start.ArgumentList.Add("-nographics");
        }
        return start;
    }

    internal const string StartupMetric = "process-launch-to-after-scene-load-receipt";

    internal static double[] StartupObservations(Run run)
    {
        if (run.Schema != Run.CurrentSchema || run.Metric != StartupMetric || run.Frequency <= 0)
            throw new InvalidDataException($"Unsupported startup run: this CLI reads schema {Run.CurrentSchema} with metric {StartupMetric}.");
        if (run.Trials.FirstOrDefault(t => t.Error != null) is { } failed)
            throw new InvalidDataException($"Incomplete run. Launch {failed.Index} failed: {failed.Error}");
        if (run.Launches < 1 || run.Trials.Count != run.Launches || run.Trials.Where((t, i) =>
            t.Index != i + 1 || t.Ticks is null or <= 0 || t.Player?.IsValid() != true || t.ExitCode != 0).Any())
            throw new InvalidDataException($"Incomplete run: {run.Trials.Count} of {run.Launches} launches recorded. Inspect the trial records and player logs.");
        if (run.Trials.Select(t => t.Player).Distinct().Count() != 1)
            throw new InvalidDataException("Player metadata changed between launches.");
        return run.Trials.Select(t => t.Ticks!.Value * 1000.0 / run.Frequency).ToArray();
    }

    private static int Summarize(Run run)
    {
        var milliseconds = StartupObservations(run);
        double median = Steady.Median(milliseconds);
        double[] nanoseconds = milliseconds.Select(ms => ms * 1e6).ToArray();
        var unit = TimeUnit.For(nanoseconds.Append(median * 1e6));
        Console.WriteLine($"{run.Trials[0].Player!.Backend}, {milliseconds.Length} launches: median {unit.Format(median * 1e6)} " +
            $"(range {unit.Value(nanoseconds.Min())}–{unit.Value(nanoseconds.Max())} {unit.Suffix})");
        Console.WriteLine(Steady.SettingsLine(run.Trials[0].Player!));
        return 0;
    }
}

internal sealed record Run(int Schema, string Metric, long Frequency, string Executable, string HostOs,
    string HostArchitecture, DateTimeOffset StartedUtc, int Launches, int TimeoutSeconds, bool Headless, List<Trial> Trials,
    string Tool, int CooldownMs, Pairing? Pairing = null)
{
    internal const int CurrentSchema = 1;
}
internal sealed record Trial(int Index, long? Ticks, PlayerInfo? Player, int? ExitCode, string? Error, int? Sequence = null);
internal sealed record BuildSettings(string Il2cppCompilerConfiguration, string Il2cppCodeGeneration,
    string ManagedStrippingLevel, string IncrementalGc, string BurstSafetyChecks);

internal sealed record PlayerInfo(string Backend, string Unity, string BuildGuid, string Platform, string Cpu, bool Development,
    string Scripts, string Burst, BuildSettings BuildSettings)
{
    public bool IsValid() => Backend is ("mono" or "il2cpp" or "coreclr") && Burst is ("enabled" or "disabled" or "absent") &&
        Scripts is ("release" or "debug") &&
        !string.IsNullOrWhiteSpace(Unity) && !string.IsNullOrWhiteSpace(BuildGuid) &&
        Platform is ("WindowsPlayer" or "OSXPlayer");
}
