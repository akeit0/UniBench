using System.Runtime.InteropServices;

namespace UniBench.Cli;

internal static class BurstCodegen
{
    internal static async Task<int> Command(string[] args, CancellationToken cancel)
    {
        if (args.Length == 0 || args[0].StartsWith('-') || string.IsNullOrWhiteSpace(args[0]))
            throw new ArgumentException(Codegen.BurstUsage);
        string project = Path.GetFullPath(args[0]);
        string? method = null, format = null, cpu = null;
        int? timeout = null;
        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i];
            string Value() => ++i < args.Length && !args[i].StartsWith('-') && !string.IsNullOrWhiteSpace(args[i])
                ? args[i] : throw new ArgumentException("Missing value for " + arg);
            if (arg == "--format" && format == null) format = Value();
            else if (arg == "--timeout-seconds" && timeout == null) timeout = Program.Positive(Value(), 86400);
            else if (arg == "--cpu" && cpu == null) cpu = Value();
            else if (!arg.StartsWith('-') && !string.IsNullOrWhiteSpace(arg) && method == null) method = arg;
            else throw new ArgumentException(Codegen.BurstUsage);
        }
        if (method == null && (cpu != null || format != null))
            throw new ArgumentException("Specify a Burst method with --cpu or --format.");
        string dump = (format ?? "asm") switch
        {
            "asm" => "Asm", "il" => "IL", "ir" => "IR", "ir-opt" => "IROptimized", "diagnostics" => "IRPassAnalysis",
            _ => throw new ArgumentException(Codegen.BurstUsage)
        };
        cpu ??= RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "ARMV8A_AARCH64", Architecture.X64 => "X64_SSE2",
            _ => throw new PlatformNotSupportedException("Specify the Burst Inspector target with --cpu.")
        };
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Burst codegen requires a Windows or macOS Editor host.");
        EditorRuns.EnsureClosed(project);
        string version = ProjectDoctor.PinnedVersion(project);
        var (_, editor) = await ProjectDoctor.LocateEditor(version, cancel);
        var directory = Directory.CreateTempSubdirectory("unibench-burst-");
        string output = Path.Combine(directory.FullName, "output.txt");
        string log = Path.Combine(directory.FullName, "editor.log");
        List<string> editorArgs = ["-quit", "-unibenchOutput", output];
        if (method != null) editorArgs.AddRange(["-unibenchMethod", method, "-unibenchDump", dump, "-unibenchCpu", cpu]);
        Console.Error.WriteLine($"Burst Inspector, Unity {version}" + (method == null ? "" : $", {cpu}, {dump}") + ".");
        int exitCode = await EditorRuns.RunEditor(editor, project, log, "UniBench.Editor.BurstInspector.Export",
            editorArgs, timeout ?? EditorRuns.DefaultTimeoutSeconds, cancel);
        if (exitCode != 0 || !File.Exists(output))
        {
            string reason = File.Exists(output + ".error") ? File.ReadAllText(output + ".error") :
                "The Editor did not export Burst Inspector output. Check script compilation and the installed UniBench package.";
            throw new InvalidOperationException($"{reason} See {log}");
        }
        using (var stream = File.OpenRead(output))
            await stream.CopyToAsync(Console.OpenStandardOutput(), cancel);
        // An Editor helper may still have editor.log open after a successful export.
        try { directory.Delete(recursive: true); }
        catch (IOException e)
        {
            Console.Error.WriteLine($"Could not remove temporary Burst files in {directory.FullName}: {e.Message}");
        }
        return 0;
    }
}
