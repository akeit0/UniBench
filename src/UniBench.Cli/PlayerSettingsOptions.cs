namespace UniBench.Cli;

// Player settings that change generated code or the collector, set for one build in the CLI's private
// project copy. The user's project is never edited. An unset option keeps the project's value, and the
// build stamp records what the player was built with either way.
internal sealed class PlayerSettingsOptions
{
    // Values as Unity names them, which is how the build stamp records them.
    public string? Il2cppCompilerConfiguration, Il2cppCodeGeneration, ManagedStrippingLevel, IncrementalGc;

    internal static readonly string[] Names = ["--il2cpp-config", "--il2cpp-codegen", "--stripping", "--incremental-gc"];

    internal bool IsEmpty => Il2cppCompilerConfiguration == null && Il2cppCodeGeneration == null &&
        ManagedStrippingLevel == null && IncrementalGc == null;

    internal bool TryApply(string key, Func<string> value)
    {
        switch (key)
        {
            case "--il2cpp-config":
                Il2cppCompilerConfiguration = Set(Il2cppCompilerConfiguration, key, value(), new()
                    { ["debug"] = "Debug", ["release"] = "Release", ["master"] = "Master" });
                return true;
            case "--il2cpp-codegen":
                Il2cppCodeGeneration = Set(Il2cppCodeGeneration, key, value(), new()
                    { ["speed"] = "OptimizeSpeed", ["size"] = "OptimizeSize" });
                return true;
            case "--stripping":
                ManagedStrippingLevel = Set(ManagedStrippingLevel, key, value(), new()
                    { ["disabled"] = "Disabled", ["minimal"] = "Minimal", ["low"] = "Low", ["medium"] = "Medium", ["high"] = "High" });
                return true;
            case "--incremental-gc":
                IncrementalGc = Set(IncrementalGc, key, value(), new() { ["on"] = "enabled", ["off"] = "disabled" });
                return true;
            default:
                return false;
        }
    }

    private static string Set(string? current, string key, string value, Dictionary<string, string> choices)
    {
        if (current != null) throw new ArgumentException("Repeated option: " + key);
        return choices.TryGetValue(value.ToLowerInvariant(), out var unity) ? unity :
            throw new ArgumentException($"{key} takes {string.Join(", ", choices.Keys)}, not '{value}'.");
    }

    // Settings that do not exist for a backend are errors rather than silently ignored.
    internal void Validate(string backend)
    {
        if (backend != "il2cpp" && (Il2cppCompilerConfiguration != null || Il2cppCodeGeneration != null))
            throw new ArgumentException("--il2cpp-config and --il2cpp-codegen apply to --backend il2cpp.");
        if (backend == "coreclr" && IncrementalGc != null)
            throw new ArgumentException("--incremental-gc applies to Mono and IL2CPP. CoreCLR uses its own collector.");
    }

    // The stamp must show every requested setting.
    internal void Verify(BuildStamp stamp)
    {
        void Check(string? requested, string actual, string name)
        {
            if (requested != null && requested != actual)
                throw new InvalidDataException($"The player was built with {name} {actual}, not the requested {requested}. " +
                    "A build profile or build processor in the project may override player settings.");
        }
        Check(Il2cppCompilerConfiguration, stamp.Il2cppCompilerConfiguration, "IL2CPP configuration");
        Check(Il2cppCodeGeneration, stamp.Il2cppCodeGeneration, "IL2CPP code generation");
        Check(ManagedStrippingLevel, stamp.ManagedStrippingLevel, "managed stripping");
        Check(IncrementalGc, stamp.IncrementalGc, "incremental GC");
    }
}
