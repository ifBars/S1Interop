using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace S1Interop.Compiler.Tests;

/// <summary>
/// Runs <c>compiler check-pair</c> on a fake game pair (Mono names and their <c>Il2Cpp</c>-namespaced counterparts) and a
/// library compiled from shared source once per runtime, the way a dual-build library such as S1API is built.
/// </summary>
internal static class PairSurfaceTests
{
    private const string MonoGame = """
        namespace ScheduleOne.NPCs
        {
            public class NPC { }
            public enum EMood { Calm, Angry }
        }
        public class GlobalThing { }
        """;

    private const string NativeGame = """
        namespace Il2CppScheduleOne.NPCs
        {
            public class NPC { }
            public enum EMood { Calm, Angry }
        }
        namespace Il2Cpp
        {
            public class GlobalThing { }
        }
        """;

    private const string LibraryHeader = """
        using System;
        using System.Collections.Generic;
        #if IL2CPP
        using Il2CppScheduleOne.NPCs;
        using GlobalThing = Il2Cpp.GlobalThing;
        #else
        using ScheduleOne.NPCs;
        #endif
        [assembly: System.Reflection.AssemblyVersion("1.2.0.0")]
        """;

    // Every signature names game types; each must map onto the IL2CPP build after MetadataSymbolMap substitution.
    private const string MappedSurface = """
        namespace PairLib
        {
            public class Wrapper
            {
                public NPC Npc;
                public static Wrapper Find(NPC npc, ref EMood mood) => null;
                public GlobalThing Global { get; set; }
                public event Action<NPC, EMood> Changed;
                public T Pick<T>(Func<NPC, T> selector) => default;
                public NPC this[int index] => null;
                protected virtual void OnChanged(NPC npc) { }
            }
            public class Person : NPC, IComparable<NPC> { public int CompareTo(NPC other) => 0; }
            public delegate void NpcHandler(NPC npc, out EMood mood);
        }
        """;

    private const string NestedSurface = """
        namespace PairLib
        {
            public static class Shapes
            {
                public static Dictionary<string, NPC[]>[] Nested(List<KeyValuePair<NPC, EMood?>> pairs) => null;
                public static (NPC Npc, EMood[,] Grid) Tuple() => default;
                public static unsafe EMood* Pointer(NPC[][] jagged) => null;
                public class Inner<T> where T : class
                {
                    public List<T> Items;
                    public Inner<NPC> Self;
                    public event Action<T, NPC> Moved;
                    public IEnumerable<T> Find(Func<T, NPC, bool> match) => null;
                }
            }
        }
        """;

    /// <summary>Game types in signatures, a property, an event, an indexer and a delegate map: no gap, exit 0.</summary>
    public static void MapsGameTypes()
    {
        var run = Check(MappedSurface, MappedSurface);
        run.ExpectExit(0);
        run.ExpectGaps();
        // 3 types (Wrapper, Person, NpcHandler); guards against a walk that compares nothing.
        if (run.Report.GetProperty("ComparedTypes").GetInt32() != 3 || run.Report.GetProperty("ComparedMembers").GetInt32() < 12)
            throw new InvalidOperationException("The mapped surface was not compared: " + run.Output);
    }

    /// <summary>Nested generic, array, tuple, pointer and nullable signatures map recursively.</summary>
    public static void MapsNestedSignatures()
    {
        var run = Check(NestedSurface, NestedSurface);
        run.ExpectExit(0);
        run.ExpectGaps();
        if (run.Report.GetProperty("ComparedTypes").GetInt32() != 2)
            throw new InvalidOperationException("The nested type was not compared: " + run.Output);
    }

    /// <summary>A Mono-only event and method are reported as missing members.</summary>
    public static void ReportsMissingMembers()
    {
        var run = Check(MonoOnlyMembers(mono: true), MonoOnlyMembers(mono: false));
        run.ExpectExit(1);
        run.ExpectGaps("member-missing:E:PairLib.Wrapper.MonoOnly", "member-missing:M:PairLib.Wrapper.Retired(ScheduleOne.NPCs.NPC)");
        if (!run.Output.Contains("S1C911", StringComparison.Ordinal))
            throw new InvalidOperationException("The failure code was not written: " + run.Output);
    }

    /// <summary>
    /// A difference beyond the mapping (<c>List&lt;T&gt;</c> against <c>IReadOnlyList&lt;T&gt;</c>), a missing type, narrower
    /// accessibility, a missing setter and a lost base type are reported in their categories.
    /// </summary>
    public static void ReportsDifferences()
    {
        const string mono = """
            namespace PairLib
            {
                public class Wrapper
                {
                    public List<NPC> Crew => null;
                    public void Open(NPC npc) { }
                    public EMood Mood { get; set; }
                }
                public class Gone { }
                public class Person : NPC { }
            }
            """;
        const string native = """
            namespace PairLib
            {
                public class Wrapper
                {
                    public IReadOnlyList<NPC> Crew => null;
                    internal void Open(NPC npc) { }
                    public EMood Mood { get; }
                }
                public class Person { }
            }
            """;
        var run = Check(mono, native);
        run.ExpectExit(1);
        run.ExpectGaps(
            "accessibility-narrower:M:PairLib.Wrapper.Open(ScheduleOne.NPCs.NPC)",
            "inheritance-differs:T:PairLib.Person",
            "signature-differs:P:PairLib.Wrapper.Crew",
            "signature-differs:P:PairLib.Wrapper.Mood",
            "type-missing:T:PairLib.Gone");
        JsonElement crew = run.Gap("signature-differs:P:PairLib.Wrapper.Crew");
        if (!crew.GetProperty("Expected").GetString()!.Contains("System.Collections.Generic.List<Il2CppScheduleOne.NPCs.NPC>", StringComparison.Ordinal) ||
            !crew.GetProperty("Native")[0].GetString()!.Contains("IReadOnlyList<Il2CppScheduleOne.NPCs.NPC>", StringComparison.Ordinal))
            throw new InvalidOperationException("The signature gap does not show both mapped signatures: " + crew);
    }

    /// <summary>Baselined gaps are listed as known and do not fail the check.</summary>
    public static void BaselineSuppresses()
    {
        var run = Check(MonoOnlyMembers(mono: true), MonoOnlyMembers(mono: false), """
            # Accepted until the IL2CPP build exposes them.
            member-missing:E:PairLib.Wrapper.MonoOnly

              member-missing:M:PairLib.Wrapper.Retired(ScheduleOne.NPCs.NPC)
            """);
        run.ExpectExit(0);
        run.ExpectGaps("member-missing:E:PairLib.Wrapper.MonoOnly", "member-missing:M:PairLib.Wrapper.Retired(ScheduleOne.NPCs.NPC)");
        if (run.Report.GetProperty("Gaps").EnumerateArray().Any(gap => !gap.GetProperty("Baselined").GetBoolean()) ||
            !run.Output.Contains("Known gaps in the baseline (2)", StringComparison.Ordinal))
            throw new InvalidOperationException("Baselined gaps were not reported as known: " + run.Output);
    }

    /// <summary>A baseline entry that matches no gap is stale and fails the check.</summary>
    public static void StaleBaselineFails()
    {
        var run = Check(MappedSurface, MappedSurface, "member-missing:M:PairLib.Wrapper.Fixed");
        run.ExpectExit(1);
        run.ExpectGaps();
        if (run.Report.GetProperty("StaleBaseline").EnumerateArray().Select(entry => entry.GetString()).SingleOrDefault() !=
            "member-missing:M:PairLib.Wrapper.Fixed" || !run.Output.Contains("S1C912", StringComparison.Ordinal))
            throw new InvalidOperationException("The stale baseline entry was not reported: " + run.Output);
    }

    /// <summary>A copy of the library already in a reference list is replaced by the build passed explicitly.</summary>
    public static void ExplicitBuildWins()
    {
        // The listed copies differ from each other and from the explicit builds, so using either one shows.
        var run = Check(MappedSurface, MappedSurface, listedLibrary: (MonoOnlyMembers(mono: true), MonoOnlyMembers(mono: false)));
        run.ExpectExit(0);
        run.ExpectGaps();
        if (run.Report.GetProperty("ComparedTypes").GetInt32() != 3)
            throw new InvalidOperationException("A listed copy of the library was compared instead of the explicit build: " + run.Output);
    }

    /// <summary>Builds with different versions fail the identity check with S1C910 and exit code 2.</summary>
    public static void RejectsMismatchedIdentity()
    {
        var run = Check(MappedSurface, MappedSurface, nativeVersion: "1.3.0.0");
        run.ExpectExit(2);
        if (!run.Output.Contains("S1C910", StringComparison.Ordinal))
            throw new InvalidOperationException("The identity failure was not reported with S1C910: " + run.Output);
    }

    private static string MonoOnlyMembers(bool mono) => $$"""
        namespace PairLib
        {
            public class Wrapper
            {
                public NPC Npc;
                {{(mono ? "public event Action<NPC> MonoOnly; public void Retired(NPC npc) { } public void Retired(int count) { }"
                        : "public void Retired(int count) { }")}}
            }
        }
        """;

    private static CheckRun Check(string monoLibrary, string nativeLibrary, string? baseline = null, (string Mono, string Native)? listedLibrary = null,
        string nativeVersion = "1.2.0.0")
    {
        string directory = Path.Combine(Path.GetTempPath(), "s1interop-pair-" + Guid.NewGuid().ToString("N"));
        try
        {
            string monoGame = Write(directory, "mono", "Assembly-CSharp", MonoGame, [], CompilationSupport.PlatformReferences);
            string nativeGame = Write(directory, "il2cpp", "Assembly-CSharp", NativeGame, [], CompilationSupport.PlatformReferences);
            var monoReferences = CompilationSupport.PlatformReferences.Add(MetadataReference.CreateFromFile(monoGame));
            var nativeReferences = CompilationSupport.PlatformReferences.Add(MetadataReference.CreateFromFile(nativeGame));
            string author = Write(directory, "lib-mono", "PairLib", LibraryHeader + monoLibrary, [], monoReferences);
            string native = Write(directory, "lib-il2cpp", "PairLib",
                LibraryHeader.Replace("1.2.0.0", nativeVersion) + nativeLibrary, ["IL2CPP"], nativeReferences);

            var authorList = CompilationSupport.PlatformReferences.Select(reference => reference.Display!).Append(monoGame).ToList();
            var targetList = CompilationSupport.PlatformReferences.Select(reference => reference.Display!).Append(nativeGame).ToList();
            if (listedLibrary is not null)
            {
                // Listed ahead of everything else, as a compiler-written list carries the consumer's own copy.
                authorList.Insert(0, Write(directory, "listed-mono", "PairLib", LibraryHeader + listedLibrary.Value.Mono, [], monoReferences));
                targetList.Insert(0, Write(directory, "listed-il2cpp", "PairLib", LibraryHeader + listedLibrary.Value.Native, ["IL2CPP"], nativeReferences));
            }
            File.WriteAllLines(Path.Combine(directory, "author.list"), authorList);
            File.WriteAllLines(Path.Combine(directory, "target.list"), targetList);
            var arguments = new List<string>
            {
                "check-pair", "--author", author, "--native", native,
                "--author-references", Path.Combine(directory, "author.list"),
                "--target-references", Path.Combine(directory, "target.list"),
                "--report", Path.Combine(directory, "report.json"),
            };
            if (baseline is not null)
            {
                File.WriteAllText(Path.Combine(directory, "baseline.txt"), baseline);
                arguments.AddRange(["--baseline", Path.Combine(directory, "baseline.txt")]);
            }

            var output = new StringWriter();
            TextWriter previousOut = Console.Out, previousError = Console.Error;
            int exitCode;
            try
            {
                Console.SetOut(output);
                Console.SetError(output);
                exitCode = CompilerCommand.Run(arguments.ToArray());
            }
            finally { Console.SetOut(previousOut); Console.SetError(previousError); }

            string reportPath = Path.Combine(directory, "report.json");
            JsonElement report = File.Exists(reportPath)
                ? JsonDocument.Parse(File.ReadAllText(reportPath)).RootElement.Clone()
                : default;
            return new CheckRun(exitCode, output.ToString(), report);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    private static string Write(string directory, string folder, string name, string source, string[] defines,
        IEnumerable<MetadataReference> references)
    {
        string path = Path.Combine(directory, folder, name + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var compilation = CSharpCompilation.Create(name,
            [CSharpSyntaxTree.ParseText(SourceText.From(source), new CSharpParseOptions(LanguageVersion.Latest, preprocessorSymbols: defines))],
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        using var stream = File.Create(path);
        var result = compilation.Emit(stream);
        if (!result.Success) throw new InvalidOperationException(string.Join(Environment.NewLine, result.Diagnostics));
        return path;
    }

    private sealed record CheckRun(int ExitCode, string Output, JsonElement Report)
    {
        public void ExpectExit(int expected)
        {
            if (ExitCode != expected) throw new InvalidOperationException($"Exit code {ExitCode}, expected {expected}:{Environment.NewLine}{Output}");
        }

        public void ExpectGaps(params string[] expected)
        {
            string[] actual = Report.GetProperty("Gaps").EnumerateArray().Select(gap => gap.GetProperty("Id").GetString()!).ToArray();
            if (!actual.SequenceEqual(expected))
                throw new InvalidOperationException($"Gaps [{string.Join(", ", actual)}], expected [{string.Join(", ", expected)}]:{Environment.NewLine}{Output}");
        }

        public JsonElement Gap(string id) =>
            Report.GetProperty("Gaps").EnumerateArray().Single(gap => gap.GetProperty("Id").GetString() == id);
    }
}
