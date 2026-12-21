using System.Text.RegularExpressions;
using S1Interop.Core.Scaffolding;

namespace S1Interop.Compiler.Tests;

internal static class BuildFileHostTests
{
    /// <summary>
    /// Visual Studio evaluates projects with .NET Framework MSBuild, where a property function that only exists on
    /// .NET fails with MSB4186 and takes IntelliSense down with it. The portable suite cannot run that host, so this
    /// guards the known offender in every build file a compiler project imports.
    /// </summary>
    public static void AvoidsCoreOnlyPropertyFunctions()
    {
        var plan = new CompilerProjectScaffolder().CreatePlan(Path.Combine(Path.GetTempPath(), "S1Interop-host-" + Guid.NewGuid().ToString("N")));
        var files = plan.Where(pair => pair.Key.EndsWith(".targets") || pair.Key.EndsWith(".props") || pair.Key.EndsWith(".csproj")).ToArray();
        if (!files.Any(pair => pair.Key.EndsWith("S1Interop.Compiler.targets")))
            throw new InvalidOperationException("The scaffold no longer carries the compiler targets this test guards.");
        // Path.GetFullPath(path, basePath) arrived in .NET Core 2.1; the one-argument form exists on both hosts.
        var twoArgumentFullPath = new Regex(@"\[System\.IO\.Path\]::GetFullPath\(\s*'[^']*'\s*,", RegexOptions.CultureInvariant);
        foreach (var file in files)
            if (twoArgumentFullPath.IsMatch(file.Value))
                throw new InvalidOperationException($"{file.Key} calls Path.GetFullPath(path, basePath), which .NET Framework MSBuild lacks. Use [MSBuild]::NormalizePath.");
    }
}
