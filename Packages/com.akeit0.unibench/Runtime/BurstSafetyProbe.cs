// Keep the probe call in the managed IL so Burst itself decides whether to compile the check.
#define ENABLE_UNITY_COLLECTIONS_CHECKS
#if UNITY_6000_6_OR_NEWER || UNITY_7000_0_OR_NEWER || UNIBENCH_BURST
using System.Diagnostics;
using Unity.Burst;

namespace UniBench
{
    [BurstCompile]
    internal static class BurstSafetyProbe
    {
        [BurstCompile]
        public static int Read()
        {
            int result = 0;
            MarkChecked(ref result);
            MarkManaged(ref result);
            return result;
        }

        [Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        private static void MarkChecked(ref int result) => result = 1;

        // A managed fallback cannot tell us which checks the native compiler retained.
        [BurstDiscard]
        private static void MarkManaged(ref int result) => result = -1;
    }
}
#endif
