using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using UniBench.SourceGenerator;

// Unity compiles player scripts as C# 9 with UNIBENCH defined in benchmark assemblies.
var parse = new CSharpParseOptions(LanguageVersion.CSharp9, preprocessorSymbols: ["UNIBENCH"]);
string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
string runtime = Path.Combine(repo, "Packages/com.akeit0.unibench/Runtime");
string[] runtimeFiles = ["BenchmarkSuite.cs", "BenchmarkGroup.cs", "BenchmarkAttributes.cs", "SteadyProtocol.cs", "AllocationCounter.cs"];

// The few Unity types these runtime files mention. Nothing here runs Unity code.
const string Stubs = """
    using System.Collections;
    using System.Threading.Tasks;
    namespace UnityEngine
    {
        public enum RuntimeInitializeLoadType { AfterSceneLoad, BeforeSceneLoad }
        [System.AttributeUsage(System.AttributeTargets.Method)]
        public sealed class RuntimeInitializeOnLoadMethodAttribute : System.Attribute
        { public RuntimeInitializeOnLoadMethodAttribute(RuntimeInitializeLoadType type) { } }
        public class AsyncOperation { public bool isDone => true; }
        public static class Debug { public static bool isDebugBuild => false; }
        public class Awaitable { }
    }
    namespace Unity.Profiling
    {
        public enum ProfilerCategory { Memory }
        public struct ProfilerRecorder : System.IDisposable
        {
            public static ProfilerRecorder StartNew(ProfilerCategory category, string name) => default;
            public bool Valid => false;
            public long CurrentValue => 0;
            public void Dispose() { }
        }
    }
    namespace UniBench
    {
        internal abstract class PendingOperation
        {
            internal static PendingOperation From(UnityEngine.AsyncOperation o) => null;
            internal static PendingOperation From(UnityEngine.Awaitable o) => null;
            internal static PendingOperation From(Task o) => null;
            internal static PendingOperation From(IEnumerator o) => null;
        }
    }
    """;

const string Samples = """
    using UniBench;
    namespace Game.Benchmarks
    {
        public enum Layout { Packed, Sparse }

        public abstract class ChunkBase
        {
            public int Resets;
            // A benchmark inherited from a base class.
            [Benchmark] public uint Inherited() => Checksum(Cells / 2);
            public int Cells;
            protected uint Checksum(int count)
            {
                uint state = Seed, checksum = 2166136261u;
                for (int i = 0; i < count; i++) { state = 1664525u * state + 1013904223u; checksum = (checksum ^ (state >> 24)) * 16777619u; }
                return checksum;
            }
            public uint Seed;
        }

        [BenchmarkGroup("chunks", Unit = "chunk", OperationsPerInvokeFrom = nameof(Cells))]
        public class ChunkBenchmarks : ChunkBase
        {
            [Params(16, 64)] public new int Cells { get => base.Cells; set => base.Cells = value; }
            [Params(17u)] public uint SeedValue { get => Seed; set => Seed = value; }
            [Params(Layout.Packed, Layout.Sparse)] public Layout Layout;
            [Params("a|b")] public string Label = "";
            public static int Created, Cleaned, Setups;
            public byte[] Buffer = new byte[0];

            public ChunkBenchmarks() => Created++;
            [GlobalSetup] public void Setup() { Setups++; Buffer = new byte[Cells]; }
            [GlobalCleanup] public void Cleanup() => Cleaned++;
            [IterationSetup] public void Reset() => Resets++;

            [Benchmark(Baseline = true)] public uint Scalar() => Checksum(Cells);
            [Benchmark(OperationsPerInvoke = 4)] public uint Unrolled() => Checksum(Cells);
            [Benchmark(OperationsPerInvokeFrom = nameof(Cells))] public uint PerCell() => Checksum(Cells);
            [Benchmark(Expected = 0u)] internal uint Wrong() => Checksum(Cells);
            [Benchmark(Unit = "fill")] public void Fill() { for (int i = 0; i < Buffer.Length; i++) Buffer[i] = 1; }
            [Benchmark] public int @class() => Cells;
            public uint Scalar(int unused) => 0; // An overload without the attribute.
        }

        internal sealed class Plain
        {
            [Benchmark] public int One() => 1;
        }

        // Every benchmark comes from the base class.
        public sealed class OnlyInherited : ChunkBase { }

        // Overrides inherit [Benchmark], [Params] and hook attributes from the members they override.
        public abstract class VirtualBase
        {
            public int Prepared;
            [Params(3)] public virtual int Size { get; set; }
            [GlobalSetup] public virtual void Prepare() => Prepared = -1;
            [Benchmark] public virtual int Work() => -1;
        }
        public sealed class Overriding : VirtualBase
        {
            public override int Size { get; set; }
            public override void Prepare() => Prepared = Size;
            public override int Work() => Prepared * 10;
        }

        // A group registered by hand, with work that returns nothing.
        public static class Manual
        {
            public static object Sink;
            public static void Register() => BenchmarkSuite.Configure += suite => suite.Group("manual", unit: "call")
                .Baseline("Allocate", () => { Sink = new byte[100]; })
                .Add("Nothing", () => { })
                .Add("Value", () => 5);
        }
    }
    namespace One.Two { public class A { [Benchmark] public int Left() => 1; } }
    namespace One_Two { public class A { [Benchmark] public int Right() => 2; } }
    """;

const string Invalid = """
    using UniBench;
    using System.Collections;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    namespace Bad
    {
        public class NeedsArgument { public NeedsArgument(int x) { } [Benchmark] public int M() => 0; }
        public class Methods
        {
            [Benchmark] public static int Static() => 0;
            [Benchmark] public int WithArgument(int x) => x;
            [Benchmark] private int Private() => 0;
            [Benchmark] public Task Async() => Task.CompletedTask;
            [Benchmark] public async void AsyncVoid() { await Task.Yield(); }
            [Benchmark] public IEnumerator Routine() { yield break; }
            [Benchmark] public IEnumerable<int> Query() => new[] { 1 }.Where(x => x > 0);
            [Benchmark] public int[] Materialized() => new[] { 1 };
        }
        public class Baselines
        {
            [Benchmark(Baseline = true)] public int A() => 0;
            [Benchmark(Baseline = true)] public int B() => 0;
        }
        public class Parameters
        {
            [Params(1)] public readonly int ReadOnly;
            [Benchmark] public int M() => 0;
        }
        [BenchmarkGroup(OperationsPerInvokeFrom = "Absent")]
        public class GroupOperations { [Benchmark] public int M() => 0; }
        public class Operations
        {
            [Params(0, 4)] public int Count;
            [Params("x")] public string Name = "";
            [Benchmark(OperationsPerInvokeFrom = nameof(Count))] public int Zero() => 0;
            [Benchmark(OperationsPerInvokeFrom = nameof(Name))] public int Text() => 0;
            [Benchmark(OperationsPerInvokeFrom = "Missing")] public int Missing() => 0;
        }
        public class Values
        {
            [Params("a,b")] public string Comma = "";
            [Params("", "abc")] public string Empty;
            [Params('=')] public char Equals;
            [Params(1, 2, 1)] public int Repeated;
            [Benchmark] public int M() => 0;
        }
        [BenchmarkGroup(Unit = " ")]
        public class Units { [Benchmark(Unit = "")] public int M() => 0; }
        public class Hooks
        {
            [GlobalSetup] public void A() { }
            [GlobalSetup] public void B() { }
            [Benchmark] public int M() => 0;
        }
        public class UnfinishedHooks
        {
            [GlobalSetup] public Task Setup() => Task.CompletedTask;
            [IterationSetup] public async void Reset() { await Task.Yield(); }
            [GlobalCleanup] public IEnumerator Cleanup() { yield break; }
            [Benchmark] public void Work() { }
        }
    }
    """;

var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
    .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

(Compilation Output, ImmutableArray<Diagnostic> Generator, GeneratorDriverRunResult Run) Generate(string source)
{
    var trees = runtimeFiles.Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(runtime, f)), parse, f))
        .Append(CSharpSyntaxTree.ParseText(Stubs, parse, "Stubs.cs"))
        .Append(CSharpSyntaxTree.ParseText(source, parse, "Samples.cs"));
    var compilation = CSharpCompilation.Create("Benchmarks", trees, references,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Disable));
    var driver = CSharpGeneratorDriver.Create([new BenchmarkGenerator().AsSourceGenerator()], parseOptions: parse)
        .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
    return (output, diagnostics, driver.GetRunResult());
}

void Check(bool condition, string message)
{
    if (!condition) throw new Exception("Generator check failed: " + message);
}

// Invalid declarations produce one error each and no code.
var invalid = Generate(Invalid);
var codes = invalid.Generator.Select(d => d.Id).Order(StringComparer.Ordinal).ToArray();
string[] expectedCodes = ["UB0001", "UB0002", "UB0002", "UB0002", "UB0002", "UB0002", "UB0002", "UB0003", "UB0004", "UB0005",
    "UB0006", "UB0006", "UB0006", "UB0007", "UB0007", "UB0007", "UB0007", "UB0008", "UB0008", "UB0008", "UB0008", "UB0009", "UB0009", "UB0010"];
Check(codes.SequenceEqual(expectedCodes), "diagnostics " + string.Join(", ", invalid.Generator.Select(d => d.ToString())));

var (output, generatorDiagnostics, run) = Generate(Samples);
Check(generatorDiagnostics.IsEmpty, string.Join("\n", generatorDiagnostics));
string generated = string.Join("\n\n", run.GeneratedTrees.Select(t => t.ToString()));
var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
Check(errors.Length == 0, string.Join("\n", errors) + "\n" + generated);
using var image = new MemoryStream();
var emitted = output.Emit(image);
Check(emitted.Success, string.Join("\n", emitted.Diagnostics));
// Each player process starts with fresh statics. Invoke the same lifecycle hooks Unity discovers.
(Assembly Player, object Suite) StartPlayer(bool steady)
{
    var player = Assembly.Load(image.ToArray());
    var init = player.GetType("UnityEngine.RuntimeInitializeOnLoadMethodAttribute")!;
    var hooks = player.GetTypes().SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public |
        BindingFlags.NonPublic | BindingFlags.DeclaredOnly)).Where(m => m.IsDefined(init, false)).ToArray();
    Check(hooks.Length <= 1, "startup callbacks must not grow with the number of benchmark classes");
    const string request = "UNIBENCH_STEADY_REQUEST", token = "UNIBENCH_STARTUP_TOKEN";
    string? oldRequest = Environment.GetEnvironmentVariable(request), oldToken = Environment.GetEnvironmentVariable(token);
    try
    {
        Environment.SetEnvironmentVariable(request, steady ? "request.json" : null);
        Environment.SetEnvironmentVariable(token, steady ? null : "startup");
        foreach (var hook in hooks) hook.Invoke(null, null);
        if (steady) player.GetType("Game.Benchmarks.Manual")!.GetMethod("Register")!.Invoke(null, null);
        return (player, BuildSuite(player));
    }
    finally
    {
        Environment.SetEnvironmentVariable(request, oldRequest);
        Environment.SetEnvironmentVariable(token, oldToken);
    }
}

var startupSuite = StartPlayer(steady: false).Suite;
var startupCases = (IEnumerable<object>)startupSuite.GetType().GetProperty("Cases", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(startupSuite)!;
Check(!startupCases.Any(), "a startup-only launch must skip generated case registration");
var (assembly, suite) = StartPlayer(steady: true);
// The player probes the allocation counter once per launch. CoreCLR counts per thread.
var allocationProbe = (string)assembly.GetType("UniBench.AllocationCounter")!.GetMethod("Probe", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
Check(allocationProbe == "thread", "allocation counter probe: " + allocationProbe);
var suiteType = assembly.GetType("UniBench.BenchmarkSuite")!;
var cases = ((IEnumerable<object>)suiteType.GetProperty("Cases", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(suite)!).ToList();
object Field(object target, string name) => target.GetType().GetField(name)!.GetValue(target)!;
var infos = cases.Select(c => c.GetType().GetProperty("Info")!.GetValue(c)!).ToList();
var ids = infos.Select(i => (string)Field(i, "id")).ToList();

Check(ids.Contains("A.Left") && ids.Contains("A.Right"), "both similarly named types register their benchmarks");
Check(ids.Count == 2 * 2 * 7 + 2 + 1 + 3 + 2, "case count " + ids.Count + ":\n" + string.Join("\n", ids));
Check(ids.Contains("chunks.Scalar(Cells=16,SeedValue=17,Layout=Packed,Label=a|b)"), "parameterized ID: " + ids[0]);
Check(ids.Contains("Plain.One") && ids.Contains("OnlyInherited.Inherited"), "group defaults to the class name");
var scalar = infos.Single(i => (string)Field(i, "id") == "chunks.Scalar(Cells=64,SeedValue=17,Layout=Sparse,Label=a|b)");
Check((bool)Field(scalar, "baseline") && (string)Field(scalar, "group") == "chunks" && (string)Field(scalar, "unit") == "chunk" &&
    (string)Field(scalar, "fixtureMode") == "per-launch-with-reset" && (string)Field(scalar, "parameters") == "Cells=64,SeedValue=17,Layout=Sparse,Label=a|b",
    "baseline case info");
Check(infos.Count(i => (bool)Field(i, "baseline") && (string)Field(i, "group") == "chunks") == 4, "one baseline per parameter combination");
var unrolled = infos.First(i => ((string)Field(i, "id")).StartsWith("chunks.Unrolled(", StringComparison.Ordinal));
Check((int)Field(unrolled, "operationsPerInvocation") == 4, "OperationsPerInvoke overrides the group's OperationsPerInvokeFrom");
Check((int)Field(scalar, "operationsPerInvocation") == 64, "group OperationsPerInvokeFrom");
Check((int)Field(infos.Single(i => (string)Field(i, "id") == "OnlyInherited.Inherited"), "operationsPerInvocation") == 1, "no group attribute");
Check(infos.Where(i => ((string)Field(i, "id")).StartsWith("chunks.PerCell(", StringComparison.Ordinal))
    .Select(i => (int)Field(i, "operationsPerInvocation")).Distinct().Order().SequenceEqual([16, 64]), "OperationsPerInvokeFrom");
Check((string)Field(infos.First(i => ((string)Field(i, "id")).StartsWith("chunks.Fill(", StringComparison.Ordinal)), "unit") == "fill", "method unit");

// Run each case as one launch would: setup once, reset per batch, cleanup at the end.
var batchInterface = assembly.GetType("UniBench.IBatchBenchmark")!;
var benchmarks = assembly.GetType("Game.Benchmarks.ChunkBenchmarks")!;
var allocated = new Dictionary<string, long>();
string? Run(object benchmark)
{
    batchInterface.GetMethod("BeginLaunch")!.Invoke(benchmark, null);
    try
    {
        object batch = null!;
        // The last batch collects first, as measured batches do.
        for (int i = 0; i < 3; i++) batch = batchInterface.GetMethod("RunBatch")!.Invoke(benchmark, [8, false, i == 2, null])!;
        allocated[(string)Field(benchmark.GetType().GetProperty("Info")!.GetValue(benchmark)!, "id")] = (long)Field(batch, "allocatedBytes");
        return (string)Field(batch, "lastResult");
    }
    catch (TargetInvocationException e) { return "error: " + e.InnerException!.Message; }
    finally { batchInterface.GetMethod("EndLaunch")!.Invoke(benchmark, null); }
}
var results = cases.ToDictionary(c => (string)Field(c.GetType().GetProperty("Info")!.GetValue(c)!, "id"), Run);
int Static(string name) => (int)benchmarks.GetField(name)!.GetValue(null)!;
Check(Static("Setups") == 2 * 2 * 7 && Static("Cleaned") == 2 * 2 * 7, $"setup {Static("Setups")}, cleanup {Static("Cleaned")}");
string id = "(Cells=16,SeedValue=17,Layout=Packed,Label=a|b)";
Check(results["chunks.Scalar" + id] == results["chunks.Unrolled" + id] && results["chunks.Scalar" + id]!.Length > 0, "equal results");
Check(results["chunks.Wrong" + id]!.StartsWith("error: Result validation failed for chunks.Wrong" + id + ": expected 0", StringComparison.Ordinal),
    "Expected mismatch: " + results["chunks.Wrong" + id]);
Check(results["chunks.Fill" + id] == "True" && results["chunks.class" + id] == "16" && results["Plain.One"] == "1", "void, keyword and plain results");
Check(results["chunks.Inherited" + id] != results["chunks.Scalar" + id], "inherited benchmark runs its own work");
Check(results["Overriding.Work(Size=3)"] == "30", "override inherits [Benchmark], [Params] and [GlobalSetup]: " + results.GetValueOrDefault("Overriding.Work(Size=3)"));
Check(results["manual.Allocate"] == "True" && results["manual.Value"] == "5", "Action and Func overloads");
// 8 invocations of a 100-byte array each, and nothing for the empty work.
Check(allocated["manual.Allocate"] >= 8 * 100 && allocated["manual.Allocate"] < 8 * 200 && allocated["manual.Nothing"] == 0,
    $"allocated bytes {allocated["manual.Allocate"]}, {allocated["manual.Nothing"]}");
// A failing registration names the handler that threw, and the catalog does not build.
var configure = suiteType.GetEvent("Configure")!;
var failing = typeof(FailingRegistration).GetMethod(nameof(FailingRegistration.Register))!;
configure.AddEventHandler(null, Delegate.CreateDelegate(configure.EventHandlerType!, failing));
try
{
    suiteType.GetMethod("Build", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null);
    Check(false, "a throwing registration must fail the build");
}
catch (TargetInvocationException e)
{
    Check(e.InnerException!.Message.Contains("FailingRegistration.Register failed: broken", StringComparison.Ordinal),
        "registration error: " + e.InnerException.Message);
}

// Registration rules that keep agents and people out of runtime-only failures. Each source gets its
// own assembly, so the static Configure event starts empty.
Assembly Load(string source)
{
    var (compiled, _, _) = Generate(source);
    var failures = compiled.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
    Check(failures.Length == 0, string.Join("\n", failures));
    using var stream = new MemoryStream();
    Check(compiled.Emit(stream).Success, "emit");
    var loaded = Assembly.Load(stream.ToArray());
    loaded.GetType("Api.Cases")!.GetMethod("Register")!.Invoke(null, null);
    return loaded;
}
object BuildSuite(Assembly loaded) => loaded.GetType("UniBench.BenchmarkSuite")!
    .GetMethod("Build", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
string BuildError(string registration)
{
    try { BuildSuite(Load(Api(registration))); }
    catch (TargetInvocationException e) { return e.InnerException!.Message; }
    return "";
}
static string Api(string registration) => $$"""
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Threading.Tasks;
    using UniBench;
    namespace Api
    {
        public static class Cases
        {
            public static void Register() => BenchmarkSuite.Configure += suite => { {{registration}} };
        }
    }
    """;

// A positional count after the work would bind to an expected result. It does not compile.
var trap = Generate(Api("""suite.Group("g").Setup(() => new long[4]).Add("Sum", v => v.Length, 1000);""")).Output
    .GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
Check(trap.Length > 0, "a positional operations count must not compile");
Check(BuildError("""suite.Case("forgot");""").Contains("forgot has no work. Call Measure", StringComparison.Ordinal), "case without Measure");
Check(BuildError("""suite.Operation("noRun").Validate(() => true);""").Contains("noRun has no work. Call Run", StringComparison.Ordinal), "operation without Run");
Check(BuildError("""suite.Case("twice").Measure(() => 1).Expect(1); suite.Case("twice");""").Contains("Duplicate case ID: twice", StringComparison.Ordinal), "duplicate ID");
// Validation is optional everywhere, and a case is registered as soon as it is defined.
var api = Load(Api("""
    suite.Case("plain").Measure(() => 1);
    suite.Case("action", operationsPerInvoke: 4, unit: "item").Measure(() => { });
    suite.Case("once").Setup(() => new int[1]).ResetEachBatch(a => a[0] = 0).Measure(a => ++a[0]).Validate(n => n == 2);
    suite.Frames("frames");
    suite.Group("g").Setup(() => 3).Baseline("A", x => x * 2, Expect.Equal(6)).Add("B", x => x + 3, operationsPerInvoke: 2);
    """));
var apiSuite = BuildSuite(api);
var apiCases = ((IEnumerable<object>)apiSuite.GetType().GetProperty("Cases", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(apiSuite)!)
    .ToDictionary(c => (string)Field(c.GetType().GetProperty("Info")!.GetValue(c)!, "id"));
Check(apiCases.Keys.Order(StringComparer.Ordinal).SequenceEqual(["action", "frames", "g.A", "g.B", "once", "plain"]), "registered: " + string.Join(", ", apiCases.Keys));
Check((string)Field(apiCases["once"].GetType().GetProperty("Info")!.GetValue(apiCases["once"])!, "fixtureMode") == "per-launch-with-reset", "Setup is per launch");
var apiBatch = api.GetType("UniBench.IBatchBenchmark")!;
string RunApi(string id, int count)
{
    var benchmark = apiCases[id];
    apiBatch.GetMethod("BeginLaunch")!.Invoke(benchmark, null);
    try { return (string)Field(apiBatch.GetMethod("RunBatch")!.Invoke(benchmark, [count, false, false, null])!, "lastResult"); }
    catch (TargetInvocationException e) { return "error: " + e.InnerException!.Message; }
    finally { apiBatch.GetMethod("EndLaunch")!.Invoke(benchmark, null); }
}
Check(RunApi("plain", 3) == "1" && RunApi("action", 3) == "True" && RunApi("g.A", 2) == "6" && RunApi("once", 2) == "2", "unvalidated and validated cases run");
Check(RunApi("once", 3) == "error: Result validation failed for once: observed 3.", "failed predicate names the result: " + RunApi("once", 3));

// Work that finishes after the call, or a deferred query, would be timed only for starting.
foreach (string registration in new[]
{
    """async void Work() { await Task.Yield(); } suite.Case("async").Measure(Work);""",
    """suite.Case("async").Setup(() => 1).Measure((Action<int>)(async x => await Task.Yield()));""",
    """Action work = async () => await Task.Yield(); work += () => { }; suite.Group("g").Baseline("async", work);""",
    """suite.Group("g").Setup(() => 1).Add("async", (Action<int>)(async x => await Task.Yield()));"""
})
    Check(BuildError(registration).Contains("Operation", StringComparison.Ordinal), "async void batch must direct the caller to Operation");
Check(BuildError("""suite.Case("task").Measure(() => Task.CompletedTask);""").Contains("task returns Task, which completes after the call", StringComparison.Ordinal), "Task result");
Check(BuildError("""suite.Case("query").Measure(() => new[] { 1 }.Where(x => x > 0));""").Contains("query returns IEnumerable<...>, a deferred sequence", StringComparison.Ordinal), "deferred result");
Check(BuildError("""suite.Group("g").Add("Q", () => new[] { 1 }.Select(x => x));""").Contains("deferred sequence", StringComparison.Ordinal), "deferred group result");
Check(BuildError("""suite.Case("list").Measure(() => new List<int>()).Expect(null); suite.Case("count").Measure(() => new[] { 1 }.Count(x => x > 0));""") == "", "materialized results are fine");
// A bare value is not a parameter string. It is usually a count meant for operationsPerInvoke.
Check(BuildError("""suite.Case("bare", "1000").Measure(() => 1);""").Contains("Parameters are name=value pairs", StringComparison.Ordinal), "bare parameter value");
Check(BuildError("""suite.Group("g", "n=1,n=2");""").Contains("each name once", StringComparison.Ordinal), "repeated parameter name");
// Reset and teardown are named, follow Setup and come before the work.
Check(BuildError("""suite.Case("r").SetupEachBatch(() => new int[1]).ResetEachBatch(a => a[0] = 0).Measure(a => 1);""").Contains("nothing to reset", StringComparison.Ordinal), "reset of a per-batch fixture");
Check(BuildError("""var g = suite.Group("late").Setup(() => 1); g.Add("A", x => x); g.Teardown(x => { });""").Contains("call Teardown right after Setup", StringComparison.Ordinal), "teardown after work");

Console.WriteLine($"Passed generator checks: {ids.Count} generated cases, {expectedCodes.Length} diagnostics.");

internal static class FailingRegistration
{
    public static void Register(object suite) => throw new InvalidOperationException("broken");
}
