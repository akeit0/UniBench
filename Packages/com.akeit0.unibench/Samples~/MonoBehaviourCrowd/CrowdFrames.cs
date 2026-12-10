using System.Collections;
using System.Collections.Generic;
using UniBench;
using UnityEngine;

[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]

namespace UniBenchSamples.MonoBehaviours
{
    public sealed class Spinner : MonoBehaviour
    {
        public int Updates;

        private void Update()
        {
            transform.Rotate(0f, 90f * Time.deltaTime, 0f);
            Updates++;
        }
    }

    // Measures the Update phase of frames in which 5,000 MonoBehaviours rotate their transforms.
    public static class CrowdFrames
    {
        private const int Count = 5000;
        private static readonly List<Spinner> Spinners = new List<Spinner>(Count);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register()
        {
            if (BenchmarkSuite.IsRequested) BenchmarkSuite.Configure += Configure;
        }

        private static void Configure(BenchmarkSuite suite) =>
            suite.Frames("monobehaviour.crowd.update/v1", parameters: "objects=5000", scope: FrameScope.Update)
                .Setup(Spawn)
                .Validate(AllUpdatedTogether);

        private static IEnumerator Spawn()
        {
            Spinners.Clear();
            for (int i = 0; i < Count; i++)
                Spinners.Add(new GameObject("Spinner " + i, typeof(Spinner)).GetComponent<Spinner>());
            // Let Start and the first Update run before warmup.
            yield return null;
        }

        // Every spinner ran in every frame since it was spawned.
        private static bool AllUpdatedTogether()
        {
            int updates = Spinners[0].Updates;
            foreach (var spinner in Spinners)
                if (spinner.Updates != updates) return false;
            return Spinners.Count == Count && updates > 0;
        }
    }
}
