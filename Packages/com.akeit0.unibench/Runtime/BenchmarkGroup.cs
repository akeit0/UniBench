using System;

namespace UniBench
{
    // Several implementations of the same work, compared against a baseline. Each Baseline or Add call
    // registers one batch case at once. Validation is optional: reports also flag a case whose final
    // result differs from the baseline's.
    //
    // Every Baseline and Add takes (method, work, validate, operationsPerInvoke, unit). The third
    // argument is always a predicate, so a positional count such as Add("M", work, 1000) does not compile.
    // Name the later arguments: Add("M", work, operationsPerInvoke: 1000).
    public sealed class GroupBuilder
    {
        private readonly GroupState group;
        internal GroupBuilder(BenchmarkSuite suite, string name, string parameters, string unit, string inputId) =>
            group = new GroupState(suite, name, parameters, unit, inputId);

        // One fixture per launch for each case, as BenchmarkDotNet creates one instance per process and runs
        // [GlobalSetup] once. Follow with ResetEachBatch, CleanupEachBatch or Teardown as needed, then Baseline and Add.
        public GroupBuilder<T> Setup<T>(Func<T> setup) => new GroupBuilder<T>(group, new Fixture<T>(setup, true));

        // A new fixture before every batch, including calibration, warmup and empty-harness batches.
        public GroupBuilder<T> SetupEachBatch<T>(Func<T> setup) => new GroupBuilder<T>(group, new Fixture<T>(setup, false));

        public GroupBuilder Baseline<TResult>(string method, Func<TResult> work, Func<TResult, bool> validate = null,
            int operationsPerInvoke = 1, string unit = null) => Add(method, work, validate, operationsPerInvoke, unit, true);

        public GroupBuilder Add<TResult>(string method, Func<TResult> work, Func<TResult, bool> validate = null,
            int operationsPerInvoke = 1, string unit = null) => Add(method, work, validate, operationsPerInvoke, unit, false);

        // Work without a result. Nothing is validated or compared with the baseline.
        public GroupBuilder Baseline(string method, Action work, int operationsPerInvoke = 1, string unit = null) =>
            Add(method, Checks.Complete(work, group.Id(method)), null, operationsPerInvoke, unit, true, work);

        public GroupBuilder Add(string method, Action work, int operationsPerInvoke = 1, string unit = null) =>
            Add(method, Checks.Complete(work, group.Id(method)), null, operationsPerInvoke, unit, false, work);

        private GroupBuilder Add<TResult>(string method, Func<TResult> work, Func<TResult, bool> validate,
            int operationsPerInvoke, string unit, bool baseline, Delegate code = null)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            var benchmark = new Benchmark<object, TResult>(group.Info(method, baseline, operationsPerInvoke, unit), work, code);
            group.Register(benchmark, validate);
            return this;
        }
    }

    public sealed class GroupBuilder<T>
    {
        private readonly GroupState group;
        private readonly Fixture<T> fixture;

        internal GroupBuilder(GroupState group, Fixture<T> fixture)
        {
            this.group = group;
            this.fixture = fixture;
        }

        // Restores the launch fixture before every batch, like BenchmarkDotNet's [IterationSetup].
        public GroupBuilder<T> ResetEachBatch(Action<T> reset)
        {
            fixture.SetReset(reset, "Group " + group.Name);
            return this;
        }

        // Runs after every batch, outside the timed loop, like BenchmarkDotNet's [IterationCleanup].
        public GroupBuilder<T> CleanupEachBatch(Action<T> cleanup)
        {
            fixture.SetCleanup(cleanup, "Group " + group.Name);
            return this;
        }

        // Releases the fixture after the last batch, or after every batch for SetupEachBatch.
        public GroupBuilder<T> Teardown(Action<T> teardown)
        {
            fixture.SetTeardown(teardown, "Group " + group.Name);
            return this;
        }

        public GroupBuilder<T> Baseline<TResult>(string method, Func<T, TResult> work, Func<TResult, bool> validate = null,
            int operationsPerInvoke = 1, string unit = null) => Add(method, work, validate, operationsPerInvoke, unit, true);

        public GroupBuilder<T> Add<TResult>(string method, Func<T, TResult> work, Func<TResult, bool> validate = null,
            int operationsPerInvoke = 1, string unit = null) => Add(method, work, validate, operationsPerInvoke, unit, false);

        public GroupBuilder<T> Baseline(string method, Action<T> work, int operationsPerInvoke = 1, string unit = null) =>
            Add(method, Checks.Complete(work, group.Id(method)), null, operationsPerInvoke, unit, true, work);

        public GroupBuilder<T> Add(string method, Action<T> work, int operationsPerInvoke = 1, string unit = null) =>
            Add(method, Checks.Complete(work, group.Id(method)), null, operationsPerInvoke, unit, false, work);

        private GroupBuilder<T> Add<TResult>(string method, Func<T, TResult> work, Func<TResult, bool> validate,
            int operationsPerInvoke, string unit, bool baseline, Delegate code = null)
        {
            if (work == null) throw new ArgumentNullException(nameof(work));
            var benchmark = new Benchmark<T, TResult>(group.Info(method, baseline, operationsPerInvoke, unit), fixture, work, code);
            group.Register(benchmark, validate);
            return this;
        }
    }

    // Checks of a group's own predicates, for a constant result: Add("M", work, Expect.Equal(12345L)).
    public static class Expect
    {
        // The result must equal expected under the type's default equality comparer.
        public static Func<TResult, bool> Equal<TResult>(TResult expected) => Checks.Equal(expected);

        public static Func<TResult, bool> Rule<TResult>(string id, Func<TResult, bool> predicate) =>
            new ResultRule<TResult>("rule:" + Checks.Identity(id), predicate).Check;
    }

    internal sealed class GroupState
    {
        private readonly BenchmarkSuite suite;
        private readonly string name, parameters, unit, inputId;
        internal string Name => name;
        private bool hasBaseline;

        internal GroupState(BenchmarkSuite suite, string name, string parameters, string unit, string inputId)
        {
            this.suite = suite;
            this.name = name;
            this.parameters = parameters;
            this.unit = unit;
            this.inputId = inputId;
        }

        internal string Id(string method) => name + "." + method + (parameters.Length == 0 ? "" : "(" + parameters + ")");

        internal void Register<T, TResult>(Benchmark<T, TResult> benchmark, Func<TResult, bool> validate)
        {
            if (validate != null) benchmark.SetValidator(validate);
            suite.Register(benchmark);
            benchmark.LockFixture();
            if (benchmark.Info.baseline) hasBaseline = true;
        }

        internal CaseInfo Info(string method, bool baseline, int operationsPerInvoke, string methodUnit)
        {
            if (string.IsNullOrWhiteSpace(method)) throw new ArgumentException("Name the method of a group case.");
            Checks.Work(operationsPerInvoke, methodUnit ?? unit);
            if (baseline && hasBaseline) throw new InvalidOperationException($"Group {name} already has a baseline.");
            return new CaseInfo
            {
                id = Id(method), parameters = parameters, unit = methodUnit ?? unit, inputId = inputId,
                operationsPerInvocation = operationsPerInvoke, group = name, baseline = baseline
            };
        }
    }
}
