#if UNIBENCH && (UNITY_STANDALONE_WIN || UNITY_STANDALONE_OSX)
using System.Collections;
using System.Threading;
using System.Threading.Tasks;
using UniBench;
using Unity.Collections;
using UnityEngine;
using UnityEngine.SceneManagement;

internal static class FixtureCases
{
    private sealed class Fixture
    {
        public int Count;
        public int Resets;
        public byte[] Buffer;
        public NativeArray<byte> NativeBuffer;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Register() => BenchmarkSuite.Configure += suite =>
    {
        suite.Case("test/reset", operationsPerInvoke: 2)
            .SetupEachBatch(() => new Fixture()).Measure(f => ++f.Count).Validate(n => n > 0);
        suite.Case("test/launch-fixture")
            .Setup(CreateFixture)
            .ResetEachBatch(f =>
            {
                // The first reset alone exceeds the pilot budget. Later resets exercise the warmup minimum.
                Thread.Sleep(++f.Resets == 1 ? 2100 : 20);
                f.Count = 0;
            })
            .Teardown(ReleaseFixture)
            .Measure(f =>
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                while (System.Diagnostics.Stopwatch.GetTimestamp() - start < System.Diagnostics.Stopwatch.Frequency / 1000) { }
                return ++f.Count;
            })
            .Validate(n => n > 0);
        suite.Case("test/launch-fixture-invalid")
            .Setup(CreateFixture).Teardown(ReleaseFixture).Measure(f => ++f.Count).Expect(0);
        suite.Case("test/slow")
            .Measure(() => { Thread.Sleep(15); return 42; }).Expect(42);
        suite.Case("test/allocations")
            .SetupEachBatch(() => new Fixture()).Measure(f =>
            {
                if (f.Count++ % 32 == 0) f.Buffer = new byte[4096];
                return f.Buffer.Length;
            }).Validate(n => n == 4096);
        suite.Case("test/invalid")
            .Measure(() => 1).Expect(2);
        // Grow once during the workload, then release the buffer outside the measured batch.
        suite.Case("test/tracked-memory", operationsPerInvoke: 2)
            .SetupEachBatch(() => new Fixture())
            .Teardown(f => { if (f.NativeBuffer.IsCreated) f.NativeBuffer.Dispose(); })
            .Measure(f =>
            {
                if (!f.NativeBuffer.IsCreated)
                    f.NativeBuffer = new NativeArray<byte>(8 * 1024 * 1024, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                return f.NativeBuffer.Length;
            });

        // Reload the first scene, then spend two frames in setup before warmup.
        suite.Frames("test/frames.scene", scope: FrameScope.Frame)
            .Scene(0)
            .SimulatedDeltaTime(0.25f)
            .Setup(SpendFrames)
            .Validate(() => setupFrames == 3 && SceneManager.GetActiveScene().buildIndex == 0 &&
                Mathf.Approximately(Time.deltaTime, 0.25f));
        suite.Frames("test/frames.invalid").Validate(() => false);
        // Unity reports an exception thrown from Update through the same log path as LogException.
        suite.Frames("test/frames.throws")
            .Setup(() => Debug.LogException(new System.InvalidOperationException("Fixture frame exception")))
            .Validate(() => true);

        // One case per completion type. A scene load completes by callback and is unloaded between operations.
        suite.Operation("test/op.scene")
            .Run(() => SceneManager.LoadSceneAsync(0, LoadSceneMode.Additive))
            .After(() => SceneManager.UnloadSceneAsync(SceneManager.GetSceneAt(SceneManager.sceneCount - 1)))
            .Validate(() => SceneManager.sceneCount == 2);
        suite.Operation("test/op.routine")
            .Run(() => { routineSteps = 0; return ThreeFrames(); })
            .Validate(() => routineSteps == 3);
        suite.Operation("test/op.awaitable")
            .Run(TwoFramesAsync)
            .Validate(() => awaited);
        suite.Operation("test/op.task", scope: OperationScope.First)
            .Run(DelayAtLeast20Milliseconds)
            .Validate(() => true);
        suite.Operation("test/op.throws")
            .Run(() =>
            {
                Debug.LogException(new System.InvalidOperationException("Fixture operation exception"));
                return Task.CompletedTask;
            })
            .Validate(() => true);
        suite.Operation("test/op.invalid")
            .Run(() => Task.CompletedTask)
            .Validate(() => false);
    };

    private static int routineSteps;
    private static bool awaited;

    private static Fixture CreateFixture()
    {
        Debug.Log("Creating test fixture");
        return new Fixture();
    }

    private static void ReleaseFixture(Fixture fixture) => Debug.Log($"Releasing test fixture after {fixture.Resets} resets");

    private static async Task DelayAtLeast20Milliseconds()
    {
        // OS timers can wake early. Give the measured Task a monotonic lower bound.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            int remaining = (int)System.Math.Max(1, 20 - clock.ElapsedMilliseconds);
            await Task.Delay(remaining).ConfigureAwait(false);
        } while (clock.ElapsedMilliseconds < 20);
    }

    private static IEnumerator ThreeFrames()
    {
        for (int i = 0; i < 3; i++)
        {
            yield return null;
            routineSteps++;
        }
    }

    private static async Awaitable TwoFramesAsync()
    {
        awaited = false;
        await Awaitable.NextFrameAsync();
        await Awaitable.NextFrameAsync();
        awaited = true;
    }

    private static int setupFrames;

    private static IEnumerator SpendFrames()
    {
        setupFrames = 1;
        yield return null;
        setupFrames++;
        yield return null;
        setupFrames++;
    }
}
#endif
