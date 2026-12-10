using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using UnityEngine;

namespace UniBench
{
    // Registration follows the same rules for every kind of case:
    // - A case is registered as soon as it is defined: Measure for a batch case, Frames or Operation for
    //   the others, Baseline or Add in a group. Nothing has to be called at the end.
    // - Setup runs once per launch everywhere, like BenchmarkDotNet's [GlobalSetup]. A batch fixture that
    //   must be rebuilt before every batch uses SetupEachBatch. ResetEachBatch and Teardown follow Setup by
    //   name, before the work, so the two Action<T> callbacks cannot swap places.
    // - Validate and Expect are optional and check the result after the work.
    // - Batch work takes operationsPerInvoke, then unit, as optional arguments in that order.
    // - Batch work must finish within the call. A Task, coroutine, AsyncOperation or deferred IEnumerable
    //   result is rejected: the batch would time only starting it. Use Operation for asynchronous work.
    // - Parameters are "name=value" pairs separated by commas. CaseParameters.Of builds them.
    public sealed class BenchmarkSuite
    {
        internal static string RequestPath => Environment.GetEnvironmentVariable("UNIBENCH_STEADY_REQUEST");
        // True for catalog and measurement launches. Registration hooks can skip startup-only launches.
        public static bool IsRequested => !string.IsNullOrEmpty(RequestPath);

        // Subscribe from RuntimeInitializeLoadType.BeforeSceneLoad. Only benchmark launches invoke this event.
        public static event Action<BenchmarkSuite> Configure;
        private readonly SortedDictionary<string, IBenchmark> cases =
            new SortedDictionary<string, IBenchmark>(StringComparer.Ordinal);

        internal static BenchmarkSuite Build()
        {
            var suite = new BenchmarkSuite();
            // One handler at a time, so a failing registration names its source. A multicast invoke would
            // stop at the first exception and report it without saying which handler threw.
            foreach (var handler in Configure?.GetInvocationList() ?? Array.Empty<Delegate>())
            {
                try { ((Action<BenchmarkSuite>)handler)(suite); }
                catch (Exception error)
                {
                    var method = handler.Method;
                    throw new InvalidOperationException($"Benchmark registration {method.DeclaringType?.FullName}.{method.Name} failed: {error.Message}", error);
                }
            }
            foreach (var entry in suite.cases)
            {
                if (entry.Value == null)
                    throw new InvalidOperationException($"Benchmark case {entry.Key} has no work. Call Measure on the value Case returns.");
                if (entry.Value is OperationBenchmark { Run: null })
                    throw new InvalidOperationException($"Operation case {entry.Key} has no work. Call Run on the value Operation returns.");
            }
            return suite;
        }

        internal IEnumerable<IBenchmark> Cases => cases.Values;
        internal IBenchmark Find(string id) => cases.TryGetValue(id, out var benchmark) ? benchmark :
            throw new ArgumentException("Unknown benchmark case: " + id + ". Registered cases: " +
                (cases.Count == 0 ? "none" : string.Join(", ", cases.Keys)) + ".");

        // A case that calls its work in calibrated batches. Measure registers it.
        public CaseBuilder Case(string id, string parameters = "", int operationsPerInvoke = 1, string unit = "operation")
        {
            Checks.Work(operationsPerInvoke, unit);
            parameters = Checks.Parameters(parameters);
            Reserve(id);
            return new CaseBuilder(this, new CaseInfo { id = id, parameters = parameters, unit = unit,
                operationsPerInvocation = operationsPerInvoke });
        }

        // Measure whole frames of Unity's player loop: MonoBehaviour updates, physics, animation, the
        // default ECS world and rendering submission all run in their usual phases. The scope selects the
        // value that reports and comparisons gate on. Every phase is recorded either way. Registered here.
        public FrameCaseBuilder Frames(string id, string parameters = "", FrameScope scope = FrameScope.Frame)
        {
            var benchmark = new FrameBenchmark(new CaseInfo { id = id, parameters = Checks.Parameters(parameters), unit = "frame",
                operationsPerInvocation = 1, kind = "frames", scope = scope.ToString(), fixtureMode = "not-applicable" });
            Register(benchmark);
            return new FrameCaseBuilder(benchmark);
        }

        // Measure operations that complete across frames, such as scene loads, asynchronous instantiation,
        // asset loads and async methods. Each launch runs the operation several times in sequence. The
        // first is cold within the process and is reported separately. The scope selects whether reports
        // and comparisons gate on the first operation or on the median of the rest. Registered here; Run
        // sets the measured operation.
        public OperationCaseBuilder Operation(string id, string parameters = "", OperationScope scope = OperationScope.Warm)
        {
            var benchmark = new OperationBenchmark(new CaseInfo { id = id, parameters = Checks.Parameters(parameters), unit = "operation",
                operationsPerInvocation = 1, kind = "operations", scope = scope.ToString(), fixtureMode = "not-applicable" });
            Register(benchmark);
            return new OperationCaseBuilder(benchmark);
        }

        // Register several implementations of the same work as one group, in the style of BenchmarkDotNet.
        // Each Baseline or Add call registers one batch case with the ID "name.Method", followed by
        // "(parameters)" when there are any. Reports compare each case with the group's baseline.
        public GroupBuilder Group(string name, string parameters = "", string unit = "operation")
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A group requires a name.");
            if (string.IsNullOrWhiteSpace(unit)) throw new ArgumentException("A group requires a unit.");
            return new GroupBuilder(this, name, Checks.Parameters(parameters), unit);
        }

        internal void Register(IBenchmark benchmark)
        {
            Reserve(benchmark.Info.id);
            cases[benchmark.Info.id] = benchmark;
        }

        // A batch case registers its ID before Measure supplies the work.
        internal void Complete(IBenchmark benchmark) => cases[benchmark.Info.id] = benchmark;

        private void Reserve(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A case requires an ID.");
            if (cases.ContainsKey(id)) throw new ArgumentException("Duplicate case ID: " + id);
            cases.Add(id, null);
        }

        public sealed class FrameCaseBuilder
        {
            private readonly FrameBenchmark benchmark;
            internal FrameCaseBuilder(FrameBenchmark benchmark) => this.benchmark = benchmark;

            // Load a scene from the build's scene list, replacing the current scene, before setup.
            public FrameCaseBuilder Scene(string nameOrPath)
            {
                if (string.IsNullOrWhiteSpace(nameOrPath)) throw new ArgumentException("Name a scene.", nameof(nameOrPath));
                benchmark.SceneName = nameOrPath;
                benchmark.SceneIndex = -1;
                return this;
            }

            public FrameCaseBuilder Scene(int buildIndex)
            {
                if (buildIndex < 0) throw new ArgumentOutOfRangeException(nameof(buildIndex));
                benchmark.SceneIndex = buildIndex;
                benchmark.SceneName = null;
                return this;
            }

            // Runs once per launch after the scene loads. Warmup starts on the frame after it returns.
            public FrameCaseBuilder Setup(Action setup) => Setup(Steps.Once(setup));

            // A coroutine that can span frames, for example to spawn objects and let Start run. Each
            // yield waits one frame, whatever it returns. Warmup starts after it finishes.
            public FrameCaseBuilder Setup(Func<IEnumerator> setup)
            {
                Checks.Unset(benchmark.Setup, "Setup", benchmark.Info.id);
                benchmark.Setup = setup ?? throw new ArgumentNullException(nameof(setup));
                return this;
            }

            // Game time that every frame advances through Time.captureDeltaTime. The default is
            // Time.fixedDeltaTime, so each frame runs exactly one fixed update.
            public FrameCaseBuilder SimulatedDeltaTime(float seconds)
            {
                if (!(seconds > 0)) throw new ArgumentOutOfRangeException(nameof(seconds));
                benchmark.DeltaTime = seconds;
                return this;
            }

            // Optional. Checked after the measured frames.
            public FrameCaseBuilder Validate(Func<bool> validate)
            {
                Checks.Unset(benchmark.Validate, "Validate", benchmark.Info.id);
                benchmark.Validate = validate ?? throw new ArgumentNullException(nameof(validate));
                return this;
            }
        }

        public sealed class OperationCaseBuilder
        {
            private readonly OperationBenchmark benchmark;
            internal OperationCaseBuilder(OperationBenchmark benchmark) => this.benchmark = benchmark;

            // Runs once per launch before the first operation. A coroutine can span frames.
            public OperationCaseBuilder Setup(Action setup) => Setup(Steps.Once(setup));
            public OperationCaseBuilder Setup(Func<IEnumerator> setup)
            {
                Checks.Unset(benchmark.Setup, "Setup", benchmark.Info.id);
                benchmark.Setup = setup ?? throw new ArgumentNullException(nameof(setup));
                return this;
            }

            // The measured operation, from the moment it is called until it completes. Required.
            public OperationCaseBuilder Run(Func<AsyncOperation> operation) => Run(Wrap(operation, o => PendingOperation.From(o())));
            public OperationCaseBuilder Run(Func<Awaitable> operation) => Run(Wrap(operation, o => PendingOperation.From(o())));
            public OperationCaseBuilder Run(Func<Task> operation) => Run(Wrap(operation, o => PendingOperation.From(o())));
            // A coroutine-style operation, also usable for handles that implement IEnumerator. Completion is
            // observed at the end of a frame.
            public OperationCaseBuilder Run(Func<IEnumerator> operation) => Run(Wrap(operation, o => PendingOperation.From(o())));

            private static Func<PendingOperation> Wrap<TOperation>(TOperation operation, Func<TOperation, PendingOperation> start)
                where TOperation : Delegate
            {
                if (operation == null) throw new ArgumentNullException(nameof(operation));
                return () => start(operation);
            }

            private OperationCaseBuilder Run(Func<PendingOperation> operation)
            {
                Checks.Unset(benchmark.Run, "Run", benchmark.Info.id);
                benchmark.Run = operation;
                return this;
            }

            // Runs after each operation and its validation, for example to unload a scene or release an
            // asset. It is not measured.
            public OperationCaseBuilder After(Action after) => After(Steps.Once(after));
            public OperationCaseBuilder After(Func<AsyncOperation> after)
            {
                if (after == null) throw new ArgumentNullException(nameof(after));
                return After(() => Steps.Wait(after()));
            }
            public OperationCaseBuilder After(Func<IEnumerator> after)
            {
                Checks.Unset(benchmark.After, "After", benchmark.Info.id);
                benchmark.After = after ?? throw new ArgumentNullException(nameof(after));
                return this;
            }

            // Optional. Checked after every operation, outside the measured time.
            public OperationCaseBuilder Validate(Func<bool> validate)
            {
                Checks.Unset(benchmark.Validate, "Validate", benchmark.Info.id);
                benchmark.Validate = validate ?? throw new ArgumentNullException(nameof(validate));
                return this;
            }
        }

        public sealed class CaseBuilder
        {
            private readonly BenchmarkSuite suite;
            private readonly CaseInfo info;
            private bool measured;
            internal CaseBuilder(BenchmarkSuite suite, CaseInfo info) { this.suite = suite; this.info = info; }
            internal CaseInfo Info => info;

            // Measure parameterless work and register the case. No fixture is required.
            public Measurement<TResult> Measure<TResult>(Func<TResult> work)
            {
                if (work == null) throw new ArgumentNullException(nameof(work));
                return Register(new Benchmark<object, TResult>(info, work));
            }

            // Work without a result. Nothing is validated.
            public void Measure(Action work)
            {
                Register(new Benchmark<object, bool>(info, Checks.Complete(work, info.id)));
            }

            // One fixture for the launch, like BenchmarkDotNet's [GlobalSetup]. It runs before calibration.
            // Follow with ResetEachBatch or Teardown as needed, then Measure.
            public FixtureBuilder<T> Setup<T>(Func<T> setup) => new FixtureBuilder<T>(this, new Fixture<T>(setup, true));

            // A new fixture before every batch, including calibration, warmup and empty-harness batches.
            // Use it when the work consumes its input. Follow with Teardown if needed, then Measure.
            public FixtureBuilder<T> SetupEachBatch<T>(Func<T> setup) => new FixtureBuilder<T>(this, new Fixture<T>(setup, false));

            internal Measurement<TResult> Register<T, TResult>(Benchmark<T, TResult> benchmark)
            {
                if (measured) throw new InvalidOperationException("Measure was already called for " + info.id);
                measured = true;
                suite.Complete(benchmark);
                return new Measurement<TResult>(benchmark);
            }
        }

        public sealed class FixtureBuilder<T>
        {
            private readonly CaseBuilder owner;
            private readonly Fixture<T> fixture;
            internal FixtureBuilder(CaseBuilder owner, Fixture<T> fixture) { this.owner = owner; this.fixture = fixture; }

            // Restores a launch fixture before every batch, including the empty-harness batches, like
            // BenchmarkDotNet's [IterationSetup]. Not for SetupEachBatch, whose fixture is new every batch.
            public FixtureBuilder<T> ResetEachBatch(Action<T> reset)
            {
                fixture.SetReset(reset, owner.Info.id);
                return this;
            }

            // Releases the fixture: after the last batch, or when a batch throws, for Setup. After every
            // batch for SetupEachBatch.
            public FixtureBuilder<T> Teardown(Action<T> teardown)
            {
                fixture.SetTeardown(teardown, owner.Info.id);
                return this;
            }

            // Measure work on the fixture and register the case.
            public Measurement<TResult> Measure<TResult>(Func<T, TResult> work) =>
                owner.Register(new Benchmark<T, TResult>(Info, fixture, work ?? throw new ArgumentNullException(nameof(work))));

            // Work on the fixture without a result. Nothing is validated.
            public void Measure(Action<T> work)
            {
                owner.Register(new Benchmark<T, bool>(Info, fixture, Checks.Complete(work, Info.id)));
            }

            private CaseInfo Info => owner.Info;
        }

        // A registered batch case. Expect or Validate adds an optional check of the final result of every batch.
        public sealed class Measurement<TResult>
        {
            private readonly IValidated<TResult> benchmark;
            internal Measurement(IValidated<TResult> benchmark) => this.benchmark = benchmark;

            // Fails the launch unless predicate returns true. It can also throw with a more specific message.
            public void Validate(Func<TResult, bool> predicate) =>
                benchmark.SetValidator(predicate ?? throw new ArgumentNullException(nameof(predicate)));

            // Fails the launch unless the result equals expected under the type's default equality comparer.
            public void Expect(TResult expected) => Validate(Checks.Equal(expected));
        }
    }

    // Builds the parameters string of a case from typed values, so it stays in step with the values the
    // workload uses: CaseParameters.Of(("cells", 256), ("seed", 17)) gives "cells=256,seed=17". Values
    // format with the invariant culture, so the string is the same on every machine.
    public static class CaseParameters
    {
        public static string Of(params (string Name, object Value)[] values)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            var parts = new string[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                string name = values[i].Name;
                string value = Convert.ToString(values[i].Value, CultureInfo.InvariantCulture) ?? "";
                if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Reserved) >= 0 || value.IndexOfAny(Reserved) >= 0)
                    throw new ArgumentException($"Parameter names need text, and neither names nor values may contain '=' or ',': {name}={value}");
                for (int j = 0; j < i; j++)
                    if (values[j].Name == name) throw new ArgumentException("Duplicate parameter: " + name);
                parts[i] = name + "=" + value;
            }
            return string.Join(",", parts);
        }

        private static readonly char[] Reserved = { '=', ',' };
    }

    public enum FrameScope { Frame, TimeUpdate, Initialization, EarlyUpdate, FixedUpdate, PreUpdate, Update, PreLateUpdate, PostLateUpdate }

    public enum OperationScope { Warm, First }

    internal static class Checks
    {
        internal static Func<bool> Complete(Action work, string id)
        {
            Synchronous(work, id);
            return () => { work(); return true; };
        }

        internal static Func<T, bool> Complete<T>(Action<T> work, string id)
        {
            Synchronous(work, id);
            return state => { work(state); return true; };
        }

        private static void Synchronous(Delegate work, string id)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            foreach (var callback in work.GetInvocationList())
                if (callback.Method.IsDefined(typeof(AsyncStateMachineAttribute), false))
                    throw new ArgumentException($"Benchmark case {id} uses async void work. Use BenchmarkSuite.Operation with an awaitable result.");
        }

        // Parameters label a case in reports and filters. A bare value such as "1000" is usually a count
        // meant for operationsPerInvoke.
        internal static string Parameters(string parameters)
        {
            if (string.IsNullOrEmpty(parameters)) return "";
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (string pair in parameters.Split(','))
            {
                int equals = pair.IndexOf('=');
                if (equals <= 0 || equals == pair.Length - 1 || pair.IndexOf('=', equals + 1) >= 0 ||
                    string.IsNullOrWhiteSpace(pair.Substring(0, equals)) || !names.Add(pair.Substring(0, equals)))
                    throw new ArgumentException($"Parameters are name=value pairs separated by commas, such as \"cells=256,seed=17\", " +
                        $"with each name once: \"{parameters}\". Build them with CaseParameters.Of. Units of work per call go to operationsPerInvoke.");
            }
            return parameters;
        }

        // A batch calls the work and keeps its result. Work that returns before it is done would be timed
        // only for starting.
        internal static void Result<TResult>(string id)
        {
            var type = typeof(TResult);
            string Name() => type.IsGenericType ? type.Name.Substring(0, type.Name.IndexOf('`')) + "<...>" : type.Name;
            if (type.GetMethod("GetAwaiter", Type.EmptyTypes) != null || typeof(AsyncOperation).IsAssignableFrom(type) ||
                typeof(IEnumerator).IsAssignableFrom(type))
                throw new ArgumentException($"Benchmark case {id} returns {Name()}, which completes after the call returns. A batch " +
                    "would time only starting it. Use BenchmarkSuite.Operation for asynchronous work and coroutines.");
            if (type.IsInterface && typeof(IEnumerable).IsAssignableFrom(type) && Deferred(type))
                throw new ArgumentException($"Benchmark case {id} returns {Name()}, a deferred sequence. A batch would time building " +
                    "the query, not running it. Return a result such as .Count(), .Sum() or .ToArray().");
        }

        private static bool Deferred(Type type)
        {
            if (type == typeof(IEnumerable) || type == typeof(System.Linq.IQueryable)) return true;
            if (!type.IsGenericType) return false;
            var definition = type.GetGenericTypeDefinition();
            return definition == typeof(IEnumerable<>) || definition == typeof(System.Linq.IOrderedEnumerable<>) ||
                definition == typeof(System.Linq.IGrouping<,>) || definition == typeof(System.Linq.IQueryable<>) ||
                definition == typeof(System.Linq.IOrderedQueryable<>);
        }

        internal static void Work(int operationsPerInvoke, string unit)
        {
            if (operationsPerInvoke < 1) throw new ArgumentOutOfRangeException(nameof(operationsPerInvoke), "Operations per invoke must be positive.");
            if (string.IsNullOrWhiteSpace(unit)) throw new ArgumentException("A unit needs text, such as \"element\".", nameof(unit));
        }

        internal static void Unset(object value, string step, string id)
        {
            if (value != null) throw new InvalidOperationException($"{step} was already called for {id}.");
        }

        internal static Func<TResult, bool> Equal<TResult>(TResult expected) => actual =>
            EqualityComparer<TResult>.Default.Equals(actual, expected) ? true :
                throw new InvalidOperationException($"expected {Steps.Format(expected)}, observed {Steps.Format(actual)}.");
    }

    internal static class Steps
    {
        internal static Func<IEnumerator> Once(Action action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            return () => Invoke(action);
        }

        private static IEnumerator Invoke(Action action)
        {
            action();
            yield break;
        }

        internal static IEnumerator Wait(AsyncOperation operation)
        {
            while (operation != null && !operation.isDone) yield return null;
        }

        internal static string Format<T>(T value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    }

    internal sealed class OperationBenchmark : IBenchmark
    {
        internal Func<IEnumerator> Setup, After;
        internal Func<PendingOperation> Run;
        internal Func<bool> Validate;

        internal OperationBenchmark(CaseInfo info) => Info = info;

        public CaseInfo Info { get; }
    }

    internal interface IBenchmark
    {
        CaseInfo Info { get; }
    }

    internal interface IBatchBenchmark : IBenchmark
    {
        void BeginLaunch();
        void EndLaunch();
        // collect runs a full garbage collection after setup and reset, just before the timed loop.
        Batch RunBatch(int count, bool empty = false, bool collect = false, TrackedMemorySamples trackedMemory = null);
    }

    internal interface IValidated<TResult>
    {
        void SetValidator(Func<TResult, bool> validate);
    }

    internal sealed class FrameBenchmark : IBenchmark
    {
        internal string SceneName;
        internal int SceneIndex = -1;
        internal Func<IEnumerator> Setup;
        internal float DeltaTime;
        internal Func<bool> Validate;

        internal FrameBenchmark(CaseInfo info) => Info = info;

        public CaseInfo Info { get; }
    }

    internal sealed class Fixture<T>
    {
        internal readonly Func<T> Setup;
        internal Action<T> Teardown { get; private set; }
        internal Action<T> Reset { get; private set; }
        internal readonly bool Once;
        // Set when the first case uses the fixture. Its mode is recorded then, so it cannot change after.
        internal bool Used;

        internal Fixture(Func<T> setup, bool once)
        {
            Setup = setup ?? throw new ArgumentNullException(nameof(setup));
            Once = once;
        }

        internal void SetReset(Action<T> reset, string owner)
        {
            if (reset == null) throw new ArgumentNullException(nameof(reset));
            if (!Once) throw new InvalidOperationException($"{owner}: SetupEachBatch creates a new fixture for every batch, so there is nothing to reset. Use Setup with ResetEachBatch, or drop ResetEachBatch.");
            Before("ResetEachBatch", owner);
            Checks.Unset(Reset, "ResetEachBatch", owner);
            Reset = reset;
        }

        internal void SetTeardown(Action<T> teardown, string owner)
        {
            if (teardown == null) throw new ArgumentNullException(nameof(teardown));
            Before("Teardown", owner);
            Checks.Unset(Teardown, "Teardown", owner);
            Teardown = teardown;
        }

        private void Before(string step, string owner)
        {
            if (Used) throw new InvalidOperationException($"{owner}: call {step} right after Setup, before the work that uses the fixture.");
        }

        internal string Mode => !Once ? "per-batch" : Reset == null ? "per-launch" : "per-launch-with-reset";
    }

    // Batch work, either on a fixture or parameterless.
    internal sealed class Benchmark<T, TResult> : IBatchBenchmark, IValidated<TResult>
    {
        private readonly Fixture<T> fixture;
        private readonly Func<T, TResult> work;
        // Work without a fixture is called directly, so the empty harness matches its dispatch.
        private readonly Func<TResult> parameterless;
        private Func<TResult, bool> validate;
        private static readonly Func<T, TResult> Empty = _ => default;
        private static readonly Func<TResult> EmptyParameterless = () => default;
        private TResult last;
        private T launchState;

        internal Benchmark(CaseInfo info, Fixture<T> fixture, Func<T, TResult> work)
        {
            Checks.Result<TResult>(info.id);
            if (fixture != null) fixture.Used = true;
            Info = info;
            Info.fixtureMode = fixture?.Mode ?? "none";
            this.fixture = fixture;
            this.work = work;
        }

        internal Benchmark(CaseInfo info, Func<TResult> work)
        {
            Checks.Result<TResult>(info.id);
            Info = info;
            Info.fixtureMode = "none";
            parameterless = work;
        }

        public CaseInfo Info { get; }

        public void SetValidator(Func<TResult, bool> predicate)
        {
            Checks.Unset(validate, "Validate or Expect", Info.id);
            validate = predicate;
        }

        public void BeginLaunch()
        {
            if (fixture?.Once == true) launchState = fixture.Setup();
        }

        public void EndLaunch()
        {
            if (fixture?.Once != true) return;
            var state = launchState;
            launchState = default;
            fixture.Teardown?.Invoke(state);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Consume(TResult value) => last = value;

        public Batch RunBatch(int count, bool empty = false, bool collect = false, TrackedMemorySamples trackedMemory = null)
        {
            var invoke = empty ? Empty : work;
            var invokeParameterless = empty ? EmptyParameterless : parameterless;
            bool perBatch = fixture != null && !fixture.Once;
            var state = perBatch ? fixture.Setup() : launchState;
            try
            {
                fixture?.Reset?.Invoke(state);
                // Like BenchmarkDotNet between iterations: every batch starts from the same heap state, so
                // garbage left by setup or an earlier batch does not trigger a collection inside this one.
                if (collect)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                }
                int collections = GC.CollectionCount(0);
                long memoryBefore = trackedMemory?.Read() ?? 0;
                long allocated = AllocationCounter.Read();
                long start = Stopwatch.GetTimestamp();
                if (fixture == null)
                {
                    for (int i = 0; i < count; i++) Consume(invokeParameterless());
                }
                else
                {
                    for (int i = 0; i < count; i++) Consume(invoke(state));
                }
                long ticks = Stopwatch.GetTimestamp() - start;
                allocated = AllocationCounter.Available ? AllocationCounter.Read() - allocated : -1;
                trackedMemory?.RecordSince(memoryBefore);
                collections = GC.CollectionCount(0) - collections;
                if (!empty) Check(last);
                return new Batch { invocations = count, ticks = ticks, gen0Collections = collections, allocatedBytes = allocated,
                    lastResult = empty ? "" : Steps.Format(last) };
            }
            finally
            {
                last = default;
                if (perBatch) fixture.Teardown?.Invoke(state);
            }
        }

        // Every validation failure names the case and, where the check gives none, the observed result.
        private void Check(TResult result)
        {
            if (validate == null) return;
            bool valid;
            try { valid = validate(result); }
            catch (Exception error)
            {
                throw new InvalidOperationException($"Result validation failed for {Info.id}: {error.Message}", error);
            }
            if (!valid) throw new InvalidOperationException($"Result validation failed for {Info.id}: observed {Steps.Format(result)}.");
        }
    }
}
