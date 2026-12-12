#if UNIBENCH && (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX || UNITY_IOS)
using UniBench;

public static class GeneratedChecksum
{
    [BenchmarkRegistration]
    internal static void Configure(BenchmarkSuite suite)
    {
        foreach (int count in new[] { 64, 256 })
            suite.Group("Checksum", CaseParameters.Of(("Cells", count)), unit: "byte")
                .Setup(() => Create(count))
                .Baseline("Scalar", Scalar, operationsPerInvoke: count)
                .Add("Unrolled", Unrolled, operationsPerInvoke: count);
    }

    private static byte[] Create(int count)
    {
        var cells = new byte[count];
        for (int i = 0; i < cells.Length; i++) cells[i] = (byte)(i * 31 + 7);
        return cells;
    }
    private static uint Scalar(byte[] cells)
    {
        uint hash = 2166136261u;
        for (int i = 0; i < cells.Length; i++) hash = (hash ^ cells[i]) * 16777619u;
        return hash;
    }

    // Same answer, fewer loop iterations.
    private static uint Unrolled(byte[] cells)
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
