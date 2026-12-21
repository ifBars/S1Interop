using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace S1Interop.Compiler;

/// <summary>
/// Compares the externally visible API of a library's Mono build with its IL2CPP build as a lowered consumer sees it.
/// </summary>
/// <remarks>
/// The lowered consumer keeps calls to library members as written and rewrites the game types it names through
/// <see cref="MetadataSymbolMap"/>, so C# binds those calls against the IL2CPP build. A Mono member therefore maps when the
/// IL2CPP build declares a member of the same kind with the Mono signature in which the library's own types keep their
/// metadata names, game and Unity types are replaced by their <see cref="MetadataSymbolMap.Resolve"/> target, and
/// framework types stay as written with their type arguments mapped. Generic constraints, default values, attributes,
/// constant values and behaviour are not compared.
/// </remarks>
public static class PairSurfaceComparer
{
    /// <summary>
    /// Compares <paramref name="authorLibrary"/> (the Mono build) with <paramref name="nativeLibrary"/> (the IL2CPP build).
    /// </summary>
    /// <param name="authorReferences">The references the Mono build binds against, without the library itself.</param>
    /// <param name="authorLibrary">The library's Mono build.</param>
    /// <param name="targetReferences">The IL2CPP game, Unity and framework references, without the library itself.</param>
    /// <param name="nativeLibrary">The library's IL2CPP build.</param>
    /// <returns>Every gap and the counts of what was compared.</returns>
    /// <exception cref="ArgumentException">Either library reference is not a managed assembly.</exception>
    public static PairSurfaceResult Compare(
        IEnumerable<MetadataReference> authorReferences,
        MetadataReference authorLibrary,
        IEnumerable<MetadataReference> targetReferences,
        MetadataReference nativeLibrary)
    {
        ArgumentNullException.ThrowIfNull(authorReferences);
        ArgumentNullException.ThrowIfNull(authorLibrary);
        ArgumentNullException.ThrowIfNull(targetReferences);
        ArgumentNullException.ThrowIfNull(nativeLibrary);

        // Non-public metadata is imported so a counterpart made internal is reported as narrower, not as missing.
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithMetadataImportOptions(MetadataImportOptions.All);
        var author = CSharpCompilation.Create("S1Interop.PairCheck", references: authorReferences.Append(authorLibrary), options: options);
        var target = CSharpCompilation.Create("S1Interop.PairCheck", references: targetReferences.Append(nativeLibrary), options: options);
        var authorAssembly = author.GetAssemblyOrModuleSymbol(authorLibrary) as IAssemblySymbol
            ?? throw new ArgumentException($"'{authorLibrary.Display}' is not a managed assembly.");
        var nativeAssembly = target.GetAssemblyOrModuleSymbol(nativeLibrary) as IAssemblySymbol
            ?? throw new ArgumentException($"'{nativeLibrary.Display}' is not a managed assembly.");
        return new PairSurfaceWalker(new MetadataSymbolMap(author, target), authorAssembly, nativeAssembly).Run();
    }

    /// <summary>Gets the kebab-case name used for <paramref name="category"/> in gap IDs and reports.</summary>
    /// <param name="category">The category to name.</param>
    /// <returns>The stable category name.</returns>
    public static string CategoryName(PairSurfaceGapCategory category) => category switch
    {
        PairSurfaceGapCategory.TypeMissing => "type-missing",
        PairSurfaceGapCategory.MemberMissing => "member-missing",
        PairSurfaceGapCategory.SignatureDiffers => "signature-differs",
        PairSurfaceGapCategory.AccessibilityNarrower => "accessibility-narrower",
        PairSurfaceGapCategory.InheritanceDiffers => "inheritance-differs",
        _ => throw new ArgumentOutOfRangeException(nameof(category)),
    };
}
