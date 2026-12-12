using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace UniBench.Cli;

internal sealed record Capability(string Backend, string Status, string Variation, string Toolchain, string? Reason);
internal sealed record Diagnosis(string Project, string PinnedEditor, string SelectedEditor, string EditorPath,
    string UnityCli, string PipelinePackage, string Target, string Architecture, List<Capability> Backends);

internal static class ProjectDoctor
{
    internal static async Task<(int Code, string Output, string Error)> Invoke(string executable, IEnumerable<string> args,
        CancellationToken cancel, IReadOnlyDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        if (environment != null)
            foreach (var (key, value) in environment) start.Environment[key] = value;
        cancel.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Could not start " + executable);
        var output = process.StandardOutput.ReadToEndAsync(cancel);
        var error = process.StandardError.ReadToEndAsync(cancel);
        try
        {
            await process.WaitForExitAsync(cancel);
            return (process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync();
            }
        }
    }

    internal static async Task<string> Unity(string[] args, CancellationToken cancel, string? log = null)
    {
        try
        {
            var result = await Invoke("unity", args, cancel);
            if (log != null) await File.WriteAllTextAsync(log, result.Output + "\n" + result.Error, cancel);
            if (result.Code != 0) throw new IOException($"unity {args[0]} exited {result.Code}. {result.Error} {result.Output}".Trim());
            return result.Output.Trim();
        }
        catch (Win32Exception e)
        {
            throw new IOException("Could not launch the Unity CLI. Add the Unity CLI executable to PATH. " + e.Message, e);
        }
    }

    internal static string PinnedVersion(string project)
    {
        var match = Regex.Match(File.ReadAllText(Path.Combine(project, "ProjectSettings", "ProjectVersion.txt")),
            @"(?m)^m_EditorVersion:\s*(\S+)");
        if (!match.Success) throw new InvalidDataException("ProjectVersion.txt is missing m_EditorVersion.");
        return match.Groups[1].Value;
    }

    internal static async Task<(string Contents, string Executable)> LocateEditor(string version, CancellationToken cancel)
    {
        using var paths = JsonDocument.Parse(await Unity(["editors", "path", version, "--json", "--non-interactive"], cancel));
        var editor = paths.RootElement.GetProperty("data");
        if (editor.GetProperty("version").GetString() != version) throw new IOException($"Editor {version} must be installed exactly.");
        string root = editor.GetProperty("path").GetString()!;
        string contents = OperatingSystem.IsWindows() ? Path.Combine(root, "Editor") :
            Path.Combine(root.EndsWith(".app", StringComparison.Ordinal) ? root : Path.Combine(root, "Unity.app"), "Contents");
        string executable = Path.Combine(contents, OperatingSystem.IsWindows() ? "Unity.exe" : "MacOS/Unity");
        if (!File.Exists(executable)) throw new IOException("Missing editor executable: " + executable);
        return (contents, executable);
    }

    internal static async Task<Diagnosis> Inspect(string project, string target, string? backend, string? version,
        CancellationToken cancel)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Build hosts supported by this release are Windows and macOS.");
        project = Path.GetFullPath(project);
        foreach (string folder in ProjectStage.Inputs)
            if (!Directory.Exists(Path.Combine(project, folder))) throw new IOException($"Missing Unity project folder: {folder} in {project}");
        var dependencies = ProjectStage.ReadObject(Path.Combine(project, "Packages", "manifest.json"))["dependencies"]?.AsObject()
            ?? throw new InvalidDataException("Missing manifest dependencies.");
        foreach (var (name, dependency) in dependencies)
        {
            string spec = dependency!.GetValue<string>();
            if (!spec.StartsWith("file:", StringComparison.Ordinal)) continue;
            string local = Path.GetFullPath(spec[5..], Path.Combine(project, "Packages"));
            if (!File.Exists(local) && !File.Exists(Path.Combine(local, "package.json")))
                throw new IOException($"Local package {name} is missing at {local}.");
        }
        string pinned = PinnedVersion(project);
        version ??= pinned;
        bool windows = target == "win-x64";
        bool ios = target == "ios-arm64";
        if (!windows && !ios && target != "macos-arm64") throw new ArgumentException("Use --target win-x64, macos-arm64 or ios-arm64.");
        if (backend != null && backend is not ("mono" or "il2cpp" or "coreclr"))
            throw new ArgumentException("Use --backend mono, il2cpp or coreclr.");
        string cli = await Unity(["--version"], cancel);
        if (!(await Unity(["run", "--help"], cancel)).Contains("--command", StringComparison.Ordinal) ||
            !(await Unity(["pipeline", "install", "--help"], cancel)).Contains("--project-path", StringComparison.Ordinal))
            throw new IOException("Install a Unity CLI with pipeline install and run --command support.");
        using (var installed = JsonDocument.Parse(await Unity(["editors", "-i", "--json", "--non-interactive"], cancel)))
        {
            var versions = installed.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
                .Select(e => e.GetProperty("version").GetString()).ToList();
            if (!versions.Contains(version))
                throw new IOException($"Unity {version}{(version == pinned ? ", pinned by ProjectSettings/ProjectVersion.txt," : "")} is not installed. " +
                    $"Run unity install {version}, or pass --editor-version with an installed editor " +
                    $"({(versions.Count == 0 ? "none found" : string.Join(", ", versions))}).");
        }
        var (contents, executable) = await LocateEditor(version, cancel);
        string module = ios ? "iOSSupport" : windows ? "WindowsStandaloneSupport" : "MacStandaloneSupport";
        // Unity Hub on macOS installs platform modules beside Unity.app; older layouts keep them inside the bundle.
        string[] playbackRoots = OperatingSystem.IsWindows() ? [Path.Combine(contents, "Data", "PlaybackEngines")] :
            [Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(contents)!)!, "PlaybackEngines"), Path.Combine(contents, "PlaybackEngines")];
        List<Capability> rows = [];
        foreach (string lane in backend != null ? new[] { backend } : ios ? ["il2cpp"] : ["mono", "il2cpp", "coreclr"])
        {
            if (ios)
            {
                var modules = playbackRoots.Select(root => Path.Combine(root, module)).ToArray();
                string? installedModule = modules.FirstOrDefault(Directory.Exists);
                string? tools = OperatingSystem.IsMacOS() ? await NativeToolchain(false, cancel, "iphoneos") : null;
                string? missing = lane != "il2cpp" ? "iOS players require IL2CPP." :
                    installedModule == null ? $"Install iOS Build Support for Unity {version}." :
                    tools == null ? "iOS builds require macOS and Xcode with the iPhoneOS SDK." : null;
                rows.Add(new(lane, missing == null ? "candidate" : "unavailable", installedModule ?? modules[0], tools ?? "", missing));
                continue;
            }
            string name = $"{(windows ? "win64" : "macos_arm64")}_player_nondevelopment_{lane}";
            bool HasPlayer(string variation) => windows ? File.Exists(Path.Combine(variation, "WindowsPlayer.exe")) &&
                File.Exists(Path.Combine(variation, "UnityPlayer.dll")) : Directory.Exists(Path.Combine(variation, "UnityPlayer.app"));
            var candidates = playbackRoots.Select(p => Path.Combine(p, module, "Variations", name)).ToList();
            string variation = candidates.FirstOrDefault(HasPlayer) ?? candidates[0];
            bool hasPlayer = HasPlayer(variation);
            string? reason = hasPlayer ? null : $"Release player variation missing. Install {target} {lane} build support for {version}, or select a compatible editor.";
            string compiler = "Managed player toolchain supplied by the Unity editor";
            if (lane == "il2cpp")
            {
                compiler = await NativeToolchain(windows, cancel) ?? "";
                if (compiler == "") reason ??= windows ? "Windows IL2CPP needs a Windows host with MSVC x64 tools and a Windows SDK." :
                    "macOS IL2CPP needs a macOS host with Xcode clang++ and the macOS SDK.";
            }
            rows.Add(new(lane, reason == null ? "candidate" : "unavailable", variation, compiler, reason));
        }
        string pipeline = (string?)dependencies[ProjectStage.Pipeline] ?? ProjectBuild.DefaultPipeline;
        return new(project, pinned, version, executable, cli, pipeline, target, windows ? "x64" : "arm64", rows);
    }

    internal static async Task<string?> NativeToolchain(bool windows, CancellationToken cancel, string appleSdk = "macosx")
    {
        if (windows != OperatingSystem.IsWindows()) return null;
        if (!windows)
        {
            if (!File.Exists("/usr/bin/xcrun")) return null;
            var clang = await Invoke("/usr/bin/xcrun", ["--sdk", appleSdk, "--find", "clang++"], cancel);
            var sdk = await Invoke("/usr/bin/xcrun", ["--sdk", appleSdk, "--show-sdk-path"], cancel);
            return File.Exists(clang.Output.Trim()) && Directory.Exists(sdk.Output.Trim()) ? clang.Output.Trim() + " / " + sdk.Output.Trim() : null;
        }
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string vswhere = Path.Combine(programs, "Microsoft Visual Studio", "Installer", "vswhere.exe");
        string? cl = null;
        if (File.Exists(vswhere))
        {
            var vs = await Invoke(vswhere, ["-products", "*", "-requires", "Microsoft.VisualStudio.Component.VC.Tools.x86.x64",
                "-find", @"VC\Tools\MSVC\**\bin\Host*\x64\cl.exe"], cancel);
            cl = vs.Output.Split(['\r','\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(File.Exists);
        }
        if (cl == null && Environment.GetEnvironmentVariable("VCToolsInstallDir") is string vc)
            cl = new[] { "Hostx64", "Hostarm64", "Hostx86" }.Select(h => Path.Combine(vc, "bin", h, "x64", "cl.exe")).FirstOrDefault(File.Exists);
        string kits = Environment.GetEnvironmentVariable("WindowsSdkDir") ?? Path.Combine(programs, "Windows Kits", "10");
        string libs = Path.Combine(kits, "Lib");
        string? sdkLib = Directory.Exists(libs) ? Directory.EnumerateDirectories(libs).OrderDescending()
            .FirstOrDefault(dir => File.Exists(Path.Combine(dir, "um", "x64", "kernel32.lib")) && File.Exists(Path.Combine(dir, "ucrt", "x64", "ucrt.lib"))) : null;
        return cl != null && sdkLib != null ? cl + " / " + sdkLib : null;
    }
}
