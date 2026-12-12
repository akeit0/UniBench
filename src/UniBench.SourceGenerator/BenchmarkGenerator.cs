using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace UniBench.SourceGenerator;

// Register explicit suites in players and the Editor, and diagnose unfinished benchmark work.
[Generator(LanguageNames.CSharp)]
public sealed class BenchmarkGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var discardedHooks = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is InvocationExpressionSyntax { ArgumentList.Arguments.Count: 1 } call &&
                CalledName(call) is "Setup" or "SetupEachBatch" or "After" or "ResetEachBatch" or "CleanupEachBatch" or "Teardown",
            static (ctx, ct) => CheckSynchronousHook((InvocationExpressionSyntax)ctx.Node, ctx.SemanticModel, ct))
            .Where(static diagnostic => diagnostic != null);
        context.RegisterSourceOutput(discardedHooks, static (spc, diagnostic) => spc.ReportDiagnostic(diagnostic!));

        var batchCalls = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is InvocationExpressionSyntax call && CalledName(call) is "Measure" or "Add" or "Baseline",
            static (ctx, ct) => CheckBatchCall((InvocationExpressionSyntax)ctx.Node, ctx.SemanticModel, ct))
            .Where(static d => d != null);
        context.RegisterSourceOutput(batchCalls, static (spc, d) => spc.ReportDiagnostic(d!));

        var registrations = context.SyntaxProvider.ForAttributeWithMetadataName("UniBench.BenchmarkRegistrationAttribute",
            static (node, _) => node is MethodDeclarationSyntax,
            static (ctx, _) => (IMethodSymbol)ctx.TargetSymbol);
        var benchmarks = context.SyntaxProvider.ForAttributeWithMetadataName("UniBench.BenchmarkAttribute",
            static (node, _) => node is MethodDeclarationSyntax,
            static (ctx, ct) =>
            {
                var method = (IMethodSymbol)ctx.TargetSymbol;
                var model = ctx.SemanticModel;
                var diagnostic = DeferredResult(method.ReturnType, ctx.TargetNode, model, method.Name)
                    ?? BatchDiagnostic(DiscardedInMethod(method, model.Compilation, ct), method.Name);
                return (method, diagnostic);
            });
        context.RegisterSourceOutput(registrations.Collect().Combine(benchmarks.Collect()), static (spc, input) =>
        {
            var manual = new List<string>();
            foreach (var method in input.Left)
            {
                if (!method.IsStatic || !method.ReturnsVoid || IsAsync(method) || IsConditional(method) || method.IsGenericMethod ||
                    !Accessible(method.ContainingType) || IsGeneric(method.ContainingType) || !Callable(method.DeclaredAccessibility) ||
                    method.Parameters.Length != 1 || method.Parameters[0].RefKind != RefKind.None ||
                    method.Parameters[0].Type.ToDisplayString() != "UniBench.BenchmarkSuite" ||
                    (method.IsPartialDefinition && method.PartialImplementationPart == null))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.InvalidRegistration, method.Locations.FirstOrDefault(), method.Name));
                    continue;
                }
                manual.Add(method.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "." + Identifier(method.Name));
            }
            foreach (var (method, diagnostic) in input.Right)
            {
                if (diagnostic != null)
                {
                    spc.ReportDiagnostic(diagnostic);
                    continue;
                }
                var type = method.ContainingType;
                if (method.IsStatic || method.IsAbstract || method.IsGenericMethod || method.Parameters.Length != 0 ||
                    IsAsync(method) || IsConditional(method) || !Callable(method.DeclaredAccessibility) ||
                    type.TypeKind != TypeKind.Class || type.IsAbstract || IsGeneric(type) || !Accessible(type) ||
                    !type.InstanceConstructors.Any(c => c.Parameters.Length == 0 && Callable(c.DeclaredAccessibility)) ||
                    (method.IsPartialDefinition && method.PartialImplementationPart == null))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(Diagnostics.InvalidBenchmark, method.Locations.FirstOrDefault(), method.Name));
                    continue;
                }
                string id = SymbolDisplay.FormatLiteral(type.ContainingAssembly.Name + "::" + type.ToDisplayString() + "." + method.Name, true);
                string fixture = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                manual.Add($"suite => suite.Case({id}).Setup(() => new {fixture}()).Measure(value => value.{Identifier(method.Name)}())");
            }
            if (manual.Count != 0) spc.AddSource("BenchmarkCatalog.g.cs", Emit(manual));
        });
    }

    private static string? CalledName(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        _ => null
    };

    // An expression lambda can convert to Action even when the invocation in its body returns a task.
    private static Diagnostic? CheckSynchronousHook(InvocationExpressionSyntax call, SemanticModel model,
        CancellationToken ct)
    {
        if (model.GetSymbolInfo(call, ct).Symbol is not IMethodSymbol method) return null;
        var argument = call.ArgumentList.Arguments[0].Expression;
        var owner = method.ContainingType.OriginalDefinition.ToDisplayString();
        bool factory = owner is "UniBench.GroupBuilder" or "UniBench.BenchmarkSuite.CaseBuilder";
        if (factory)
        {
            var fixture = method.TypeArguments.Single();
            if (CanAwait(fixture, model, call.SpanStart))
                return Diagnostic.Create(Diagnostics.DiscardedHook, argument.GetLocation(), method.Name,
                    "Batch fixture setup must finish before returning the fixture.");
        }
        bool batch = factory || owner is "UniBench.GroupBuilder<T>" or "UniBench.BenchmarkSuite.FixtureBuilder<T>";
        if (!batch && owner is not ("UniBench.BenchmarkSuite.FrameCaseBuilder" or "UniBench.BenchmarkSuite.OperationCaseBuilder"))
            return null;

        Diagnostic Use(string suffix, SyntaxNode node) => Diagnostic.Create(Diagnostics.DiscardedHook,
            node.GetLocation(), method.Name, batch ? "Finish the batch fixture callback before returning." :
            $"Use '{method.Name}{suffix}' to wait for this callback to finish.");
        var invocation = model.GetOperation(call, ct) as IInvocationOperation;
        var callback = Callback(invocation?.Arguments[0].Value);
        if (callback is IAnonymousFunctionOperation lambda && lambda.Symbol.IsAsync ||
            callback is IMethodReferenceOperation reference && IsAsync(reference.Method))
            return Use("Async", argument);
        var discarded = DiscardedCallback(callback, model, ct, returnsFixture: factory);
        if (discarded is { Suffix: "Job" } job)
            return Diagnostic.Create(Diagnostics.UnfinishedJob, job.Node.GetLocation(), method.Name);
        return discarded.HasValue ? Use(discarded.Value.Suffix, discarded.Value.Node) : null;
    }

    private static (string Suffix, SyntaxNode Node)? DiscardedWork(CSharpSyntaxNode body, SemanticModel model, CancellationToken ct)
    {
        // Explicit discards and work inside nested functions belong to the caller.
        var expressions = body is ExpressionSyntax value ? new[] { value } :
            body.DescendantNodes(n => n is not AnonymousFunctionExpressionSyntax and not LocalFunctionStatementSyntax)
                .OfType<ExpressionStatementSyntax>().Select(s => s.Expression);
        foreach (var expression in expressions)
        {
            if (expression is not (InvocationExpressionSyntax or ConditionalAccessExpressionSyntax or BaseObjectCreationExpressionSyntax))
                continue;
            var type = model.GetTypeInfo(expression, ct).Type;
            if (type == null) continue;
            if (type.SpecialType == SpecialType.System_Void)
            {
                IOperation? operation = model.GetOperation(expression, ct);
                while (operation is IConditionalAccessOperation conditional) operation = conditional.WhenNotNull;
                if (operation is IInvocationOperation call && IsAsync(call.TargetMethod)) return ("Async", expression);
                continue;
            }
            if (IsJobHandle(type)) return ("Job", expression);
            // Bind await at the actual call site to include extension GetAwaiter methods in scope.
            var awaited = model.GetSpeculativeTypeInfo(expression.SpanStart, SyntaxFactory.AwaitExpression(expression),
                SpeculativeBindingOption.BindAsExpression).Type;
            if (awaited != null && awaited.TypeKind != TypeKind.Error) return ("Async", expression);
            if (type.ToDisplayString() == "System.Collections.IEnumerator" ||
                type.AllInterfaces.Any(i => i.ToDisplayString() == "System.Collections.IEnumerator"))
                return ("Coroutine", expression);
        }
        return null;
    }

    private static Diagnostic? CheckBatchCall(InvocationExpressionSyntax call, SemanticModel model, CancellationToken ct)
    {
        if (model.GetSymbolInfo(call, ct).Symbol is not IMethodSymbol method ||
            method.DeclaredAccessibility != Accessibility.Public || method.ContainingType.OriginalDefinition.ToDisplayString() is not
            ("UniBench.GroupBuilder" or "UniBench.GroupBuilder<T>" or "UniBench.BenchmarkSuite.CaseBuilder" or "UniBench.BenchmarkSuite.FixtureBuilder<T>"))
            return null;
        if (method.TypeArguments.Length == 1 && DeferredResult(method.TypeArguments[0], call, model, method.Name) is { } deferred)
            return deferred;
        var invocation = model.GetOperation(call, ct) as IInvocationOperation;
        var work = invocation?.Arguments.FirstOrDefault(a => a.Parameter?.Name == "work")?.Value;
        return BatchDiagnostic(DiscardedCallback(Callback(work), model, ct), method.Name);
    }

    private static Diagnostic? DeferredResult(ITypeSymbol type, SyntaxNode node, SemanticModel model, string name)
    {
        if (IsJobHandle(type)) return Diagnostic.Create(Diagnostics.UnfinishedJob, node.GetLocation(), name);
        return CanAwait(type, model, node.SpanStart) ? Diagnostic.Create(Diagnostics.Asynchronous, node.GetLocation(), name) : null;
    }

    private static Diagnostic? BatchDiagnostic((string Suffix, SyntaxNode Node)? discarded, string name) =>
        discarded is { } work ? Diagnostic.Create(work.Suffix == "Job" ? Diagnostics.UnfinishedJob : Diagnostics.Asynchronous,
            work.Node.GetLocation(), name) : null;

    private static IOperation? Callback(IOperation? value)
    {
        while (value is IConversionOperation conversion) value = conversion.Operand;
        return value is IDelegateCreationOperation creation ? creation.Target : value;
    }

    private static (string Suffix, SyntaxNode Node)? DiscardedCallback(IOperation? callback, SemanticModel model,
        CancellationToken ct, bool returnsFixture = false) => callback switch
    {
        IAnonymousFunctionOperation { Syntax: AnonymousFunctionExpressionSyntax lambda }
            when !returnsFixture || lambda.Body is not ExpressionSyntax => DiscardedWork(lambda.Body, model, ct),
        IMethodReferenceOperation reference => DiscardedInMethod(reference.Method, model.Compilation, ct),
        _ => null
    };

    private static (string Suffix, SyntaxNode Node)? DiscardedInMethod(IMethodSymbol method, Compilation compilation, CancellationToken ct)
    {
        var source = (method.PartialImplementationPart ?? method).DeclaringSyntaxReferences.FirstOrDefault(r => compilation.ContainsSyntaxTree(r.SyntaxTree));
        CSharpSyntaxNode? body = source?.GetSyntax(ct) switch
        {
            MethodDeclarationSyntax m => (CSharpSyntaxNode?)m.Body ?? m.ExpressionBody?.Expression,
            LocalFunctionStatementSyntax f => (CSharpSyntaxNode?)f.Body ?? f.ExpressionBody?.Expression,
            _ => null
        };
        return body == null || (body is ExpressionSyntax && !method.ReturnsVoid) ? null : DiscardedWork(body, compilation.GetSemanticModel(body.SyntaxTree), ct);
    }

    private static bool CanAwait(ITypeSymbol type, SemanticModel model, int position)
    {
        if (type.SpecialType == SpecialType.System_Void || type.TypeKind == TypeKind.Dynamic || type.IsAnonymousType) return false;
        var value = SyntaxFactory.DefaultExpression(SyntaxFactory.ParseTypeName(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
        var awaited = model.GetSpeculativeTypeInfo(position, SyntaxFactory.AwaitExpression(value), SpeculativeBindingOption.BindAsExpression).Type;
        return awaited != null && awaited.TypeKind != TypeKind.Error;
    }

    private static string Emit(List<string> manual)
    {
        string subscriptions = string.Join("\n", manual.OrderBy(name => name, StringComparer.Ordinal)
            .Select(handler => $"            global::UniBench.BenchmarkSuite.Configure += {handler};"));
        return $$"""
            // <auto-generated/>
            #if UNIBENCH
            namespace UniBench.Generated
            {
                internal static class BenchmarkCatalog
                {
            #if UNITY_EDITOR
                    [global::UnityEditor.InitializeOnLoadMethod]
            #else
                    [global::UnityEngine.RuntimeInitializeOnLoadMethod(global::UnityEngine.RuntimeInitializeLoadType.BeforeSceneLoad)]
            #endif
                    private static void Subscribe()
                    {
            #if !UNITY_EDITOR
                        if (!global::UniBench.BenchmarkSuite.IsRequested) return;
            #endif
            {{subscriptions}}
                    }
                }
            }
            #endif
            """;
    }

    private static bool IsConditional(IMethodSymbol method)
    {
        for (var m = method; m != null; m = m.OverriddenMethod)
            if (m.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Diagnostics.ConditionalAttribute")) return true;
        return false;
    }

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

    private static bool IsJobHandle(ITypeSymbol type) => type.ToDisplayString() == "Unity.Jobs.JobHandle";

    // Roslyn exposes the state-machine attribute instead of IsAsync on an inherited method from another assembly.
    private static bool IsAsync(IMethodSymbol method) => method.IsAsync ||
        method.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.AsyncStateMachineAttribute");

    private static string Identifier(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
}

internal static class Diagnostics
{
    private const string Category = "UniBench";

    public static readonly DiagnosticDescriptor InvalidBenchmark = new("UB0002", "Invalid benchmark method",
        "Benchmark '{0}' needs an accessible synchronous parameterless instance method and parameterless constructor. Use explicit registration for fixtures and inputs.",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidRegistration = new("UB0015", "Invalid benchmark registration",
        "Registration '{0}' must be an accessible, synchronous, non-generic static void method taking a BenchmarkSuite",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor DiscardedHook = new("UB0014", "Asynchronous work in a synchronous hook",
        "'{0}' runs synchronously. {1}",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnfinishedJob = new("UB0016", "Job handle returned from a batch",
        "'{0}' leaves a JobHandle unfinished. Call Complete() to include execution, or retain the handle for cleanup when measuring scheduling.",
        Category, DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor Asynchronous = new("UB0006", "Asynchronous benchmark",
        "Benchmark '{0}' must finish synchronously. Use BenchmarkSuite.Operation to time completion, or explicitly discard the return value to time submission.",
        Category, DiagnosticSeverity.Error, true);
}
