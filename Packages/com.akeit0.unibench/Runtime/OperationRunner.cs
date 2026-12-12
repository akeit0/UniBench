using System;
using System.Collections;
using System.Diagnostics;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.LowLevel;

namespace UniBench
{
    // An operation in flight. Completion is timestamped by the operation's own callback where Unity
    // provides one, and otherwise when the end of a frame observes it.
    internal abstract class PendingOperation
    {
        private volatile bool done;
        internal long End;
        internal bool Done => done;
        internal virtual string Completion => "callback";

        protected void Complete()
        {
            if (done) return;
            End = Stopwatch.GetTimestamp();
            done = true;
        }

        // Called at the end of every frame until Done, on the main thread.
        internal virtual void Poll() { }
        // Called once after Done, on the main thread. Rethrows the operation's failure.
        internal virtual void Observe() { }

        internal static PendingOperation From(AsyncOperation operation) => new AsyncOperationPending(operation);
        internal static PendingOperation From(Awaitable operation) => new AwaitablePending(operation);
        internal static PendingOperation From(Task operation) => new TaskPending(operation);
        internal static PendingOperation From(IEnumerator operation) => new RoutinePending(operation);

        private sealed class AsyncOperationPending : PendingOperation
        {
            internal AsyncOperationPending(AsyncOperation operation)
            {
                if (operation == null) throw new InvalidOperationException("The operation returned no AsyncOperation.");
                if (operation.isDone) Complete();
                else operation.completed += _ => Complete();
            }
        }

        private sealed class AwaitablePending : PendingOperation
        {
            private readonly Awaitable.Awaiter awaiter;

            internal AwaitablePending(Awaitable operation)
            {
                if (operation == null) throw new InvalidOperationException("The operation returned no Awaitable.");
                awaiter = operation.GetAwaiter();
                if (awaiter.IsCompleted) Complete();
                else awaiter.OnCompleted(Complete);
            }

            internal override void Observe() => awaiter.GetResult();
        }

        private sealed class TaskPending : PendingOperation
        {
            private readonly Task task;

            internal TaskPending(Task operation)
            {
                task = operation ?? throw new InvalidOperationException("The operation returned no Task.");
                task.ContinueWith(_ => Complete(), TaskContinuationOptions.ExecuteSynchronously);
            }

            internal override void Observe() => task.GetAwaiter().GetResult();
        }

        // Polls the coroutine and its yielded waits at frame boundaries.
        private sealed class RoutinePending : PendingOperation
        {
            private readonly IEnumerator routine;

            internal RoutinePending(IEnumerator operation)
            {
                routine = Steps.PerFrame(operation);
                Poll();
            }

            internal override string Completion => "frame";
            internal override void Poll()
            {
                if (!Done && !routine.MoveNext()) Complete();
            }
        }
    }

    // Runs an operation case from a hook at the end of every frame: setup once, then each operation
    // followed by its validation and the optional After step.
    internal sealed class OperationRunner
    {
        private enum State { Setup, Running, After, Done }

        private struct EndOfFrame { }

        private readonly OperationBenchmark benchmark;
        private readonly SteadyProfile profile;
        private readonly OperationResponse response;
        private readonly Action finish;
        private State state = State.Setup;
        private readonly ExceptionWatch exceptions = new ExceptionWatch();
        private IEnumerator step;
        private PendingOperation pending;
        private long started;
        private int index, frames, gcAtStart;

        private OperationRunner(OperationBenchmark benchmark, SteadyProfile profile, OperationResponse response, Action finish)
        {
            if (benchmark.Info.scope == "Warm" && profile.operations < 2)
                throw new ArgumentException("A Warm operation case needs at least two operations per launch.");
            this.benchmark = benchmark;
            this.profile = profile;
            this.response = response;
            this.finish = finish;
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            var data = response.operations;
            data.scope = benchmark.Info.scope;
            data.ticks = new long[profile.operations];
            data.frames = new int[profile.operations];
            data.gen0Collections = new int[profile.operations];
            step = benchmark.Setup == null ? null : Steps.PerFrame(benchmark.Setup());

            var loop = PlayerLoop.GetCurrentPlayerLoop();
            var top = (PlayerLoopSystem[])loop.subSystemList.Clone();
            int last = top.Length - 1;
            var inner = top[last].subSystemList ?? new PlayerLoopSystem[0];
            var wrapped = new PlayerLoopSystem[inner.Length + 1];
            Array.Copy(inner, wrapped, inner.Length);
            wrapped[inner.Length] = new PlayerLoopSystem { type = typeof(EndOfFrame), updateDelegate = EndFrame };
            top[last].subSystemList = wrapped;
            loop.subSystemList = top;
            PlayerLoop.SetPlayerLoop(loop);
        }

        internal static void Start(OperationBenchmark benchmark, SteadyProfile profile, OperationResponse response, Action finish) =>
            new OperationRunner(benchmark, profile, response, finish);

        private void EndFrame()
        {
            if (state == State.Done) return;
            try
            {
                exceptions.Check(benchmark.Info.id);
                Advance();
            }
            catch (Exception error)
            {
                UnityEngine.Debug.LogException(error);
                response.error = error.Message;
                Complete();
            }
        }

        private void Advance()
        {
            var data = response.operations;
            switch (state)
            {
                case State.Setup:
                    data.setupFrames++;
                    if (step != null && step.MoveNext()) return;
                    StartOperation();
                    return;
                case State.Running:
                    // Frame boundaries crossed between the start and the observed completion.
                    SteadyRunner.CheckSettings(response);
                    frames++;
                    pending.Poll();
                    if (pending.Done) Record();
                    return;
                case State.After:
                    if (step != null && step.MoveNext()) return;
                    exceptions.Check(benchmark.Info.id);
                    if (++index < profile.operations)
                    {
                        StartOperation();
                        return;
                    }
                    Complete();
                    return;
            }
        }

        private void Complete()
        {
            exceptions.Dispose();
            state = State.Done;
            finish();
        }

        private void StartOperation()
        {
#if UNITY_IOS && !UNITY_EDITOR
            if (index == 0) response.thermalStateBefore = SteadyRunner.ReadThermalState();
#endif
            if (index == 0) SteadyRunner.CaptureSettings(response);
            else SteadyRunner.CheckSettings(response);
            var priority = Application.backgroundLoadingPriority.ToString();
            if (index == 0) response.operations.loadingPriority = priority;
            else if (response.operations.loadingPriority != priority)
                throw new InvalidOperationException("Background loading priority changed between operations.");
            frames = 0;
            gcAtStart = GC.CollectionCount(0);
            started = Stopwatch.GetTimestamp();
            pending = benchmark.Run();
            var data = response.operations;
            if (string.IsNullOrEmpty(data.completion)) data.completion = pending.Completion;
            else if (data.completion != pending.Completion) throw new InvalidOperationException("Operations must complete the same way.");
            state = State.Running;
            if (pending.Done) Record();
        }

        private void Record()
        {
            var data = response.operations;
            pending.Observe();
            SteadyRunner.CheckSettings(response);
            if (Application.backgroundLoadingPriority.ToString() != data.loadingPriority)
                throw new InvalidOperationException("Background loading priority changed during the operation.");
            data.ticks[index] = pending.End - started;
            data.frames[index] = frames;
            data.gen0Collections[index] = GC.CollectionCount(0) - gcAtStart;
#if UNITY_IOS && !UNITY_EDITOR
            if (index + 1 == profile.operations) response.thermalStateAfter = SteadyRunner.ReadThermalState();
#endif
            if (benchmark.Validate?.Invoke() == false)
                throw new InvalidOperationException($"Result validation failed for {benchmark.Info.id} after operation {index + 1}");
            step = benchmark.After == null ? null : Steps.PerFrame(benchmark.After());
            state = State.After;
        }
    }
}
