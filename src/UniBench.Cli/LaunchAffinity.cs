using System.Diagnostics;
using System.Globalization;

namespace UniBench.Cli;

// Processor affinity of player launches. A process inherits its parent's affinity when it is created, so
// pinning the CLI before the first launch pins every player from its first instruction, with no window in
// which it runs elsewhere. Hybrid CPUs run the same code at different speeds on performance and efficiency
// cores, so the observed mask is recorded with every run and compared as a condition.
internal static class LaunchAffinity
{
    // A mask in hexadecimal with a 0x prefix, or in decimal. Bit n selects logical processor n.
    internal static long Parse(string text)
    {
        bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (!ulong.TryParse(hex ? text[2..] : text, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out ulong mask) || mask == 0)
            throw new ArgumentException("--affinity expects a nonzero processor mask, such as 0xFFFF or 255.");
        return unchecked((long)mask);
    }

    internal static void Apply(long? mask)
    {
        if (mask is not long value) return;
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            using var process = Process.GetCurrentProcess();
            try { process.ProcessorAffinity = (IntPtr)value; }
            catch (System.ComponentModel.Win32Exception e)
            {
                throw new ArgumentException($"Cannot set --affinity 0x{value:X}: {e.Message}", e);
            }
            process.Refresh();
            if (process.ProcessorAffinity.ToInt64() != value)
                throw new ArgumentException("The OS did not apply the requested --affinity mask.");
            return;
        }
        throw new ArgumentException("--affinity is available on Windows. macOS does not let a process choose its cores.");
    }

    internal static string Observed()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return "unavailable";
        try
        {
            using var process = Process.GetCurrentProcess();
            long mask = process.ProcessorAffinity.ToInt64();
            return "0x" + mask.ToString("X", CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is InvalidOperationException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
        {
            return "unavailable";
        }
    }
}
