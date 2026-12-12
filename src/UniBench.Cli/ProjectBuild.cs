using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml.Linq;

namespace UniBench.Cli;

// The settings the editor stamps into StreamingAssets at build time.
internal sealed record BuildStamp(string Il2cppCompilerConfiguration, string Il2cppCodeGeneration, string ManagedStrippingLevel, string IncrementalGc, string ManagedCodeVariant);

internal sealed record BuildReceipt(string Unity, string BuildGuid, string Backend, string Target, string[] Scenes, bool GeneratedScene,
    bool Allocations, string[] WorkloadScripts);

internal static class ProjectBuild
{
    private static string NativeTarget => OperatingSystem.IsWindows() ? "win-x64" : "macos-arm64";
    internal const string DefaultPipeline = "1.0.1";

    internal static async Task<int> Command(string[] args)
    {
        bool build = args[0] == "build";
        var options = new Dictionary<string, string>();
        bool noCache = false, allocations = false;
        var settings = new PlayerSettingsOptions();
        for (int i = 1; i < args.Length; i++)
        {
            string key = args[i];
            if (build && settings.TryApply(key, () => ++i < args.Length && !args[i].StartsWith("--") ? args[i] :
                    throw new ArgumentException("Missing value for " + key))) continue;
            if (build && key == "--no-cache" && !noCache) { noCache = true; continue; }
            if (build && key == "--allocations" && !allocations) { allocations = true; continue; }
            if (!(key is "--project" or "--target" or "--backend" or "--editor-version" ||
                (build && key is ("--out" or "--timeout-seconds" or "--cache-dir"))))
                throw new ArgumentException("Unknown project option: " + key);
            if (++i >= args.Length || args[i].StartsWith("--") || !options.TryAdd(key, args[i]))
                throw new ArgumentException("Missing value or repeated option: " + key);
        }
        if (noCache && options.ContainsKey("--cache-dir"))
            throw new ArgumentException("Choose either --no-cache or --cache-dir.");
        string project = options.GetValueOrDefault("--project") ?? throw new ArgumentException("Specify --project");
        string target = options.GetValueOrDefault("--target", NativeTarget);
        string? backend = options.GetValueOrDefault("--backend");
        if (build) settings.Validate(backend ??= target == "ios-arm64" ? "il2cpp" : "mono");
        if (!int.TryParse(options.GetValueOrDefault("--timeout-seconds", "1800"), out int seconds) || seconds is < 1 or > 86400)
            throw new ArgumentException("--timeout-seconds must be between 1 and 86400 seconds.");
        using var interrupt = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; interrupt.Cancel(); };
        Console.CancelKeyPress += handler;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(interrupt.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            var info = await ProjectDoctor.Inspect(project, target, backend, options.GetValueOrDefault("--editor-version"), deadline.Token);
            if (!build)
            {
                Console.WriteLine(JsonSerializer.Serialize(info, Program.Json));
                return info.Backends.Any(b => b.Status == "candidate") ? ExitCodes.Success : ExitCodes.Failure;
            }
            var lane = info.Backends.Single();
            if (lane.Reason != null) throw new InvalidOperationException(lane.Reason);
            Console.WriteLine(await Build(info, lane, options.GetValueOrDefault("--out", "artifacts"), seconds,
                options.GetValueOrDefault("--cache-dir"), noCache, allocations, settings, deadline.Token));
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine(interrupt.IsCancellationRequested ? "Cancelled." : $"Timed out after {seconds} seconds.");
            return interrupt.IsCancellationRequested ? ExitCodes.Interrupted : ExitCodes.Failure;
        }
        catch (Exception error) when (!build && error is IOException or JsonException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { status = "unavailable", project, target, backend, reason = error.Message }, Program.Json));
            return ExitCodes.Failure;
        }
        finally { Console.CancelKeyPress -= handler; }
    }

    // Builds a player for run or list --project, with the default Library cache, and returns its manifest.
    // With allocations, the player is the development player that counts allocations.
    internal static async Task<string> PlayerFor(string project, string? backend, string? editorVersion, string root,
        int seconds, PlayerSettingsOptions settings, CancellationToken cancel, bool allocations = false)
    {
        string target = NativeTarget;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            var info = await ProjectDoctor.Inspect(project, target, backend ?? "mono", editorVersion, deadline.Token);
            var lane = info.Backends.Single();
            if (lane.Reason != null) throw new InvalidOperationException(lane.Reason);
            settings.Validate(lane.Backend);
            string manifest = await Build(info, lane, root, seconds, null, false, allocations, settings, deadline.Token);
            Console.Error.WriteLine("Built " + manifest);
            return manifest;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new TimeoutException($"The build timed out after {seconds} seconds.");
        }
    }

    internal static string DataDirectory(string player) =>
        Path.GetExtension(player).Equals(".app", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(player, "Contents", "Resources", "Data")
            : Path.Combine(Path.GetDirectoryName(player)!, Path.GetFileNameWithoutExtension(player) + "_Data");

    // A build manifest names its player relative to itself, so a copied build directory still works.
    internal static PlayerTarget ReadPlayer(string manifest)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(manifest), new JsonDocumentOptions { AllowDuplicateProperties = false });
        var (type, schema) = FileFormat.Header(doc.RootElement);
        FileFormat.Check(type, schema, FileFormat.Build, manifest);
        if (doc.RootElement.TryGetProperty("xcodeProjectRelativePath", out _))
            throw new InvalidDataException("This manifest describes an iOS Xcode export. Install the signed app, then pass --device DEVICE --player BUNDLE_ID.");
        return doc.RootElement.TryGetProperty("playerRelativePath", out var relative) && relative.GetString() is { Length: > 0 } path && !Path.IsPathRooted(path)
            && doc.RootElement.TryGetProperty("buildGuid", out var id)
            ? new(Path.GetFullPath(path, Path.GetDirectoryName(manifest)!), PlayerTarget.ParseGuid(id.GetString()),
                doc.RootElement.TryGetProperty("backend", out var backend) ? backend.GetString() : null,
                doc.RootElement.TryGetProperty("toolchain", out var toolchain) ? toolchain.GetString() : null,
                doc.RootElement.TryGetProperty("cppSourceHashes", out var hashes) ? hashes.Deserialize<Dictionary<string, string>>() : null)
            : throw new InvalidDataException("Missing player path or build GUID: " + manifest);
    }

    private static async Task<string> Build(Diagnosis info, Capability lane, string root, int seconds,
        string? cacheRoot, bool noCache, bool allocations, PlayerSettingsOptions requested, CancellationToken cancel)
    {
        bool ios = info.Target == "ios-arm64";
        if (allocations && ios) throw new ArgumentException("iOS export supports release players only.");
        if (allocations)
        {
            if (lane.Backend == "coreclr")
                throw new ArgumentException("CoreCLR players count allocations themselves. Build without --allocations.");
            string development = lane.Variation.Replace("_player_nondevelopment_", "_player_development_", StringComparison.Ordinal);
            if (!Directory.Exists(development))
                throw new InvalidOperationException($"Development player variation missing: {development}. An allocation player is a development player.");
        }
        string variant = allocations ? "-allocations" : "";
        string directory = Path.GetFullPath(Path.Combine(root, $"build-{info.Target}-{lane.Backend}{variant}-{Guid.NewGuid():N}"));
        var timer = Stopwatch.StartNew();
        using var workspace = await BuildWorkspace.Open(info, lane.Backend, directory, cacheRoot, noCache, cancel);
        Directory.CreateDirectory(directory);
        Console.Error.WriteLine("Build logs: " + directory);
        Console.Error.WriteLine($"Unity Library cache: {workspace.Status} {workspace.Entry}".TrimEnd());
        try
        {
            var source = BuildSource.Capture(info.Project, Program.Collector);
            string project = ProjectStage.Create(info.Project, workspace.Scratch, info.SelectedEditor, info.SelectedEditor != info.PinnedEditor, cancel);
            if (source != BuildSource.Capture(info.Project, Program.Collector, out var patch, out var untracked))
                throw new IOException("The project Git revision or worktree state changed during staging. Retry the build.");
            source = source with { StagedInputs = ProjectStage.Fingerprint(project, cancel) };
            string? sourceChanges = SaveSourceChanges(source, directory, patch, untracked);
            string player = ios ? Path.Combine(directory, "Xcode") : Path.Combine(directory, "player", info.Target == "win-x64" ? "Benchmark.exe" : "Benchmark.app");
            Directory.CreateDirectory(Path.GetDirectoryName(player)!);
            string receipt = Path.Combine(directory, "editor-report.json");
            Program.Save(Path.Combine(project, "unibench-request.json"), new
            {
                info.Target, lane.Backend, output = player, receipt, allocations,
                provenanceJson = JsonSerializer.Serialize(source, Program.Json),
                il2cppCompilerConfiguration = requested.Il2cppCompilerConfiguration ?? "",
                il2cppCodeGeneration = requested.Il2cppCodeGeneration ?? "",
                managedStrippingLevel = requested.ManagedStrippingLevel ?? "",
                incrementalGc = requested.IncrementalGc ?? ""
            });
            var dependencies = ProjectStage.ReadObject(Path.Combine(project, "Packages", "manifest.json"))["dependencies"]!;
            List<string> install = ["pipeline", "install", "--project-path", project, "--json", "--non-interactive"];
            if (dependencies[ProjectStage.Pipeline] == null)
                install.AddRange(["--version", DefaultPipeline]);
            using var installation = JsonDocument.Parse(await ProjectDoctor.Unity(install.ToArray(), cancel, Path.Combine(directory, "pipeline-install.log")));
            string? pipelinePackage = installation.RootElement.GetProperty("data").GetProperty("version").GetString();
            Console.Error.WriteLine($"Building {info.Target} {lane.Backend}{(allocations ? " allocation player" : "")} with Unity {info.SelectedEditor}.");
            // On macOS the Unity CLI requires the .app bundle rather than Contents/MacOS/Unity.
            string editorPath = OperatingSystem.IsMacOS() ? Path.GetFullPath(Path.Combine(info.EditorPath, "..", "..", "..")) : info.EditorPath;
            List<string> build = ["run", project, "--editor-path", editorPath, "--timeout", seconds.ToString(),
                "--log-file", Path.Combine(directory, "editor.log"), "--no-tail", "--json", "--non-interactive"];
            if (ios)
                build.AddRange(["--", "-buildTarget", "iOS", "-executeMethod", "UniBench.BuildTools.BenchmarkBuild.ExportIos"]);
            else
                build.AddRange(["--command", "unibench_build"]);
            await ProjectDoctor.Unity(build.ToArray(), cancel, Path.Combine(directory, "pipeline-build.log"));
            var report = JsonSerializer.Deserialize<BuildReceipt>(await File.ReadAllTextAsync(receipt, cancel), Program.Json);
            if (report == null || report.Unity != info.SelectedEditor || report.Target != info.Target ||
                report.Backend != lane.Backend || report.Scenes.Length == 0 ||
                report.Allocations != allocations || (allocations && report.WorkloadScripts.Length == 0))
                throw new InvalidDataException("Unity build report does not match the requested build.");

            var guid = PlayerTarget.ParseGuid(report.BuildGuid);
            string streamingAssets = ios ? Path.Combine(player, "Data", "Raw") :
                Path.Combine(DataDirectory(player), "StreamingAssets");
            string stampDirectory = Path.Combine(streamingAssets, "com.akeit0.unibench");
            string sourcePath = Path.Combine(stampDirectory, "provenance.json");
            if (!File.Exists(sourcePath) || JsonSerializer.Deserialize<BuildSource>(await File.ReadAllTextAsync(sourcePath, cancel), Program.Json) != source)
                throw new InvalidDataException("Packaged player provenance differs from the original build inputs.");

            if (ios)
            {
                string xcodeProject = Path.Combine(player, "Unity-iPhone.xcodeproj");
                if (!File.Exists(Path.Combine(xcodeProject, "project.pbxproj")))
                    throw new InvalidDataException("Unity did not export the iOS Xcode project.");
                string stampPath = Path.Combine(stampDirectory, "build-settings.json");
                var iosStamp = JsonSerializer.Deserialize<BuildStamp>(await File.ReadAllTextAsync(stampPath, cancel), Program.Json)
                    ?? throw new InvalidDataException("Missing iOS player build settings.");
                requested.Verify(iosStamp);
                await workspace.PublishLibrary(cancel);
                string export = Path.Combine(directory, "build.json");
                Program.Save(export, new { type = FileFormat.Build, schema = FileFormat.Version, status = "exported", tool = Program.Version, builder = Program.Collector, provenance = source, sourceChanges, pipelinePackage, createdUtc = DateTimeOffset.UtcNow,
                    info.Project, info.PinnedEditor, info.SelectedEditor, info.EditorPath, info.UnityCli, info.Target, info.Architecture,
                    lane.Backend, lane.Toolchain, report.BuildGuid, report.Scenes, report.GeneratedScene, xcodeProjectRelativePath = Path.GetRelativePath(directory, xcodeProject),
                    buildSettings = iosStamp, buildElapsedMs = timer.ElapsedMilliseconds, libraryCache = new { status = workspace.Status, directory = workspace.Entry } });
                return export;
            }
            await VerifyArchitecture(player, info.Target);
            bool canLaunch = info.Target == "win-x64" ? OperatingSystem.IsWindows() :
                OperatingSystem.IsMacOS() && RuntimeInformation.OSArchitecture == Architecture.Arm64;
            CatalogResponse? observed = null;
            if (canLaunch)
            {
                var target = (await Program.ResolvePlayer(player)) with { BuildGuid = guid };
                observed = await Steady.Catalog(target, Path.Combine(directory, "verification"), 60, true, cancel);
                var p = observed.player;
                var reported = BuildSource.From(p.provenance);
                if (reported != source) throw new InvalidDataException("Launched player provenance differs from the packaged stamp.");
                if (p.backend != lane.Backend || p.unity != report.Unity || p.development != allocations || p.scripts != BuildSettingsMetadata.ExpectedScripts(p.buildSettings.managedCodeVariant) ||
                    p.platform != (info.Target == "win-x64" ? "WindowsPlayer" : "OSXPlayer"))
                    throw new InvalidDataException("Launched player metadata does not match Unity's build report.");
            }
            string settingsPath = Path.Combine(stampDirectory, "build-settings.json");
            if (!File.Exists(settingsPath))
                throw new InvalidDataException("The player has no UniBench build settings stamp. Build it with the UniBench package from this checkout.");
            var stamp = JsonSerializer.Deserialize<BuildStamp>(await File.ReadAllTextAsync(settingsPath, cancel), Program.Json)
                ?? throw new InvalidDataException("Empty UniBench build settings stamp: " + settingsPath);
            requested.Verify(stamp);
            // Burst safety checks are known only at run time, so the stamp leaves them out.
            var settings = new BuildSettings(stamp.Il2cppCompilerConfiguration, stamp.Il2cppCodeGeneration, stamp.ManagedStrippingLevel,
                stamp.IncrementalGc, observed?.player.buildSettings.burstSafetyChecks ?? "unknown", stamp.ManagedCodeVariant);
            if (observed != null && settings != Steady.Settings(observed.player))
                throw new InvalidDataException("Launched player settings differ from the packaged build settings.");
            string manifest = Path.Combine(directory, "build.json");
            var cppSourceHashes = lane.Backend == "il2cpp" ? Codegen.CaptureSourceHashes(player, cancel) : null;
            Console.Error.WriteLine(Steady.SettingsLine(lane.Backend, allocations, observed?.player.scripts, settings, observed?.player.burst));
            await workspace.PublishLibrary(cancel);
            Program.Save(manifest, new { type = FileFormat.Build, schema = FileFormat.Version, status = canLaunch ? "verified" : "built", tool = Program.Version, builder = Program.Collector, provenance = source, sourceChanges, player,
                playerRelativePath = Path.GetRelativePath(directory, player), cppSourceHashes, pipelinePackage, createdUtc = DateTimeOffset.UtcNow,
                info.Project, info.PinnedEditor, info.SelectedEditor, info.EditorPath, info.UnityCli, info.Target, info.Architecture,
                lane.Backend, lane.Toolchain, report.BuildGuid, report.Scenes, report.GeneratedScene, allocations, report.WorkloadScripts,
                buildElapsedMs = timer.ElapsedMilliseconds, libraryCache = new { status = workspace.Status, directory = workspace.Entry },
                buildSettings = settings, observedPlayer = observed?.player, cases = observed?.cases });
            return manifest;
        }
        // A failed build usually still leaves a valid import, for example after a compile error. Keep it
        // so the next attempt does not reimport the project. A cancelled build may have killed Unity mid-write.
        catch (Exception) when (!cancel.IsCancellationRequested)
        {
            workspace.KeepLibraryAfterFailure();
            throw;
        }
    }

    private static async Task VerifyArchitecture(string player, string target)
    {
        if (target == "win-x64")
        {
            using var file = File.OpenRead(player);
            using var pe = new PEReader(file);
            if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64) throw new InvalidDataException("Expected an x64 Windows player.");
            return;
        }
        string executable;
        if (OperatingSystem.IsMacOS()) executable = (await Program.ResolvePlayer(player)).Path;
        else
        {
            var plist = XDocument.Load(Path.Combine(player, "Contents", "Info.plist"));
            var name = plist.Descendants("key").Single(k => k.Value == "CFBundleExecutable").ElementsAfterSelf().First().Value;
            if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name)) throw new InvalidDataException("Invalid macOS bundle executable.");
            executable = Path.Combine(player, "Contents", "MacOS", name);
        }
        using var binary = new BinaryReader(File.OpenRead(executable));
        if (binary.ReadUInt32() != 0xfeedfacf || binary.ReadUInt32() != 0x0100000c)
            throw new InvalidDataException("Expected an arm64 Mach-O player.");
    }

    // Keep the exact tracked patch and untracked paths used for the fingerprint beside the build.
    private static string? SaveSourceChanges(BuildSource source, string directory, byte[]? patch, string[]? untracked)
    {
        if (patch == null || untracked == null) return null;
        File.WriteAllBytes(Path.Combine(directory, "source-changes.patch"), patch);
        string path = Path.Combine(directory, "source-changes.json");
        Program.Save(path, new { type = FileFormat.SourceChanges, schema = FileFormat.Version, commit = source.BenchmarkCommit, changes = source.BenchmarkChanges,
            trackedPatch = "source-changes.patch", untrackedFiles = untracked });
        Console.Error.WriteLine($"Uncommitted benchmark changes recorded in {path}");
        return Path.GetFileName(path);
    }
}
