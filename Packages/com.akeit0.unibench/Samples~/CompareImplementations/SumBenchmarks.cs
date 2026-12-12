using System;
using System.Linq;
using UniBench;

[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]

namespace UniBenchSamples.Compare
{
    public static class SumBenchmarks
    {
        [BenchmarkRegistration]
        internal static void Configure(BenchmarkSuite suite)
        {
            Register(suite, 1_000, 45_907L);
            Register(suite, 100_000, -288_708L);
        }

        private static void Register(BenchmarkSuite suite, int length, long expected)
        {
            var validate = Expect.Equal(expected);
            suite.Group("Sum", CaseParameters.Of(("Length", length)), unit: "element", inputId: "random-17/v1/length-" + length)
                .Setup(() => Create(length))
                .Baseline("ForLoop", ForLoop, validate, operationsPerInvoke: length)
                .Add("Foreach", Foreach, validate, operationsPerInvoke: length)
                .Add("Linq", Linq, validate, operationsPerInvoke: length);
        }

        private static int[] Create(int length)
        {
            var random = new Random(17);
            var values = new int[length];
            for (int i = 0; i < values.Length; i++) values[i] = random.Next(-1000, 1000);
            return values;
        }
        private static long ForLoop(int[] values)
        {
            long sum = 0;
            for (int i = 0; i < values.Length; i++) sum += values[i];
            return sum;
        }

        private static long Foreach(int[] values)
        {
            long sum = 0;
            foreach (int value in values) sum += value;
            return sum;
        }

        private static long Linq(int[] values) => values.Sum(v => (long)v);
    }
}
