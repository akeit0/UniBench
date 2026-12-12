using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace UniBench.Cli;

// The Mac controls launches. All measured ticks are produced by the Unity player on the device.
internal sealed record IosDevice(string Id, string Model, string Os)
{
    internal static void ValidateBundle(string bundle)
    {
        if (!Regex.IsMatch(bundle, @"\A[A-Za-z0-9][A-Za-z0-9.-]*\z"))
            throw new ArgumentException("With --device, --player must name the installed application's bundle identifier.");
    }

    internal FileStream Reserve()
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Id)));
        try { return File.Open(Path.Combine(Path.GetTempPath(), $"unibench-ios-{key}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new IOException("Could not reserve the iOS device. Check for another UniBench collection.", ex); }
    }

    internal static async Task<IosDevice> Resolve(string selector, CancellationToken cancel)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("--device needs Xcode on macOS.");
        var result = await ProjectDoctor.Invoke("/usr/bin/xcrun", ["devicectl", "device", "info", "details", "--device", selector,
            "--timeout", "30", "--json-output", "-"], cancel);
        if (result.Code != 0) throw new IOException("Cannot inspect the iOS device: " + result.Error.Trim());
        using var doc = JsonDocument.Parse(result.Output);
        var device = doc.RootElement.GetProperty("result");
        var hardware = device.GetProperty("hardwareProperties");
        if (hardware.GetProperty("platform").GetString() != "iOS" ||
            (hardware.TryGetProperty("reality", out var reality) && reality.GetString() != "physical"))
            throw new ArgumentException("--device needs a physical iOS device.");
        var properties = device.GetProperty("deviceProperties");
        return new(device.GetProperty("identifier").GetString()!, hardware.GetProperty("productType").GetString()!,
            $"iOS {properties.GetProperty("osVersionNumber").GetString()} ({properties.GetProperty("osBuildUpdate").GetString()})");
    }

    internal ProcessStartInfo Start(string bundle, SteadyRequest request)
    {
        var start = new ProcessStartInfo("/usr/bin/xcrun") { UseShellExecute = false };
        foreach (string arg in new[] { "devicectl", "device", "process", "launch", "--device", Id,
            "--console", "--terminate-existing", bundle }) start.ArgumentList.Add(arg);
        start.Environment["DEVICECTL_CHILD_UNIBENCH_IOS_REQUEST"] = JsonSerializer.Serialize(request, Program.Json);
        return start;
    }

    internal async Task Fetch(string bundle, string destination, CancellationToken cancel)
    {
        var result = await ProjectDoctor.Invoke("/usr/bin/xcrun", ["devicectl", "device", "copy", "from", "--device", Id,
            "--domain-type", "appDataContainer", "--domain-identifier", bundle, "--source", "Documents/unibench-last-request.result",
            "--destination", destination], cancel);
        if (result.Code != 0) throw new IOException("Cannot retrieve the iOS benchmark response: " + result.Error.Trim());
    }
}
