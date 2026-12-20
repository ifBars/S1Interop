using System.Reflection;

/// <summary>
/// Checks prebuilt libraries that supply one build for authoring and another for the IL2CPP compilation.
/// </summary>
internal static class NativeReferencePairs
{
    /// <summary>
    /// Requires every native reference to replace an authoring reference with the same assembly identity.
    /// </summary>
    /// <param name="authorPaths">The references the author compilation binds against.</param>
    /// <param name="nativePaths">The declared native builds, already substituted into the target references.</param>
    /// <exception cref="NativeReferenceException">A native reference has no authoring counterpart, or the two builds differ in identity.</exception>
    public static void Validate(IReadOnlyCollection<string> authorPaths, IReadOnlyCollection<string> nativePaths)
    {
        if (nativePaths.Count == 0) return;
        var authors = new List<(string Path, AssemblyName Identity)>();
        foreach (string path in authorPaths)
        {
            // The author list also carries native images and resources that hold no managed identity.
            try { authors.Add((path, AssemblyName.GetAssemblyName(path))); }
            catch (BadImageFormatException) { }
        }

        foreach (string nativePath in nativePaths)
        {
            if (!File.Exists(nativePath))
                throw new NativeReferenceException($"Native reference '{nativePath}' does not exist.");
            AssemblyName native = AssemblyName.GetAssemblyName(nativePath);
            var matches = authors.Where(author => string.Equals(author.Identity.Name, native.Name, StringComparison.Ordinal)).ToArray();
            if (matches.Length == 0)
                throw new NativeReferenceException($"Native reference '{nativePath}' has no authoring counterpart. " +
                    $"Reference the Mono build of '{native.Name}' as well; the native build only replaces it in the IL2CPP compilation.");
            foreach (var author in matches)
            {
                if (string.Equals(Path.GetFullPath(author.Path), Path.GetFullPath(nativePath), StringComparison.OrdinalIgnoreCase))
                    throw new NativeReferenceException($"Native reference '{nativePath}' is also the authoring reference. " +
                        $"Reference the Mono build of '{native.Name}' for authoring.");
                if (author.Identity.Version != native.Version ||
                    !(author.Identity.GetPublicKeyToken() ?? []).SequenceEqual(native.GetPublicKeyToken() ?? []))
                    throw new NativeReferenceException($"'{native.Name}' has mismatched builds: authoring '{author.Path}' is " +
                        $"{author.Identity.Version}, native '{nativePath}' is {native.Version}. Use both builds from one release.");
            }
        }
    }
}

internal sealed class NativeReferenceException(string message) : Exception(message);
