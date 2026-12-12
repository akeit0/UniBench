using System;
using System.Collections.Generic;
using System.Linq;

// Shared with the desktop CLI. Keep these field-based records compatible with Unity JsonUtility.
// Each endpoint assigns different fields. The other endpoint populates them via deserialization.
#pragma warning disable CS0649
namespace UniBench
{
    [Serializable]
    internal sealed class SteadyProfile
    {
        public int targetMs = 10;
        public int warmupBatches = 8;
        public int warmupMs = 500;
        public int measuredBatches = 20;
        public bool trackedMemory;
        public int warmupFrames = 120;
        public int frames = 600;
        public int operations = 10;
        // Largest positive power of two representable by the int batch counter.
        // The calibration time and wall-clock budgets still bound each pass.
        public const int MaxDoublings = 30;
        public const int MaxInvocations = 1 << MaxDoublings;
        public const int PilotBudgetMs = 2000;
        public const int WarmupBudgetMs = 2000;
        public const int MaxWarmupMs = 60000;
        // Calibration wall limit and the minimum wall budget for warmup, including setup and teardown.
        public const int WarmupWallLimitMs = 15000;
        public const int MaxWarmupBatches = 1000;

        internal bool WarmupUnstable(List<Batch> batches, long ticks, long frequency) =>
            batches.Count < warmupBatches || ticks < Math.Ceiling(warmupMs * (double)frequency / 1000) || Drifting(batches);

        private static bool Drifting(List<Batch> batches)
        {
            int n = batches.Count;
            long earlier = Median3(batches[n-6].ticks, batches[n-5].ticks, batches[n-4].ticks);
            long later = Median3(batches[n-3].ticks, batches[n-2].ticks, batches[n-1].ticks);
            return earlier == 0 || Math.Abs((double)later - earlier) > 0.10 * earlier;
        }

        private static long Median3(long a, long b, long c) => Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), c));

        public bool IsValid() => targetMs >= 1 && targetMs <= 1000 &&
            warmupBatches >= 6 && warmupBatches <= MaxWarmupBatches && warmupMs >= 1 &&
            warmupMs <= MaxWarmupMs && measuredBatches >= 1 && measuredBatches <= 10000 &&
            warmupFrames >= 0 && warmupFrames <= MaxFrames && frames >= 1 && frames <= MaxFrames &&
            operations >= 1 && operations <= MaxOperations;
        public const int MaxOperations = 10000;
        public const int MaxFrames = 100000;
    }

    [Serializable]
    internal sealed class SteadyRequest
    {
        // Increment for any change to these messages. The CLI launches only players of its own protocol.
        // Saved runs embed responses and use the CLI's archive schema (FileFormat.cs).
        public const int Version = 12;

        public int protocol;
        public string token = "";
        public string command = "";
        public string caseId = "";
        public SteadyProfile profile = new SteadyProfile();
    }

    [Serializable]
    internal sealed class CaseInfo
    {
        internal (string, string, string, string, int, string, string, string) WorkKey =>
            (parameters, kind, scope, unit, operationsPerInvocation, fixtureMode, inputId, validationRule);

        internal bool SameWork(CaseInfo other) => WorkKey == other.WorkKey;

        internal bool SameDefinition(CaseInfo other) =>
            id == other.id && group == other.group && baseline == other.baseline && SameWork(other);

        // Optional workload identity and checked result contract, shared by catalog and run evidence.
        public string inputId = "";
        public string validationRule = "";
        public string id = "";
        public string parameters = "";
        public string unit = "";
        public int operationsPerInvocation;
        // "batch" for invocation batches, "frame" for player-loop frames, "operation" for operations
        // that complete across frames.
        public string kind = "batch";
        // "none", "per-batch", "per-launch" or "per-launch-with-reset" for a batch case, "not-applicable" otherwise.
        public string fixtureMode = "";
        // Cases registered together to compare implementations share a group. Reports show each case's
        // ratio to the group's baseline with the same parameters. Empty for a standalone case.
        public string group = "";
        public bool baseline;
        // For frame cases, "Frame" or the name of the top-level player-loop phase that is gated. For
        // operation cases, "First" or "Warm".
        public string scope = "";
        // Identity of the native code a batch case's work delegate runs, for IL2CPP players: the offset of its
        // function from a fixed function in the same binary, for example "il2cpp:+1234". The native linker can
        // fold methods that compile to identical machine code into one function, so two cases of a group with
        // the same value run the same code. "unavailable" where the backend cannot tell (Mono, CoreCLR) and
        // "not-applicable" for frame and operation cases.
        public string nativeCode = "";
    }

    [Serializable]
    internal sealed class OperationData
    {
        public string scope = "";
        // "callback" when the operation's completion callback stamped the end, "frame" when the end of a
        // frame observed it.
        public string completion = "";
        public string loadingPriority = "";
        public int setupFrames;
        // Per operation in launch order. The first runs cold within the process.
        public long[] ticks = new long[0];
        public int[] frames = new int[0];
        public int[] gen0Collections = new int[0];
    }

    [Serializable]
    internal sealed class FrameData
    {
        public string scope = "";
        public float simulatedDeltaTime;
        public int setupFrames;
        public int warmupFrames;
        public string[] phases = new string[0];
        // Ticks from the start of the first phase to the end of the last, per measured frame.
        public long[] frameTicks = new long[0];
        // Ticks per phase, frame-major: phaseTicks[frame * phases.Length + phase].
        public long[] phaseTicks = new long[0];
        public int[] gen0Collections = new int[0];
        // FixedUpdate runs per measured frame.
        public int[] fixedSteps = new int[0];
        // Ticks from the end of the previous frame's last phase to the start of this frame, which the
        // frame total excludes.
        public long[] betweenFrameTicks = new long[0];
    }

    [Serializable]
    internal sealed class BuildSettingsMetadata
    {
        public string il2cppCompilerConfiguration = "unrecorded";
        public string il2cppCodeGeneration = "unrecorded";
        // CLI-built players compile the timed workload without development-only script options.
        internal static string ExpectedScripts(string variant) => variant == "Debug" ? "debug" : "release";
        public string managedCodeVariant = "unrecorded";
        public string managedStrippingLevel = "unrecorded";
        public string incrementalGc = "unrecorded";
        public string burstSafetyChecks = "unrecorded";
    }

    [Serializable]
    internal sealed class PlayerSourceMetadata
    {
        public string benchmarkCommit = "";
        public string benchmarkWorktree = "";
        public string builderVersion = "";
        public string builderCommit = "";
        public string builderWorktree = "";
        public string builderModuleId = "";
        // A hash of the uncommitted changes when benchmarkWorktree is dirty, otherwise empty.
        public string benchmarkChanges = "";
        // Git state of local file: packages outside the benchmark repository, "name=commit (state)" joined by "; ".
        public string packageSources = "";
        // Digest of the staged inputs for CLI builds.
        public string stagedInputs = "";
    }

    [Serializable]
    internal class PlayerMetadata
    {
        public string unity = "";
        public string backend = "";
        public string buildGuid = "";
        public string platform = "";
        public string cpu = "";
        public bool development;
        // Optimization observed on the probe assembly, independent of the configured managed code variant.
        public string scripts = "";
        // "enabled" or "disabled" when the player includes Burst, "absent" otherwise.
        public string burst = "";
        public PlayerSourceMetadata provenance = new PlayerSourceMetadata();
        public BuildSettingsMetadata buildSettings = new BuildSettingsMetadata();
    }

    [Serializable]
    internal sealed class StartupMarker : PlayerMetadata
    {
        public const int Version = 2;
        public int protocol;
        public string token = "";
    }

    [Serializable]
    internal sealed class Batch
    {
        public int invocations;
        public long ticks;
        public int gen0Collections;
        public string lastResult = "";
        public string resultType = "";
        internal string ResultKey => Key(resultType, lastResult);

        // Enum type IDs can contain "::". Escape the separator only on the type side.
        internal static string Key(string type, string value) =>
            type.Length == 0 ? "" : type.Replace("%", "%25").Replace(":", "%3A") + ":" + value;

        internal static bool ResultsDiffer(string rule, string left, string right) =>
            left.Length > 0 && right.Length > 0 && !rule.StartsWith("rule:", StringComparison.Ordinal) && left != right;
        // Bytes allocated during the timed loop, or -1 when the player cannot count them.
        public long allocatedBytes = -1;
    }

    // unibench run --in-editor: one Editor process lists the cases and measures the selected batch cases.
    [Serializable]
    internal sealed class EditorBenchRequest
    {
        public int protocol;
        public string token = "";
        public string command = "";
        // The CLI's selection: IDs, --filter globs with * and ?, or all. Frame and operation cases that a
        // filter or all selects are skipped. Naming one is an error.
        public string[] ids = new string[0];
        public string[] filters = new string[0];
        public bool all;
        public SteadyProfile profile = new SteadyProfile();
    }

    [Serializable]
    internal sealed class EditorBenchResult
    {
        public int protocol;
        public string token = "";
        public string error = "";
        public string activeBuildTarget = "";
        public List<CaseInfo> cases = new List<CaseInfo>();
        public string[] skipped = new string[0];
        // One launch per selected batch case, in case ID order.
        public List<BatchResponse> runs = new List<BatchResponse>();
    }

    internal static class CaseFilter
    {
        // * for any characters and ? for one, as the CLI's --filter.
        internal static bool Matches(string pattern, string text)
        {
            int p = 0, t = 0, star = -1, mark = 0;
            while (t < text.Length)
            {
                if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
                else if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t])) { p++; t++; }
                else if (star >= 0) { p = star + 1; t = ++mark; }
                else return false;
            }
            while (p < pattern.Length && pattern[p] == '*') p++;
            return p == pattern.Length;
        }
    }

    [Serializable]
    internal abstract class SteadyResponse
    {
        public int protocol;
        public string token = "";
        public string error = "";
        public PlayerMetadata player = new PlayerMetadata();
        public List<CaseInfo> cases = new List<CaseInfo>();
        public long frequency;
        public bool profilerEnabled;
        public int jobWorkers;
        // Required for completed iOS measurements. Empty on other platforms and catalog probes.
        public string thermalStateBefore = "";
        public string thermalStateAfter = "";
    }

    [Serializable]
    internal sealed class CatalogResponse : SteadyResponse { }

    [Serializable]
    internal sealed class BatchResponse : SteadyResponse
    {
        internal double NanosecondsPerUnit(Batch batch) =>
            batch.ticks * 1e9 / frequency / batch.invocations / cases[0].operationsPerInvocation;

        internal (double[] Values, double Median) MeasuredTimes()
        {
            var values = measured.Select(NanosecondsPerUnit).ToArray();
            var sorted = values.OrderBy(v => v).ToArray();
            double low = sorted[(sorted.Length - 1) / 2];
            return (values, low + (sorted[sorted.Length / 2] - low) / 2);
        }

        public long[] timerReadTicks = new long[0];
        public long targetTicks;
        public int invocations;
        public bool targetReached;
        public bool unstable;
        // "thread" when batches count the bytes their thread allocates (CoreCLR), "frame" when they count every
        // thread's allocations with the profiler's frame counter (development players), "unavailable" otherwise.
        public string allocationCounter = "unavailable";
        public List<Batch> pilot = new List<Batch>();
        public List<Batch> warmup = new List<Batch>();
        public List<Batch> confirmation = new List<Batch>();
        public List<Batch> harness = new List<Batch>();
        public List<Batch> measured = new List<Batch>();
        // Signed change in Unity's process-wide Total Used Memory, in measured batch order.
        public long[] trackedMemoryDeltaBytes = new long[0];
    }

    [Serializable]
    internal sealed class FrameResponse : SteadyResponse
    {
        public FrameData frames = new FrameData();
    }

    [Serializable]
    internal sealed class OperationResponse : SteadyResponse
    {
        public OperationData operations = new OperationData();
    }
}
