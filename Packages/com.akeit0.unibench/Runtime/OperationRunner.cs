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

        // Advances once when started and once per frame after that, like a coroutine. Whatever it
        // yields waits one frame.
        private sealed class RoutinePending : PendingOperation
        {
            private readonly IEnumerator routine;

            internal RoutinePending(IEnumerator operation)
            {
                routine = operation ?? throw new InvalidOperationException("The operation returned no IEnumerator.");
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
        private readonly SteadyResponse response;
        private readonly Action finish;
        private State state = State.Setup;
        private readonly ExceptionWatch exceptions = new ExceptionWatch();
        private IEnumerator step;
        private PendingOperation pending;
        private long started;
        private int index, frames, gcAtStart;

        private OperationRunner(OperationBenchmark benchmark, SteadyProfile profile, SteadyResponse response, Action finish)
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
            data.loadingPriority = Application.backgroundLoadingPriority.ToString();
            data.ticks = new long[profile.operations];
            data.frames = new int[profile.operations];
            data.gen0Collections = new int[profile.operations];
            step = benchmark.Setup?.Invoke();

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

        internal static void Start(OperationBenchmark benchmark, SteadyProfile profile, SteadyResponse response, Action finish) =>
            new OperationRunner(benchmark, profile, response, finish);

        private void EndFrame()
        {
            if (state == State.Done) return;
            try
            {
                if (exceptions.Failure is string failure)
                    throw new InvalidOperationException($"An exception was logged during {benchmark.Info.id}: {failure}");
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
                    frames++;
                    pending.Poll();
                    if (pending.Done) Record();
                    return;
                case State.After:
                    if (step != null && step.MoveNext()) return;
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
            data.ticks[index] = pending.End - started;
            data.frames[index] = frames;
            data.gen0Collections[index] = GC.CollectionCount(0) - gcAtStart;
            if (benchmark.Validate?.Invoke() == false)
                throw new InvalidOperationException($"Result validation failed for {benchmark.Info.id} after operation {index + 1}");
            step = benchmark.After?.Invoke();
            state = State.After;
        }
    }
}
