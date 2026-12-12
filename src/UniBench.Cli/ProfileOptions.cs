using System.Globalization;

namespace UniBench.Cli;

// The measurement-profile options shared by run and compare, with one set of ranges. The ranges match
// SteadyProfile.IsValid, so an accepted option never yields a profile the player rejects.
internal static class ProfileOptions
{
    internal static readonly string[] Names =
        ["--target-ms", "--batches", "--measurement-ms", "--warmup-batches", "--warmup-ms", "--frames", "--warmup-frames", "--operations"];

    internal static void Preset(SteadyProfile profile, bool shortRun, HashSet<string> seen)
    {
        if (!seen.Contains("--target-ms")) profile.targetMs = shortRun ? 10 : 25;
        if (!seen.Contains("--batches")) profile.measuredBatches = shortRun ? 5 : 15;
        if (!seen.Contains("--warmup-batches")) profile.warmupBatches = 6;
        if (!seen.Contains("--warmup-ms")) profile.warmupMs = shortRun ? 100 : 250;
        if (!shortRun) return;
        if (!seen.Contains("--frames")) profile.frames = 120;
        if (!seen.Contains("--warmup-frames")) profile.warmupFrames = 30;
        if (!seen.Contains("--operations")) profile.operations = 4;
    }

    // Resolve once before collection. Both arms and exported plans retain the same fixed count.
    internal static void ApplyMeasurementTime(SteadyProfile profile, int? milliseconds, HashSet<string> seen)
    {
        if (milliseconds is not int ms) return;
        if (seen.Contains("--batches")) throw new ArgumentException("Choose --measurement-ms or --batches.");
        int count = (ms - 1) / profile.targetMs + 1;
        if (count > 10000) throw new ArgumentException("--measurement-ms at this --target-ms exceeds 10000 batches.");
        profile.measuredBatches = count;
    }

    // Only these settings affect the measured workload of this case kind.
    internal static Dictionary<string, int> MeasuredFields(SteadyProfile p, string kind) => kind switch
    {
        "batch" => new() { [nameof(p.targetMs)] = p.targetMs, [nameof(p.warmupBatches)] = p.warmupBatches,
            [nameof(p.warmupMs)] = p.warmupMs, [nameof(p.measuredBatches)] = p.measuredBatches },
        "frame" => new() { [nameof(p.warmupFrames)] = p.warmupFrames, [nameof(p.frames)] = p.frames },
        "operation" => new() { [nameof(p.operations)] = p.operations },
        _ => throw new InvalidDataException("Unknown benchmark kind: " + kind)
    };

    // Applies key to the profile and returns true, or returns false for any other option.
    internal static bool TryApply(SteadyProfile profile, string key, Func<string> value)
    {
        int Integer(int min, int max)
        {
            string text = value();
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= min && n <= max ? n :
                throw new ArgumentException($"Expected an integer from {min} to {max} for {key}, got '{text}'.");
        }
        switch (key)
        {
            case "--target-ms": profile.targetMs = Integer(1, 1000); return true;
            case "--batches": profile.measuredBatches = Integer(1, 10000); return true;
            // The drift check compares the last six warmup batches.
            case "--warmup-batches": profile.warmupBatches = Integer(6, SteadyProfile.MaxWarmupBatches); return true;
            case "--warmup-ms": profile.warmupMs = Integer(1, SteadyProfile.MaxWarmupMs); return true;
            case "--frames": profile.frames = Integer(1, SteadyProfile.MaxFrames); return true;
            case "--warmup-frames": profile.warmupFrames = Integer(0, SteadyProfile.MaxFrames); return true;
            case "--operations": profile.operations = Integer(1, SteadyProfile.MaxOperations); return true;
            default: return false;
        }
    }
}
