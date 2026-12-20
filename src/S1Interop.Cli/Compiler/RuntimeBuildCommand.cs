using Microsoft.CodeAnalysis;
using S1Interop.Compiler;

/// <summary>Builds the shared S1Interop.Runtime.dll for a reference set without lowering a mod.</summary>
internal static class RuntimeBuildCommand
{
    public static int Run(string[] args)
    {
        if (args is not ["--target-references", var list, "--output", var output])
            throw new ArgumentException("Expected build-runtime --target-references <list> --output <file>.");
        string outputPath = Path.GetFullPath(output);
        if (Directory.Exists(outputPath))
            outputPath = Path.Combine(outputPath, "S1Interop.Runtime.dll");
        string[] references = CompilerCommand.ReadFileList(list);
        if (references.Contains(outputPath, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
            throw new ArgumentException($"Output would overwrite target reference '{outputPath}'.");

        RuntimeBuildResult result = new InteropCompiler().BuildRuntime(CompilerCommand.References(list));
        foreach (Diagnostic diagnostic in result.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning))
            Console.Error.WriteLine(diagnostic.ToString());
        if (result.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            return 1;
        if (result.Image.IsDefaultOrEmpty)
        {
            Console.Error.WriteLine(CompilerCommand.MissingSupportMetadata);
            return 1;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllBytes(outputPath, result.Image.ToArray());
        Console.WriteLine($"S1Interop: built S1Interop.Runtime.dll with runtime ABI {result.AbiVersion} " +
            $"(build signature {result.BuildSignature}) at {outputPath}.");
        return 0;
    }
}
