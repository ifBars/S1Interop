using System.Collections.Immutable;

namespace S1Interop.Compiler;

/// <summary>
/// The stable kinds of difference <see cref="PairSurfaceComparer"/> reports between a library's Mono and IL2CPP builds.
/// </summary>
public enum PairSurfaceGapCategory
{
    /// <summary>An externally visible Mono type has no IL2CPP type with the same metadata name.</summary>
    TypeMissing,

    /// <summary>A Mono member has no IL2CPP member with its name, or every same-named IL2CPP member matches another Mono overload.</summary>
    MemberMissing,

    /// <summary>Same-named IL2CPP members exist, but none has the mapped Mono signature, or a modifier a consumer depends on differs.</summary>
    SignatureDiffers,

    /// <summary>The IL2CPP counterpart exists with the mapped signature but is less accessible to consumers.</summary>
    AccessibilityNarrower,

    /// <summary>A base type, implemented interface, or overriding contract a consumer can rely on is not preserved.</summary>
    InheritanceDiffers,
}

/// <summary>
/// One externally visible part of a library's Mono build that a lowered consumer cannot bind against its IL2CPP build.
/// </summary>
/// <param name="Id">The baseline key: <c>category:documentation-comment-id</c> of the Mono symbol.</param>
/// <param name="Category">The kind of difference.</param>
/// <param name="Symbol">The documentation comment ID of the Mono symbol.</param>
/// <param name="Expected">The Mono declaration with every game type replaced by its IL2CPP mapping.</param>
/// <param name="Native">The IL2CPP declarations considered as counterparts; empty when none exists.</param>
/// <param name="Detail">A short explanation of the difference.</param>
public sealed record PairSurfaceGap(
    string Id,
    PairSurfaceGapCategory Category,
    string Symbol,
    string Expected,
    ImmutableArray<string> Native,
    string Detail)
{
    /// <summary>Gets the category as written in gap IDs and reports.</summary>
    public string CategoryName => PairSurfaceComparer.CategoryName(Category);
}

/// <summary>
/// The outcome of <see cref="PairSurfaceComparer.Compare"/>.
/// </summary>
/// <param name="AssemblyName">The library's assembly name.</param>
/// <param name="Gaps">Every gap, ordered by <see cref="PairSurfaceGap.Id"/>.</param>
/// <param name="ComparedTypes">The number of externally visible Mono types compared.</param>
/// <param name="ComparedMembers">The number of externally visible Mono members compared.</param>
/// <param name="NativeOnly">Externally visible IL2CPP types and members that no Mono symbol mapped onto.</param>
/// <param name="Unresolved">Types the comparison could not resolve or map; usually a reference missing from a list.</param>
public sealed record PairSurfaceResult(
    string AssemblyName,
    ImmutableArray<PairSurfaceGap> Gaps,
    int ComparedTypes,
    int ComparedMembers,
    int NativeOnly,
    ImmutableArray<string> Unresolved);
