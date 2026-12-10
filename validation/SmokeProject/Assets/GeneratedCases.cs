#if UNIBENCH && (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX)
using UniBench;

// Registered by the UniBench source generator, with no Configure callback in this file. Times are per
// byte at every length, and neither method allocates.
[BenchmarkGroup(Unit = "byte", OperationsPerInvokeFrom = nameof(Cells))]
public class GeneratedChecksum
{
    [Params(64, 256)] public int Cells;
    private byte[] cells;

    [GlobalSetup] public void Setup()
    {
        cells = new byte[Cells];
        for (int i = 0; i < cells.Length; i++) cells[i] = (byte)(i * 31 + 7);
    }

    [Benchmark(Baseline = true)]
    public uint Scalar()
    {
        uint hash = 2166136261u;
        for (int i = 0; i < cells.Length; i++) hash = (hash ^ cells[i]) * 16777619u;
        return hash;
    }

    // Same answer, fewer loop iterations.
    [Benchmark]
    public uint Unrolled()
    {
        uint hash = 2166136261u;
        int i = 0;
        for (; i + 4 <= cells.Length; i += 4)
        {
            hash = (hash ^ cells[i]) * 16777619u;
            hash = (hash ^ cells[i + 1]) * 16777619u;
            hash = (hash ^ cells[i + 2]) * 16777619u;
            hash = (hash ^ cells[i + 3]) * 16777619u;
        }
        for (; i < cells.Length; i++) hash = (hash ^ cells[i]) * 16777619u;
        return hash;
    }
}
#endif
