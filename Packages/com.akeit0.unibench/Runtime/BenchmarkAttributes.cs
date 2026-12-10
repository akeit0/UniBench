using System;

namespace UniBench
{
    // Attributes read at compile time by the UniBench source generator. A class with [Benchmark] methods
    // becomes one group per parameter combination, registered without reflection, so IL2CPP stripping
    // and AOT compilation see ordinary method calls. Put the class in an assembly that references
    // UniBench.Runtime and is constrained to UNIBENCH.

    // A measured method: public or internal, instance, parameterless. Its return value is consumed and
    // compared with the baseline's in reports. A void method is measured as well.
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class BenchmarkAttribute : Attribute
    {
        // Reports give every other method's ratio to this one. At most one per class.
        public bool Baseline { get; set; }
        // Units of work one call completes, such as elements processed.
        public int OperationsPerInvoke { get; set; } = 1;
        // The name of an integer [Params] member whose value is the units of work per call, such as
        // nameof(Length), so a method reports time per element at every length. Replaces OperationsPerInvoke.
        public string OperationsPerInvokeFrom { get; set; }
        // Name of one unit of work. Defaults to the class's unit, or "operation".
        public string Unit { get; set; }
        // When set, the final result of every batch must equal this constant.
        public object Expected { get; set; }
    }

    // Overrides the group name, which defaults to the class name, and the unit for all methods.
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class BenchmarkGroupAttribute : Attribute
    {
        public BenchmarkGroupAttribute(string name = null) => Name = name;
        public string Name { get; }
        public string Unit { get; set; }
        // Default for every method that sets neither OperationsPerInvoke nor OperationsPerInvokeFrom.
        public string OperationsPerInvokeFrom { get; set; }
    }

    // Values for a public or internal field or property. Every combination of all [Params] members
    // becomes its own set of cases, with the values in the case ID and parameters.
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
    public sealed class ParamsAttribute : Attribute
    {
        public ParamsAttribute(params object[] values) => Values = values;
        public object[] Values { get; }
    }

    // Runs once per launch after the parameters are set, before calibration.
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class GlobalSetupAttribute : Attribute { }

    // Runs once per launch after the last batch.
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class GlobalCleanupAttribute : Attribute { }

    // Runs before every batch, outside the timed loop. A batch is UniBench's iteration.
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class IterationSetupAttribute : Attribute { }
}
