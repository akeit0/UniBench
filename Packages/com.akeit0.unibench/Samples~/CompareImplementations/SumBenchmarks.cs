using System;
using System.Linq;
using UniBench;

[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]

namespace UniBenchSamples.Compare
{
    // Three ways to sum an array, compared against the plain loop. The UniBench source generator turns
    // this class into six cases, one per method and Length:
    //   unibench run --player PLAYER --filter "Sum.*"
    // The suite summary then shows time and allocation per element, and each method's ratio to the
    // baseline for the same Length. Linq allocates a delegate and an enumerator per call.
    [BenchmarkGroup("Sum", Unit = "element", OperationsPerInvokeFrom = nameof(Length))]
    public class SumBenchmarks
    {
        [Params(1_000, 100_000)] public int Length;
        private int[] values;

        [GlobalSetup]
        public void Setup()
        {
            var random = new Random(17);
            values = new int[Length];
            for (int i = 0; i < values.Length; i++) values[i] = random.Next(-1000, 1000);
        }

        [Benchmark(Baseline = true)]
        public long ForLoop()
        {
            long sum = 0;
            for (int i = 0; i < values.Length; i++) sum += values[i];
            return sum;
        }

        [Benchmark]
        public long Foreach()
        {
            long sum = 0;
            foreach (int value in values) sum += value;
            return sum;
        }

        [Benchmark]
        public long Linq() => values.Sum(v => (long)v);
    }
}
