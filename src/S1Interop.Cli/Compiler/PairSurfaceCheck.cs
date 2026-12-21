using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using S1Interop.Compiler;

/// <summary>
/// Implements <c>compiler check-pair</c>: reports the externally visible members of a library's Mono build that a lowered
/// consumer cannot bind against the library's IL2CPP build, with a baseline for accepted gaps.
/// </summary>
internal static class PairSurfaceCheck
{
    internal const string Usage = "s1interop compiler check-pair --author <mono dll> --native <il2cpp dll> " +
                                  "--author-references <list> --target-references <list> [--baseline <file>] [--report <json>]";

    private static readonly string[] KnownOptions =
        ["author", "native", "author-references", "target-references", "baseline", "report"];

    /// <summary>Runs the check.</summary>
    /// <param name="args">The arguments after <c>check-pair</c>.</param>
    /// <returns>0 with no unbaselined gap and no stale baseline entry, 1 otherwise.</returns>
    /// <exception cref="ArgumentException">An option is missing, unknown, or names a file that is not a usable build.</exception>
    /// <exception cref="NativeReferenceException">The two builds do not share an assembly identity.</exception>
    public static int Run(string[] args)
    {
        var options = ParseOptions(args);
        string authorPath = Path.GetFullPath(Required(options, "author"));
        string nativePath = Path.GetFullPath(Required(options, "native"));
        if (!File.Exists(authorPath))
            throw new ArgumentException($"Mono build '{authorPath}' does not exist.");
        // Read first so a Mono build without managed metadata fails as itself, not as an unpaired native build.
        string library = AssemblyName.GetAssemblyName(authorPath).Name!;
        NativeReferencePairs.Validate([authorPath], [nativePath]);

        // The explicit builds replace any copy of the library a compiler-written list already carries.
        string[] authorPaths = ManagedReferences(CompilerCommand.ReadFileList(Required(options, "author-references")), library);
        string[] targetPaths = ManagedReferences(CompilerCommand.ReadFileList(Required(options, "target-references")), library);
        string[] baseline = options.TryGetValue("baseline", out string? baselinePath) ? ReadBaseline(baselinePath) : [];

        PairSurfaceResult result = PairSurfaceComparer.Compare(
            AuthoringReferences.Resolve(authorPaths).References,
            MetadataReference.CreateFromFile(authorPath),
            targetPaths.Select(path => MetadataReference.CreateFromFile(path)),
            MetadataReference.CreateFromFile(nativePath));

        var accepted = baseline.ToHashSet(StringComparer.Ordinal);
        var gapIds = result.Gaps.Select(gap => gap.Id).ToHashSet(StringComparer.Ordinal);
        PairSurfaceGap[] unaccepted = result.Gaps.Where(gap => !accepted.Contains(gap.Id)).ToArray();
        PairSurfaceGap[] known = result.Gaps.Where(gap => accepted.Contains(gap.Id)).ToArray();
        string[] stale = baseline.Where(id => !gapIds.Contains(id)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

        if (options.TryGetValue("report", out string? reportPath))
            WriteReport(Path.GetFullPath(reportPath), authorPath, nativePath, result, accepted, stale);
        Print(authorPath, nativePath, result, unaccepted, known, stale);

        if (unaccepted.Length != 0)
            Console.Error.WriteLine($"S1C911: {unaccepted.Length} pair gaps are not in the baseline. Fix the IL2CPP build or add their IDs to the baseline.");
        if (stale.Length != 0)
            Console.Error.WriteLine($"S1C912: {stale.Length} baseline entries no longer match a gap. Remove them from the baseline.");
        return unaccepted.Length == 0 && stale.Length == 0 ? 0 : 1;
    }

    private static void Print(string authorPath, string nativePath, PairSurfaceResult result,
        PairSurfaceGap[] unaccepted, PairSurfaceGap[] known, string[] stale)
    {
        Console.WriteLine($"S1Interop pair check: {result.AssemblyName}");
        Console.WriteLine($"  Mono:   {authorPath}");
        Console.WriteLine($"  IL2CPP: {nativePath}");
        Console.WriteLine($"Compared {result.ComparedTypes} types and {result.ComparedMembers} members.");
        if (result.Unresolved.Length != 0)
        {
            Console.WriteLine($"Unresolved types ({result.Unresolved.Length}); gaps that name them may be caused by an incomplete reference list:");
            foreach (string entry in result.Unresolved) Console.WriteLine("  " + entry);
        }
        if (unaccepted.Length != 0)
        {
            Console.WriteLine($"Gaps ({unaccepted.Length}):");
            foreach (PairSurfaceGap gap in unaccepted)
            {
                Console.WriteLine("  " + gap.Id);
                Console.WriteLine("    expected: " + gap.Expected);
                if (gap.Native.IsEmpty) Console.WriteLine("    IL2CPP:   (none)");
                foreach (string declaration in gap.Native) Console.WriteLine("    IL2CPP:   " + declaration);
                Console.WriteLine("    " + gap.Detail);
            }
        }
        if (known.Length != 0)
        {
            Console.WriteLine($"Known gaps in the baseline ({known.Length}):");
            foreach (PairSurfaceGap gap in known) Console.WriteLine("  " + gap.Id);
        }
        if (stale.Length != 0)
        {
            Console.WriteLine($"Stale baseline entries ({stale.Length}):");
            foreach (string id in stale) Console.WriteLine("  " + id);
        }
        string counts = string.Join(", ", result.Gaps.GroupBy(gap => gap.CategoryName).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => $"{group.Key} {group.Count()}"));
        Console.WriteLine($"Summary: {unaccepted.Length} gaps, {known.Length} known, {stale.Length} stale" +
                          (counts.Length == 0 ? "" : $" ({counts})") +
                          $"; {result.NativeOnly} IL2CPP-only types and members (not checked).");
    }

    private static void WriteReport(string path, string authorPath, string nativePath, PairSurfaceResult result,
        HashSet<string> accepted, string[] stale)
    {
        var report = new
        {
            Assembly = result.AssemblyName,
            Mono = authorPath,
            Il2Cpp = nativePath,
            result.ComparedTypes,
            result.ComparedMembers,
            result.NativeOnly,
            result.Unresolved,
            Gaps = result.Gaps.Select(gap => new
            {
                gap.Id,
                Category = gap.CategoryName,
                gap.Symbol,
                Baselined = accepted.Contains(gap.Id),
                gap.Expected,
                gap.Native,
                gap.Detail,
            }),
            StaleBaseline = stale,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
    }

    /// <summary>Drops files with no managed identity and every copy of the library under check.</summary>
    private static string[] ManagedReferences(string[] paths, string library) => paths.Where(path =>
    {
        // Compiler-written lists also carry native images and resources that hold no managed identity.
        try { return AssemblyName.GetAssemblyName(path).Name != library; }
        catch (BadImageFormatException) { return false; }
    }).ToArray();

    private static string[] ReadBaseline(string path) => File.ReadAllLines(Path.GetFullPath(path))
        .Select(line => line.Trim())
        .Where(line => line.Length != 0 && !line.StartsWith('#'))
        .ToArray();

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int index = 0; index < args.Length; index += 2)
        {
            if (!args[index].StartsWith("--", StringComparison.Ordinal) || index + 1 == args.Length)
                throw new ArgumentException($"Expected an option and value at '{args[index]}'. Usage: {Usage}");
            string key = args[index][2..];
            if (!KnownOptions.Contains(key) || !result.TryAdd(key, args[index + 1]))
                throw new ArgumentException($"Unknown or duplicate option '--{key}'. Usage: {Usage}");
        }
        return result;
    }

    private static string Required(Dictionary<string, string> options, string key) =>
        options.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException($"Missing --{key}. Usage: {Usage}");
}
