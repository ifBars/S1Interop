using System.Diagnostics;
using System.Text.Json;
using S1Interop.Core.Scaffolding;

namespace S1Interop.Compiler.Tests;

internal static class NativeReferenceTests
{
    /// <summary>Checks the identity rules a declared native build has to meet before lowering starts.</summary>
    public static void Validate(string scenario)
    {
        string directory = Path.Combine(Path.GetTempPath(), "s1interop-native-" + Guid.NewGuid().ToString("N"));
        try
        {
            string author = Emit(directory, "mono", "PairedLibrary", "3.3.0.0");
            string unrelated = Emit(directory, "mono", "Unrelated", "1.0.0.0");
            string native = scenario switch
            {
                "version" => Emit(directory, "il2cpp", "PairedLibrary", "3.4.0.0"),
                "unpaired" => Emit(directory, "il2cpp", "OtherLibrary", "3.3.0.0"),
                "same" => author,
                "absent" => Path.Combine(directory, "il2cpp", "PairedLibrary.dll"),
                _ => Emit(directory, "il2cpp", "PairedLibrary", "3.3.0.0"),
            };
            // A resource beside the references must not stop the identity scan.
            string resource = Path.Combine(directory, "mono", "native.dll");
            File.WriteAllText(resource, "not a managed image");
            try
            {
                NativeReferencePairs.Validate([author, unrelated, resource], [native]);
                if (scenario != "match") throw new InvalidOperationException($"Native reference scenario '{scenario}' was accepted.");
            }
            catch (NativeReferenceException) when (scenario != "match") { }
            NativeReferencePairs.Validate([author, unrelated, resource], []);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    /// <summary>Checks which build each compilation and the output directory receive.</summary>
    public static void Substitution()
    {
        string root = Path.Combine(Path.GetTempPath(), "S1Interop-native-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var plan = new CompilerProjectScaffolder().CreatePlan(root);
            foreach (var asset in plan.Where(pair => pair.Key.EndsWith(".targets") || pair.Key.EndsWith(".props")))
            {
                string path = Path.Combine(root, asset.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, asset.Value);
            }
            // Reference resolution is replaced so the probe needs no game install; the pairing target is the real one.
            File.WriteAllText(Path.Combine(root, "Probe.csproj"), """
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup>
                    <TargetFramework>net8.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <S1InteropNativeReference Include="native\Library.dll" Private="$(NativePrivate)" />
                  </ItemGroup>
                  <Import Project=".s1interop/S1Interop.Compiler.targets" />
                  <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
                  <Target Name="ResolveReferences">
                    <ItemGroup>
                      <_S1CompilerPublicMonoAssembly Include="game\Shared.dll" Condition="'$(GameShipsShared)'=='true'" />
                      <ReferencePath Include="package\Shared.dll" Condition="'$(GameShipsShared)'=='true'" />
                      <ReferencePath Include="mono\Library.dll;other\Library.Extra.dll;other\Other.dll" />
                      <ReferencePathWithRefAssemblies Include="@(ReferencePath)" />
                      <ReferenceCopyLocalPaths Include="mono\Library.dll;mono\Library.pdb;other\Other.dll" />
                    </ItemGroup>
                  </Target>
                </Project>
                """);

            var paired = Items(root, "Il2Cpp", nativePrivate: false);
            Expect(paired, "ReferencePath", "other/Library.Extra.dll", "other/Other.dll", "native/Library.dll");
            Expect(paired, "ReferencePathWithRefAssemblies", "other/Library.Extra.dll", "other/Other.dll", "native/Library.dll");
            Expect(paired, "_S1CompilerAuthorReference", "mono/Library.dll", "other/Library.Extra.dll", "other/Other.dll");
            Expect(paired, "ReferenceCopyLocalPaths", "other/Other.dll");

            var copied = Items(root, "Il2Cpp", nativePrivate: true);
            Expect(copied, "ReferenceCopyLocalPaths", "other/Other.dll", "native/Library.dll");

            // A package assembly the Mono game also ships: author binding takes the game's copy, as the Mono build does.
            var shared = Items(root, "Il2Cpp", nativePrivate: false, "-p:GameShipsShared=true");
            Expect(shared, "_S1CompilerAuthorReference", "mono/Library.dll", "other/Library.Extra.dll", "other/Other.dll", "game/Shared.dll");
            Expect(shared, "ReferencePath", "package/Shared.dll", "other/Library.Extra.dll", "other/Other.dll", "native/Library.dll");

            var mono = Items(root, "Mono", nativePrivate: true);
            Expect(mono, "ReferencePath", "mono/Library.dll", "other/Library.Extra.dll", "other/Other.dll");
            Expect(mono, "ReferenceCopyLocalPaths", "mono/Library.dll", "mono/Library.pdb", "other/Other.dll");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string Emit(string directory, string folder, string name, string version)
    {
        string path = Path.Combine(directory, folder, name + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, CompilationSupport.Emit(name,
            $"[assembly: System.Reflection.AssemblyVersion(\"{version}\")] public class Marker {{ }}"));
        return path;
    }

    private static Dictionary<string, string[]> Items(string root, string configuration, bool nativePrivate, params string[] extra)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = root, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (string argument in new[] { "msbuild", "Probe.csproj", "-nologo", "-t:ResolveReferences;S1InteropPairNativeReferences",
            "-p:Configuration=" + configuration, "-p:NativePrivate=" + nativePrivate,
            "-getItem:ReferencePath,ReferencePathWithRefAssemblies,ReferenceCopyLocalPaths,_S1CompilerAuthorReference" })
            start.ArgumentList.Add(argument);
        foreach (string argument in extra) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(15000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new InvalidOperationException("Native reference MSBuild probe timed out.");
        }
        string actual = output.GetAwaiter().GetResult();
        if (process.ExitCode != 0) throw new InvalidOperationException(error.GetAwaiter().GetResult() + actual);
        using var document = JsonDocument.Parse(actual);
        return document.RootElement.GetProperty("Items").EnumerateObject().ToDictionary(
            item => item.Name,
            item => item.Value.EnumerateArray()
                .Select(entry => Path.GetRelativePath(root, entry.GetProperty("FullPath").GetString()!).Replace('\\', '/'))
                .ToArray());
    }

    private static void Expect(Dictionary<string, string[]> items, string name, params string[] expected)
    {
        if (!items[name].SequenceEqual(expected))
            throw new InvalidOperationException($"{name} was [{string.Join(", ", items[name])}], expected [{string.Join(", ", expected)}].");
    }
}
