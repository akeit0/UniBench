using System.Globalization;

namespace UniBench.Cli;

// The measurement-profile options shared by run and compare, with one set of ranges. The ranges match
// SteadyProfile.IsValid, so an accepted option never yields a profile the player rejects.
internal static class ProfileOptions
{
    internal static readonly string[] Names =
        ["--target-ms", "--batches", "--warmup-batches", "--warmup-ms", "--frames", "--warmup-frames", "--operations"];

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
            case "--warmup-ms": profile.warmupMs = Integer(1, SteadyProfile.WarmupBudgetMs); return true;
            case "--frames": profile.frames = Integer(1, SteadyProfile.MaxFrames); return true;
            case "--warmup-frames": profile.warmupFrames = Integer(0, SteadyProfile.MaxFrames); return true;
            case "--operations": profile.operations = Integer(1, SteadyProfile.MaxOperations); return true;
            default: return false;
        }
    }
}
