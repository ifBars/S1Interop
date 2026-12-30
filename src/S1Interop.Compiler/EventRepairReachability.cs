using Mono.Cecil;

namespace S1Interop.Compiler;

/// <summary>
/// Limits planned event repairs to the accessors a compiled mod can reach. A repair that cannot install stops the
/// mod from loading, so a mod should only carry the ones it needs.
/// </summary>
public static class EventRepairReachability
{
    /// <summary>
    /// Follows static references from every method of <paramref name="mod"/> through the target images, including
    /// overrides of the virtual methods it finds. Accessors reached only through reflection are not included.
    /// </summary>
    /// <param name="mod">The compiled mod image.</param>
    /// <param name="targets">Original target images by assembly name; assemblies without an image are not followed.</param>
    /// <param name="plans">Plans created from those target images.</param>
    /// <returns>The plans with their reachable accessors, without the plans that have none.</returns>
    public static IReadOnlyList<AtomicEventRepairPlan> Select(byte[] mod, IReadOnlyDictionary<string, byte[]> targets,
        IReadOnlyList<AtomicEventRepairPlan> plans)
    {
        ArgumentNullException.ThrowIfNull(mod);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(plans);
        using var images = new TargetImages(targets);
        using var stream = new MemoryStream(mod, writable: false);
        using var assembly = AssemblyDefinition.ReadAssembly(stream, new ReaderParameters { AssemblyResolver = images });
        var reached = new HashSet<MethodDefinition>();
        var pending = new Queue<MethodDefinition>();
        foreach (var method in assembly.Modules.SelectMany(module => module.GetTypes()).SelectMany(type => type.Methods)) Follow(method);
        ILookup<string, MethodDefinition>? overrides = null;
        while (pending.TryDequeue(out var current))
        {
            // Every method of the mod is already a starting point, so only calls into the targets need their overrides.
            if (current.IsVirtual && current.Module.Assembly != assembly)
            {
                overrides ??= images.All().SelectMany(image => image.Modules).SelectMany(module => module.GetTypes())
                    .SelectMany(type => type.Methods).Where(method => method.IsVirtual).ToLookup(Shape, StringComparer.Ordinal);
                foreach (var candidate in overrides[Shape(current)])
                    if (!reached.Contains(candidate) && Implements(candidate.DeclaringType, current.DeclaringType)) Follow(candidate);
            }
            if (!current.HasBody) continue;
            foreach (var instruction in current.Body.Instructions)
            {
                if (instruction.Operand is MethodReference called) Follow(Resolve(called.Resolve));
                else if (instruction.Operand is FieldReference field) FollowInitializer(Resolve(field.DeclaringType.Resolve));
            }
        }

        return plans.Select(plan =>
        {
            var tokens = reached.Where(method => method.Module.Assembly.Name.FullName == plan.TargetAssembly)
                .Select(method => method.MetadataToken.ToInt32()).ToHashSet();
            return plan with { Accessors = plan.Accessors.Where(accessor => tokens.Contains(accessor.MetadataToken)).ToArray() };
        }).Where(plan => plan.Accessors.Count != 0).ToArray();

        void Follow(MethodDefinition? method)
        {
            if (method is null || !reached.Add(method)) return;
            pending.Enqueue(method);
            FollowInitializer(method.DeclaringType);
        }

        void FollowInitializer(TypeDefinition? type)
        {
            if (type?.Methods.FirstOrDefault(method => method.IsConstructor && method.IsStatic) is { } initializer) Follow(initializer);
        }
    }

    private static string Shape(MethodDefinition method) => method.Name + "/" + method.Parameters.Count;

    private static bool Implements(TypeDefinition type, TypeDefinition contract)
    {
        for (TypeDefinition? current = type; current is not null; current = current.BaseType is { } parent ? Resolve(parent.Resolve) : null)
        {
            if (current == contract) return true;
            if (contract.IsInterface && current.Interfaces.Any(item => Resolve(item.InterfaceType.Resolve) == contract)) return true;
        }
        return false;
    }

    // Framework reference packs and missing dependencies have no image to follow.
    private static T? Resolve<T>(Func<T?> resolve) where T : class
    {
        try { return resolve(); }
        catch (AssemblyResolutionException) { return null; }
    }

    private sealed class TargetImages(IReadOnlyDictionary<string, byte[]> images) : IAssemblyResolver
    {
        private readonly Dictionary<string, AssemblyDefinition> loaded = new(StringComparer.Ordinal);

        public IEnumerable<AssemblyDefinition> All() => images.Keys.Select(name => Load(name)!).ToArray();

        public AssemblyDefinition Resolve(AssemblyNameReference name) => Load(name.Name) ?? throw new AssemblyResolutionException(name);

        public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters) => Resolve(name);

        public void Dispose()
        {
            foreach (var assembly in loaded.Values) assembly.Dispose();
            loaded.Clear();
        }

        private AssemblyDefinition? Load(string name)
        {
            if (loaded.TryGetValue(name, out var assembly)) return assembly;
            if (!images.TryGetValue(name, out byte[]? image)) return null;
            // Cecil reads method bodies on demand, so the stream lives as long as the definition that owns it.
            assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image, writable: false), new ReaderParameters { AssemblyResolver = this });
            loaded.Add(name, assembly);
            return assembly;
        }
    }
}
