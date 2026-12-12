using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace UniBench.Cli;

internal static class Program
{
    private const string Help = $"""
        UniBench — Unity Player benchmarks

        unibench doctor --project PROJECT [--target win-x64|macos-arm64|ios-arm64] [--backend BACKEND] [--editor-version VERSION]
        unibench build --project PROJECT [--target TARGET] [--backend mono|il2cpp|coreclr] [--allocations] [PLAYER SETTINGS]
                       [--editor-version VERSION] [--out DIRECTORY] [--timeout-seconds SECONDS] [--cache-dir DIRECTORY | --no-cache]
        unibench startup PLAYER [--launches N] [--timeout-seconds SECONDS] [--cooldown-ms N] [--affinity MASK] [--headless] [--out DIRECTORY]
        unibench list (--player PLAYER | --project PROJECT [--backend BACKEND] [PLAYER SETTINGS] | --project PROJECT --in-editor) [--timeout-seconds SECONDS] [--out DIRECTORY]
        unibench run (--player PLAYER | --project PROJECT [--backend BACKEND] [--editor-version VERSION] [PLAYER SETTINGS])
                     [--allocations | --allocation-player PLAYER] [--tracked-memory]
                     (--case ID | --filter GLOB | --all) [--short | --launches N] [--budget SECONDS] [--batches N | --measurement-ms N] [--target-ms N]
                     [--warmup-batches N] [--warmup-ms N] [--frames N] [--warmup-frames N] [--operations N]
                     [--timeout-seconds SECONDS] [--cooldown-ms N] [--affinity MASK] [--headless] [--out DIRECTORY]
        unibench list|run --device DEVICE --player BUNDLE_ID [CASE AND PROFILE OPTIONS]
        unibench run --project PROJECT --in-editor (--case ID | --filter GLOB | --all) [--short] [PROFILE OPTIONS] [--timeout-seconds SECONDS]
        unibench report RUN.json|AUTO.json|SUITE.json [FILE ...] [--format text|md|github|unity]
        unibench codegen BUILD.json|PLAYER METHOD [--cpp | --asm]
        {Codegen.BurstUsage}
        unibench --version
        unibench pilot (BASELINE.json CANDIDATE.json | LIVE COMPARISON OPTIONS) --detect-percent P [--power 0.8] [--max-blocks 200]
        unibench plan BASELINE.json CANDIDATE.json [--baseline-revision REF] [--candidate-revision REF]
        unibench compare --plan PLAN.json (--baseline-player A --candidate-player B | --player PLAYER) [--device DEVICE] [--out DIR] [--ci] [--timeline] [--format md|json]
        unibench compare BASELINE.json CANDIDATE.json [--ci] [--timeline] [--format md|json]
        unibench compare --player PLAYER --baseline-case ID --candidate-case ID [collection and reporting options]
        unibench compare --baseline-player A --candidate-player B (--case ID | --filter GLOB | --all | --startup)
                         [--blocks N] [--seed N] [--threshold-percent P] [--confidence 0.95]
                         [--family-size N] [--allow-change NAME[,NAME...]]
                         [--cooldown-ms N] [--affinity MASK] [--headless] [--out DIR] [--ci] [--timeline] [--format md|json]

        PLAYER is a Windows .exe, a macOS .app, its Contents/MacOS executable, or the build.json from unibench build.
        With --device, PLAYER is an installed iOS benchmark app's bundle ID. Each trial relaunches it in the foreground.
        build defaults to the host target and Mono. build --target ios-arm64 uses IL2CPP and exports an Xcode project for signing and installation.
        PLAYER SETTINGS are options for the player that build or --project makes:
          --il2cpp-config debug|release|master   IL2CPP C++ compiler configuration. Master adds link-time optimization.
          --il2cpp-codegen speed|size            IL2CPP code generation: OptimizeSpeed or OptimizeSize.
          --stripping disabled|minimal|low|medium|high   Managed stripping level.
          --incremental-gc on|off                Mono and IL2CPP incremental garbage collection.
        They change only UniBench's private copy of the project. Unset ones keep the project's values. Every run
        prints the settings its player was built with, and reports flag those that make timings unrepresentative.
        --project builds a player for this machine first, with the Library cache, then runs it. BACKEND defaults to mono.
        --short runs one short launch. By default run plans fresh launches from three pilot launches (--precision-percent 2).
        --budget SECONDS caps elapsed time across the selection, including setup and pilot. Auto defaults to 180 seconds.
        For batch cases, --measurement-ms sets nominal timed work per launch. The batch count is fixed at
        ceil(measurement-ms / target-ms). Warmup, setup, GC and process startup take additional time.
        CoreCLR players count allocations themselves. Mono and IL2CPP release players cannot: build --allocations
        makes an allocation player (a development player compiled with the timed player’s script settings), and run adds one short
        launch of it per batch case for the Allocated column. run --project --allocations builds both players.
        run --tracked-memory adds Unity's tracked memory delta in B/batch. With --project it builds the
        Mono or IL2CPP allocation player. With --player, supply --allocation-player.
        Repeat --case and --filter to select a suite. Compare sets the family size to the number of selected cases.
        The build command enables UNIBENCH for the benchmark player. Manual benchmark builds need the same define.
        Startup defaults to 10 fresh processes. Player timing runs estimate precision unless --short or --launches is supplied. Fixed runs use a
        10 ms batch target, at least 8 warmup batches spanning 500 ms (budget 2 seconds)
        and 20 measured batches per launch. Precision and comparison checks need at least 4.
        Frame cases default to 120 warmup and
        600 measured frames per launch. Operation cases default to 10 operations per launch.
        Both default to 60 seconds per process and normal graphics. --headless adds
        -batchmode -nographics. list and catalog probes always run headless.
        --cooldown-ms idles before each measured launch so the machine settles between processes.
        --affinity pins every player launch to a processor mask, such as 0xFFFF for the first 16 logical processors,
        on Windows. Players inherit it from their first instruction. Runs record the mask, and comparisons require it to match.
        Each command writes evidence under ./artifacts by default.
        Reports pick ns, µs, ms or s per group of values. report --format md prints a Markdown summary
        table with one row per run, in the style of BenchmarkDotNet. report --format github prints the
        customSmallerIsBetter JSON of github-action-benchmark, and --format unity the PerformanceTestResults.json
        of Unity's Performance Testing package. Both give times in nanoseconds per unit.
        run --in-editor measures batch cases in a batch-mode Editor on the project itself, without a copy or a build.
        The Editor must compile with UNIBENCH, from its active build profile, and the project must be closed
        elsewhere. Each case runs once in that process. Editor runs compare only with Editor runs.
        codegen prints generated IL2CPP C++ and native instructions for Windows x64 and macOS arm64
        players on the matching host. Keep the PDB or dSYM next to the generated C++ for --asm.
        """;

    internal static readonly JsonSerializerOptions Json = CreateJsonOptions();

    // Recorded in evidence so a raw run can be traced to the CLI and estimator that collected it.
    internal static readonly string Version = typeof(Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    internal static readonly CliIdentity Collector = CliIdentity.Compiled();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            // Measurement fields are required. A missing tick count must never deserialize as a valid
            // zero-duration batch. Platform-specific requirements are checked against player metadata.
            if (info.Kind == JsonTypeInfoKind.Object && info.Type.Namespace == typeof(SteadyResponse).Namespace)
                foreach (var field in info.Properties)
                {
                    bool optional = (typeof(SteadyResponse).IsAssignableFrom(info.Type) &&
                        field.Name is nameof(SteadyResponse.thermalStateBefore) or nameof(SteadyResponse.thermalStateAfter)) ||
                        (info.Type == typeof(CaseInfo) && field.Name is nameof(CaseInfo.inputId) or nameof(CaseInfo.validationRule));
                    field.IsRequired = !optional;
                    if (optional) field.ShouldSerialize = (_, value) => value is string { Length: > 0 };
                }
        });
        return new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
            WriteIndented = true, IncludeFields = true, AllowDuplicateProperties = false,
            RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
            Converters = { new SteadyResponseConverter() }, TypeInfoResolver = resolver
        };
    }

    private static async Task<int> Main(string[] args)
    {
        // Reports contain µs, ×, → and en dashes. Without this, Windows encodes redirected output with the
        // legacy code page and they arrive garbled in files, pipes and CI logs.
        Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        MeasurementBudget? budget = null;
        try
        {
            if (args.Length == 0 || args[0] is "--help" or "-h" ||
                args is ["doctor" or "build" or "startup" or "run" or "list" or "report", "--help" or "-h"])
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
                int formatAt = Array.IndexOf(reportArgs, "--format");
                string format = formatAt < 0 ? "text" : formatAt + 1 < reportArgs.Length ? reportArgs[formatAt + 1] : "";
                var paths = reportArgs.Where((a, i) => formatAt < 0 || i != formatAt && i != formatAt + 1).ToArray();
                if (paths.Length == 0 || paths.Any(p => p.StartsWith("--", StringComparison.Ordinal)) || format is not ("text" or "md" or "github" or "unity"))
                    throw new ArgumentException("Usage: unibench report RUN.json|AUTO.json|SUITE.json [FILE ...] [--format text|md|github|unity]");
                return SavedReports.Print(paths, format);
            }
            string command = args[0];
            if (command == "pilot") return await Pilot.Command(args[1..]);
            if (command == "plan") return ExperimentPlan.Export(args[1..]);
            if (command == "compare") return await Comparison.Command(args[1..]);
            if (command is "doctor" or "build") return await ProjectBuild.Command(args);
            using var cancel = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
            if (command == "codegen") return await Codegen.Command(args[1..], cancel.Token);
            if (args.Length < 2 || command is not ("startup" or "run" or "list"))
                throw new ArgumentException(Help);

            int launches = command == "startup" ? 10 : 1, timeout = 60;
            bool headless = false;
            int cooldown = 0;
            long? affinity = null;
            string root = "artifacts";
            string? executable = command == "startup" ? args[1] : null;
            string? project = null, backend = null, editorVersion = null, allocationPlayer = null;
            string? deviceId = null;
            double precisionPercent = 2;
            bool shortRun = false, allocations = false, trackedMemory = false, editor = false;
            var selection = new CaseSelection();
            var profile = new SteadyProfile();
            int? measurementMs = null;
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
                    case "--device" when command != "startup": deviceId = Value(); break;
                    case "--player" when command != "startup": executable = Value(); break;
                    case "--project" when command != "startup": project = Value(); break;
                    case "--backend" when command != "startup": backend = Value(); break;
                    case "--editor-version" when command != "startup": editorVersion = Value(); break;
                    case "--short" when command == "run": shortRun = true; break;
                    case "--precision-percent" when command == "run":
                        if (!double.TryParse(Value(), System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture,
                                out precisionPercent) || precisionPercent is <= 0 or >= 100 || !double.IsFinite(precisionPercent))
                            throw new ArgumentException("--precision-percent must be more than 0 and less than 100.");
                        break;
                    case "--budget" when command == "run": budget = new MeasurementBudget(Positive(Value(), 86400)); break;
                    case "--measurement-ms" when command == "run": measurementMs = Positive(Value(), 10000000); break;
                    case "--in-editor" when command != "startup": editor = true; break;
                    case "--allocations" when command == "run": allocations = true; break;
                    case "--tracked-memory" when command == "run": trackedMemory = true; break;
                    case "--allocation-player" when command == "run": allocationPlayer = Value(); break;
                    case "--case" when command == "run": selection.Ids.Add(Value()); break;
                    case "--filter" when command == "run": selection.Filters.Add(Value()); break;
                    case "--all" when command == "run" && !selection.All: selection.All = true; break;
                    case "--timeout-seconds": timeout = Positive(Value(), 86400); break;
                    case "--cooldown-ms" when command != "list":
                        cooldown = int.TryParse(Value(), out int c) && c is >= 0 and <= 600000 ? c :
                            throw new ArgumentException("Expected an integer from 0 to 600000 for --cooldown-ms.");
                        break;
                    case "--affinity" when command != "list": affinity = LaunchAffinity.Parse(Value()); break;
                    case "--headless": headless = true; break;
                    case "--out": root = Value(); break;
                    default: throw new ArgumentException($"Unknown option '{key}'.");
                }
            }
            // Listing never needs graphics.
            if (command == "list") headless = true;
            if (shortRun && seen.Contains("--launches")) throw new ArgumentException("Choose --short or --launches.");
            bool auto = command == "run" && !editor && !shortRun && !seen.Contains("--launches");
            if (!auto && seen.Contains("--precision-percent")) throw new ArgumentException("--precision-percent requires automatic player timing.");
            if (shortRun || auto) ProfileOptions.Preset(profile, shortRun, seen);
            if (shortRun) launches = 1;
            if (auto) budget ??= new MeasurementBudget(180);
            budget?.Arm(cancel);
            ProfileOptions.ApplyMeasurementTime(profile, measurementMs, seen);
            if (project != null && executable != null) throw new ArgumentException("Choose either --player or --project.");
            if (deviceId != null)
            {
                if (executable == null || project != null || seen.Contains("--headless") || affinity != null ||
                    allocations || trackedMemory || allocationPlayer != null || editor)
                    throw new ArgumentException("--device runs an installed --player BUNDLE_ID on iOS with normal graphics and no allocation player or CPU affinity.");
                IosDevice.ValidateBundle(executable);
                headless = false;
            }
            if (editor)
            {
                if (project == null) throw new ArgumentException("--in-editor runs the cases in the Editor of --project.");
                var unsupported = seen.Intersect(["--backend", "--allocations", "--allocation-player", "--tracked-memory", "--launches", "--cooldown-ms", "--headless"]).ToList();
                if (unsupported.Count > 0 || !playerSettings.IsEmpty)
                    throw new ArgumentException($"--in-editor runs every case once in one Editor process, without a build. Leave out {string.Join(", ", unsupported.DefaultIfEmpty("player settings"))}.");
                if (command == "run") selection.Validate();
                if (!profile.IsValid()) throw new ArgumentException("Invalid measurement profile.");
                LaunchAffinity.Apply(affinity);
                // The Editor starts, imports changes and compiles before it measures, so the default bounds the whole process.
                return await EditorRuns.Execute(command, project, editorVersion, selection, profile,
                    seen.Contains("--timeout-seconds") ? timeout : EditorRuns.DefaultTimeoutSeconds, root, cancel.Token);
            }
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
            bool CooldownsExceedBudget(int cases)
            {
                long count = (auto ? AutoRun.MinimumTotalLaunches : launches) * (long)cases;
                if (budget?.CooldownLimit(count, cooldown) is not string reason) return false;
                Console.Error.WriteLine(reason);
                return true;
            }
            if (CooldownsExceedBudget(Math.Max(1, selection.Ids.Distinct().Count()))) return ExitCodes.Undecided;
            // Build first, so one command goes from source to results. Build progress goes to stderr.
            if (project != null)
            {
                executable = await ProjectBuild.PlayerFor(project, backend, editorVersion, root, 1800, playerSettings, cancel.Token);
                if ((allocations || trackedMemory) && backend != "coreclr")
                    allocationPlayer = await ProjectBuild.PlayerFor(project, backend, editorVersion, root, 1800, playerSettings, cancel.Token, allocations: true);
            }
            // After any build, so Unity's import and compilation keep every core.
            LaunchAffinity.Apply(affinity);
            var device = deviceId == null ? null : await IosDevice.Resolve(deviceId, cancel.Token);
            using var reservation = device?.Reserve();
            var player = device == null ? await ResolvePlayer(executable!) : new PlayerTarget(executable!);
            var allocation = allocationPlayer == null ? null : await ResolvePlayer(allocationPlayer);
            string directory = Path.GetFullPath(Path.Combine(root, $"{command}-{Guid.NewGuid():N}"));
            Directory.CreateDirectory(directory);
            async Task<int> MeasureCase(string id, string location)
            {
                int code = auto
                    ? await AutoRun.Execute(player, id, profile, timeout, headless, location, cancel.Token, cooldown, allocation, trackedMemory, device, budget!, precisionPercent / 100, seen)
                    : await Steady.Execute("run", player, id, profile, launches, timeout, headless, location, cancel.Token, cooldown, allocation, trackedMemory, device);
                return budget?.Expired == true ? budget.Report(false) : code;
            }
            if (selection.IsSuite)
            {
                var cases = await selection.Discover(player, Path.Combine(directory, "catalog"), timeout, cancel.Token, device);
                if (CooldownsExceedBudget(cases.Length)) return ExitCodes.Undecided;
                string index = SuiteIndex.Write(directory, cases);
                Console.WriteLine(index);
                if (auto)
                    for (int i = 0; i < cases.Length; i++)
                        PrecisionReport.Pending(SuiteIndex.CaseDirectory(directory, i), cases[i], profile, precisionPercent / 100);
                int status = 0;
                var completed = new List<int>();
                for (int i = 0; i < cases.Length; i++)
                {
                    var location = Directory.CreateDirectory(SuiteIndex.CaseDirectory(directory, i)).FullName;
                    try
                    {
                        int code = await MeasureCase(cases[i], location);
                        if (code == 0) completed.Add(i);
                        else if (status == 0 || code == ExitCodes.Failure) status = code;
                    }
                    // One failed case must not hide the others. Only cancellation stops the suite.
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        Console.Error.WriteLine($"{cases[i]}: {error.Message}");
                        status = ExitCodes.Failure;
                    }
                    if (cancel.IsCancellationRequested)
                    {
                        status = budget?.Expired == true ? ExitCodes.Undecided : 130;
                        break;
                    }
                }
                // A BenchmarkDotNet-style summary of the suite, with ratios for grouped cases. Failed cases
                // are left out and named, so one failure does not hide the other results.
                if (auto) SavedReports.Print([index], "md");
                else if (completed.Count > 0)
                {
                    Console.WriteLine();
                    Markdown.Report(completed.Select(i => Path.Combine(SuiteIndex.CaseDirectory(directory, i), "run.json"))
                        .SelectMany(SuiteIndex.ReportRuns));
                    if (completed.Count < cases.Length)
                        Console.WriteLine($"Failed and left out: {string.Join(", ", cases.Where((_, i) => !completed.Contains(i)))}");
                }
                return status;
            }
            if (command == "run") return await MeasureCase(selection.Ids.Single(), directory);
            if (command != "startup")
                return await Steady.Execute(command, player, selection.Ids.FirstOrDefault() ?? "", profile, launches, timeout, headless, directory, cancel.Token, cooldown,
                    allocation, trackedMemory, device);
            string file = Path.Combine(directory, "run.json");
            var run = new Run(FileFormat.Version, StartupMetric, Stopwatch.Frequency,
                player.Path, RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString(),
                DateTimeOffset.UtcNow, launches, timeout, headless, [], Version, cooldown, LaunchAffinity.Observed(), Collector: Collector, ExpectedGuid: player.BuildGuid);
            RunArchive.Header(file, run);
            Console.WriteLine(file);
            for (int i = 1; i <= launches; i++)
            {
                var trial = await Startup.Measure(run, i, directory, cancel.Token);
                RunArchive.Append(file, i, trial);
                if (trial.Error != null)
                {
                    Console.Error.WriteLine($"Launch {i}: {trial.Error}");
                    return cancel.IsCancellationRequested ? ExitCodes.Interrupted : ExitCodes.Failure;
                }
            }
            using var saved = RunArchive.Open(file);
            return Summarize(saved.RootElement.Deserialize<Run>(Json)!);
        }
        catch (OperationCanceledException) { return budget?.Expired == true ? budget.Report(false) : 130; }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return ExitCodes.Failure;
        }
    }

    internal static int Positive(string value, int maximum) =>
        int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int n) && n >= 1 && n <= maximum ? n :
            throw new ArgumentException($"Expected an integer from 1 to {maximum}, got '{value}'.");

    internal static async Task<PlayerTarget> ResolvePlayer(string path)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Player launches currently target Windows and macOS.");
        path = Path.GetFullPath(path);
        // The build.json that unibench build prints.
        var target = new PlayerTarget(path);
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            target = ProjectBuild.ReadPlayer(path);
        path = target.Path;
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
        return File.Exists(path) ? target with { Path = path } : throw new FileNotFoundException($"Player does not exist: {path}");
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

    internal static double[] StartupObservations(Run run, HashSet<string>? tokens = null)
    {
        FileFormat.Check(run.Type, run.Schema, FileFormat.StartupRun, run.Executable);
        if (run.Metric != StartupMetric || run.Frequency <= 0)
            throw new InvalidDataException($"Unsupported startup run: this CLI reads metric {StartupMetric}.");
        if (run.Trials.FirstOrDefault(t => t.Error != null) is { } failed)
            throw new InvalidDataException($"Incomplete run. Launch {failed.Index} failed: {failed.Error}");
        if (run.Launches < 1 || run.Trials.Count != run.Launches || run.Trials.Where((t, i) =>
            t.Index != i + 1 || t.Ticks is null or <= 0 || t.Player == null || t.ExitCode != 0).Any())
            throw new InvalidDataException($"Incomplete run: {run.Trials.Count} of {run.Launches} launches recorded. Inspect the trial records and player logs.");
        tokens ??= new(StringComparer.OrdinalIgnoreCase);
        foreach (var trial in run.Trials)
        {
            trial.Player!.Validate(run.ExpectedGuid);
            Evidence.CheckLaunchToken(trial.Token, tokens);
        }
        if (run.Trials.Select(t => t.Player).Distinct().Count() != 1)
            throw new InvalidDataException("Player metadata changed between launches.");
        return run.Trials.Select(t => t.Ticks!.Value * 1000.0 / run.Frequency).ToArray();
    }

    internal static int Summarize(Run run)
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

internal sealed record CliIdentity(string Version, string Commit, string Worktree, Guid ModuleId)
{
    internal static CliIdentity Compiled()
    {
        var assembly = typeof(Program).Assembly;
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(a => a.Key, a => a.Value);
        return new(Program.Version, metadata.GetValueOrDefault("UniBenchCommit") ?? "",
            metadata.GetValueOrDefault("UniBenchWorktree") ?? "unknown", assembly.ManifestModule.ModuleVersionId);
    }
}

// BenchmarkChanges hashes the uncommitted content of a dirty benchmark checkout (see SourceCheckout).
// PackageSources records the Git state of local file: packages that live outside the benchmark repository,
// whose edits its own worktree state cannot see. One "name=commit (state[, changes])" entry per package,
// ordered by name and separated by "; ".
internal sealed record BuildSource(string BenchmarkCommit, string BenchmarkWorktree, string BuilderVersion = "",
    string BuilderCommit = "", string BuilderWorktree = "", string BuilderModuleId = "",
    string BenchmarkChanges = "", string PackageSources = "", string StagedInputs = "")
{
    // Release and allocation builds may use different builders and GUIDs for the same benchmark.
    private static bool IsDigest(string value) => value.Length == 71 && value.StartsWith("sha256:", StringComparison.Ordinal) &&
        value.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0;

    internal bool SameBenchmark(BuildSource? other) => other != null &&
        IsDigest(StagedInputs) && StagedInputs == other.StagedInputs &&
        BenchmarkCommit == other.BenchmarkCommit && BenchmarkWorktree == other.BenchmarkWorktree &&
        BenchmarkChanges == other.BenchmarkChanges && PackageSources == other.PackageSources;

    internal static BuildSource Capture(string project, CliIdentity? builder = null) =>
        Capture(project, builder, out _, out _);

    internal static BuildSource Capture(string project, CliIdentity? builder, out byte[]? patch, out string[]? untracked)
    {
        var source = UniBench.Build.SourceCheckout.ReadState(project, out patch, out untracked);
        return new(source.Commit, source.Worktree, builder?.Version ?? "", builder?.Commit ?? "",
            builder?.Worktree ?? "", builder?.ModuleId.ToString() ?? "", source.Changes, ExternalPackages(project));
    }

    internal static string ExternalPackages(string project)
    {
        string manifest = Path.Combine(project, "Packages", "manifest.json");
        if (!File.Exists(manifest)) return "";
        string? projectRoot = UniBench.Build.SourceCheckout.Root(project);
        List<string> entries = [];
        using var document = JsonDocument.Parse(File.ReadAllText(manifest),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!document.RootElement.TryGetProperty("dependencies", out var dependencies) || dependencies.ValueKind != JsonValueKind.Object)
            return "";
        foreach (var dependency in dependencies.EnumerateObject().OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            if (dependency.Value.GetString() is not { } value || !value.StartsWith("file:", StringComparison.Ordinal)) continue;
            string path = Path.GetFullPath(Path.Combine(project, "Packages", value["file:".Length..]));
            if (File.Exists(path))
            {
                // ProjectStage copies a file: archive by content. Its directory can be outside Git.
                using var archive = File.OpenRead(path);
                entries.Add($"{dependency.Name}=archive (sha256:{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(archive))})");
                continue;
            }
            if (!Directory.Exists(path)) continue;
            string? root = UniBench.Build.SourceCheckout.Root(path);
            // Packages inside the benchmark repository are already covered by its worktree state.
            if (root != null && projectRoot != null && Path.GetFullPath(root) == Path.GetFullPath(projectRoot)) continue;
            var state = UniBench.Build.SourceCheckout.ReadState(path);
            string detail = state.Changes.Length > 0 ? $"{state.Worktree}, {state.Changes}" : state.Worktree;
            entries.Add($"{dependency.Name}={state.Commit} ({detail})".Replace("= (", "=(", StringComparison.Ordinal));
        }
        return string.Join("; ", entries);
    }

    internal static BuildSource? From(PlayerSourceMetadata data) => string.IsNullOrEmpty(data.benchmarkWorktree) ? null :
        new(data.benchmarkCommit, data.benchmarkWorktree, data.builderVersion, data.builderCommit, data.builderWorktree, data.builderModuleId,
            data.benchmarkChanges, data.packageSources, data.stagedInputs);
}

internal sealed record Run(int Schema, string Metric, long Frequency, string Executable, string HostOs,
    string HostArchitecture, DateTimeOffset StartedUtc, int Launches, int TimeoutSeconds, bool Headless, List<Trial> Trials,
    string Tool, int CooldownMs, string Affinity, Pairing? Pairing = null, CliIdentity? Collector = null, Guid? ExpectedGuid = null)
{
    [System.Text.Json.Serialization.JsonPropertyOrder(-1), System.Text.Json.Serialization.JsonRequired]
    public string Type { get; init; } = FileFormat.StartupRun;
}
internal sealed record PlayerTarget(string Path, Guid? BuildGuid = null, string? Backend = null, string? Toolchain = null,
    Dictionary<string, string>? CppSourceHashes = null)
{
    internal static Guid ParseGuid(string? value) => Guid.TryParse(value, out var guid) && guid != Guid.Empty
        ? guid : throw new InvalidDataException($"Invalid player build GUID: '{value}'.");

    internal static void Verify(Guid? expected, string? actual)
    {
        var guid = ParseGuid(actual);
        if (expected.HasValue && guid != expected)
            throw new InvalidDataException($"Build manifest GUID {expected} differs from observed player GUID {actual}.");
    }
}
internal sealed record Trial(int Index, string Token, long? Ticks, PlayerInfo? Player, int? ExitCode, string? Error, int? Sequence = null);
internal sealed record BuildSettings(string Il2cppCompilerConfiguration, string Il2cppCodeGeneration,
    string ManagedStrippingLevel, string IncrementalGc, string BurstSafetyChecks, string ManagedCodeVariant);

internal sealed record PlayerInfo(string Backend, string Unity, string BuildGuid, string Platform, string Cpu, bool Development,
    string Scripts, string Burst, BuildSettings BuildSettings, BuildSource? Provenance = null)
{
    internal void Validate(Guid? expectedGuid = null)
    {
        if (string.IsNullOrWhiteSpace(Cpu) || Cpu.Trim().ToLowerInvariant() is "unknown" or "n/a" or "unrecorded")
            throw new InvalidDataException("Missing player CPU.");
        if (Backend is not ("mono" or "il2cpp" or "coreclr") || Burst is not ("enabled" or "disabled" or "absent") ||
            Scripts is not ("release" or "debug") || string.IsNullOrWhiteSpace(Unity) ||
            Platform is not ("IPhonePlayer" or "WindowsPlayer" or "OSXPlayer" or "WindowsEditor" or "OSXEditor"))
            throw new InvalidDataException("Invalid Unity player metadata.");
        if (IsEditor)
        {
            if (BuildGuid != "editor" || expectedGuid.HasValue)
                throw new InvalidDataException("Expected the Editor build identity.");
        }
        else PlayerTarget.Verify(expectedGuid, BuildGuid);
        if (BuildSettings == null) throw new InvalidDataException("Missing player build settings.");
        static void Check(bool valid, string field, string value)
        {
            if (!valid && value != "unrecorded") throw new InvalidDataException($"Invalid player {field}: '{value}'.");
        }
        var s = BuildSettings;
        Check(Backend == "il2cpp" ? s.Il2cppCompilerConfiguration is "Release" or "Master" or "Debug" : s.Il2cppCompilerConfiguration == "not-applicable",
            "il2cppCompilerConfiguration", s.Il2cppCompilerConfiguration);
        Check(Backend == "il2cpp" ? s.Il2cppCodeGeneration is "OptimizeSize" or "OptimizeSpeed" : s.Il2cppCodeGeneration == "not-applicable",
            "il2cppCodeGeneration", s.Il2cppCodeGeneration);
        var version = Unity.Split('.');
        if (version.Length < 2 || !int.TryParse(version[0], out int major) || !int.TryParse(version[1], out int minor))
            throw new InvalidDataException($"Invalid Unity version: '{Unity}'.");
        bool supportsVariant = !IsEditor && (major > 6000 || major == 6000 && minor >= 6);
        if (!(supportsVariant ? s.ManagedCodeVariant is "Release" or "Instrumented" or "Checked" or "Debug" or "unrecorded"
                              : s.ManagedCodeVariant == "not-applicable"))
            throw new InvalidDataException($"Invalid player managedCodeVariant: '{s.ManagedCodeVariant}'.");
        Check(IsEditor ? s.ManagedStrippingLevel == "not-applicable" : s.ManagedStrippingLevel is "Disabled" or "Minimal" or "Low" or "Medium" or "High",
            "managedStrippingLevel", s.ManagedStrippingLevel);
        Check(!IsEditor && Backend == "coreclr" ? s.IncrementalGc == "not-applicable" : s.IncrementalGc is "enabled" or "disabled",
            "incrementalGc", s.IncrementalGc);
        Check(Burst == "enabled" ? s.BurstSafetyChecks is "enabled" or "disabled" or "unknown" : s.BurstSafetyChecks == "not-applicable",
            "burstSafetyChecks", s.BurstSafetyChecks);
    }

    // A batch-mode Editor from run --in-editor, not a player.
    public bool IsEditor => Platform is "WindowsEditor" or "OSXEditor";
}
