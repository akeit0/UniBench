#if !UNIBENCH
using UnityEditor;

namespace UniBench.Editor
{
    // Without UNIBENCH, the runtime and benchmark assemblies do not compile in this Editor, so the Editor Bench
    // window is absent. This menu item explains how to enable it.
    internal static class EditorBenchSetup
    {
        [MenuItem("Window/UniBench/Editor Bench")]
        private static void Explain()
        {
            if (EditorUtility.DisplayDialog("UniBench Editor Bench",
                    "Benchmark code compiles only where the UNIBENCH scripting define is set. To run cases in this Editor, " +
                    "create a Build Profile for benchmarking, add UNIBENCH to its Scripting Defines, and make it active. " +
                    "Switch back to your usual profile when you are done. Shipping builds made from other profiles stay " +
                    "free of benchmarks. Avoid adding UNIBENCH to the shared Player Settings, which every build uses.",
                    "Open Build Profiles", "Close"))
                EditorApplication.ExecuteMenuItem("File/Build Profiles");
        }
    }
}
#endif
