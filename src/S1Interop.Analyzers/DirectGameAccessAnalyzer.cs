using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace S1Interop.Analyzers;

/// <summary>
/// Warns when a mod uses a library member marked <c>[DirectGameAccess]</c> in a build that the S1Interop source
/// compiler does not drive, because that build only works on the runtime it was compiled for. Mods that build once
/// per runtime and handle the difference themselves are expected to suppress the warning.
/// </summary>
/// <remarks>
/// A library opts in by declaring an attribute class named <c>DirectGameAccessAttribute</c> in any namespace and
/// applying it to the methods whose signatures name a game type.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DirectGameAccessAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// The diagnostic ID reported for direct game access outside a source compiler build.
    /// </summary>
    public const string DiagnosticId = "S1IC050";

    private const string MarkerAttributeName = "DirectGameAccessAttribute";
    private const string CompilerProperty = "build_property.S1InteropCompilerRuntime";

    private static readonly DiagnosticDescriptor Rule = new DiagnosticDescriptor(
        DiagnosticId,
        "Direct game access needs a build per runtime",
        "'{0}' uses a game type that is a different type on Mono and IL2CPP. If you already build this mod once per runtime and handle the difference yourself, nothing is wrong: suppress S1IC050. To build both runtimes from one source instead, use the S1Interop source compiler.",
        "Compatibility",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: "https://ifbars.github.io/S1Interop/articles/diagnostics.html#s1ic050---direct-game-access-outside-a-compiler-build");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            // The compiler build files set this property; such a build produces both runtimes from one source.
            if (start.Options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue(CompilerProperty, out string? runtime)
                && !string.IsNullOrWhiteSpace(runtime))
                return;

            IAssemblySymbol analyzed = start.Compilation.Assembly;
            start.RegisterOperationAction(
                operation => Report(operation, ((IInvocationOperation)operation.Operation).TargetMethod, analyzed),
                OperationKind.Invocation);
            start.RegisterOperationAction(
                operation => Report(operation, ((IMethodReferenceOperation)operation.Operation).Method, analyzed),
                OperationKind.MethodReference);
        });
    }

    private static void Report(OperationAnalysisContext context, IMethodSymbol method, IAssemblySymbol analyzed)
    {
        IMethodSymbol definition = method.OriginalDefinition;

        // A library builds once per runtime on purpose, so its own uses of its marked members are not a mistake.
        if (SymbolEqualityComparer.Default.Equals(definition.ContainingAssembly, analyzed))
            return;

        foreach (AttributeData attribute in definition.GetAttributes())
        {
            if (attribute.AttributeClass?.Name != MarkerAttributeName)
                continue;

            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                context.Operation.Syntax.GetLocation(),
                method.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)));
            return;
        }
    }
}
