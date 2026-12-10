using System;
using Unity.Profiling;

namespace UniBench
{
    internal sealed class TrackedMemorySamples : IDisposable
    {
        private ProfilerRecorder recorder;
        private readonly long[] deltas;
        private int index;

        internal TrackedMemorySamples(long[] deltas)
        {
            this.deltas = deltas;
            recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "Total Used Memory");
            if (!recorder.Valid)
                throw new InvalidOperationException("Unity's Total Used Memory counter is unavailable in this player.");
        }

        internal long Read() => recorder.CurrentValue;
        internal void RecordSince(long before) => deltas[index++] = Read() - before;
        public void Dispose() => recorder.Dispose();
    }

    // Counts managed bytes allocated during a batch's timed loop, for an Allocated column like BenchmarkDotNet's
    // memory diagnoser. Two counters exist:
    //   "thread" — GC.GetAllocatedBytesForCurrentThread, exact for the measuring thread. Only CoreCLR implements
    //              it: IL2CPP throws and Unity's Mono returns no count.
    //   "frame"  — the profiler's "GC Allocated In Frame" counter, exact for every thread in the current frame.
    //              Only development players have it, so Mono and IL2CPP count allocations in a development
    //              player whose scripts unibench build --allocations compiles as release. A batch runs within
    //              one frame, so the difference of two reads is the batch's allocation.
    internal static class AllocationCounter
    {
        internal static string Kind { get; private set; } = "unavailable";
        internal static bool Available => Kind != "unavailable";
        private static bool probed;
        private static ProfilerRecorder frame;

        // Checks once that a counter sees a known allocation, and nothing for no work.
        internal static string Probe()
        {
            if (probed) return Kind;
            probed = true;
            const int size = 64 * 1024;
            try
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                Keep(new byte[size]);
                long after = GC.GetAllocatedBytesForCurrentThread();
                long empty = GC.GetAllocatedBytesForCurrentThread() - GC.GetAllocatedBytesForCurrentThread();
                if (after - before >= size && after - before < 2 * size && empty == 0)
                    return Kind = "thread";
            }
            catch (Exception) { }
            if (!UnityEngine.Debug.isDebugBuild) return Kind;
            frame = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            if (!frame.Valid) return Kind;
            // Another thread can allocate between two reads. Accept the counter once a probe is clean.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                long before = frame.CurrentValue;
                Keep(new byte[size]);
                long after = frame.CurrentValue;
                long empty = frame.CurrentValue - frame.CurrentValue;
                if (after - before >= size && after - before < 2 * size && empty == 0)
                    return Kind = "frame";
            }
            frame.Dispose();
            return Kind;
        }

        internal static long Read()
        {
            if (Kind == "thread") return GC.GetAllocatedBytesForCurrentThread();
            if (Kind == "frame") return frame.CurrentValue;
            return 0;
        }

        private static object kept;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void Keep(object value) { kept = value; kept = null; }
    }
}
