using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UniBench.SourceGenerator;

// Turns classes with [Benchmark] methods into BenchmarkSuite.Group registrations. The generated code
// calls each method directly, so the player needs no reflection and IL2CPP keeps every benchmark.
[Generator(LanguageNames.CSharp)]
public sealed class BenchmarkGenerator : IIncrementalGenerator
{
    private const string Namespace = "UniBench";
    private const string BenchmarkAttribute = Namespace + ".BenchmarkAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var declaring = context.SyntaxProvider.ForAttributeWithMetadataName(BenchmarkAttribute,
            static (node, _) => node is MethodDeclarationSyntax,
            static (ctx, _) => ctx.TargetSymbol.ContainingType);
        // A class can inherit all of its benchmarks from an abstract base class.
        var inheriting = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
            static (ctx, ct) => ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) as INamedTypeSymbol)
            .Where(static t => t != null && InheritsBenchmarks(t))
            .Select(static (t, _) => t!);
        var types = declaring.Collect().Combine(inheriting.Collect());
        context.RegisterSourceOutput(types, static (spc, pair) =>
        {
            var models = new List<Model>();
            foreach (var type in pair.Left.Concat(pair.Right).Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
                         .Where(t => !t.IsAbstract)
                         .OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal))
            {
                spc.CancellationToken.ThrowIfCancellationRequested();
                var model = Analyze(type, spc);
                if (model == null) continue;
                // Classes in different namespaces can have the same simple name.
                model.ClassName = "Benchmarks_" + type.Name + "_" + models.Count.ToString(CultureInfo.InvariantCulture);
                models.Add(model);
            }
            if (models.Count != 0) spc.AddSource("BenchmarkCatalog.g.cs", Emit(models));
        });
    }

    private sealed class Method
    {
        public string Name = "";
        public bool Void, Baseline;
        public int Operations = 1;
        public string? Unit, Expected, OperationsFrom;
        public int OperationsParameter = -1;
        public IMethodSymbol Symbol = null!;
    }

    private sealed class Parameter
    {
        public string Name = "", Type = "";
        public List<string> Values = new();
        public List<object?> Raw = new();
        public bool Integer;
    }

    private sealed class Model
    {
        public string ClassName = "", Type = "", Group = "";
        public string? Unit, Setup, Cleanup, IterationSetup, OperationsFrom;
        public List<Method> Methods = new();
        public List<Parameter> Parameters = new();
    }

    private static Model? Analyze(INamedTypeSymbol type, SourceProductionContext spc)
    {
        bool ok = true;
        void Report(DiagnosticDescriptor descriptor, ISymbol symbol, params object[] args)
        {
            ok = false;
            spc.ReportDiagnostic(Diagnostic.Create(descriptor, symbol.Locations.FirstOrDefault(), args));
        }

        if (type.TypeKind != TypeKind.Class || type.IsStatic || IsGeneric(type) || !Accessible(type) ||
            !type.InstanceConstructors.Any(c => c.Parameters.Length == 0 && Callable(c.DeclaredAccessibility)))
        {
            Report(Diagnostics.InvalidClass, type, type.Name);
            return null;
        }

        var model = new Model
        {
            Type = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            Group = type.Name,
        };
        if (Attribute(type, "BenchmarkGroupAttribute") is { } group)
        {
            if (group.ConstructorArguments.FirstOrDefault().Value is string name && name.Trim().Length > 0) model.Group = name;
            model.Unit = Named(group, "Unit") as string;
            if (model.Unit != null && model.Unit.Trim().Length == 0) Report(Diagnostics.BlankUnit, type, type.Name);
            model.OperationsFrom = Named(group, "OperationsPerInvokeFrom") as string;
        }

        // Members of the class and its base classes, nearest first. A derived member hides or overrides a
        // base member with the same name and parameter count. Benchmarks and hooks take no parameters.
        var members = new List<ISymbol>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var t = type; t != null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
            foreach (var member in t.GetMembers())
                if (member is IMethodSymbol or IFieldSymbol or IPropertySymbol && seen.Add(member.Name + "#" + (member is IMethodSymbol m ? m.Parameters.Length : -1)))
                    members.Add(member);

        string? Hook(string attribute)
        {
            var found = members.OfType<IMethodSymbol>().Where(m => Attribute(m, attribute) != null).ToList();
            if (found.Count == 0) return null;
            foreach (var extra in found.Skip(1)) Report(Diagnostics.DuplicateHook, extra, attribute.Replace("Attribute", ""), type.Name);
            var hook = found[0];
            if (hook.IsStatic || hook.Parameters.Length != 0 || hook.IsGenericMethod || !Callable(hook.DeclaredAccessibility) ||
                !hook.ReturnsVoid || IsAsync(hook))
                Report(Diagnostics.InvalidMethod, hook, hook.Name, "a synchronous void setup or cleanup method");
            return hook.Name;
        }
        model.Setup = Hook("GlobalSetupAttribute");
        model.Cleanup = Hook("GlobalCleanupAttribute");
        model.IterationSetup = Hook("IterationSetupAttribute");

        foreach (var method in members.OfType<IMethodSymbol>())
        {
            if (Attribute(method, "BenchmarkAttribute") is not { } attribute) continue;
            if (method.IsStatic || method.Parameters.Length != 0 || method.IsGenericMethod || !Callable(method.DeclaredAccessibility) ||
                method.ReturnsByRef || method.ReturnsByRefReadonly || method.ReturnType.IsRefLikeType ||
                method.ReturnType.TypeKind == TypeKind.Pointer)
            {
                Report(Diagnostics.InvalidMethod, method, method.Name, "a benchmark");
                continue;
            }
            if (IsAsync(method) || IsAwaitable(method.ReturnType) || IsCoroutine(method.ReturnType))
            {
                Report(Diagnostics.Asynchronous, method, method.Name);
                continue;
            }
            if (IsDeferred(method.ReturnType))
            {
                Report(Diagnostics.Deferred, method, method.Name, method.ReturnType.ToDisplayString());
                continue;
            }
            var entry = new Method
            {
                Name = method.Name,
                Void = method.ReturnsVoid,
                Baseline = Named(attribute, "Baseline") is true,
                Unit = Named(attribute, "Unit") as string,
                OperationsFrom = Named(attribute, "OperationsPerInvokeFrom") as string ??
                    (Named(attribute, "OperationsPerInvoke") == null ? model.OperationsFrom : null),
                Symbol = method,
            };
            if (entry.Unit != null && entry.Unit.Trim().Length == 0) Report(Diagnostics.BlankUnit, method, method.Name);
            if (Named(attribute, "OperationsPerInvoke") is int operations)
            {
                if (operations < 1) Report(Diagnostics.InvalidMethod, method, method.Name, "a benchmark with positive OperationsPerInvoke");
                entry.Operations = operations;
            }
            var expected = attribute.NamedArguments.FirstOrDefault(a => a.Key == "Expected");
            if (expected.Key != null)
            {
                if (entry.Void) Report(Diagnostics.InvalidMethod, method, method.Name, "a benchmark with a result to compare with Expected");
                else entry.Expected = Cast(method.ReturnType, expected.Value);
            }
            model.Methods.Add(entry);
        }
        foreach (var extra in model.Methods.Where(m => m.Baseline).Skip(1))
            Report(Diagnostics.DuplicateBaseline, type, type.Name);

        foreach (var member in members)
        {
            if (Attribute(member, "ParamsAttribute") is not { } attribute) continue;
            ITypeSymbol? memberType = member switch
            {
                IFieldSymbol f when !f.IsStatic && !f.IsReadOnly && !f.IsConst && Callable(f.DeclaredAccessibility) => f.Type,
                IPropertySymbol p when !p.IsStatic && p.SetMethod is { } set && Callable(set.DeclaredAccessibility) &&
                    !set.IsInitOnly && p.Parameters.Length == 0 => p.Type,
                _ => null
            };
            var values = attribute.ConstructorArguments.FirstOrDefault();
            if (memberType == null || values.Kind != TypedConstantKind.Array || values.IsNull || values.Values.Length == 0)
            {
                Report(Diagnostics.InvalidParams, member, member.Name);
                continue;
            }
            // CaseParameters.Of formats each value with the invariant culture and rejects ',' and '='. A
            // repeated value would register the same case ID twice. Both would fail the whole catalog at
            // startup, so report them here.
            var raw = values.Values.Select(v => v.IsNull ? null : v.Value).ToList();
            if (raw.Any(v => v is null or ""))
            {
                Report(Diagnostics.InvalidParamsValue, member, member.Name, "contains a null or empty value");
                continue;
            }
            if (raw.Any(v => v is string text && text.IndexOfAny(Reserved) >= 0 || v is char c && Array.IndexOf(Reserved, c) >= 0))
            {
                Report(Diagnostics.InvalidParamsValue, member, member.Name, "contains ',' or '='");
                continue;
            }
            if (raw.Distinct().Count() != raw.Count)
            {
                Report(Diagnostics.InvalidParamsValue, member, member.Name, "repeats a value");
                continue;
            }
            model.Parameters.Add(new Parameter
            {
                Name = member.Name,
                Type = memberType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                Values = values.Values.Select(v => Cast(memberType, v)).ToList(),
                Raw = raw,
                Integer = memberType.SpecialType is SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or
                    SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or
                    SpecialType.System_UInt64,
            });
        }
        // Operations per call taken from a parameter: every value must be a positive int.
        foreach (var method in model.Methods.Where(m => m.OperationsFrom != null))
        {
            int index = model.Parameters.FindIndex(p => p.Name == method.OperationsFrom);
            bool valid = index >= 0 && model.Parameters[index].Integer && model.Parameters[index].Raw.All(v =>
                v != null && decimal.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) &&
                n >= 1 && n <= int.MaxValue);
            if (!valid) Report(Diagnostics.InvalidOperationsFrom, method.Symbol, method.Name, method.OperationsFrom!);
            else method.OperationsParameter = index;
        }
        return ok && model.Methods.Count > 0 ? model : null;
    }

    private static string Emit(List<Model> models)
    {
        var s = new StringBuilder();
        s.AppendLine("// <auto-generated/> UniBench source generator");
        s.AppendLine("#if UNIBENCH");
        s.AppendLine("#nullable disable");
        s.AppendLine("namespace UniBench.Generated");
        s.AppendLine("{");
        s.AppendLine("    internal static class BenchmarkCatalog");
        s.AppendLine("    {");
        s.AppendLine("        [global::UnityEngine.RuntimeInitializeOnLoadMethod(global::UnityEngine.RuntimeInitializeLoadType.BeforeSceneLoad)]");
        s.AppendLine("        private static void Register()");
        s.AppendLine("        {");
        s.AppendLine("            if (global::UniBench.BenchmarkSuite.IsRequested) Subscribe();");
        s.AppendLine("        }");
        s.AppendLine("        private static void Subscribe()");
        s.AppendLine("        {");
        foreach (var model in models)
            s.AppendLine($"            global::UniBench.BenchmarkSuite.Configure += {model.ClassName}.Configure;");
        s.AppendLine("        }");
        s.AppendLine("    }");
        foreach (var model in models) EmitClass(s, model);
        s.AppendLine("}");
        s.AppendLine("#endif");
        return s.ToString();
    }

    private static void EmitClass(StringBuilder s, Model model)
    {
        s.AppendLine($"    internal static class {model.ClassName}");
        s.AppendLine("    {");
        s.AppendLine("        internal static void Configure(global::UniBench.BenchmarkSuite suite)");
        s.AppendLine("        {");
        // Every combination, first parameter slowest, as BenchmarkDotNet orders them.
        IEnumerable<IReadOnlyList<string>> combinations = new[] { Array.Empty<string>() };
        foreach (var parameter in model.Parameters)
            combinations = combinations.SelectMany(c => parameter.Values.Select(v => (IReadOnlyList<string>)c.Append(v).ToList()));
        foreach (var combination in combinations)
            s.AppendLine($"            Add(suite{string.Concat(combination.Select(v => ", " + v))});");
        s.AppendLine("        }");
        s.AppendLine();
        string arguments = string.Concat(model.Parameters.Select((p, i) => $", {p.Type} p{i}"));
        s.AppendLine($"        private static void Add(global::UniBench.BenchmarkSuite suite{arguments})");
        s.AppendLine("        {");
        string parameters = model.Parameters.Count == 0 ? "\"\"" :
            "global::UniBench.CaseParameters.Of(" + string.Join(", ", model.Parameters.Select((p, i) => $"({Literal(p.Name)}, (object)p{i})")) + ")";
        s.AppendLine($"            suite.Group({Literal(model.Group)}, {parameters}, {Literal(model.Unit ?? "operation")})");
        s.AppendLine($"                .Setup<{model.Type}>(() =>");
        s.AppendLine("                {");
        s.AppendLine($"                    var instance = new {model.Type}();");
        for (int i = 0; i < model.Parameters.Count; i++)
            s.AppendLine($"                    instance.{Identifier(model.Parameters[i].Name)} = p{i};");
        if (model.Setup != null) s.AppendLine($"                    instance.{Identifier(model.Setup)}();");
        s.AppendLine("                    return instance;");
        s.Append("                })");
        if (model.IterationSetup != null) s.Append($"\n                .ResetEachBatch(instance => instance.{Identifier(model.IterationSetup)}())");
        if (model.Cleanup != null) s.Append($"\n                .Teardown(instance => instance.{Identifier(model.Cleanup)}())");
        foreach (var method in model.Methods)
        {
            string call = $"instance.{Identifier(method.Name)}()";
            string work = method.Void ? $"instance => {{ {call}; return true; }}" : $"instance => {call}";
            var extra = new StringBuilder();
            if (method.Expected != null) extra.Append($", validate: global::UniBench.Expect.Equal({method.Expected})");
            if (method.OperationsParameter >= 0) extra.Append($", operationsPerInvoke: (int)p{method.OperationsParameter}");
            else if (method.Operations != 1) extra.Append($", operationsPerInvoke: {method.Operations.ToString(CultureInfo.InvariantCulture)}");
            if (method.Unit != null) extra.Append($", unit: {Literal(method.Unit)}");
            s.Append($"\n                .{(method.Baseline ? "Baseline" : "Add")}({Literal(method.Name)}, {work}{extra})");
        }
        s.AppendLine(";");
        s.AppendLine("        }");
        s.AppendLine("    }");
    }

    private static bool InheritsBenchmarks(INamedTypeSymbol type)
    {
        for (var t = type.BaseType; t != null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
            if (t.GetMembers().OfType<IMethodSymbol>().Any(m => Attribute(m, "BenchmarkAttribute") != null)) return true;
        return false;
    }

    // Roslyn returns only the attributes declared on a symbol. An override inherits [Benchmark], [Params]
    // and the hook attributes from the member it overrides, as reflection with inherit: true would.
    private static AttributeData? Attribute(ISymbol symbol, string name)
    {
        for (ISymbol? s = symbol; s != null; s = s switch
             {
                 IMethodSymbol { IsOverride: true } m => m.OverriddenMethod,
                 IPropertySymbol { IsOverride: true } p => p.OverriddenProperty,
                 _ => null
             })
        {
            var found = s.GetAttributes().FirstOrDefault(a => a.AttributeClass is { } c && c.Name == name &&
                c.ContainingNamespace?.ToDisplayString() == Namespace);
            if (found != null) return found;
        }
        return null;
    }

    private static object? Named(AttributeData attribute, string name) =>
        attribute.NamedArguments.FirstOrDefault(a => a.Key == name).Value.Value;

    private static bool Callable(Accessibility accessibility) =>
        accessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;

    private static bool Accessible(INamedTypeSymbol type)
    {
        for (var t = type; t != null; t = t.ContainingType)
            if (!Callable(t.DeclaredAccessibility)) return false;
        return true;
    }

    private static bool IsGeneric(INamedTypeSymbol type)
    {
        for (var t = type; t != null; t = t.ContainingType)
            if (t.IsGenericType) return true;
        return false;
    }

    // A Task, ValueTask, Awaitable or anything else with GetAwaiter would be timed only until it returns.
    private static bool IsAwaitable(ITypeSymbol type) =>
        type.GetMembers("GetAwaiter").OfType<IMethodSymbol>().Any(m => m.Parameters.Length == 0 && !m.IsStatic);

    // Roslyn exposes the state-machine attribute instead of IsAsync on an inherited method from another assembly.
    private static bool IsAsync(IMethodSymbol method) => method.IsAsync ||
        method.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.AsyncStateMachineAttribute");

    // Coroutines and Unity's AsyncOperation finish after the call returns, like awaitables.
    private static bool IsCoroutine(ITypeSymbol type) =>
        type.ToDisplayString() is "System.Collections.IEnumerator" or "UnityEngine.AsyncOperation" ||
        type.AllInterfaces.Any(i => i.ToDisplayString() == "System.Collections.IEnumerator") ||
        (type.BaseType is { } b && b.ToDisplayString() == "UnityEngine.AsyncOperation");

    // A LINQ query or iterator returned as an interface runs only when enumerated.
    private static bool IsDeferred(ITypeSymbol type) =>
        type.TypeKind == TypeKind.Interface && type is INamedTypeSymbol named &&
        named.ConstructedFrom.ToDisplayString() is "System.Collections.IEnumerable" or "System.Collections.Generic.IEnumerable<T>" or
            "System.Linq.IOrderedEnumerable<TElement>" or "System.Linq.IGrouping<TKey, TElement>" or "System.Linq.IQueryable" or
            "System.Linq.IQueryable<T>" or "System.Linq.IOrderedQueryable<T>";

    private static readonly char[] Reserved = { ',', '=' };

    private static string Identifier(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, quote: true);

    // A constant converted to the member's type, for example (global::System.UInt32)(17U).
    private static string Cast(ITypeSymbol target, TypedConstant constant)
    {
        string type = target.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (constant.IsNull) return $"({type})null";
        object value = constant.Value!;
        string literal = value switch
        {
            string text => Literal(text),
            char c => SymbolDisplay.FormatLiteral(c, quote: true),
            bool b => b ? "true" : "false",
            float f => float.IsNaN(f) ? "float.NaN" : float.IsPositiveInfinity(f) ? "float.PositiveInfinity" :
                float.IsNegativeInfinity(f) ? "float.NegativeInfinity" : f.ToString("R", CultureInfo.InvariantCulture) + "F",
            double d => double.IsNaN(d) ? "double.NaN" : double.IsPositiveInfinity(d) ? "double.PositiveInfinity" :
                double.IsNegativeInfinity(d) ? "double.NegativeInfinity" : d.ToString("R", CultureInfo.InvariantCulture) + "D",
            long l => l.ToString(CultureInfo.InvariantCulture) + "L",
            ulong u => u.ToString(CultureInfo.InvariantCulture) + "UL",
            uint u => u.ToString(CultureInfo.InvariantCulture) + "U",
            IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()
        };
        // An enum constant arrives as its underlying number. Cast through the enum type it came from.
        if (constant.Type is { TypeKind: TypeKind.Enum } enumType)
            literal = $"({enumType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})({literal})";
        return $"({type})({literal})";
    }
}

internal static class Diagnostics
{
    private const string Category = "UniBench";

    public static readonly DiagnosticDescriptor InvalidClass = new("UB0001", "Unsupported benchmark class",
        "Benchmark class '{0}' must be a non-generic, non-private class with a public or internal parameterless constructor. Abstract classes are skipped and their benchmarks run in derived classes.",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidMethod = new("UB0002", "Unsupported benchmark method",
        "'{0}' must be {1}: a public or internal, non-static, non-generic method without parameters",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor DuplicateBaseline = new("UB0003", "Several baselines",
        "Benchmark class '{0}' marks more than one method as Baseline",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidParams = new("UB0004", "Unsupported [Params] member",
        "[Params] member '{0}' must be a public or internal, writable, non-static field or property with at least one value",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor DuplicateHook = new("UB0005", "Several setup methods",
        "Only one method in '{1}' may be marked [{0}]",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidOperationsFrom = new("UB0007", "Unsupported OperationsPerInvokeFrom",
        "Benchmark '{0}' takes its operations per call from '{1}', which must be an integer [Params] member whose values are all from 1 to int.MaxValue",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidParamsValue = new("UB0008", "Unsupported [Params] value",
        "[Params] member '{0}' {1}. Each value must be distinct and must not contain ',' or '=', because the values form the case ID and parameters.",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor BlankUnit = new("UB0009", "Blank unit",
        "'{0}' sets a blank Unit. Name the unit of work, such as \"element\", or leave Unit unset.",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor Asynchronous = new("UB0006", "Asynchronous benchmark",
        "Benchmark '{0}' must finish synchronously. Use BenchmarkSuite.Operation for asynchronous work and coroutines.",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor Deferred = new("UB0010", "Deferred sequence",
        "Benchmark '{0}' returns {1}, a deferred sequence. A batch would time building the query, not running it. Return a result such as Count(), Sum() or ToArray().",
        Category, DiagnosticSeverity.Error, true);
}
