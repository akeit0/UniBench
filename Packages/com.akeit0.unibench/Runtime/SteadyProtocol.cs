using System;
using System.Collections.Generic;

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
        public const int MaxInvocations = 1 << 20;
        public const int PilotBudgetMs = 2000;
        public const int WarmupBudgetMs = 2000;
        // Wall-clock limit for calibration and for warmup, including per-batch setup and teardown.
        public const int WarmupWallLimitMs = 15000;
        public const int MaxWarmupBatches = 1000;

        public bool IsValid() => targetMs >= 1 && targetMs <= 1000 &&
            warmupBatches >= 6 && warmupBatches <= MaxWarmupBatches && warmupMs >= 1 &&
            warmupMs <= WarmupBudgetMs && measuredBatches >= 1 && measuredBatches <= 10000 &&
            warmupFrames >= 0 && warmupFrames <= MaxFrames && frames >= 1 && frames <= MaxFrames &&
            operations >= 1 && operations <= MaxOperations;
        public const int MaxOperations = 10000;
        public const int MaxFrames = 100000;
    }

    [Serializable]
    internal sealed class SteadyRequest
    {
        // Increment for any change to these messages. The CLI reads only players and runs of its own version.
        public const int Version = 1;

        public int protocol;
        public string token = "";
        public string command = "";
        public string caseId = "";
        public SteadyProfile profile = new SteadyProfile();
    }

    [Serializable]
    internal sealed class CaseInfo
    {
        public string id = "";
        public string parameters = "";
        public string unit = "";
        public int operationsPerInvocation;
        // "batch" for invocation batches, "frames" for player-loop frames, "operations" for operations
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
        public string managedStrippingLevel = "unrecorded";
        public string incrementalGc = "unrecorded";
        public string burstSafetyChecks = "unrecorded";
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
        // "release" when the player's scripts were compiled with optimizations, "debug" otherwise. Unity
        // compiles a development player's scripts as debug unless unibench build --allocations replaces them.
        public string scripts = "";
        // "enabled" or "disabled" when the player includes Burst, "absent" otherwise.
        public string burst = "";
        public BuildSettingsMetadata buildSettings = new BuildSettingsMetadata();
    }

    [Serializable]
    internal sealed class Batch
    {
        public int invocations;
        public long ticks;
        public int gen0Collections;
        public string lastResult = "";
        // Bytes allocated during the timed loop, or -1 when the player cannot count them.
        public long allocatedBytes = -1;
    }

    [Serializable]
    internal sealed class SteadyResponse
    {
        public int protocol;
        public string token = "";
        public string error = "";
        public PlayerMetadata player = new PlayerMetadata();
        public List<CaseInfo> cases = new List<CaseInfo>();
        public long frequency;
        public long[] timerReadTicks = new long[0];
        public long targetTicks;
        public int invocations;
        public bool targetReached;
        public bool unstable;
        public bool profilerEnabled;
        public int jobWorkers;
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
        public FrameData frames = new FrameData();
        public OperationData operations = new OperationData();
    }
}
