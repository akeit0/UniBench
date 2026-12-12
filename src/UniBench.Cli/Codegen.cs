using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace UniBench.Cli;

// Reads generated C++ and native code from a standalone IL2CPP build and its debug symbols.
internal static class Codegen
{
    internal const string BurstUsage = "unibench codegen --burst PROJECT [METHOD] [--format asm|il|ir|ir-opt|diagnostics] [--cpu CPU] [--timeout-seconds N]";
    internal const string Usage = "Usage: unibench codegen BUILD.json|PLAYER METHOD [--cpp | --asm]\n       " + BurstUsage;
    private const string BackupSuffix = "_BackUpThisFolder_ButDontShipItWithYourGame";

    internal static async Task<int> Command(string[] args, CancellationToken cancel)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine(Usage);
            Console.WriteLine("Omit METHOD in --burst mode to list Burst Inspector targets from the project's pinned Editor.");
            return 0;
        }
        if (args is ["--burst", .. var burstArgs]) return await BurstCodegen.Command(burstArgs, cancel);
        var positional = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
        var flags = args.Where(a => a.StartsWith("--", StringComparison.Ordinal)).ToList();
        if (positional.Count != 2 || flags.Any(f => f is not ("--cpp" or "--asm")) || flags.Count > 1)
            throw new ArgumentException(Usage + """


                METHOD is a C# method as Type.Method or Method, for example SumCode.ForLoop. * matches any
                characters within a name. IL2CPP drops namespaces, and a lambda's name contains its enclosing
                method, so Configure* finds delegates declared in a Configure registration method.
                --cpp prints only the generated C++, --asm only the machine code (Windows x64 or macOS arm64 on the matching host).
                """);
        bool cpp = !flags.Contains("--asm"), asm = !flags.Contains("--cpp");
        var target = await Program.ResolvePlayer(positional[0]);
        if (target.Backend is { } backend && backend != "il2cpp")
            throw new InvalidOperationException($"codegen reads IL2CPP builds. This build uses {backend}, which compiles methods at run time.");
        string player = target.Path;
        var executableDirectory = new DirectoryInfo(Path.GetDirectoryName(player)!);
        var contents = executableDirectory.Parent;
        bool macBundle = executableDirectory.Name == "MacOS" && contents?.Name == "Contents" &&
            contents.Parent?.Extension.Equals(".app", StringComparison.OrdinalIgnoreCase) == true;
        string artifact = macBundle ? contents!.Parent!.FullName : player;
        if (target.BuildGuid.HasValue)
        {
            const string key = "build-guid=";
            var line = File.ReadLines(Path.Combine(ProjectBuild.DataDirectory(artifact), "boot.config")).SingleOrDefault(l => l.StartsWith(key, StringComparison.Ordinal));
            PlayerTarget.Verify(target.BuildGuid, line?[key.Length..]);
        }
        if (target.BuildGuid.HasValue && target.CppSourceHashes == null)
            throw new InvalidDataException("This manifest has no generated C++ hashes. Rebuild the player, or pass its path directly to inspect local output.");
        string backup = FindBackup(artifact) ?? throw new DirectoryNotFoundException(
            $"No IL2CPP output next to {artifact}. Keep the generated C++ in the folder ending in {BackupSuffix}.");
        string output = Path.Combine(backup, "il2cppOutput");
        var pattern = Pattern(positional[1]);

        var functions = FindFunctions(output, pattern, target.CppSourceHashes, cancel);
        if (functions.Count == 0)
            throw new InvalidOperationException($"No IL2CPP function in {output} matches {positional[1]}. " +
                "Name the method as Type.Method with the class's own name, without its namespace. Stripping removes methods nothing calls.");

        Dictionary<string, List<Instruction>>? machine = null;
        Dictionary<string, ulong>? addresses = null;
        string? binary = null;
        string arch = macBundle ? "arm64" : "x64";
        if (asm)
        {
            if (OperatingSystem.IsMacOS() && macBundle)
            {
                binary = Path.Combine(contents!.FullName, "Frameworks", "GameAssembly.dylib");
                try
                {
                    machine = await MacCodegen.Disassemble(binary, backup, functions.Select(f => f.Name), cancel);
                    if (!cpp && machine.Count == 0)
                        throw new InvalidDataException("No standalone ARM64 instruction range for the selected methods in GameAssembly.dSYM.");
                }
                catch (Exception error) when (cpp && error is IOException or InvalidDataException)
                {
                    Console.Error.WriteLine($"Printing only the C++: {error.Message}");
                }
            }
            else if (OperatingSystem.IsWindows() && player.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                binary = Path.Combine(Path.GetDirectoryName(player)!, "GameAssembly.dll");
                addresses = Symbols.Addresses(binary, backup, functions.Select(f => f.Name));
                machine = await Disassemble(binary, backup, target.Toolchain, addresses.Values.ToHashSet(), cancel);
            }
            else
            {
                if (!cpp) throw new PlatformNotSupportedException("--asm needs a Windows x64 or macOS arm64 player on the matching host.");
                Console.Error.WriteLine("Printing the C++. Native disassembly needs the matching host.");
            }
        }

        foreach (var function in functions)
        {
            Console.WriteLine($"## {function.Name}");
            if (cpp)
            {
                Console.WriteLine();
                Console.WriteLine($"C++: {Path.GetRelativePath(backup, function.File)}:{function.Line}");
                Console.WriteLine("```cpp");
                Console.WriteLine(function.Source.TrimEnd());
                Console.WriteLine("```");
            }
            if (machine != null)
            {
                Console.WriteLine();
                if (machine.TryGetValue(function.Name, out var code))
                {
                    ulong address = code[0].Address;
                    Console.WriteLine($"{arch}: {Path.GetFileName(binary)} at 0x{address:X}, {code.Count} instructions, " +
                        $"starting {address % 64} bytes into a 64-byte block");
                    Layout(code, macBundle ? 4u : 2u);
                    Console.WriteLine("```asm");
                    foreach (var instruction in code) Console.WriteLine(instruction.Text);
                    Console.WriteLine("```");
                }
                else if (addresses != null && addresses.TryGetValue(function.Name, out ulong address))
                {
                    // MSVC folds functions with identical machine code into one (identical COMDAT folding). Every
                    // name keeps its symbol at the shared address, and the disassembly labels one of them.
                    var shared = machine.FirstOrDefault(m => m.Value.Count > 0 && m.Value[0].Address == address);
                    Console.WriteLine($"x64: 0x{address:X}, the same code as {shared.Key ?? "another function"}. The linker folded " +
                        "identical machine code into one function, so both names run these instructions.");
                }
                else
                {
                    Console.WriteLine($"{arch}: no standalone instruction range found for this method in the debug symbols.");
                }
            }
            Console.WriteLine();
        }
        return 0;
    }

    internal sealed record Function(string Name, string File, int Line, string Source);
    internal sealed record Instruction(ulong Address, string Text, ulong? Target);

    // Loops are the backward jumps within a function. Their place relative to 64-byte boundaries changes
    // how the front end fetches them, so the same instructions can run at different speeds in two builds.
    private static void Layout(List<Instruction> code, uint finalInstructionBytes)
    {
        ulong first = code[0].Address;
        foreach (var jump in code.Where(i => i.Target is { } t && t >= first && t <= i.Address))
        {
            ulong head = jump.Target!.Value;
            // The range includes the backward branch. AArch64 instructions are four bytes wide.
            ulong end = code.FirstOrDefault(i => i.Address > jump.Address)?.Address ?? jump.Address + finalInstructionBytes;
            bool crosses = head / 64 != (end - 1) / 64;
            Console.WriteLine($"Loop 0x{head:X}-0x{end - 1:X}: {end - head} bytes, head {head % 64} bytes into a 64-byte block" +
                (crosses ? ", crossing a 64-byte boundary" : ", within one 64-byte block"));
        }
    }

    // IL2CPP names a method Type_Method_m followed by 40 hex digits. Non-identifier characters, such as the
    // angle brackets of compiler-generated names, become U3C and U3E.
    internal static Regex Pattern(string method)
    {
        if (method.Length == 0 || method.Any(c => !(char.IsLetterOrDigit(c) || c is '_' or '.' or '*' or '<' or '>')))
            throw new ArgumentException($"Expected a C# method name such as SumCode.ForLoop: {method}");
        string Part(string text) => string.Concat(text.Replace("<", "U3C").Replace(">", "U3E")
            .Split('*').Select(Regex.Escape).Select((p, i) => i == 0 ? p : @"\w*" + p));
        var parts = method.Split('.');
        string type = parts.Length == 1 ? @"\w+" : Part(parts[^2]);
        return new Regex($@"\b({type}_{Part(parts[^1])}_m[0-9A-F]{{40}})\b", RegexOptions.CultureInvariant);
    }

    internal static Dictionary<string, string>? CaptureSourceHashes(string player, CancellationToken cancel)
    {
        if (FindBackup(player) is not { } backup) return null;
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(Path.Combine(backup, "il2cppOutput"), "*.cpp").Order(StringComparer.Ordinal))
        {
            cancel.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(file);
            hashes.Add(Path.GetFileName(file), Convert.ToHexStringLower(SHA256.HashData(stream)));
        }
        return hashes;
    }

    // Read the definitions from the same bytes that were checked against the build manifest.
    private static List<Function> FindFunctions(string output, Regex pattern, Dictionary<string, string>? hashes, CancellationToken cancel)
    {
        if (!Directory.Exists(output)) throw new DirectoryNotFoundException("The IL2CPP output is missing: " + output);
        var found = new List<Function>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = Directory.GetFiles(output, "*.cpp").Order(StringComparer.Ordinal).ToArray();
        if (hashes != null && files.Length != hashes.Count)
            throw new InvalidDataException("Generated C++ file set differs from the build manifest.");
        foreach (string file in files)
        {
            cancel.ThrowIfCancellationRequested();
            byte[] bytes = File.ReadAllBytes(file);
            if (hashes != null && (!hashes.TryGetValue(Path.GetFileName(file), out var expected) ||
                Convert.ToHexStringLower(SHA256.HashData(bytes)) != expected))
                throw new InvalidDataException($"Generated C++ differs from the build manifest: {file}");
            using var reader = new StreamReader(new MemoryStream(bytes));
            for (int lineNumber = 1; reader.ReadLine() is string line; lineNumber++)
            {
                if (!line.Contains("IL2CPP_METHOD_ATTR", StringComparison.Ordinal) || line.TrimEnd().EndsWith(';')) continue;
                var match = pattern.Match(line);
                // The name must be the function this line defines, the first identifier before its parameters.
                if (!match.Success || line.IndexOf('(') < match.Index || !seen.Add(match.Groups[1].Value)) continue;
                int start = lineNumber;
                var source = new StringBuilder(line);
                while (reader.ReadLine() is string body)
                {
                    lineNumber++;
                    source.Append('\n').Append(body);
                    if (body == "}") break;
                }
                found.Add(new Function(match.Groups[1].Value, file, start, source.ToString()));
            }
        }
        return found;
    }

    private static string? FindBackup(string player)
    {
        // Next to the .exe on Windows, next to the .app bundle on macOS.
        string directory = Path.GetDirectoryName(player)!;
        string named = Path.Combine(directory, Path.GetFileNameWithoutExtension(player) + BackupSuffix);
        if (Directory.Exists(Path.Combine(named, "il2cppOutput"))) return named;
        var candidates = Directory.EnumerateDirectories(directory, "*" + BackupSuffix)
            .Where(d => Directory.Exists(Path.Combine(d, "il2cppOutput")))
            .ToList();
        return candidates.Count switch
        {
            1 => candidates[0],
            0 => null,
            _ => throw new InvalidDataException("Several IL2CPP output folders: " + string.Join(", ", candidates))
        };
    }

    // dumpbin labels functions from the PDB that _NT_SYMBOL_PATH points to. The whole binary takes a few seconds.
    private static async Task<Dictionary<string, List<Instruction>>> Disassemble(string binary, string backup, string? toolchain,
        HashSet<ulong> addresses, CancellationToken cancel)
    {
        string? compiler = toolchain?.Split(" / ")[0];
        if (compiler is null or "" || !File.Exists(compiler)) compiler = (await ProjectDoctor.NativeToolchain(true, cancel))?.Split(" / ")[0];
        string? dumpbin = compiler == null ? null : Path.Combine(Path.GetDirectoryName(compiler)!, "dumpbin.exe");
        if (dumpbin == null || !File.Exists(dumpbin))
            throw new FileNotFoundException("dumpbin.exe was not found next to the MSVC compiler. Install the Visual Studio C++ build tools that IL2CPP uses.");
        var start = new ProcessStartInfo(dumpbin)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "/nologo", "/disasm:nobytes", binary }) start.ArgumentList.Add(arg);
        start.Environment["_NT_SYMBOL_PATH"] = backup;
        using var process = Process.Start(start) ?? throw new IOException("Could not start " + dumpbin);
        var error = process.StandardError.ReadToEndAsync(cancel);
        // Each label at column 0 starts a function, keyed by its name. The functions of interest are those
        // whose first instruction is at one of the addresses. Instructions are indented.
        var result = new Dictionary<string, List<Instruction>>(StringComparer.Ordinal);
        string? label = null;
        List<Instruction>? current = null;
        while (await process.StandardOutput.ReadLineAsync(cancel) is { } line)
        {
            if (line.Length > 1 && line[0] != ' ' && line.EndsWith(':'))
            {
                label = line[..^1];
                current = null;
                continue;
            }
            if (label == null || !line.StartsWith("  ", StringComparison.Ordinal)) continue;
            var match = InstructionLine.Match(line);
            if (!match.Success) continue;
            ulong address = ulong.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (current == null && !result.ContainsKey(label) && addresses.Contains(address)) current = result[label] = [];
            if (current == null) { label = null; continue; }
            ulong? target = match.Groups[3].Success ? ulong.Parse(match.Groups[3].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : null;
            current.Add(new Instruction(address, line.Trim(), match.Groups[2].Value.StartsWith('j') ? target : null));
        }
        await process.WaitForExitAsync(cancel);
        if (process.ExitCode != 0) throw new IOException($"dumpbin failed with exit code {process.ExitCode}: {await error}");
        return result;
    }

    // "0000000180544D83: jge         0000000180544D9A": the address, the mnemonic and a direct target.
    private static readonly Regex InstructionLine = new(@"^\s+([0-9A-F]{16}):\s+(\w+)(?:\s+([0-9A-F]{16})\b)?", RegexOptions.CultureInvariant);

    // Addresses of public symbols from the PDB, through the DbgHelp library that ships with Windows. A folded
    // function keeps its own symbol at the address of the code it shares.
    [SupportedOSPlatform("windows")]
    private static class Symbols
    {
        internal static Dictionary<string, ulong> Addresses(string binary, string searchPath, IEnumerable<string> names)
        {
            var process = new IntPtr(0x5542); // Any unique value identifies a DbgHelp session without a live process.
            SymSetOptions(0x2 | 0x4000); // SYMOPT_UNDNAME | SYMOPT_PUBLICS_ONLY
            if (!SymInitializeW(process, searchPath, false)) throw new IOException("DbgHelp could not start: " + Marshal.GetLastWin32Error());
            var buffer = Marshal.AllocHGlobal(SymbolSize + 2 * MaxName);
            try
            {
                if (SymLoadModuleExW(process, IntPtr.Zero, binary, null, 0, 0, IntPtr.Zero, 0) == 0)
                    throw new IOException($"DbgHelp could not load {binary}: {Marshal.GetLastWin32Error()}");
                var result = new Dictionary<string, ulong>(StringComparer.Ordinal);
                foreach (string name in names)
                {
                    Marshal.Copy(new byte[SymbolSize], 0, buffer, SymbolSize);
                    Marshal.WriteInt32(buffer, 0, SymbolSize);   // SizeOfStruct
                    Marshal.WriteInt32(buffer, 80, MaxName);     // MaxNameLen
                    if (SymFromNameW(process, name, buffer)) result[name] = (ulong)Marshal.ReadInt64(buffer, 56); // Address
                }
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
                SymCleanup(process);
            }
        }

        // SYMBOL_INFOW up to its Name field, which holds MaxNameLen characters after it.
        private const int SymbolSize = 88, MaxName = 1024;

        [DllImport("dbghelp.dll")] private static extern uint SymSetOptions(uint options);
        [DllImport("dbghelp.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SymInitializeW(IntPtr process, string? searchPath, bool invade);
        [DllImport("dbghelp.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern ulong SymLoadModuleExW(IntPtr process, IntPtr file, string imageName, string? moduleName,
            ulong baseOfDll, uint dllSize, IntPtr data, uint flags);
        [DllImport("dbghelp.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool SymFromNameW(IntPtr process, string name, IntPtr symbol);
        [DllImport("dbghelp.dll")] private static extern bool SymCleanup(IntPtr process);
    }
}
