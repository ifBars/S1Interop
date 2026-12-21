using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace S1Interop.Compiler;

/// <summary>
/// Walks the externally visible Mono API of one library and finds each symbol's IL2CPP counterpart.
/// </summary>
internal sealed class PairSurfaceWalker(MetadataSymbolMap map, IAssemblySymbol author, IAssemblySymbol native)
{
    private const string CompilerGenerated = "System.Runtime.CompilerServices.CompilerGeneratedAttribute";

    private readonly Dictionary<string, PairSurfaceGap> gaps = new(StringComparer.Ordinal);
    private readonly HashSet<ISymbol> matched = new(SymbolEqualityComparer.Default);
    private readonly SortedSet<string> unresolved = new(StringComparer.Ordinal);
    private int comparedTypes;
    private int comparedMembers;

    public PairSurfaceResult Run()
    {
        foreach (INamedTypeSymbol type in TopLevelTypes(author.GlobalNamespace))
            CheckType(type, null);
        int nativeOnly = TopLevelTypes(native.GlobalNamespace).Sum(CountUnmatched);
        return new PairSurfaceResult(author.Name,
            gaps.Values.OrderBy(gap => gap.Id, StringComparer.Ordinal).ToImmutableArray(),
            comparedTypes, comparedMembers, nativeOnly, unresolved.ToImmutableArray());
    }

    private void CheckType(INamedTypeSymbol mono, INamedTypeSymbol? nativeContainer)
    {
        if (!IsVisibleType(mono)) return;
        comparedTypes++;
        INamedTypeSymbol? counterpart = nativeContainer is null
            ? native.GetTypeByMetadataName(MetadataPath(mono))
            : nativeContainer.GetTypeMembers(mono.Name, mono.Arity).FirstOrDefault();
        if (counterpart is null)
        {
            Add(PairSurfaceGapCategory.TypeMissing, mono, TypeSignature(mono, mapped: true), [],
                "the IL2CPP build has no type with this metadata name");
            return;
        }

        matched.Add(counterpart);
        if (mono.TypeKind != counterpart.TypeKind ||
            mono.EnumUnderlyingType?.SpecialType != counterpart.EnumUnderlyingType?.SpecialType)
        {
            Add(PairSurfaceGapCategory.SignatureDiffers, mono, TypeSignature(mono, mapped: true),
                [TypeSignature(counterpart, mapped: false)], "the type kind or enum underlying type differs");
            return;
        }

        if (Rank(counterpart.DeclaredAccessibility) < Rank(mono.DeclaredAccessibility))
            Add(PairSurfaceGapCategory.AccessibilityNarrower, mono, TypeSignature(mono, mapped: true),
                [TypeSignature(counterpart, mapped: false)], Narrowing(mono.DeclaredAccessibility, counterpart.DeclaredAccessibility));

        var inheritance = InheritanceReasons(mono, counterpart);
        CheckMembers(mono, counterpart);
        if (IsImplementable(mono))
        {
            // Members are matched first, so only abstract members with no Mono counterpart remain here.
            inheritance.AddRange(counterpart.GetMembers()
                .Where(member => member.IsAbstract && !member.IsStatic && member is not INamedTypeSymbol &&
                                 IsVisibleMember(member, counterpart) && !matched.Contains(member))
                .Select(member => $"the IL2CPP build adds abstract member '{Signature(member, mapped: false)}', " +
                                  "so consumer implementations do not compile"));
        }
        if (inheritance.Count != 0)
            Add(PairSurfaceGapCategory.InheritanceDiffers, mono, TypeSignature(mono, mapped: true),
                [TypeSignature(counterpart, mapped: false)], string.Join("; ", inheritance));

        foreach (INamedTypeSymbol nested in mono.GetTypeMembers().OrderBy(type => type.MetadataName, StringComparer.Ordinal))
            CheckType(nested, counterpart);
    }

    private List<string> InheritanceReasons(INamedTypeSymbol mono, INamedTypeSymbol counterpart)
    {
        var reasons = new List<string>();
        if (mono.TypeKind == TypeKind.Class)
        {
            if (mono.BaseType is { SpecialType: not SpecialType.System_Object } baseType)
            {
                string expected = TypeText(baseType, mapped: true, key: true);
                if (!Ancestors(counterpart).Any(ancestor => TypeText(ancestor, mapped: false, key: true) == expected))
                    reasons.Add($"base type '{TypeText(baseType, mapped: true, key: false)}' is not a base of the IL2CPP type " +
                                $"(IL2CPP base: '{(counterpart.BaseType is { } nativeBase ? TypeText(nativeBase, mapped: false, key: false) : "none")}')");
            }
            if (!mono.IsSealed && !mono.IsStatic && counterpart.IsSealed)
                reasons.Add("sealed in the IL2CPP build, so consumers cannot derive from it");
            if (!mono.IsAbstract && counterpart.IsAbstract && !counterpart.IsStatic)
                reasons.Add("abstract in the IL2CPP build, so consumers cannot create it");
        }

        var nativeInterfaces = counterpart.AllInterfaces.Select(type => TypeText(type, mapped: false, key: true)).ToHashSet(StringComparer.Ordinal);
        foreach (INamedTypeSymbol contract in mono.AllInterfaces.Where(IsPublicType))
        {
            if (!nativeInterfaces.Contains(TypeText(contract, mapped: true, key: true)))
                reasons.Add($"does not implement '{TypeText(contract, mapped: true, key: false)}'");
        }
        return reasons;
    }

    private void CheckMembers(INamedTypeSymbol mono, INamedTypeSymbol counterpart)
    {
        ISymbol[] members = mono.GetMembers()
            .Where(member => member is not INamedTypeSymbol && IsVisibleMember(member, mono))
            .OrderBy(DocumentationId, StringComparer.Ordinal)
            .ToArray();
        comparedMembers += members.Length;
        var candidates = members.ToDictionary(member => member, member => Candidates(counterpart, member),
            SymbolEqualityComparer.Default);
        var exact = members.ToDictionary(member => member,
            member => candidates[member].Where(candidate => Key(candidate, mapped: false) == Key(member, mapped: true)).ToArray(),
            SymbolEqualityComparer.Default);
        var claimed = exact.Values.SelectMany(match => match).ToHashSet(SymbolEqualityComparer.Default);

        foreach (ISymbol member in members)
        {
            if (exact[member].Length != 0)
            {
                ISymbol counterpartMember = exact[member].FirstOrDefault(candidate =>
                    SymbolEqualityComparer.Default.Equals(candidate.ContainingType, counterpart)) ?? exact[member][0];
                matched.Add(counterpartMember);
                CheckModifiers(member, counterpartMember, mono, counterpart);
                continue;
            }

            ISymbol[] unclaimed = candidates[member].Where(candidate => !claimed.Contains(candidate)).ToArray();
            if (unclaimed.Length == 0)
            {
                Add(PairSurfaceGapCategory.MemberMissing, member, Signature(member, mapped: true),
                    candidates[member].Select(candidate => Signature(candidate, mapped: false, counterpart)).ToImmutableArray(),
                    candidates[member].Length == 0
                        ? "the IL2CPP build has no member with this name"
                        : "every same-named IL2CPP member matches another Mono overload");
                continue;
            }

            Add(PairSurfaceGapCategory.SignatureDiffers, member, Signature(member, mapped: true),
                unclaimed.Select(candidate => Signature(candidate, mapped: false, counterpart)).ToImmutableArray(),
                "no same-named IL2CPP member has the mapped Mono signature");
        }
    }

    /// <summary>Checks what an exact signature match can still differ in: accessibility, accessors and call-site modifiers.</summary>
    private void CheckModifiers(ISymbol mono, ISymbol counterpart, INamedTypeSymbol monoType, INamedTypeSymbol nativeType)
    {
        var narrower = new List<string>();
        var signature = new List<string>();
        var inheritance = new List<string>();
        if (Rank(counterpart.DeclaredAccessibility) < Rank(mono.DeclaredAccessibility))
            narrower.Add(Narrowing(mono.DeclaredAccessibility, counterpart.DeclaredAccessibility));

        void Accessor(IMethodSymbol? monoAccessor, IMethodSymbol? nativeAccessor, string name)
        {
            if (monoAccessor is null || !IsVisibleIn(monoAccessor.DeclaredAccessibility, monoType)) return;
            if (nativeAccessor is null)
            {
                signature.Add($"the IL2CPP build has no {name}");
                return;
            }
            if (Rank(nativeAccessor.DeclaredAccessibility) < Rank(monoAccessor.DeclaredAccessibility))
                narrower.Add($"{name}: " + Narrowing(monoAccessor.DeclaredAccessibility, nativeAccessor.DeclaredAccessibility));
            if (!monoAccessor.IsInitOnly && nativeAccessor.IsInitOnly)
                signature.Add($"the IL2CPP {name} is init-only");
        }

        switch (mono, counterpart)
        {
            case (IPropertySymbol monoProperty, IPropertySymbol nativeProperty):
                Accessor(monoProperty.GetMethod, nativeProperty.GetMethod, "getter");
                Accessor(monoProperty.SetMethod, nativeProperty.SetMethod, "setter");
                break;
            case (IFieldSymbol monoField, IFieldSymbol nativeField):
                if (monoField.IsConst && !nativeField.IsConst)
                    signature.Add("const in the Mono build only, so it cannot be used in constant expressions");
                else if (!monoField.IsConst && !monoField.IsReadOnly && (nativeField.IsConst || nativeField.IsReadOnly))
                    signature.Add("writable in the Mono build, read-only in the IL2CPP build");
                break;
            case (IMethodSymbol monoMethod, IMethodSymbol nativeMethod):
                if (monoMethod.IsExtensionMethod && !nativeMethod.IsExtensionMethod)
                    signature.Add("an extension method in the Mono build only");
                foreach (var (monoParameter, nativeParameter) in monoMethod.Parameters.Zip(nativeMethod.Parameters))
                {
                    if (monoParameter.IsParams && !nativeParameter.IsParams)
                        signature.Add($"parameter '{monoParameter.Name}' is params in the Mono build only");
                    if (monoParameter.IsOptional && !nativeParameter.IsOptional)
                        signature.Add($"parameter '{monoParameter.Name}' is optional in the Mono build only");
                }
                break;
        }

        if (IsDerivableClass(monoType) && !mono.IsStatic && mono is not IFieldSymbol &&
            mono is not IMethodSymbol { MethodKind: MethodKind.Constructor })
        {
            if (Overridable(mono) && !Overridable(counterpart))
                inheritance.Add("overridable in the Mono build only");
            if (counterpart.IsAbstract && !mono.IsAbstract)
                inheritance.Add("abstract in the IL2CPP build only, so derived consumers must override it");
        }

        string expected = Signature(mono, mapped: true);
        ImmutableArray<string> actual = [Signature(counterpart, mapped: false, nativeType)];
        if (narrower.Count != 0)
            Add(PairSurfaceGapCategory.AccessibilityNarrower, mono, expected, actual, string.Join("; ", narrower));
        if (signature.Count != 0)
            Add(PairSurfaceGapCategory.SignatureDiffers, mono, expected, actual, string.Join("; ", signature));
        if (inheritance.Count != 0)
            Add(PairSurfaceGapCategory.InheritanceDiffers, mono, expected, actual, string.Join("; ", inheritance));
    }

    /// <summary>
    /// Gets the IL2CPP members a consumer could reach by the Mono member's name: those of the counterpart type at any
    /// accessibility, and the non-private members it inherits.
    /// </summary>
    private static ISymbol[] Candidates(INamedTypeSymbol counterpart, ISymbol member)
    {
        IEnumerable<INamedTypeSymbol> inherited = member is IMethodSymbol { MethodKind: MethodKind.Constructor }
            ? []
            : counterpart.TypeKind == TypeKind.Interface ? counterpart.AllInterfaces : Ancestors(counterpart).Skip(1);
        return counterpart.GetMembers(member.Name).Where(IsComparableKind)
            .Concat(inherited.SelectMany(type => type.GetMembers(member.Name))
                .Where(candidate => IsComparableKind(candidate) && Rank(candidate.DeclaredAccessibility) > 0))
            .ToArray();
    }

    private int CountUnmatched(INamedTypeSymbol type)
    {
        if (!IsVisibleType(type)) return 0;
        if (!matched.Contains(type)) return 1;
        return type.GetMembers().Count(member => member is not INamedTypeSymbol && IsVisibleMember(member, type) && !matched.Contains(member)) +
               type.GetTypeMembers().Sum(CountUnmatched);
    }

    private void Add(PairSurfaceGapCategory category, ISymbol symbol, string expected, ImmutableArray<string> nativeDeclarations, string detail)
    {
        string documentationId = DocumentationId(symbol);
        string id = PairSurfaceComparer.CategoryName(category) + ":" + documentationId;
        gaps[id] = gaps.TryGetValue(id, out PairSurfaceGap? existing)
            ? existing with { Detail = existing.Detail + "; " + detail }
            : new PairSurfaceGap(id, category, documentationId, expected, nativeDeclarations, detail);
    }

    /// <summary>The comparison key of a member: kind, static-ness, generic arity, ref kinds, and mapped types.</summary>
    private string Key(ISymbol member, bool mapped)
    {
        string Type(ITypeSymbol type) => TypeText(type, mapped, key: true);
        string Parameters(ImmutableArray<IParameterSymbol> parameters) =>
            string.Join(",", parameters.Select(parameter => parameter.RefKind + " " + Type(parameter.Type)));
        string scope = member.IsStatic ? "static" : "instance";
        return member switch
        {
            IMethodSymbol method => $"M {scope} `{method.Arity} {method.RefKind} {Type(method.ReturnType)} ({Parameters(method.Parameters)})",
            IPropertySymbol property => $"P {scope} {property.RefKind} {Type(property.Type)} [{Parameters(property.Parameters)}]",
            IFieldSymbol field => $"F {scope} {Type(field.Type)}",
            IEventSymbol @event => $"E {scope} {Type(@event.Type)}",
            _ => member.Kind.ToString(),
        };
    }

    /// <summary>
    /// Renders a type for comparison (<paramref name="key"/>) or display. Mono types are mapped when <paramref name="mapped"/>:
    /// the library's own types keep their names, other types go through <see cref="MetadataSymbolMap.Resolve"/>.
    /// </summary>
    private string TypeText(ITypeSymbol type, bool mapped, bool key)
    {
        switch (type)
        {
            case ITypeParameterSymbol parameter:
                if (!key) return parameter.Name;
                return parameter.TypeParameterKind == TypeParameterKind.Method
                    ? "!!" + parameter.Ordinal
                    : "!" + (parameter.DeclaringType is { } owner ? MetadataPath(owner) : "?") + "#" + parameter.Ordinal;
            case IArrayTypeSymbol array:
                return TypeText(array.ElementType, mapped, key) + "[" + new string(',', array.Rank - 1) + "]";
            case IPointerTypeSymbol pointer:
                return TypeText(pointer.PointedAtType, mapped, key) + "*";
            case IDynamicTypeSymbol:
                return "dynamic";
            case INamedTypeSymbol named:
                return NamedText(named, mapped, key);
            default:
                return type.ToDisplayString();
        }
    }

    private string NamedText(INamedTypeSymbol type, bool mapped, bool key)
    {
        if (type.TypeKind == TypeKind.Error)
        {
            unresolved.Add($"{(mapped ? "Mono" : "IL2CPP")} build references '{type.ToDisplayString()}', which no reference in its list defines");
            return "?" + type.ToDisplayString();
        }
        if (type.IsTupleType && type.TupleUnderlyingType is { } tuple) type = tuple;
        if (Keyword(type.SpecialType) is { } keyword) return keyword;
        if (type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            return TypeText(type.TypeArguments[0], mapped, key) + "?";

        INamespaceSymbol ns = type.ContainingNamespace;
        string name = type.Name;
        string marker = "";
        if (mapped && !SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, author))
        {
            TypeMapping mapping = map.Resolve(type);
            if (mapping.Status is TypeMappingStatus.Missing or TypeMappingStatus.Ambiguous)
            {
                unresolved.Add($"'{type.OriginalDefinition.ToDisplayString()}' has no IL2CPP counterpart ({mapping.Status}: {mapping.Detail})");
                marker = "?";
            }
            else if (mapping is { Status: TypeMappingStatus.Mapped, Target: { } target } && type.ContainingType is null)
            {
                ns = target.ContainingNamespace;
                name = target.Name;
            }
        }

        string prefix = type.ContainingType is { } container
            ? NamedText(container, mapped, key) + "."
            : ns.IsGlobalNamespace ? "" : ns.ToDisplayString() + ".";
        string arguments = type.TypeArguments.Length == 0
            ? ""
            : "<" + string.Join(", ", type.TypeArguments.Select(argument => TypeText(argument, mapped, key))) + ">";
        return marker + prefix + name + arguments;
    }

    private string TypeSignature(INamedTypeSymbol type, bool mapped)
    {
        string kind = type.TypeKind switch
        {
            TypeKind.Interface => "interface",
            TypeKind.Struct => "struct",
            TypeKind.Enum => "enum",
            TypeKind.Delegate => "delegate",
            _ => "class",
        };
        string modifiers = type.TypeKind != TypeKind.Class ? ""
            : type.IsStatic ? "static " : type.IsAbstract ? "abstract " : type.IsSealed ? "sealed " : "";
        var bases = new List<string>();
        if (type.TypeKind == TypeKind.Class && type.BaseType is { SpecialType: not SpecialType.System_Object } baseType)
            bases.Add(TypeText(baseType, mapped, key: false));
        if (type.TypeKind == TypeKind.Enum && type.EnumUnderlyingType is { } underlying)
            bases.Add(TypeText(underlying, mapped, key: false));
        bases.AddRange(type.Interfaces.Where(IsPublicType).Select(contract => TypeText(contract, mapped, key: false)));
        return $"{AccessibilityText(type.DeclaredAccessibility)} {modifiers}{kind} {TypeText(type, mapped: false, key: false)}" +
               (bases.Count == 0 ? "" : " : " + string.Join(", ", bases));
    }

    /// <summary>Renders a member declaration; <paramref name="owner"/> marks members inherited from another type.</summary>
    private string Signature(ISymbol member, bool mapped, INamedTypeSymbol? owner = null)
    {
        string Type(ITypeSymbol type) => TypeText(type, mapped, key: false);
        string Parameter(IParameterSymbol parameter) =>
            (parameter.Ordinal == 0 && parameter.ContainingSymbol is IMethodSymbol { IsExtensionMethod: true } ? "this " : "") +
            (parameter.IsParams ? "params " : "") + RefText(parameter.RefKind) + Type(parameter.Type) + " " + parameter.Name +
            (parameter.IsOptional ? " = …" : "");
        string modifiers = (member.IsStatic ? "static " : "") +
            (member.IsAbstract ? "abstract " : member.IsVirtual ? "virtual " : member.IsOverride ? (member.IsSealed ? "sealed override " : "override ") : "");
        string text = member switch
        {
            IMethodSymbol { MethodKind: MethodKind.Constructor } constructor =>
                $"{constructor.ContainingType.Name}({string.Join(", ", constructor.Parameters.Select(Parameter))})",
            IMethodSymbol method =>
                $"{modifiers}{RefText(method.RefKind)}{Type(method.ReturnType)} {method.Name}" +
                (method.Arity == 0 ? "" : "<" + string.Join(", ", method.TypeParameters.Select(parameter => parameter.Name)) + ">") +
                $"({string.Join(", ", method.Parameters.Select(Parameter))})",
            IPropertySymbol property =>
                $"{modifiers}{RefText(property.RefKind)}{Type(property.Type)} " +
                (property.IsIndexer ? $"this[{string.Join(", ", property.Parameters.Select(Parameter))}]" : property.Name) +
                " {" + AccessorText(property.GetMethod, property, "get") + AccessorText(property.SetMethod, property, "set") + " }",
            IFieldSymbol field =>
                $"{(field.IsConst ? "const " : field.IsStatic ? "static " : "")}{(field.IsReadOnly ? "readonly " : "")}{Type(field.Type)} {field.Name}",
            IEventSymbol @event => $"{modifiers}event {Type(@event.Type)} {@event.Name}",
            _ => member.ToDisplayString(),
        };
        string inherited = owner is not null && member.ContainingType is { } declaring &&
                           !SymbolEqualityComparer.Default.Equals(declaring, owner)
            ? $" (inherited from {TypeText(declaring, mapped: false, key: false)})"
            : "";
        return AccessibilityText(member.DeclaredAccessibility) + " " + text + inherited;
    }

    private static string AccessorText(IMethodSymbol? accessor, IPropertySymbol property, string name)
    {
        if (accessor is null) return "";
        string accessibility = accessor.DeclaredAccessibility == property.DeclaredAccessibility
            ? "" : AccessibilityText(accessor.DeclaredAccessibility) + " ";
        return " " + accessibility + (accessor.IsInitOnly ? "init" : name) + ";";
    }

    private static IEnumerable<INamedTypeSymbol> TopLevelTypes(INamespaceSymbol ns) =>
        ns.GetTypeMembers().OrderBy(type => type.MetadataName, StringComparer.Ordinal)
            .Concat(ns.GetNamespaceMembers().OrderBy(child => child.Name, StringComparer.Ordinal).SelectMany(TopLevelTypes));

    private static IEnumerable<INamedTypeSymbol> Ancestors(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
            yield return current;
    }

    private static bool IsVisibleType(INamedTypeSymbol type) =>
        !type.Name.Contains('<') && !HasCompilerGenerated(type) &&
        (type.ContainingType is { } container ? IsVisibleIn(type.DeclaredAccessibility, container) : type.DeclaredAccessibility == Accessibility.Public);

    private static bool IsVisibleMember(ISymbol member, INamedTypeSymbol container)
    {
        if (member.IsImplicitlyDeclared || member.Name.Contains('<') || !IsComparableKind(member)) return false;
        if (member is IFieldSymbol { IsConst: false } field && field.ContainingType.TypeKind == TypeKind.Enum) return false;
        return IsVisibleIn(member.DeclaredAccessibility, container) && !HasCompilerGenerated(member);
    }

    private static bool IsComparableKind(ISymbol member) => member switch
    {
        IMethodSymbol method => method.MethodKind is MethodKind.Ordinary or MethodKind.Constructor or
            MethodKind.UserDefinedOperator or MethodKind.Conversion or MethodKind.DelegateInvoke,
        IPropertySymbol or IFieldSymbol or IEventSymbol => true,
        _ => false,
    };

    // Protected members of a sealed type cannot be reached from another assembly.
    private static bool IsVisibleIn(Accessibility accessibility, INamedTypeSymbol container) =>
        accessibility == Accessibility.Public ||
        accessibility is Accessibility.Protected or Accessibility.ProtectedOrInternal && !container.IsSealed;

    private static bool IsPublicType(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
            if (current.DeclaredAccessibility != Accessibility.Public) return false;
        return true;
    }

    private static bool IsDerivableClass(INamedTypeSymbol type) =>
        type.TypeKind == TypeKind.Class && !type.IsSealed && !type.IsStatic;

    private static bool IsImplementable(INamedTypeSymbol type) => type.TypeKind == TypeKind.Interface || IsDerivableClass(type);

    private static bool Overridable(ISymbol member) => member.IsAbstract || member.IsVirtual || member.IsOverride && !member.IsSealed;

    private static bool HasCompilerGenerated(ISymbol symbol) =>
        symbol.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == CompilerGenerated);

    private static int Rank(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Public => 2,
        Accessibility.Protected or Accessibility.ProtectedOrInternal => 1,
        _ => 0,
    };

    private static string Narrowing(Accessibility mono, Accessibility native) =>
        $"{AccessibilityText(mono)} in the Mono build, {AccessibilityText(native)} in the IL2CPP build";

    private static string AccessibilityText(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Public => "public",
        Accessibility.Protected => "protected",
        Accessibility.ProtectedOrInternal => "protected internal",
        Accessibility.ProtectedAndInternal => "private protected",
        Accessibility.Internal => "internal",
        Accessibility.Private => "private",
        _ => "",
    };

    private static string RefText(RefKind kind) => kind switch
    {
        RefKind.Ref => "ref ",
        RefKind.Out => "out ",
        RefKind.In => "in ",
        RefKind.RefReadOnlyParameter => "ref readonly ",
        _ => "",
    };

    private static string? Keyword(SpecialType type) => type switch
    {
        SpecialType.System_Object => "object",
        SpecialType.System_Void => "void",
        SpecialType.System_Boolean => "bool",
        SpecialType.System_Char => "char",
        SpecialType.System_SByte => "sbyte",
        SpecialType.System_Byte => "byte",
        SpecialType.System_Int16 => "short",
        SpecialType.System_UInt16 => "ushort",
        SpecialType.System_Int32 => "int",
        SpecialType.System_UInt32 => "uint",
        SpecialType.System_Int64 => "long",
        SpecialType.System_UInt64 => "ulong",
        SpecialType.System_Decimal => "decimal",
        SpecialType.System_Single => "float",
        SpecialType.System_Double => "double",
        SpecialType.System_String => "string",
        _ => null,
    };

    private static string MetadataPath(INamedTypeSymbol type) => type.ContainingType is { } container
        ? MetadataPath(container) + "+" + type.MetadataName
        : type.ContainingNamespace.IsGlobalNamespace ? type.MetadataName : type.ContainingNamespace.ToDisplayString() + "." + type.MetadataName;

    private static string DocumentationId(ISymbol symbol) => symbol.GetDocumentationCommentId() ?? symbol.ToDisplayString();
}
