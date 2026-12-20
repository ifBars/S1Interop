using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace S1Interop.Compiler;

/// <summary>Builds one shared, game-type-independent ABI for every lowered mod.</summary>
internal static class RuntimeSupportBuilder
{
    public const string AssemblyName = "S1Interop.Runtime";
    public const string FileName = AssemblyName + ".dll";
    public const string ContractType = "global::S1Interop.Compiler.Generated.S1InteropRuntimeContract";

    // A fixed language and release configuration keep the support ABI independent of each mod's project options.
    private static readonly CSharpParseOptions Parse = new(LanguageVersion.CSharp9);

    public static (ImmutableArray<byte> Image, ImmutableArray<Diagnostic> Diagnostics, string Signature) Build(
        CSharpCompilation target, MetadataSymbolMap map, CancellationToken token) =>
        Build(target, map, (S1InteropRuntimeAbi.Major, S1InteropRuntimeAbi.Minor), token);

    // Only tests stamp an ABI version other than S1InteropRuntimeAbi.
    internal static (ImmutableArray<byte> Image, ImmutableArray<Diagnostic> Diagnostics, string Signature) Build(
        CSharpCompilation target, MetadataSymbolMap map, (int Major, int Minor) abi, CancellationToken token)
    {
        SyntaxTree[] trees = [.. CreateSupportTrees(RuntimeFeatures.Probe(map), token), CreateContractTree(abi, token)];
        string?[] loaders =
        [
            map.NativeObjectBase!.ContainingAssembly.Identity.ToString(),
            map.FindTargetType("Il2CppSystem.Collections.Generic.List`1")?.ContainingAssembly.Identity.ToString(),
            map.FindTargetType(CoroutineSupportSource.AdapterType)?.ContainingAssembly.Identity.ToString()
        ];
        // The signature identifies this exact build for diagnostics only; compatibility is decided by the ABI version.
        string contract = string.Join("\n", trees.Select(tree => tree.ToString())) + "\n" + string.Join("\n", loaders);
        string signature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contract)));
        var compilation = CSharpCompilation.Create(AssemblyName,
            trees.Append(CreateMetadataTree(abi, signature, loaders, token)).Append(CreateNoticeTree(token)), target.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release,
                deterministic: true, allowUnsafe: true));
        using var output = new MemoryStream();
        var emitted = compilation.Emit(output, cancellationToken: token);
        return (emitted.Success ? ImmutableArray.CreateRange(output.ToArray()) : [], emitted.Diagnostics, signature);
    }

    /// <summary>Creates the support trees for the given feature set, without the contract or assembly metadata.</summary>
    internal static SyntaxTree[] CreateSupportTrees(RuntimeFeatures features, CancellationToken token)
    {
        var trees = new List<SyntaxTree>
        {
            NativeCastHelperSource.CreateTree(Parse, token),
            NativeFieldInfoSource.CreateTree(Parse, token),
            NativeDelegateCacheSource.CreateTree(Parse, features.HandleType, token),
            NativeListSource.CreateTree(Parse, token),
            NativeEqualityComparerSource.CreateTree(Parse, token),
            InjectionSupportSource.CreateTree(Parse, features.NativeClassAccessor, features.HandleType, token)
        };
        if (features.Dictionaries)
            trees.Add(NativeDictionarySource.CreateTree(Parse, features.NativeStringComparers, token));
        if (features.NativeArrays)
            trees.Add(NativeArraySource.CreateTree(Parse, token));
        if (features.NativeReferenceArrays)
            trees.Add(NativeReferenceArraySource.CreateTree(Parse, token));
        if (features.Coroutines)
            trees.Add(CoroutineSupportSource.CreateTree(Parse, features.HandleType, features.DisposableCoroutineViews, token));
        if (features.EventRepair)
            trees.Add(NativeEventRepairSource.CreateTree(Parse, token));
        return [.. trees];
    }

    /// <summary>
    /// Creates the runtime side of the mod handshake. Lowered mods call the integer overload from a module initializer;
    /// the string overload only exists so mods from compilers that predate ABI versioning fail with a rebuild message.
    /// </summary>
    internal static SyntaxTree CreateContractTree((int Major, int Minor) abi, CancellationToken token) =>
        CSharpSyntaxTree.ParseText($$"""
            namespace S1Interop.Compiler.Generated {
                public static class S1InteropRuntimeContract {
                    public static int AbiMajor => {{abi.Major}};
                    public static int AbiMinor => {{abi.Minor}};

                    public static void Validate(int requiredMajor, int requiredMinor, string mod) {
                        if (requiredMajor == AbiMajor && requiredMinor <= AbiMinor) return;
                        string required = requiredMajor + "." + requiredMinor;
                        string loaded = AbiMajor + "." + AbiMinor;
                        string action = requiredMajor < AbiMajor
                            ? "Rebuild " + mod + " with an S1Interop compiler that targets runtime ABI " + AbiMajor + ".x."
                            : "Update S1Interop.Runtime.dll (for example by updating S1API) to a release that provides runtime ABI " +
                              (requiredMajor > AbiMajor ? requiredMajor + ".x." : required + " or a later " + requiredMajor + ".x.");
                        throw new global::System.InvalidOperationException("S1Interop runtime ABI mismatch for " + mod +
                            ": the mod requires runtime ABI " + required + ", but the loaded S1Interop.Runtime provides " + loaded + ". " + action);
                    }

                    public static void Validate(string expected, string mod) {
                        throw new global::System.InvalidOperationException("S1Interop runtime ABI mismatch for " + mod +
                            ": the mod was built by an S1Interop compiler that predates runtime ABI versioning and requires the exact runtime build " +
                            expected + ". The loaded S1Interop.Runtime provides runtime ABI " + AbiMajor + "." + AbiMinor +
                            ". Rebuild " + mod + " with a current S1Interop compiler.");
                    }
                }
            }
            """, Parse, "S1Interop.Runtime.Contract.g.cs", Encoding.UTF8, token);

    /// <summary>Creates the handshake statement every lowered mod runs before its own code.</summary>
    public static string CreateValidateStatement(string assemblyName) =>
        $"{ContractType}.Validate({S1InteropRuntimeAbi.Major}, {S1InteropRuntimeAbi.Minor}, {SyntaxFactory.Literal(assemblyName)});";

    // Only the major goes into the assembly version, so minor releases keep the identity every mod references.
    private static SyntaxTree CreateMetadataTree((int Major, int Minor) abi, string signature, string?[] loaders,
        CancellationToken token)
    {
        string[] roles = ["Il2CppInterop", "NativeCollections", "CoroutineAdapter"];
        string builtAgainst = string.Concat(roles.Zip(loaders, (role, identity) => identity is null ? "" :
            $"[assembly: System.Reflection.AssemblyMetadata(\"S1Interop.BuiltAgainst.{role}\", {SyntaxFactory.Literal(identity)})]\n"));
        return CSharpSyntaxTree.ParseText($"""
            [assembly: System.Reflection.AssemblyVersion("{abi.Major}.0.0.0")]
            [assembly: System.Reflection.AssemblyFileVersion("{abi.Major}.{abi.Minor}.0.0")]
            [assembly: System.Reflection.AssemblyInformationalVersion("{abi.Major}.{abi.Minor}")]
            [assembly: System.Reflection.AssemblyMetadata("S1Interop.RuntimeAbiVersion", "{abi.Major}.{abi.Minor}")]
            [assembly: System.Reflection.AssemblyMetadata("S1Interop.RuntimeBuildSignature", "{signature}")]
            {builtAgainst}
            """, Parse, "S1Interop.Runtime.Version.g.cs", Encoding.UTF8, token);
    }

    // Identifies the redistributed DLL's license for anyone inspecting it. It stays outside the build signature
    // so notice wording never changes the signature.
    private static SyntaxTree CreateNoticeTree(CancellationToken token) => CSharpSyntaxTree.ParseText("""
        [assembly: System.Reflection.AssemblyCopyright("Copyright (c) 2026 ifBars. Licensed under MIT-0.")]
        [assembly: System.Reflection.AssemblyMetadata("License", "MIT-0")]
        [assembly: System.Reflection.AssemblyMetadata("LicenseUrl", "https://github.com/ifBars/S1Interop/blob/main/LICENSE-MIT-0")]
        """, Parse, "S1Interop.Runtime.License.g.cs", Encoding.UTF8, token);

    public static SyntaxTree CreateModGuard(string assemblyName, CSharpParseOptions options, CSharpCompilation target)
    {
        var dependencies = target.References.Select(target.GetAssemblyOrModuleSymbol).OfType<IAssemblySymbol>()
            .Where(assembly => assembly.GetAttributes().Any(attribute =>
                attribute.AttributeClass?.ToDisplayString() == "System.Reflection.AssemblyMetadataAttribute" &&
                attribute.ConstructorArguments.Length == 2 &&
                attribute.ConstructorArguments[0].Value as string == "S1Interop.AuthoringSha256"))
            .Select(assembly => assembly.Identity.ToString()).Distinct().OrderBy(name => name, StringComparer.Ordinal);
        string registrations = string.Join("\n", dependencies.Select(identity =>
            "global::MelonLoader.RegisterTypeInIl2Cpp.RegisterAssembly(global::System.Reflection.Assembly.Load(" +
            SyntaxFactory.Literal(identity) + "));"));
        return CSharpSyntaxTree.ParseText($$"""
            namespace S1Interop.Compiler.Generated {
                internal static class S1InteropRuntimeCheck {
                    [global::System.Runtime.CompilerServices.ModuleInitializer]
                    internal static void Initialize() {
                        {{CreateValidateStatement(assemblyName)}}
                        {{registrations}}
                    }
                }
            }
            """, options, "S1Interop.Compiler.RuntimeCheck.g.cs", Encoding.UTF8);
    }
}

/// <summary>
/// The optional runtime support the target loader can carry. Real MelonLoader installs expose every feature; the
/// reduced variants exist for the small contract assemblies the portable tests compile against. The loader's GC
/// handle type only appears in private runtime members.
/// </summary>
internal sealed record RuntimeFeatures(
    string HandleType,
    bool NativeClassAccessor,
    bool Dictionaries,
    bool NativeStringComparers,
    bool NativeArrays,
    bool NativeReferenceArrays,
    bool Coroutines,
    bool DisposableCoroutineViews,
    bool EventRepair)
{
    /// <summary>Every optional feature, for describing the runtime's public surface without a real install.</summary>
    public static RuntimeFeatures All { get; } = new("global::System.IntPtr", true, true, true, true, true, true, true, true);

    /// <summary>Probes the target references; throws <see cref="InvalidOperationException"/> for unsupported loaders.</summary>
    public static RuntimeFeatures Probe(MetadataSymbolMap map) => new(
        NativeDelegateCacheSource.ResolveHandleType(map),
        map.FindTargetType(InjectionSupportSource.NativeClassAccessorType) is not null,
        map.FindTargetType("Il2CppSystem.Collections.Generic.Dictionary`2") is not null,
        map.FindTargetType(NativeDictionarySource.NativeStringComparerType) is not null,
        map.SupportsNativeArrays,
        map.SupportsNativeReferenceArrays,
        map.FindTargetType(CoroutineSupportSource.AdapterType) is not null,
        map.FindTargetType(CoroutineSupportSource.NativeDisposableType) is not null,
        map.FindTargetType("HarmonyLib.Harmony") is not null);
}
