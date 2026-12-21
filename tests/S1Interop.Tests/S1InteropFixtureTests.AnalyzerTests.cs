using Microsoft.CodeAnalysis.Diagnostics;
using S1Interop.Analyzers;

internal sealed partial class S1InteropFixtureTests
{
    private const string DirectGameAccessLibrary = """
        namespace Library.GameAccess
        {
            [System.AttributeUsage(System.AttributeTargets.Method)]
            public sealed class DirectGameAccessAttribute : System.Attribute { }
        }

        namespace Library.Entities
        {
            public class NPC
            {
                public string ID => "";

                [Library.GameAccess.DirectGameAccess]
                public object ToS1() => this;

                [Library.GameAccess.DirectGameAccess]
                public static NPC FromS1(object npc) => new NPC();

                public object Own() => ToS1();
            }
        }
        """;

    private const string DirectGameAccessConsumer = """
        using Library.Entities;

        public static class Use
        {
            public static object Direct(NPC npc) => npc.ToS1();
            public static System.Func<object, NPC> Group() => NPC.FromS1;
            public static string Wrapped(NPC npc) => npc.ID;
        }
        """;

    private void DirectGameAccessAnalyzerReportsOnlyOutsideCompilerBuilds()
    {
        ImmutableArray<Diagnostic> ordinary = AnalyzeDirectGameAccess(DirectGameAccessConsumer, compilerRuntime: null);
        Assert(
            ordinary.Length == 2 && ordinary.All(diagnostic => diagnostic.Id == DirectGameAccessAnalyzer.DiagnosticId),
            $"An ordinary build should report {DirectGameAccessAnalyzer.DiagnosticId} for the call and the method group, found: {string.Join("; ", ordinary)}");
        Assert(
            ordinary.Any(diagnostic => diagnostic.GetMessage().Contains("NPC.ToS1()", StringComparison.Ordinal)) &&
            ordinary.Any(diagnostic => diagnostic.GetMessage().Contains("NPC.FromS1(", StringComparison.Ordinal)),
            "The direct game access warning should name the member used.");
        Assert(
            ordinary.All(diagnostic => diagnostic.Severity == RoslynDiagnosticSeverity.Warning),
            "Direct game access outside a compiler build should be a warning.");

        Assert(
            AnalyzeDirectGameAccess(DirectGameAccessConsumer, compilerRuntime: "Il2Cpp").IsEmpty,
            "A source compiler build should not report direct game access.");
        Assert(
            AnalyzeDirectGameAccess(DirectGameAccessConsumer, compilerRuntime: " ").Length == 2,
            "A blank compiler runtime property is not a source compiler build.");
        Assert(
            AnalyzeDirectGameAccess(consumer: null, compilerRuntime: null).IsEmpty,
            "The library that declares a marked member should not be warned about its own uses.");
    }

    private static ImmutableArray<Diagnostic> AnalyzeDirectGameAccess(string? consumer, string? compilerRuntime)
    {
        string frameworkDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        MetadataReference[] platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => path.StartsWith(frameworkDirectory, StringComparison.OrdinalIgnoreCase))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToArray();
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        CSharpCompilation library = CSharpCompilation.Create(
            "Library", new[] { CSharpSyntaxTree.ParseText(DirectGameAccessLibrary) }, platform, options);

        Compilation analyzed = library;
        if (consumer is not null)
        {
            using var image = new MemoryStream();
            Assert(library.Emit(image).Success, "The direct game access fixture library should compile.");
            analyzed = CSharpCompilation.Create(
                "Mod", new[] { CSharpSyntaxTree.ParseText(consumer) },
                platform.Append(MetadataReference.CreateFromImage(image.ToArray())), options);
        }

        Assert(
            analyzed.GetDiagnostics().All(diagnostic => diagnostic.Severity != RoslynDiagnosticSeverity.Error),
            "The direct game access fixture should compile.");

        var analyzerOptions = new AnalyzerOptions(
            ImmutableArray<AdditionalText>.Empty, new CompilerRuntimeOptions(compilerRuntime));
        return analyzed
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new DirectGameAccessAnalyzer()), analyzerOptions)
            .GetAnalyzerDiagnosticsAsync()
            .GetAwaiter()
            .GetResult();
    }

    private sealed class CompilerRuntimeOptions : AnalyzerConfigOptionsProvider
    {
        private readonly Values global;

        public CompilerRuntimeOptions(string? compilerRuntime) => global = new Values(compilerRuntime);

        public override AnalyzerConfigOptions GlobalOptions => global;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => global;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => global;

        private sealed class Values : AnalyzerConfigOptions
        {
            private readonly string? compilerRuntime;

            public Values(string? compilerRuntime) => this.compilerRuntime = compilerRuntime;

            public override bool TryGetValue(string key, out string value)
            {
                value = compilerRuntime ?? string.Empty;
                return key == "build_property.S1InteropCompilerRuntime" && compilerRuntime is not null;
            }
        }
    }
}
