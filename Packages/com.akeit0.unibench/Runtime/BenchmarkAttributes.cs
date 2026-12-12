using System;

namespace UniBench
{
    // A synchronous public or internal static void method taking the suite to populate.
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class BenchmarkRegistrationAttribute : Attribute { }

    // One parameterless method on a new instance for each launch.
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    public sealed class BenchmarkAttribute : Attribute { }
}
