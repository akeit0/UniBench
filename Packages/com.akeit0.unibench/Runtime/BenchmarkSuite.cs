using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using UnityEngine;

namespace UniBench
{
    // Registration follows the same rules for every kind of case:
    // - A case is registered as soon as it is defined: Measure for a batch case, Frames or Operation for
    //   the others, Baseline or Add in a group. Nothing has to be called at the end.
    // - Setup runs once per launch everywhere, like BenchmarkDotNet's [GlobalSetup]. A batch fixture that
    //   must be rebuilt before every batch uses SetupEachBatch. ResetEachBatch, CleanupEachBatch and
    //   Teardown follow Setup by name, before the work, so the Action<T> callbacks cannot swap places.
    // - Validate and Expect are optional and check the result after the work.
    // - Batch work takes operationsPerInvoke, then unit, as optional arguments in that order.
    // - Batch work must finish within the call. A Task, coroutine, AsyncOperation or deferred IEnumerable
    //   result is rejected: the batch would time only starting it. Use Operation for asynchronous work.
    // - Parameters are "name=value" pairs separated by commas. CaseParameters.Of builds them.
    public sealed class BenchmarkSuite
    {
        internal static string RequestPath
        {
            get
            {
#if UNITY_IOS && !UNITY_EDITOR
                return string.IsNullOrEmpty(Environment.GetEnvironmentVariable("UNIBENCH_IOS_REQUEST")) ? null :
                    System.IO.Path.Combine(Application.persistentDataPath, "unibench-last-request");
#else
                return Environment.GetEnvironmentVariable("UNIBENCH_STEADY_REQUEST");
#endif
            }
        }
        // True for catalog and measurement launches. Registration hooks can skip startup-only launches.
        public static bool IsRequested =>
#if UNITY_EDITOR
            editorBenchmarkActive ||
#endif
            !string.IsNullOrEmpty(RequestPath);

#if UNITY_EDITOR
        private static bool editorBenchmarkActive;

        internal static T InEditorBenchmark<T>(Func<T> run)
        {
            bool previous = editorBenchmarkActive;
            editorBenchmarkActive = true;
            try { return run(); }
            finally { editorBenchmarkActive = previous; }
        }
#endif

        // The generated catalog subscribes the benchmark registrations for this assembly.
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
                try
                {
                    Checks.Synchronous(handler, "BenchmarkSuite.Configure");
                    ((Action<BenchmarkSuite>)handler)(suite);
                }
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
                    throw new InvalidOperationException($"Operation case {entry.Key} has no work. Call RunAsync, RunAwaitable, RunAsyncOperation or RunCoroutine.");
            }
            return suite;
        }

        internal IEnumerable<IBenchmark> Cases => cases.Values;
        internal IBenchmark Find(string id) => cases.TryGetValue(id, out var benchmark) ? benchmark :
            throw new ArgumentException("Unknown benchmark case: " + id + ". Registered cases: " +
                (cases.Count == 0 ? "none" : string.Join(", ", cases.Keys)) + ".");

        // A case that calls its work in calibrated batches. Measure registers it.
        public CaseBuilder Case(string id, string parameters = "", int operationsPerInvoke = 1, string unit = "operation", string inputId = null)
        {
            Checks.Work(operationsPerInvoke, unit);
            parameters = Checks.Parameters(parameters);
            inputId = Checks.Input(inputId);
            Reserve(id);
            return new CaseBuilder(this, new CaseInfo { id = id, inputId = inputId, parameters = parameters, unit = unit,
                operationsPerInvocation = operationsPerInvoke });
        }

        // Measure whole frames of Unity's player loop: MonoBehaviour updates, physics, animation, the
        // default ECS world and rendering submission all run in their usual phases. The scope selects the
        // value that reports and comparisons gate on. Every phase is recorded either way. Registered here.
        public FrameCaseBuilder Frames(string id, string parameters = "", FrameScope scope = FrameScope.Frame, string inputId = null)
        {
            if (!Enum.IsDefined(typeof(FrameScope), scope)) throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown frame scope.");
            var benchmark = new FrameBenchmark(new CaseInfo { id = id, inputId = Checks.Input(inputId), parameters = Checks.Parameters(parameters), unit = "frame",
                operationsPerInvocation = 1, kind = "frame", scope = scope.ToString(), fixtureMode = "not-applicable", nativeCode = "not-applicable" });
            Register(benchmark);
            return new FrameCaseBuilder(benchmark);
        }

        // Measure operations that complete across frames, such as scene loads, asynchronous instantiation,
        // asset loads and async methods. Each launch runs the operation several times in sequence. The
        // first is cold within the process and is reported separately. The scope selects whether reports
        // and comparisons gate on the first operation or on the median of the rest. Registered here; Run
        // sets the measured operation.
        public OperationCaseBuilder Operation(string id, string parameters = "", OperationScope scope = OperationScope.Warm, string inputId = null)
        {
            if (!Enum.IsDefined(typeof(OperationScope), scope)) throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown operation scope.");
            var benchmark = new OperationBenchmark(new CaseInfo { id = id, inputId = Checks.Input(inputId), parameters = Checks.Parameters(parameters), unit = "operation",
                operationsPerInvocation = 1, kind = "operation", scope = scope.ToString(), fixtureMode = "not-applicable", nativeCode = "not-applicable" });
            Register(benchmark);
            return new OperationCaseBuilder(benchmark);
        }

        // Register several implementations of the same work as one group, in the style of BenchmarkDotNet.
        // Each Baseline or Add call registers one batch case with the ID "name.Method", followed by
        // "(parameters)" when there are any. Reports compare each case with the group's baseline.
        public GroupBuilder Group(string name, string parameters = "", string unit = "operation", string inputId = null)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A group requires a name.");
            if (string.IsNullOrWhiteSpace(unit)) throw new ArgumentException("A group requires a unit.");
            return new GroupBuilder(this, name, Checks.Parameters(parameters), unit, Checks.Input(inputId));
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
            public FrameCaseBuilder Setup(Action setup) => SetupCoroutine(Steps.Once(setup, benchmark.Info.id + " Setup"));
            public FrameCaseBuilder SetupAsync(Func<Task> setup) => SetupCoroutine(Steps.AwaitTask(setup, benchmark.Info.id + " SetupAsync"));

            // A coroutine that can span frames, for example to spawn objects and let Start run. Each
            // yield is observed at a frame boundary. Warmup starts after it finishes.
            public FrameCaseBuilder SetupCoroutine(Func<IEnumerator> setup)
            {
                Checks.Unset(benchmark.Setup, "Setup", benchmark.Info.id);
                benchmark.Setup = setup ?? throw new ArgumentNullException(nameof(setup));
                return this;
            }

            // Game time that every frame advances through Time.captureDeltaTime. The default is
            // Time.fixedDeltaTime, so each frame runs exactly one fixed update.
            public FrameCaseBuilder SimulatedDeltaTime(float seconds)
            {
                if (!(seconds > 0) || float.IsInfinity(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds), "A frame step must be finite and positive.");
                benchmark.DeltaTime = seconds;
                return this;
            }

            // Optional. Checked after the measured frames.
            public FrameCaseBuilder Validate(string ruleId, Func<bool> validate)
            {
                string rule = "rule:" + Checks.Identity(ruleId);
                Validate(validate);
                benchmark.Info.validationRule = rule;
                return this;
            }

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
            public OperationCaseBuilder Setup(Action setup) => SetupCoroutine(Steps.Once(setup, benchmark.Info.id + " Setup"));
            public OperationCaseBuilder SetupAsync(Func<Task> setup) => SetupCoroutine(Steps.AwaitTask(setup, benchmark.Info.id + " SetupAsync"));
            public OperationCaseBuilder SetupCoroutine(Func<IEnumerator> setup)
            {
                Checks.Unset(benchmark.Setup, "Setup", benchmark.Info.id);
                benchmark.Setup = setup ?? throw new ArgumentNullException(nameof(setup));
                return this;
            }

            // The measured operation, from the moment it is called until it completes. Required.
            public OperationCaseBuilder RunAsyncOperation(Func<AsyncOperation> operation) => SetOperation(Wrap(operation, o => PendingOperation.From(o())));
            public OperationCaseBuilder RunAwaitable(Func<Awaitable> operation) => SetOperation(Wrap(operation, o => PendingOperation.From(o())));
            public OperationCaseBuilder RunAsync(Func<Task> operation) => SetOperation(Wrap(operation, o => PendingOperation.From(o())));
            // A coroutine-style operation, also usable for handles that implement IEnumerator. Completion is
            // observed at the end of a frame.
            public OperationCaseBuilder RunCoroutine(Func<IEnumerator> operation) => SetOperation(Wrap(operation, o => PendingOperation.From(o())));

            private static Func<PendingOperation> Wrap<TOperation>(TOperation operation, Func<TOperation, PendingOperation> start)
                where TOperation : Delegate
            {
                if (operation == null) throw new ArgumentNullException(nameof(operation));
                return () => start(operation);
            }

            private OperationCaseBuilder SetOperation(Func<PendingOperation> operation)
            {
                Checks.Unset(benchmark.Run, "Run", benchmark.Info.id);
                benchmark.Run = operation;
                return this;
            }

            // Runs after each operation and its validation, for example to unload a scene or release an
            // asset. It is not measured.
            public OperationCaseBuilder After(Action after) => AfterCoroutine(Steps.Once(after, benchmark.Info.id + " After"));
            public OperationCaseBuilder AfterAsync(Func<Task> after) => AfterCoroutine(Steps.AwaitTask(after, benchmark.Info.id + " AfterAsync"));
            public OperationCaseBuilder AfterCoroutine(Func<IEnumerator> after)
            {
                Checks.Unset(benchmark.After, "After", benchmark.Info.id);
                benchmark.After = after ?? throw new ArgumentNullException(nameof(after));
                return this;
            }

            // Optional. Checked after every operation, outside the measured time.
            public OperationCaseBuilder Validate(string ruleId, Func<bool> validate)
            {
                string rule = "rule:" + Checks.Identity(ruleId);
                Validate(validate);
                benchmark.Info.validationRule = rule;
                return this;
            }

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
            internal CaseInfo PendingInfo => measured ? throw new InvalidOperationException("Measure was already called for " + info.id) : info;
            internal string Id => info.id;

            // Measure parameterless work and register the case. No fixture is required.
            public Measurement<TResult> Measure<TResult>(Func<TResult> work)
            {
                if (work == null) throw new ArgumentNullException(nameof(work));
                return Register(new Benchmark<object, TResult>(PendingInfo, work));
            }

            // Work without a result. Nothing is validated.
            public void Measure(Action work)
            {
                Register(new Benchmark<object, NoResult>(PendingInfo, Checks.Complete(work, info.id), code: work));
            }

            // One fixture for the launch, like BenchmarkDotNet's [GlobalSetup]. It runs before calibration.
            // Follow with ResetEachBatch or Teardown as needed, then Measure.
            public FixtureBuilder<T> Setup<T>(Func<T> setup) => new FixtureBuilder<T>(this, new Fixture<T>(setup, true));

            // A new fixture before every batch, including calibration, warmup and empty-harness batches.
            // Use it when the work consumes its input. Follow with Teardown if needed, then Measure.
            public FixtureBuilder<T> SetupEachBatch<T>(Func<T> setup) => new FixtureBuilder<T>(this, new Fixture<T>(setup, false));

            internal Measurement<TResult> Register<T, TResult>(Benchmark<T, TResult> benchmark)
            {
                suite.Complete(benchmark);
                benchmark.LockFixture();
                measured = true;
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
                fixture.SetReset(reset, owner.Id);
                return this;
            }

            // Runs after every batch of a launch fixture, outside the timed loop, like BenchmarkDotNet's
            // [IterationCleanup]. Not for SetupEachBatch, whose Teardown already runs after every batch.
            public FixtureBuilder<T> CleanupEachBatch(Action<T> cleanup)
            {
                fixture.SetCleanup(cleanup, owner.Id);
                return this;
            }

            // Releases the fixture: after the last batch, or when a batch throws, for Setup. After every
            // batch for SetupEachBatch.
            public FixtureBuilder<T> Teardown(Action<T> teardown)
            {
                fixture.SetTeardown(teardown, owner.Id);
                return this;
            }

            // Measure work on the fixture and register the case.
            public Measurement<TResult> Measure<TResult>(Func<T, TResult> work) =>
                owner.Register(new Benchmark<T, TResult>(owner.PendingInfo, fixture, work ?? throw new ArgumentNullException(nameof(work))));

            // Work on the fixture without a result. Nothing is validated.
            public void Measure(Action<T> work)
            {
                owner.Register(new Benchmark<T, NoResult>(owner.PendingInfo, fixture, Checks.Complete(work, owner.Id), code: work));
            }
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

            public void Validate(string ruleId, Func<TResult, bool> predicate) => Validate(UniBench.Expect.Rule(ruleId, predicate));
        }
    }

    // Workload identities use invariant values and stable type names across Mono, CoreCLR and IL2CPP.
    public static class CaseParameters
    {
        internal static string ValueText(object value, out string typeId, bool forInput)
        {
            typeId = "";
            if (value == null) { typeId = "null"; return ""; }
            if (value is Array array)
            {
                string digest = ArrayId(array, forInput);
                if (digest.Length == 0) return "";
                typeId = "array";
                return digest;
            }
            var type = value.GetType();
            if (!Comparable(type)) return "";
            typeId = type.IsEnum ? type.Assembly.GetName().Name + "::" + type.FullName : type.FullName;
            return ScalarText(value, forInput);
        }

        internal static bool Comparable(Type type) => type.IsPrimitive || type.IsEnum || type == typeof(decimal) || type == typeof(string);

        private static string ScalarText(object value, bool forInput)
        {
            // Result comparison follows typed equality. Inputs can observe the sign of zero or a NaN payload.
            if (value is float f)
            {
                if (!forInput) f = float.IsNaN(f) ? float.NaN : f == 0 ? 0f : f;
                return BitConverter.SingleToInt32Bits(f).ToString("x8", CultureInfo.InvariantCulture);
            }
            if (value is double d)
            {
                if (!forInput) d = double.IsNaN(d) ? double.NaN : d == 0 ? 0d : d;
                return BitConverter.DoubleToInt64Bits(d).ToString("x16", CultureInfo.InvariantCulture);
            }
            return value switch
            {
                decimal m when forInput => string.Concat(Array.ConvertAll(decimal.GetBits(m),
                    word => word.ToString("x8", CultureInfo.InvariantCulture))),
                decimal m => m.ToString("G29", CultureInfo.InvariantCulture),
                Enum e => e.ToString("D"),
                bool b => b ? "true" : "false",
                _ => Convert.ToString(value, CultureInfo.InvariantCulture)
            };
        }

        private static string ArrayId(Array array, bool forInput)
        {
            using var sha = SHA256.Create();
            using var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
            using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true), true);
            if (!WriteArray(writer, array, new HashSet<Array>(), forInput)) return "";
            writer.Flush();
            stream.FlushFinalBlock();
            return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
        }

        // Length-prefixed strings, rank and bounds distinguish separators, empty dimensions and nested arrays.
        private static bool WriteArray(BinaryWriter writer, Array array, HashSet<Array> parents, bool forInput)
        {
            if (!parents.Add(array)) return false;
            WriteType(writer, array.GetType());
            writer.Write(array.Rank);
            for (int i = 0; i < array.Rank; i++)
            {
                writer.Write(array.GetLowerBound(i));
                writer.Write(array.GetLength(i));
            }
            foreach (object item in array)
            {
                if (item == null) writer.Write((byte)0);
                else if (item is Array nested)
                {
                    writer.Write((byte)1);
                    if (!WriteArray(writer, nested, parents, forInput)) return false;
                }
                else
                {
                    writer.Write((byte)2);
                    if (!Comparable(item.GetType())) return false;
                    WriteType(writer, item.GetType());
                    writer.Write(ScalarText(item, forInput));
                }
            }
            parents.Remove(array);
            return true;
        }

        private static void WriteType(BinaryWriter writer, Type type)
        {
            if (type.IsArray)
            {
                writer.Write((byte)1);
                // A vector (T[]) and a one-dimensional rectangular array (T[*]) are distinct types.
                int rank = type.GetArrayRank();
                writer.Write(rank == 1 && !type.IsSZArray ? -1 : rank);
                WriteType(writer, type.GetElementType());
                return;
            }
            writer.Write((byte)0);
            var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
            // The core library has different assembly names in the player and on CoreCLR.
            writer.Write(definition.Assembly == typeof(object).Assembly ? "" : definition.Assembly.GetName().Name);
            writer.Write(definition.FullName);
            foreach (var argument in type.GetGenericArguments()) WriteType(writer, argument);
        }

        public static string Of(params (string Name, object Value)[] values)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            var parts = new string[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                string name = values[i].Name;
                var input = values[i].Value;
                string value = ValueText(input, out var type, forInput: true);
                if (type.Length == 0) throw new ArgumentException($"Parameter '{name}' needs a scalar or an array of scalars.");
                if (value.Length == 0) throw new ArgumentException($"Parameter '{name}' requires a nonempty value.", nameof(values));
                // Int32 is the default for counts. Every other type has a nonnumeric prefix.
                if (!(input is int)) value = type + ":" + value;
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

    internal readonly struct NoResult { }

    internal static class Checks
    {
        internal static Func<NoResult> Complete(Action work, string id)
        {
            Synchronous(work, id, workload: true);
            return () => { work(); return default; };
        }

        internal static Func<T, NoResult> Complete<T>(Action<T> work, string id)
        {
            Synchronous(work, id, workload: true);
            return state => { work(state); return default; };
        }

        internal static void Synchronous(Delegate work, string id, bool workload = false)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            foreach (var callback in work.GetInvocationList())
                if (callback.Method.IsDefined(typeof(AsyncStateMachineAttribute), false))
                    throw new ArgumentException(workload
                        ? $"Benchmark case {id} uses async void work. Use BenchmarkSuite.Operation with an awaitable result."
                        : $"{id} uses an async{(callback.Method.ReturnType == typeof(void) ? " void" : "")} callback. The callback must finish before returning.");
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
        internal static void Result(Type type, string id)
        {
            string Name()
            {
                int arity = type.Name.IndexOf('`');
                return arity < 0 ? type.Name : type.Name.Substring(0, arity) + "<...>";
            }
            if (type == typeof(Unity.Jobs.JobHandle))
                throw new ArgumentException($"Benchmark case {id} returns a JobHandle. Call Complete() inside the measured work to include job execution.");
            if (Awaitable(type) || typeof(IEnumerator).IsAssignableFrom(type) || IsAsyncStream(type) || Array.Exists(type.GetInterfaces(), IsAsyncStream))
                throw new ArgumentException($"Benchmark case {id} returns {Name()}, which completes after the call returns. A batch " +
                    "would time only starting it. Use BenchmarkSuite.Operation for asynchronous work and coroutines.");
            if (type.IsInterface && typeof(IEnumerable).IsAssignableFrom(type) && Deferred(type))
                throw new ArgumentException($"Benchmark case {id} returns {Name()}, a deferred sequence. A batch would time building " +
                    "the query, not running it. Return a result such as .Count(), .Sum() or .ToArray().");
        }

        private static bool IsAsyncStream(Type type) => type.IsGenericType &&
            (type.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>) || type.GetGenericTypeDefinition() == typeof(IAsyncEnumerator<>));

        private static bool Deferred(Type type)
        {
            if (type == typeof(IEnumerable) || type == typeof(System.Linq.IQueryable)) return true;
            if (!type.IsGenericType) return false;
            var definition = type.GetGenericTypeDefinition();
            return definition == typeof(IEnumerable<>) || definition == typeof(System.Linq.IOrderedEnumerable<>) ||
                definition == typeof(System.Linq.IGrouping<,>) || definition == typeof(System.Linq.IQueryable<>) ||
                definition == typeof(System.Linq.IOrderedQueryable<>);
        }

        internal static bool Awaitable(Type type)
        {
            if (typeof(Task).IsAssignableFrom(type) || typeof(AsyncOperation).IsAssignableFrom(type) ||
                type == typeof(Awaitable) || type == typeof(ValueTask) ||
                type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>)) return true;
            const BindingFlags instance = BindingFlags.Public | BindingFlags.Instance;
            static MethodInfo Parameterless(Type owner, string name)
            {
                foreach (MethodInfo method in owner.GetMember(name, MemberTypes.Method, instance))
                    if (!method.IsGenericMethod && method.GetParameters().Length == 0) return method;
                return null;
            }
            var awaiter = Parameterless(type, "GetAwaiter")?.ReturnType;
            return awaiter != null && typeof(INotifyCompletion).IsAssignableFrom(awaiter) &&
                awaiter.GetProperty("IsCompleted", instance)?.GetMethod?.ReturnType == typeof(bool) &&
                Parameterless(awaiter, "GetResult") != null;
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

        internal static string Input(string id) => id == null ? "" : Identity(id);

        internal static string Identity(string id) => !string.IsNullOrWhiteSpace(id) ? id :
            throw new ArgumentException("Benchmark input and rule identifiers must contain text.", nameof(id));

        internal static Func<TResult, bool> Equal<TResult>(TResult expected)
        {
            bool Test(TResult actual) => EqualityComparer<TResult>.Default.Equals(actual, expected) ? true :
                throw new InvalidOperationException($"expected {Steps.Format(expected)}, observed {Steps.Format(actual)}.");
            object value = expected;
            if (value != null && !CaseParameters.Comparable(value.GetType())) return Test;
            string text = CaseParameters.ValueText(value, out string type, forInput: false);
            return new ResultRule<TResult>("equals:" + Batch.Key(type, text), Test).Check;
        }
    }

    internal sealed class ResultRule<T>
    {
        internal readonly string Id;
        private readonly Func<T, bool> predicate;
        internal ResultRule(string id, Func<T, bool> predicate)
        {
            Id = id;
            this.predicate = predicate ?? throw new ArgumentNullException(nameof(predicate));
        }
        internal bool Check(T value) => predicate(value);
    }

    internal static class Steps
    {
        // Poll Unity waits at frame boundaries. Engine-only yield instructions need Unity's scheduler.
        internal static IEnumerator PerFrame(IEnumerator routine)
        {
            if (routine == null) throw new InvalidOperationException("Coroutine returned no IEnumerator.");
            using (routine as IDisposable)
            {
                while (routine.MoveNext())
                {
                    var wait = routine.Current;
                    switch (wait)
                    {
                        case null:
                            yield return null;
                            break;
                        case IEnumerator nested:
                            var child = PerFrame(nested);
                            using (child as IDisposable)
                                while (child.MoveNext()) yield return null;
                            break;
                        case AsyncOperation operation:
                            while (!operation.isDone) yield return null;
                            break;
                        default:
                            throw new InvalidOperationException($"Unsupported coroutine yield {wait.GetType().FullName}. Use null, an IEnumerator or an AsyncOperation.");
                    }
                }
            }
        }

        internal static Func<IEnumerator> Once(Action action, string step)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            Checks.Synchronous(action, step);
            return () => Invoke(action);
        }

        private static IEnumerator Invoke(Action action)
        {
            action();
            yield break;
        }

        internal static Func<IEnumerator> AwaitTask(Func<Task> start, string step)
        {
            if (start == null) throw new ArgumentNullException(nameof(start));
            return () => WaitForTask(start, step);
        }

        private static IEnumerator WaitForTask(Func<Task> start, string step)
        {
            var task = start() ?? throw new InvalidOperationException($"{step} returned no Task.");
            while (!task.IsCompleted) yield return null;
            task.GetAwaiter().GetResult();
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
        Batch RunBatch(int count, bool empty = false, bool collect = false, TrackedMemorySamples trackedMemory = null, Action observeSettings = null, bool compareArray = false);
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
        private readonly Func<T> setup;
        private Type checkedType = typeof(T);
        internal Action<T> Teardown { get; private set; }
        internal Action<T> Reset { get; private set; }
        internal Action<T> Cleanup { get; private set; }
        internal readonly bool Once;
        // Set when the first case uses the fixture. Its mode is recorded then, so it cannot change after.
        internal bool Used;

        internal Fixture(Func<T> setup, bool once)
        {
            if (setup == null) throw new ArgumentNullException(nameof(setup));
            Checks.Synchronous(setup, once ? "Setup" : "SetupEachBatch");
            RequireReadyFixture(typeof(T));
            this.setup = setup;
            Once = once;
        }

        internal T Setup()
        {
            var value = setup();
            if (!typeof(T).IsSealed && value is object && value.GetType() != checkedType)
            {
                RequireReadyFixture(value.GetType());
                checkedType = value.GetType();
            }
            return value;
        }

        private static void RequireReadyFixture(Type type)
        {
            if (Checks.Awaitable(type))
                throw new ArgumentException($"Batch fixture setup returned {type.Name}. Return the initialized fixture synchronously.");
        }

        internal void SetReset(Action<T> reset, string owner)
        {
            if (reset == null) throw new ArgumentNullException(nameof(reset));
            if (!Once) throw new InvalidOperationException($"{owner}: SetupEachBatch creates a new fixture for every batch, so there is nothing to reset. Use Setup with ResetEachBatch, or drop ResetEachBatch.");
            Before("ResetEachBatch", owner);
            Checks.Synchronous(reset, owner + " ResetEachBatch");
            Checks.Unset(Reset, "ResetEachBatch", owner);
            Reset = reset;
        }

        internal void SetCleanup(Action<T> cleanup, string owner)
        {
            if (cleanup == null) throw new ArgumentNullException(nameof(cleanup));
            if (!Once) throw new InvalidOperationException($"{owner}: SetupEachBatch creates a new fixture for every batch, and Teardown runs after each one. Use Teardown, or Setup with CleanupEachBatch.");
            Before("CleanupEachBatch", owner);
            Checks.Synchronous(cleanup, owner + " CleanupEachBatch");
            Checks.Unset(Cleanup, "CleanupEachBatch", owner);
            Cleanup = cleanup;
        }

        internal void SetTeardown(Action<T> teardown, string owner)
        {
            if (teardown == null) throw new ArgumentNullException(nameof(teardown));
            Before("Teardown", owner);
            Checks.Synchronous(teardown, owner + " Teardown");
            Checks.Unset(Teardown, "Teardown", owner);
            Teardown = teardown;
        }

        private void Before(string step, string owner)
        {
            if (Used) throw new InvalidOperationException($"{owner}: call {step} right after Setup, before the work that uses the fixture.");
        }

        // A cleanup after each batch changes the state the next batch starts from, as a reset does.
        internal string Mode => !Once ? "per-batch" : Reset == null && Cleanup == null ? "per-launch" : "per-launch-with-reset";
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
        private Type checkedResultType = typeof(TResult);
        private T launchState;

        // code is the delegate the caller supplied, when work wraps it, so the native code identity names the
        // workload rather than the wrapper that every Action shares.
        internal Benchmark(CaseInfo info, Fixture<T> fixture, Func<T, TResult> work, Delegate code = null)
        {
            Checks.Result(typeof(TResult), info.id);
            Info = info;
            Info.fixtureMode = fixture?.Mode ?? "none";
            Info.nativeCode = NativeCode.Of(code ?? work);
            this.fixture = fixture;
            this.work = work;
        }

        internal Benchmark(CaseInfo info, Func<TResult> work, Delegate code = null)
        {
            Checks.Result(typeof(TResult), info.id);
            Info = info;
            Info.fixtureMode = "none";
            Info.nativeCode = NativeCode.Of(code ?? work);
            parameterless = work;
        }

        public CaseInfo Info { get; }

        internal void LockFixture()
        {
            if (fixture != null) fixture.Used = true;
        }

        public void SetValidator(Func<TResult, bool> predicate)
        {
            Checks.Unset(validate, "Validate or Expect", Info.id);
            validate = predicate;
            Info.validationRule = (predicate.Target as ResultRule<TResult>)?.Id ?? "";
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

        public Batch RunBatch(int count, bool empty = false, bool collect = false, TrackedMemorySamples trackedMemory = null, Action observeSettings = null, bool compareArray = false)
        {
            var invoke = empty ? Empty : work;
            var invokeParameterless = empty ? EmptyParameterless : parameterless;
            bool perBatch = fixture != null && !fixture.Once;
            var state = perBatch ? fixture.Setup() : launchState;
            Exception failure = null;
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
                    // The second collection can queue more finalizers. Keep their allocations
                    // outside the measured interval of the process-wide frame counter.
                    GC.WaitForPendingFinalizers();
                }
                observeSettings?.Invoke();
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
                observeSettings?.Invoke();
                if (!empty) Check(last);
                var batch = new Batch { invocations = count, ticks = ticks, gen0Collections = collections, allocatedBytes = allocated };
                if (!empty && typeof(TResult) != typeof(NoResult) && (compareArray || !(last is Array)))
                    batch.lastResult = CaseParameters.ValueText(last, out batch.resultType, forInput: false);
                return batch;
            }
            catch (Exception error)
            {
                failure = error;
                throw;
            }
            finally
            {
                last = default;
                try
                {
                    if (perBatch) fixture.Teardown?.Invoke(state);
                    else fixture?.Cleanup?.Invoke(state);
                }
                catch (Exception cleanupError) when (failure != null)
                {
                    throw new AggregateException(failure, cleanupError);
                }
            }
        }

        // Every validation failure names the case and, where the check gives none, the observed result.
        private void Check(TResult result)
        {
            if (!typeof(TResult).IsSealed && result is object && result.GetType() != checkedResultType)
            {
                var type = result.GetType();
                Checks.Result(type, Info.id);
                checkedResultType = type;
            }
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

    // Identifies the native function a delegate calls in an IL2CPP player. IL2CPP stores it in the delegate's
    // method_ptr field. The value is an offset from a fixed function of this assembly, so it is stable across
    // launches of one build despite address randomization. Mono and CoreCLR compile on demand, so they report
    // "unavailable".
    internal static class NativeCode
    {
#if ENABLE_IL2CPP && !UNITY_EDITOR
        private static readonly System.Reflection.FieldInfo MethodPointer = typeof(Delegate).GetField("method_ptr",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        private static readonly Func<int> Anchor = AnchorFunction;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int AnchorFunction() => 17;
#endif

        internal static string Of(Delegate work)
        {
#if ENABLE_IL2CPP && !UNITY_EDITOR
            try
            {
                if (work == null || MethodPointer == null || work.GetInvocationList().Length != 1) return "unavailable";
                long code = ((IntPtr)MethodPointer.GetValue(work)).ToInt64();
                long anchor = ((IntPtr)MethodPointer.GetValue(Anchor)).ToInt64();
                if (code == 0 || anchor == 0) return "unavailable";
                return "il2cpp:" + (code - anchor).ToString("+0;-0", CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return "unavailable";
            }
#else
            return "unavailable";
#endif
        }
    }
}
