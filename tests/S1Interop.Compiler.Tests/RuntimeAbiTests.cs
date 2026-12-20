using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace S1Interop.Compiler.Tests;

/// <summary>
/// Gates the shared runtime's public surface against the ABI version and checks the mod/runtime handshake.
/// </summary>
/// <remarks>
/// The portable contract assemblies cannot compile the full-feature runtime (they lack HarmonyLib, the native class
/// accessor, Il2CppSystem.StringComparer and Il2CppSystem.IDisposable), so the surface is read from the support
/// syntax trees with every feature forced on. That is deterministic and needs no install.
/// </remarks>
internal static class RuntimeAbiTests
{
    private static readonly (int Major, int Minor) Current = (S1InteropRuntimeAbi.Major, S1InteropRuntimeAbi.Minor);
    private static string BaselineDirectory => Path.Combine(AppContext.BaseDirectory, "RuntimeAbi");

    public static string[] CurrentSurface() => RuntimeAbiSurface.Describe(
            RuntimeSupportBuilder.CreateSupportTrees(RuntimeFeatures.All, default)
                .Append(RuntimeSupportBuilder.CreateContractTree(Current, default)))
        .Select(entry => entry.Text).Distinct().Order(StringComparer.Ordinal).ToArray();

    public static void SurfaceMatchesBaseline()
    {
        var baselines = Directory.GetFiles(BaselineDirectory, "*.txt")
            .Select(path => (Version: ParseVersion(Path.GetFileNameWithoutExtension(path)), Path: path))
            .OrderBy(item => item.Version.Major).ThenBy(item => item.Version.Minor).ToArray();
        string currentName = $"{Current.Major}.{Current.Minor}";
        Require(baselines.Any(item => item.Version == Current),
            $"No runtime ABI baseline RuntimeAbi/{currentName}.txt. Record one with: dotnet run --project " +
            "tests/S1Interop.Compiler.Tests -- --runtime-abi-surface > tests/S1Interop.Compiler.Tests/RuntimeAbi/" + currentName + ".txt");
        var ahead = baselines.Where(item => item.Version.Major > Current.Major ||
            item.Version.Major == Current.Major && item.Version.Minor > Current.Minor).ToArray();
        Require(ahead.Length == 0, $"Runtime ABI baseline {Path.GetFileName(ahead.FirstOrDefault().Path)} is newer than " +
            $"S1InteropRuntimeAbi {currentName}; bump the version in S1InteropRuntimeAbi.cs.");

        // Within one major, minors are consecutive and each baseline keeps every line of the previous one.
        foreach (var major in baselines.GroupBy(item => item.Version.Major))
        {
            var ordered = major.ToArray();
            Require(ordered.Select((item, index) => item.Version.Minor == index).All(value => value),
                $"Runtime ABI baselines for major {major.Key} must be consecutive minors starting at 0.");
            for (int index = 1; index < ordered.Length; index++)
            {
                var missing = ReadBaseline(ordered[index - 1].Path).Except(ReadBaseline(ordered[index].Path)).ToArray();
                Require(missing.Length == 0, $"Runtime ABI baseline {Path.GetFileName(ordered[index].Path)} drops public surface " +
                    $"recorded in {Path.GetFileName(ordered[index - 1].Path)}; a minor version can only add surface:{Format(missing)}");
            }
        }

        var baseline = ReadBaseline(baselines.Single(item => item.Version == Current).Path);
        var surface = CurrentSurface();
        var removed = baseline.Except(surface).ToArray();
        Require(removed.Length == 0, $"The runtime's public surface removed or changed members recorded in RuntimeAbi/{currentName}.txt. " +
            $"That needs a major ABI bump ({Current.Major + 1}.0) and a new baseline; baselines are append-only:{Format(removed)}");
        var added = surface.Except(baseline).ToArray();
        Require(added.Length == 0, $"The runtime's public surface grew beyond RuntimeAbi/{currentName}.txt. Bump " +
            $"S1InteropRuntimeAbi.Minor to {Current.Minor + 1} and record RuntimeAbi/{Current.Major}.{Current.Minor + 1}.txt " +
            $"(unreleased current baselines may instead be extended):{Format(added)}");
    }

    public static void SurfaceCoversCompiledRuntime()
    {
        // Validates the syntax reader against real metadata: everything public in a compiled runtime is described.
        var runtime = new InteropCompiler().BuildRuntime(CompilationSupport.PlatformReferences.Add(Contracts.NativeReference));
        Require(runtime.Success, string.Join(Environment.NewLine, runtime.Diagnostics));
        var described = RuntimeAbiSurface.Describe(
                RuntimeSupportBuilder.CreateSupportTrees(RuntimeFeatures.All, default)
                    .Append(RuntimeSupportBuilder.CreateContractTree(Current, default)))
            .Select(entry => entry.Container + "::" + entry.Name).ToHashSet(StringComparer.Ordinal);
        var compilation = CSharpCompilation.Create("Inspect", references:
            CompilationSupport.PlatformReferences.Add(Contracts.NativeReference).Add(MetadataReference.CreateFromImage(runtime.Image)));
        var assembly = compilation.References.Select(compilation.GetAssemblyOrModuleSymbol).OfType<IAssemblySymbol>()
            .Single(symbol => symbol.Name == RuntimeSupportBuilder.AssemblyName);
        var missing = new List<string>();
        foreach (var type in VisibleTypes(assembly.GlobalNamespace))
        {
            string name = MetadataName(type);
            if (!described.Contains(Container(type) + "::" + type.MetadataName)) missing.Add("type " + name);
            if (type.TypeKind == TypeKind.Delegate) continue;
            foreach (var member in type.GetMembers().Where(IsVisible))
            {
                string? memberName = member switch
                {
                    IMethodSymbol { MethodKind: MethodKind.Constructor, IsImplicitlyDeclared: true, ContainingType.IsValueType: true } => null,
                    IMethodSymbol { MethodKind: MethodKind.Constructor } => ".ctor",
                    IMethodSymbol { MethodKind: MethodKind.Ordinary } method => method.Name,
                    IPropertySymbol { IsIndexer: false } property => property.Name,
                    IFieldSymbol { IsImplicitlyDeclared: false } field => field.Name,
                    IEventSymbol @event => @event.Name,
                    _ => null
                };
                if (memberName is not null && !described.Contains(name + "::" + memberName))
                    missing.Add(name + "::" + memberName);
            }
        }
        Require(missing.Count == 0, "The runtime ABI surface reader missed compiled public members:" + Format(missing));
    }

    public static void RuntimeMetadata()
    {
        var references = CompilationSupport.PlatformReferences.Add(Contracts.NativeReference);
        var first = new InteropCompiler().BuildRuntime(references);
        var second = new InteropCompiler().BuildRuntime(references);
        Require(first.Success, string.Join(Environment.NewLine, first.Diagnostics));
        Require(first.Image.SequenceEqual(second.Image), "BuildRuntime is not deterministic.");
        var author = CompilationSupport.Create("Probe", "public static class Probe { public static int Run() => 1; }",
            CompilationSupport.PlatformReferences.Add(Contracts.MonoReference));
        var lowered = new InteropCompiler().Lower(author, references);
        Require(lowered.Success && lowered.RuntimeAssembly.SequenceEqual(first.Image),
            "BuildRuntime and Lower produced different runtime images for the same target references.");
        var withRuntime = new InteropCompiler().BuildRuntime(references.Add(MetadataReference.CreateFromImage(first.Image)));
        Require(withRuntime.Image.SequenceEqual(first.Image), "An existing runtime in the reference list changed the build.");

        var context = new AssemblyLoadContext("RuntimeAbiMetadata", isCollectible: true);
        try
        {
            context.LoadFromStream(new MemoryStream(Contracts.NativeBytes));
            var assembly = context.LoadFromStream(new MemoryStream(first.Image.ToArray()));
            Require(assembly.GetName().Version == new Version(Current.Major, 0, 0, 0),
                $"Runtime assembly version {assembly.GetName().Version} must carry only the ABI major.");
            var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(item => item.Key, item => item.Value);
            Require(metadata.GetValueOrDefault("S1Interop.RuntimeAbiVersion") == S1InteropRuntimeAbi.Version, "ABI version metadata is missing.");
            Require(metadata.GetValueOrDefault("S1Interop.RuntimeBuildSignature") == first.BuildSignature, "Build signature metadata is missing.");
            Require(metadata.GetValueOrDefault("S1Interop.BuiltAgainst.Il2CppInterop") == "NativeContract, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null",
                "Built-against loader identity metadata is missing.");
            Require(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion == S1InteropRuntimeAbi.Version,
                "Informational version must be the ABI version.");
        }
        finally { context.Unload(); }
    }

    public static void GuardSemantics()
    {
        // A runtime one minor ahead of the compiler serves mods for this and the previous minor.
        var runtime = BuildRuntime(CompilationSupport.PlatformReferences.Add(Contracts.NativeReference), (Current.Major, Current.Minor + 1));
        var context = new AssemblyLoadContext("RuntimeAbiGuard", isCollectible: true);
        try
        {
            context.LoadFromStream(new MemoryStream(Contracts.NativeBytes));
            var contract = context.LoadFromStream(new MemoryStream(runtime.ToArray()))
                .GetType("S1Interop.Compiler.Generated.S1InteropRuntimeContract")!;
            var validate = contract.GetMethod("Validate", [typeof(int), typeof(int), typeof(string)])!;
            var legacy = contract.GetMethod("Validate", [typeof(string), typeof(string)])!;
            Require((int)contract.GetProperty("AbiMajor")!.GetValue(null)! == Current.Major &&
                (int)contract.GetProperty("AbiMinor")!.GetValue(null)! == Current.Minor + 1, "Runtime ABI properties are wrong.");
            string loaded = $"{Current.Major}.{Current.Minor + 1}";

            validate.Invoke(null, [Current.Major, Current.Minor + 1, "Equal"]);
            validate.Invoke(null, [Current.Major, Current.Minor, "Older"]);
            ExpectFailure(() => validate.Invoke(null, [Current.Major, Current.Minor + 2, "Newer"]),
                $"S1Interop runtime ABI mismatch for Newer: the mod requires runtime ABI {Current.Major}.{Current.Minor + 2}, but the loaded S1Interop.Runtime provides {loaded}.",
                "Update S1Interop.Runtime.dll");
            ExpectFailure(() => validate.Invoke(null, [Current.Major + 1, 0, "NextMajor"]),
                "S1Interop runtime ABI mismatch for NextMajor:", $"provides runtime ABI {Current.Major + 1}.x.");
            ExpectFailure(() => validate.Invoke(null, [Current.Major - 1, 0, "PreviousMajor"]),
                "S1Interop runtime ABI mismatch for PreviousMajor:", "Rebuild PreviousMajor with an S1Interop compiler");
            ExpectFailure(() => legacy.Invoke(null, ["0123ABCD", "Legacy"]),
                "S1Interop runtime ABI mismatch for Legacy: the mod was built by an S1Interop compiler that predates runtime ABI versioning",
                "Rebuild Legacy with a current S1Interop compiler.");
        }
        finally { context.Unload(); }
    }

    public static void ModGuardEmitsCurrentAbi()
    {
        var author = CompilationSupport.Create("Probe", "public static class Probe { public static int Run() => 1; }",
            CompilationSupport.PlatformReferences.Add(Contracts.MonoReference));
        var lowered = new InteropCompiler().Lower(author, CompilationSupport.PlatformReferences.Add(Contracts.NativeReference));
        Require(lowered.Success, string.Join(Environment.NewLine, lowered.Diagnostics));
        string expected = $"S1InteropRuntimeContract.Validate({Current.Major}, {Current.Minor}, \"Probe\");";
        Require(lowered.Compilation.SyntaxTrees.Any(tree => tree.ToString().Contains(expected, StringComparison.Ordinal)),
            "The lowered mod does not validate the current runtime ABI version.");
    }

    internal static ImmutableArray<byte> BuildRuntime(IEnumerable<MetadataReference> references, (int Major, int Minor) abi)
    {
        var target = CSharpCompilation.Create("Target", references: references);
        var built = RuntimeSupportBuilder.Build(target, new MetadataSymbolMap(CSharpCompilation.Create(null), target), abi, default);
        Require(!built.Image.IsEmpty, string.Join(Environment.NewLine, built.Diagnostics));
        return built.Image;
    }

    private static void ExpectFailure(Action action, string prefix, string fragment)
    {
        try { action(); }
        catch (TargetInvocationException exception) when (exception.InnerException is InvalidOperationException failure)
        {
            Require(failure.Message.StartsWith(prefix, StringComparison.Ordinal) && failure.Message.Contains(fragment, StringComparison.Ordinal),
                $"Unexpected guard message: {failure.Message}");
            return;
        }
        throw new InvalidOperationException($"The guard accepted an incompatible mod ({prefix}).");
    }

    private static (int Major, int Minor) ParseVersion(string name)
    {
        string[] parts = name.Split('.');
        Require(parts.Length == 2 && int.TryParse(parts[0], out _) && int.TryParse(parts[1], out _),
            $"Runtime ABI baseline '{name}.txt' must be named <major>.<minor>.txt.");
        return (int.Parse(parts[0]), int.Parse(parts[1]));
    }

    private static string[] ReadBaseline(string path) => File.ReadAllLines(path)
        .Where(line => line.Length != 0 && !line.StartsWith('#')).ToArray();

    private static string Format(IEnumerable<string> lines) =>
        string.Concat(lines.Take(40).Select(line => Environment.NewLine + "  " + line));

    private static IEnumerable<INamedTypeSymbol> VisibleTypes(INamespaceSymbol ns) =>
        ns.GetNamespaceMembers().SelectMany(VisibleTypes)
            .Concat(ns.GetTypeMembers().Where(type => type.DeclaredAccessibility == Accessibility.Public).SelectMany(Nested));

    private static IEnumerable<INamedTypeSymbol> Nested(INamedTypeSymbol type) =>
        new[] { type }.Concat(type.GetTypeMembers().Where(IsVisible).SelectMany(Nested));

    private static bool IsVisible(ISymbol symbol) => symbol.DeclaredAccessibility is Accessibility.Public or
        Accessibility.Protected or Accessibility.ProtectedOrInternal && !(symbol.ContainingType is { IsSealed: true } &&
        symbol.DeclaredAccessibility != Accessibility.Public);

    private static string Container(INamedTypeSymbol type) => type.ContainingType is { } owner
        ? MetadataName(owner) : type.ContainingNamespace.ToDisplayString();

    private static string MetadataName(INamedTypeSymbol type) => Container(type) + "." + type.MetadataName;

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

/// <summary>
/// Describes the public surface of C# declarations as one normalized line per type or member. Bodies, attributes,
/// initializers and non-ABI modifiers are dropped; parameter defaults, constant values and enum values are kept
/// because callers compile them in.
/// </summary>
internal static class RuntimeAbiSurface
{
    public sealed record Entry(string Container, string Name, string Text);

    private sealed record Owner(string Name, bool IsInterface, bool IsSealed);

    private static readonly HashSet<string> IgnoredModifiers = new(StringComparer.Ordinal) { "async", "extern", "new", "partial", "unsafe" };

    public static IReadOnlyList<Entry> Describe(IEnumerable<SyntaxTree> trees)
    {
        var entries = new List<Entry>();
        foreach (var tree in trees)
            Visit(((CompilationUnitSyntax)tree.GetRoot()).Members, string.Empty, null, entries);
        return entries;
    }

    private static void Visit(SyntaxList<MemberDeclarationSyntax> members, string ns, Owner? owner, List<Entry> entries)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case BaseNamespaceDeclarationSyntax nested:
                    Visit(nested.Members, ns.Length == 0 ? nested.Name.ToString() : ns + "." + nested.Name, null, entries);
                    break;
                case BaseTypeDeclarationSyntax type when IsVisible(type.Modifiers, owner):
                {
                    string container = owner?.Name ?? ns;
                    string metadataName = type.Identifier.Text + (type is TypeDeclarationSyntax { TypeParameterList: { } parameters }
                        ? "`" + parameters.Parameters.Count : string.Empty);
                    string name = container + "." + metadataName;
                    entries.Add(new Entry(container, metadataName, "type " + name + ": " + Render(type, header: true)));
                    if (type is TypeDeclarationSyntax declaration)
                    {
                        var self = new Owner(name, declaration is InterfaceDeclarationSyntax,
                            declaration is StructDeclarationSyntax || HasModifier(declaration.Modifiers, "sealed") ||
                            HasModifier(declaration.Modifiers, "static"));
                        Visit(declaration.Members, ns, self, entries);
                        AddImplicitConstructor(declaration, name, entries);
                    }
                    else if (type is EnumDeclarationSyntax enumeration)
                    {
                        foreach (var value in enumeration.Members)
                            entries.Add(new Entry(name, value.Identifier.Text, "member " + name + ": " + Render(value, header: false)));
                    }
                    break;
                }
                case DelegateDeclarationSyntax @delegate when IsVisible(@delegate.Modifiers, owner):
                {
                    string container = owner?.Name ?? ns;
                    string metadataName = @delegate.Identifier.Text + (@delegate.TypeParameterList is { } parameters
                        ? "`" + parameters.Parameters.Count : string.Empty);
                    entries.Add(new Entry(container, metadataName, "type " + container + "." + metadataName + ": " + Render(@delegate, header: false)));
                    break;
                }
                case BaseNamespaceDeclarationSyntax or BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                    break;
                default:
                    if (owner is not null && IsVisible(member.Modifiers, owner) && !IsExplicitImplementation(member))
                    {
                        string text = "member " + owner.Name + ": " + Render(member, header: false);
                        foreach (string name in Names(member))
                            entries.Add(new Entry(owner.Name, name, text));
                    }
                    break;
            }
        }
    }

    // A class without instance constructors gets a public (protected when abstract) parameterless one from the compiler.
    private static void AddImplicitConstructor(TypeDeclarationSyntax type, string name, List<Entry> entries)
    {
        if (type is not ClassDeclarationSyntax || HasModifier(type.Modifiers, "static") ||
            type.Members.OfType<ConstructorDeclarationSyntax>().Any(constructor => !HasModifier(constructor.Modifiers, "static")))
            return;
        string access = HasModifier(type.Modifiers, "abstract") ? "protected" : "public";
        entries.Add(new Entry(name, ".ctor", $"member {name}: {access} {type.Identifier.Text}() (implicit)"));
    }

    private static IEnumerable<string> Names(MemberDeclarationSyntax member) => member switch
    {
        ConstructorDeclarationSyntax => [".ctor"],
        MethodDeclarationSyntax method => [method.Identifier.Text],
        PropertyDeclarationSyntax property => [property.Identifier.Text],
        EventDeclarationSyntax @event => [@event.Identifier.Text],
        BaseFieldDeclarationSyntax field => field.Declaration.Variables.Select(variable => variable.Identifier.Text),
        IndexerDeclarationSyntax => ["this[]"],
        OperatorDeclarationSyntax @operator => ["operator " + @operator.OperatorToken.Text],
        ConversionOperatorDeclarationSyntax conversion => ["operator " + conversion.ImplicitOrExplicitKeyword.Text],
        _ => [member.Kind().ToString()]
    };

    private static bool IsExplicitImplementation(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax method => method.ExplicitInterfaceSpecifier is not null,
        BasePropertyDeclarationSyntax property => property.ExplicitInterfaceSpecifier is not null,
        _ => false
    };

    private static bool IsVisible(SyntaxTokenList modifiers, Owner? owner)
    {
        if (owner is null) return HasModifier(modifiers, "public");
        if (owner.IsInterface) return !HasModifier(modifiers, "private");
        if (HasModifier(modifiers, "public")) return true;
        return HasModifier(modifiers, "protected") && !HasModifier(modifiers, "private") && !owner.IsSealed;
    }

    private static bool HasModifier(SyntaxTokenList modifiers, string text) => modifiers.Any(token => token.Text == text);

    private static string Render(MemberDeclarationSyntax root, bool header)
    {
        var modifiers = root.Modifiers;
        var tokens = root.DescendantTokens(node => node == root || !Skip(node, header))
            .Where(token => !modifiers.Contains(token) &&
                !(token.Parent == root && token.Kind() is SyntaxKind.OpenBraceToken or SyntaxKind.CloseBraceToken or SyntaxKind.SemicolonToken) &&
                // `get;`, `get => x;` and `get { }` are the same accessor.
                !(token.Parent is AccessorDeclarationSyntax && token.IsKind(SyntaxKind.SemicolonToken)))
            .Select(token => token.Text);
        var kept = modifiers.Select(token => token.Text).Where(text => !IgnoredModifiers.Contains(text)).Order(StringComparer.Ordinal);
        // An expression-bodied property or indexer is a getter-only one.
        var getter = root is BasePropertyDeclarationSyntax { AccessorList: null } ? new[] { "{", "get", "}" } : [];
        return Normalize(string.Join(" ", kept.Concat(tokens).Concat(getter)));
    }

    private static bool Skip(SyntaxNode node, bool header) => node switch
    {
        MemberDeclarationSyntax when header => true,
        AttributeListSyntax or BlockSyntax or ArrowExpressionClauseSyntax or ConstructorInitializerSyntax => true,
        EqualsValueClauseSyntax value => !(value.Parent is ParameterSyntax or EnumMemberDeclarationSyntax ||
            value.Parent?.Parent?.Parent is FieldDeclarationSyntax field && HasModifier(field.Modifiers, "const")),
        AccessorDeclarationSyntax accessor => accessor.Modifiers.Count != 0 && !HasModifier(accessor.Modifiers, "protected") &&
            !HasModifier(accessor.Modifiers, "public"),
        _ => false
    };

    private static string Normalize(string text)
    {
        text = Regex.Replace(text, @"\s*::\s*", "::");
        text = Regex.Replace(text, @"\s+([,;)\]<>.(\[?*])", "$1");
        text = Regex.Replace(text, @"([(\[<.])\s+", "$1");
        return Regex.Replace(text, @"\s+", " ").Trim();
    }
}
