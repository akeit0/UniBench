using UniBench;
using UnityEngine;

[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]

namespace UniBenchSamples
{
    public static class ChunkBenchmark
    {
        private const int Cells = 256;
        private const uint Seed = 17;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register()
        {
            if (BenchmarkSuite.IsRequested) BenchmarkSuite.Configure += Configure;
        }

        private static void Configure(BenchmarkSuite suite) =>
            suite.Case("chunks.generate/v1", parameters: CaseParameters.Of(("cells", Cells), ("seed", Seed)), unit: "chunk")
                .SetupEachBatch(() => new byte[Cells])
                .Measure(Generate)
                .Expect(1935803248u);

        private static uint Generate(byte[] cells)
        {
            unchecked
            {
                uint state = Seed, checksum = 2166136261u;
                for (int i = 0; i < cells.Length; i++)
                {
                    state = 1664525u * state + 1013904223u;
                    cells[i] = (byte)(state >> 24);
                    checksum = (checksum ^ cells[i]) * 16777619u;
                }
                return checksum;
            }
        }
    }
}
