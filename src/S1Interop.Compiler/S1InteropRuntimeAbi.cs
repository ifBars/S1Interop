namespace S1Interop.Compiler;

/// <summary>
/// The ABI version of the generated <c>S1Interop.Runtime.dll</c>. Lowered mods record the version they were built
/// for; a runtime accepts a mod when the major versions are equal and the runtime's minor version is at least the
/// mod's.
/// </summary>
/// <remarks>
/// Bump <see cref="Minor"/> when the runtime's public surface only grows, and <see cref="Major"/> (resetting the
/// minor to zero) when any public type or member is removed or changed. Each version has an append-only public
/// surface baseline under <c>tests/S1Interop.Compiler.Tests/RuntimeAbi</c>; see <c>docs/RELEASING.md</c>.
/// </remarks>
public static class S1InteropRuntimeAbi
{
    /// <summary>The major ABI version. Runtimes and mods with different majors never load together.</summary>
    public const int Major = 1;

    /// <summary>The minor ABI version. A runtime serves every mod built for an equal or lower minor.</summary>
    public const int Minor = 0;

    /// <summary>Gets the ABI version as <c>major.minor</c>.</summary>
    public static string Version => Major + "." + Minor;
}
