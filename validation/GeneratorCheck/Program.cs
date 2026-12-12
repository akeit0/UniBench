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
    namespace Unity.Jobs { public struct JobHandle { } }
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
    public class Simple { [Benchmark] public int Work() => 42; }
    internal static class Sample {
        [BenchmarkRegistration] internal static void Cases(BenchmarkSuite suite) =>
            suite.Case("test", CaseParameters.Of(("n", 1))).Measure(() => 42).Expect(42);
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

Check(ids.Order().SequenceEqual(["Benchmarks::Simple.Work", "test"]), "registered catalog");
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
    var (compiled, diagnostics, _) = Generate(source);
    var failures = diagnostics.Concat(compiled.GetDiagnostics()).Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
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

// Applications may catch a rejected registration and continue building the catalog.
var recovered = BuildSuite(Load(Api("""
    var c = suite.Case("kept");
    c.Measure(() => 7).Expect(7);
    try { c.SetupEachBatch(() => 1).Measure(x => x); } catch (InvalidOperationException) { }
    """)));
var kept = recovered.GetType().GetMethod("Find", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(recovered, ["kept"])!;
var keptInfo = kept.GetType().GetProperty("Info")!.GetValue(kept)!;
Check((string)Field(keptInfo, "fixtureMode") == "none", "a rejected Measure changed the original case's fixture mode");
Check(BuildError("""
    var g = suite.Group("g");
    try { g.Baseline("A", () => Enumerable.Empty<int>()); } catch (ArgumentException) { }
    g.Baseline("A", () => 1);
    """) == "", "a rejected result type consumed the group's baseline");
Check(BuildError("""
    suite.Case("g.A").Measure(() => 1);
    var g = suite.Group("g").Setup(() => 1);
    try { g.Baseline("A", x => x); } catch (ArgumentException) { }
    g.Teardown(x => { }).Baseline("B", x => x);
    """) == "", "a duplicate ID locked an unused fixture or consumed the baseline");

foreach (string expression in new[] { """CaseParameters.Of(("length", null));""", """CaseParameters.Of(("length", ""));""" })
    Check(BuildError(expression).Contains("length"), "CaseParameters.Of emitted an unusable parameter label");
Check(BuildError("""if (CaseParameters.Of(("f", float.MaxValue), ("d", double.MaxValue)) != "f=System.Single:7f7fffff,d=System.Double:7fefffffffffffff") throw new Exception("maximum float identity");""") == "", "maximum float identity");
Check(BuildError("""
    var negativeZero = BitConverter.Int64BitsToDouble(long.MinValue);
    var first = BitConverter.Int32BitsToSingle(0x7fc00001);
    var second = BitConverter.Int32BitsToSingle(0x7fc00002);
    if (CaseParameters.Of(("x", negativeZero)) == CaseParameters.Of(("x", 0d)) ||
        CaseParameters.Of(("x", new[] { first })) == CaseParameters.Of(("x", new[] { second })))
        throw new Exception("indistinguishable inputs");
    if (CaseParameters.ValueText(negativeZero, out _, false) != CaseParameters.ValueText(0d, out _, false) ||
        CaseParameters.ValueText(new[] { first }, out _, false) != CaseParameters.ValueText(new[] { second }, out _, false))
        throw new Exception("unequal result keys");
    """) == "", "floating-point inputs preserve IEEE bits while results use typed equality");
Check(BuildError("""
    if (CaseParameters.Of(("x", 1.0m)) == CaseParameters.Of(("x", 1.00m)) ||
        CaseParameters.Of(("x", new[] { 1.0m })) == CaseParameters.Of(("x", new[] { 1.00m })) ||
        CaseParameters.Of(("x", new decimal(0, 0, 0, true, 0))) == CaseParameters.Of(("x", 0m)))
        throw new Exception("decimal inputs lost their representation");
    if (CaseParameters.ValueText(1.0m, out _, false) != CaseParameters.ValueText(1.00m, out _, false))
        throw new Exception("unequal decimal result keys");
    """) == "", "decimal input identity and result equality");

// A positional count after the work would bind to an expected result. It does not compile.
var trap = Generate(Api("""suite.Group("g").Setup(() => new long[4]).Add("Sum", v => v.Length, 1000);""")).Output
    .GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
Check(trap.Length > 0, "a positional operations count must not compile");
Check(BuildError("""suite.Group("g", inputId: " ");""").Contains("must contain text"), "empty input ID");
Check(BuildError("""suite.Case("forgot");""").Contains("forgot has no work. Call Measure", StringComparison.Ordinal), "case without Measure");
Check(BuildError("""suite.Operation("noRun").Validate(() => true);""").Contains("noRun has no work. Call Run", StringComparison.Ordinal), "operation without Run");
Check(BuildError("""suite.Case("twice").Measure(() => 1).Expect(1); suite.Case("twice");""").Contains("Duplicate case ID: twice", StringComparison.Ordinal), "duplicate ID");
// Validation is optional everywhere, and a case is registered as soon as it is defined.
var api = Load(Api("""
    suite.Case("plain").Measure(() => 1);
    suite.Case("action", operationsPerInvoke: 4, unit: "item").Measure(() => { });
    suite.Case("once", inputId: "counter/v1").Setup(() => new int[1]).ResetEachBatch(a => a[0] = 0).Measure(a => ++a[0]).Validate("counter=2", n => n == 2);
    suite.Case("cleanup").Setup(() => new int[1]).CleanupEachBatch(a => ++a[0])
        .Teardown(a => { if (a[0] != 1) throw new Exception("missing cleanup"); })
        .Measure(a => 1).Expect(2);
    suite.Case("both-fail").Setup(() => 1).CleanupEachBatch(x => throw new Exception("cleanup failed"))
        .Measure(x => 1).Expect(2);
    suite.Frames("frames", inputId: "scene/v1").Validate("visible/v1", () => true);
    suite.Group("g", inputId: "three/v1").Setup(() => 3).Baseline("A", x => x * 2, Expect.Equal(6)).Add("B", x => x + 3, operationsPerInvoke: 2);
    """));
var apiSuite = BuildSuite(api);
var apiCases = ((IEnumerable<object>)apiSuite.GetType().GetProperty("Cases", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(apiSuite)!)
    .ToDictionary(c => (string)Field(c.GetType().GetProperty("Info")!.GetValue(c)!, "id"));
Check(apiCases.Keys.Order(StringComparer.Ordinal).SequenceEqual(["action", "both-fail", "cleanup", "frames", "g.A", "g.B", "once", "plain"]), "registered: " + string.Join(", ", apiCases.Keys));
Check((string)Field(apiCases["once"].GetType().GetProperty("Info")!.GetValue(apiCases["once"])!, "fixtureMode") == "per-launch-with-reset", "Setup is per launch");
string CaseField(string id, string name) => (string)Field(apiCases[id].GetType().GetProperty("Info")!.GetValue(apiCases[id])!, name);
Check(CaseField("once", "inputId") == "counter/v1" && CaseField("once", "validationRule") == "rule:counter=2", "named batch rule");
Check(CaseField("frames", "inputId") == "scene/v1" && CaseField("frames", "validationRule") == "rule:visible/v1", "named frame rule");
Check(CaseField("g.B", "inputId") == "three/v1" && CaseField("g.A", "validationRule") == "equals:System.Int32:6", "group identity");
var apiBatch = api.GetType("UniBench.IBatchBenchmark")!;
string RunApi(string id, int count)
{
    var benchmark = apiCases[id];
    apiBatch.GetMethod("BeginLaunch")!.Invoke(benchmark, null);
    try { return (string)Field(apiBatch.GetMethod("RunBatch")!.Invoke(benchmark, [count, false, false, null, null, false])!, "lastResult"); }
    catch (TargetInvocationException e) { return "error: " + e.InnerException!.Message; }
    finally { apiBatch.GetMethod("EndLaunch")!.Invoke(benchmark, null); }
}
Check(RunApi("plain", 3) == "1" && RunApi("action", 3) == "" && RunApi("g.A", 2) == "6" && RunApi("once", 2) == "2", "unvalidated and validated cases run");
Check(RunApi("once", 3) == "error: Result validation failed for once: observed 3.", "failed predicate names the result: " + RunApi("once", 3));

Check(RunApi("cleanup", 1).Contains("expected 2, observed 1"), "validation failure runs cleanup before teardown");
string bothErrors = RunApi("both-fail", 1);
Check(bothErrors.Contains("expected 2, observed 1") && bothErrors.Contains("cleanup failed"), bothErrors);
Check(BuildError("""Action callback = async () => await Task.Yield(); suite.Frames("f").Setup(callback);""").Contains("async void"),
    "registration accepted an async void delegate");

var hooks = Generate(Api("""
    suite.Frames("frame").Setup(() => Task.Delay(1));
    suite.Operation("op").After(() => { Task.Yield(); });
    suite.Case("reset").Setup(() => 1).ResetEachBatch(x => Task.Delay(x));
    suite.Frames("sync").Setup(() => new HashSet<int>().Add(1));
    suite.Frames("async").SetupAsync(async () => await Task.Yield());
    """));
Check(hooks.Generator.Select(d => (d.Id, d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan)))
        .SequenceEqual(new[] { ("UB0014", "Task.Delay(1)"), ("UB0014", "Task.Yield()"), ("UB0014", "Task.Delay(x)") }),
    "only discarded awaitables in synchronous hooks should fail: " + string.Join(", ", hooks.Generator));

var asyncRegistration = Load(Api("await Task.Yield();").Replace("+= suite =>", "+= async suite =>"));
try
{
    BuildSuite(asyncRegistration);
    throw new Exception("async void Configure was accepted");
}
catch (TargetInvocationException e)
{
    Check(e.InnerException!.Message.Contains("BenchmarkSuite.Configure uses an async void callback"), e.ToString());
}

// Work that finishes after the call, or a deferred query, would be timed only for starting.
foreach (string registration in new[]
{
    """async void Work() { await Task.Yield(); } suite.Case("async").Measure(Work);""",
    """suite.Case("async").Setup(() => 1).Measure((Action<int>)(async x => await Task.Yield()));""",
    """Action work = async () => await Task.Yield(); work += () => { }; suite.Group("g").Baseline("async", work);""",
    """suite.Group("g").Setup(() => 1).Add("async", (Action<int>)(async x => await Task.Yield()));"""
})
    Check(BuildError(registration).Contains("Operation", StringComparison.Ordinal), "async void batch must direct the caller to Operation");
var extensionWork = Generate("""
    using System.Runtime.CompilerServices;
    using System.Threading.Tasks;
    using UniBench;
    namespace AsyncCases
    {
        public struct Pending { }
        public static class Extensions
        {
            public static TaskAwaiter GetAwaiter(this Pending _) => Task.CompletedTask.GetAwaiter();
        }
        public class Cases
        {
            [Benchmark] public int Unfinished() { Task.Yield(); return 42; }
            private async void StartWork() { await Task.Yield(); }
            [Benchmark] public int UnfinishedVoid() { StartWork(); return 42; }
            [Benchmark] public void ConditionalVoid() => this?.StartWork();
            [Benchmark] public void Enqueue() { _ = Task.Yield(); }
            [BenchmarkRegistration] public static void Configure(BenchmarkSuite suite)
            {
                suite.Case("c").Measure(() => new Pending());
                suite.Group("g").Setup(() => 1).Baseline("b", x => new Pending());
                suite.Group("g").Add("a", () => Task.CompletedTask);
                suite.Case("block").Measure(() => { Task.Delay(1); });
                suite.Group("g").Baseline("block", (System.Action)(() => { Task.Yield(); }));
                suite.Group("g").Setup(() => 0).Add("block", x => { Task.Delay(x); });
                int Work() { Task.Delay(1); return 1; }
                suite.Case("method-group").Measure(Work);
                suite.Case("explicit-discard").Measure(() => { _ = Task.CompletedTask; });
            }
        }
    }
    """);
Check(extensionWork.Generator.Length == 10 && extensionWork.Generator.All(d => d.Id == "UB0006"),
    "async batch declarations and registrations: " + string.Join(", ", extensionWork.Generator));
Check(BuildError("""suite.Case("stream").Measure(() => (IAsyncEnumerable<int>)null);""").Contains("Operation"), "async stream factory");
Check(BuildError("""suite.Group("g").Add("cursor", () => (IAsyncEnumerator<int>)null);""").Contains("Operation"), "async stream cursor");
Check(BuildError("""suite.Case("query").Measure(() => new[] { 1 }.Where(x => x > 0));""").Contains("query returns IEnumerable<...>, a deferred sequence", StringComparison.Ordinal), "deferred result");
Check(BuildError("""suite.Group("g").Add("Q", () => new[] { 1 }.Select(x => x));""").Contains("deferred sequence", StringComparison.Ordinal), "deferred group result");
Check(BuildError("""suite.Case("list").Measure(() => new List<int>()).Expect(null); suite.Case("count").Measure(() => new[] { 1 }.Count(x => x > 0));""") == "", "materialized results are fine");
// A bare value is not a parameter string. It is usually a count meant for operationsPerInvoke.
Check(BuildError("""suite.Case("bare", "1000").Measure(() => 1);""").Contains("Parameters are name=value pairs", StringComparison.Ordinal), "bare parameter value");
Check(BuildError("""suite.Group("g", "n=1,n=2");""").Contains("each name once", StringComparison.Ordinal), "repeated parameter name");
// Reset and teardown are named, follow Setup and come before the work.
Check(BuildError("""suite.Case("r").SetupEachBatch(() => new int[1]).ResetEachBatch(a => a[0] = 0).Measure(a => 1);""").Contains("nothing to reset", StringComparison.Ordinal), "reset of a per-batch fixture");
Check(BuildError("""var g = suite.Group("late").Setup(() => 1); g.Add("A", x => x); g.Teardown(x => { });""").Contains("call Teardown right after Setup", StringComparison.Ordinal), "teardown after work");
Check(BuildError("""suite.Case("c").SetupEachBatch(() => new int[1]).CleanupEachBatch(a => { }).Measure(a => 1);""").Contains("Use Teardown", StringComparison.Ordinal), "cleanup of a per-batch fixture");

if (Environment.GetEnvironmentVariable("UNIBENCH_SHOW_GENERATED") == "1") Console.WriteLine(generated);
Console.WriteLine($"Passed generator checks: {ids.Count} generated cases, async diagnostics verified.");

internal static class FailingRegistration
{
    public static void Register(object suite) => throw new InvalidOperationException("broken");
}
