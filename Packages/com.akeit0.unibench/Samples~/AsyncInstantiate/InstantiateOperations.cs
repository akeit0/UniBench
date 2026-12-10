using UniBench;
using UnityEngine;

[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]

namespace UniBenchSamples.Operations
{
    // Measures Object.InstantiateAsync of 1,000 copies from the call until its completion callback.
    // The first operation in each launch is reported separately from the warm median.
    public static class InstantiateOperations
    {
        private const int Copies = 1000;
        private static GameObject template;
        private static AsyncInstantiateOperation<GameObject> operation;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register()
        {
            if (BenchmarkSuite.IsRequested) BenchmarkSuite.Configure += Configure;
        }

        private static void Configure(BenchmarkSuite suite) =>
            suite.Operation("objects.instantiate-async/v1", parameters: "copies=1000,children=8")
                .Setup(CreateTemplate)
                .Run(() => operation = Object.InstantiateAsync(template, Copies))
                .After(DestroyCopies)
                .Validate(() => operation.Result.Length == Copies && operation.Result[0].transform.childCount == 8);

        private static void CreateTemplate()
        {
            template = new GameObject("Template");
            for (int i = 0; i < 8; i++)
                new GameObject("Child " + i, typeof(BoxCollider)).transform.SetParent(template.transform, false);
            template.SetActive(false);
        }

        private static void DestroyCopies()
        {
            foreach (var copy in operation.Result) Object.Destroy(copy);
        }
    }
}
