using System.Globalization;
using System.Text.RegularExpressions;

namespace UniBench.Cli;

internal static class MacCodegen
{
    // Read the linked addresses from the dSYM and the instructions themselves from the shipped dylib.
    internal static async Task<Dictionary<string, List<Codegen.Instruction>>> Disassemble(
        string binary, string backup, IEnumerable<string> names, CancellationToken cancel)
    {
        string symbols = Path.Combine(backup, "GameAssembly.dSYM", "Contents", "Resources", "DWARF", "GameAssembly.dylib");
        if (!File.Exists(binary) || !File.Exists(symbols))
            throw new FileNotFoundException("ARM64 disassembly needs GameAssembly.dylib and its GameAssembly.dSYM from the same build.");

        string uuids = await Xcrun(["dwarfdump", "--arch=arm64", "--uuid", binary, symbols], cancel);
        var ids = Regex.Matches(uuids, @"(?m)^UUID: ([\da-fA-F-]+) \(arm64\) ");
        if (ids.Count != 2 || ids[0].Groups[1].Value != ids[1].Groups[1].Value)
            throw new InvalidDataException("GameAssembly.dylib and GameAssembly.dSYM must have matching arm64 UUIDs.");

        var result = new Dictionary<string, List<Codegen.Instruction>>(StringComparer.Ordinal);
        // Limit the argument list even for a wildcard matching thousands of IL2CPP methods.
        foreach (var batch in names.Chunk(100))
        {
            string debug = await Xcrun(["dwarfdump", "--arch=arm64", .. batch.Select(n => "--find=" + n), symbols], cancel);
            foreach (string entry in debug.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (!entry.StartsWith("0x", StringComparison.Ordinal) || !entry.Contains(": DW_TAG_subprogram\n", StringComparison.Ordinal)) continue;
                string name = MethodName.Match(entry).Groups[1].Value;
                var low = LowPc.Match(entry);
                var high = HighPc.Match(entry);
                if (!batch.Contains(name) || !low.Success || !high.Success) continue;
                ulong start = Hex(low.Groups[1].Value), end = Hex(high.Groups[1].Value);
                if (end <= start) continue;
                if (result.TryGetValue(name, out var existing))
                {
                    if (existing[0].Address == start && existing[^1].Address + 4 == end) continue;
                    throw new InvalidDataException($"Multiple standalone instruction ranges for {name} in the dSYM.");
                }

                string assembly = await Xcrun(["llvm-objdump", "--arch=arm64", "--disassemble", "--no-show-raw-insn",
                    $"--start-address=0x{start:x}", $"--stop-address=0x{end:x}", binary], cancel);
                var code = new List<Codegen.Instruction>();
                foreach (Match line in InstructionLine.Matches(assembly))
                {
                    ulong address = Hex(line.Groups[1].Value);
                    if (address != start + (ulong)code.Count * 4)
                        throw new InvalidDataException($"Noncontiguous ARM64 disassembly at 0x{address:x}.");
                    var branch = BranchTarget.Match(line.Groups[2].Value);
                    code.Add(new(address, line.Value.Trim(), branch.Success ? Hex(branch.Groups[1].Value) : null));
                }
                if (start + (ulong)code.Count * 4 != end)
                    throw new InvalidDataException($"Incomplete ARM64 disassembly for {name} at 0x{start:x}.");
                result.Add(name, code);
            }
        }
        return result;
    }

    private static readonly Regex MethodName = new("""DW_AT_name\s+\("(\w+)"\)""");
    private static readonly Regex LowPc = new(@"DW_AT_low_pc\s+\(0x([0-9a-fA-F]+)\)");
    private static readonly Regex HighPc = new(@"DW_AT_high_pc\s+\(0x([0-9a-fA-F]+)\)");
    private static readonly Regex InstructionLine = new(@"(?m)^[ \t]*([0-9a-fA-F]+):[ \t]+(\S[^\n]*)$");
    // b / b.cond take an immediate target. Compare-and-branch and test-bit-and-branch take it last.
    private static readonly Regex BranchTarget = new(@"^(?:b(?:\.\w+)?\s+|(?:cbn?z|tbn?z)\s+[^;<>]+,\s*)0x([0-9a-fA-F]+)\b");
    private static ulong Hex(string value) => ulong.Parse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static async Task<string> Xcrun(string[] args, CancellationToken cancel)
    {
        var result = await ProjectDoctor.Invoke("/usr/bin/xcrun", args, cancel);
        if (result.Code != 0) throw new IOException($"xcrun {args[0]} failed: {result.Error.Trim()}");
        return result.Output;
    }
}
