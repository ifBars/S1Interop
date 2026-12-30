using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace S1Interop.Compiler.Tests;

/// <summary>
/// Runs a mod's generated repair initializer against a wrapper image other than the one it was built with. Players
/// generate their own wrappers, so the same game has different module IDs, hashes and tokens on every machine.
/// </summary>
/// <remarks>
/// The interop and Harmony contracts are small managed stand-ins that record patches. They cover accessor lookup and
/// module initialization, not native field updates, which need a real installation.
/// </remarks>
internal static class EventRepairInstallTests
{
    private const string FailedBody = "throw new System.NotSupportedException(\"Method unstripping failed\");";

    public static void AcceptsIndependentlyGeneratedWrapper()
    {
        byte[] build = Wrapper(FailedBody);
        byte[] player = Wrapper(FailedBody, "public class Unrelated { public void First() { } public void Second() { } }");
        var plan = Plan(build);
        Require(Plan(player).TargetModuleMvid != plan.TargetModuleMvid &&
            !Plan(player).Accessors.Select(a => a.MetadataToken).SequenceEqual(plan.Accessors.Select(a => a.MetadataToken)),
            "The fixture wrappers must differ in module ID and tokens.");
        Require(Load(plan, player) == "add_Changed,remove_Changed", "Repairs did not install on an independently generated wrapper.");
        Require(Load(plan, build) == "add_Changed,remove_Changed", "Repairs did not install on the build machine's wrapper.");
    }

    public static void LeavesWorkingAccessorsAlone() =>
        Require(Load(Plan(Wrapper(FailedBody)), Wrapper("Changed = value;")) == "",
            "An accessor that the installed wrapper restored itself was patched.");

    public static void RejectsMissingAccessor()
    {
        var plan = Plan(Wrapper(FailedBody));
        byte[] changed = Emit("WrapperFixture", """
            namespace Game {
                public class Callback : Il2CppSystem.Delegate { }
                public class OtherCallback : Il2CppSystem.Delegate { }
                public class Events : Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase {
                    public OtherCallback Changed { get; set; }
                    public void add_Changed(OtherCallback value) { throw new System.NotSupportedException("Method unstripping failed"); }
                }
            }
            """, Interop);
        try { Load(plan, changed); }
        catch (Exception exception) when (exception.GetBaseException() is InvalidOperationException failure &&
            failure.Message.StartsWith("S1IC040:", StringComparison.Ordinal) &&
            failure.Message.Contains("Game.Events", StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("A wrapper without the planned accessor signature was accepted.");
    }

    private static readonly byte[] Interop = CompilationSupport.Emit("InteropContract", """
        using System;
        using System.Collections.Generic;
        using System.Reflection;
        namespace Il2CppInterop.Runtime.InteropTypes { public class Il2CppObjectBase { } }
        namespace Il2CppSystem {
            public class Delegate : Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase {
                public static Delegate Combine(Delegate a, Delegate b) => throw new NotImplementedException();
                public static Delegate Remove(Delegate a, Delegate b) => throw new NotImplementedException();
            }
        }
        namespace Il2CppSystem.Threading { public class Interlocked { } }
        namespace Il2CppInterop.Runtime {
            public static class Il2CppClassPointerStore {
                private static readonly List<object> Known = new List<object>();
                public static IntPtr GetNativeClassPointer(Type type) => Id(type);
                internal static IntPtr Id(object value) {
                    if (!Known.Contains(value)) Known.Add(value);
                    return (IntPtr)(Known.IndexOf(value) + 1);
                }
                internal static object Get(IntPtr pointer) => Known[(int)pointer - 1];
            }
            public class Il2CppException { public static void RaiseExceptionIfNecessary(IntPtr exception) { } }
            public static unsafe class IL2CPP {
                private static PropertyInfo Field(IntPtr field) => (PropertyInfo)Il2CppClassPointerStore.Get(field);
                public static IntPtr il2cpp_domain_get() => (IntPtr)1;
                public static IntPtr il2cpp_thread_current() => (IntPtr)1;
                public static IntPtr il2cpp_class_get_field_from_name(IntPtr klass, string name) {
                    var property = ((Type)Il2CppClassPointerStore.Get(klass)).GetProperty(name,
                        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    return property == null ? IntPtr.Zero : Il2CppClassPointerStore.Id(property);
                }
                public static IntPtr il2cpp_field_get_parent(IntPtr field) => Il2CppClassPointerStore.Id(Field(field).DeclaringType);
                public static int il2cpp_field_get_flags(IntPtr field) => Field(field).GetGetMethod(true).IsStatic ? 0x11 : 0x1;
                public static uint il2cpp_field_get_offset(IntPtr field) => 16;
                public static IntPtr il2cpp_field_get_type(IntPtr field) => Il2CppClassPointerStore.Id(Field(field).PropertyType);
                public static IntPtr il2cpp_class_from_type(IntPtr type) => type;
                public static IntPtr GetIl2CppMethod(IntPtr klass, bool generic, string name, string result, params string[] parameters) => (IntPtr)1000;
                public static uint il2cpp_method_get_param_count(IntPtr method) => 3;
                public static IntPtr il2cpp_method_get_return_type(IntPtr method) => (IntPtr)2000;
                public static IntPtr il2cpp_method_get_param(IntPtr method, uint index) => (IntPtr)(index == 0 ? 2001 : 2000);
                public static string il2cpp_type_get_name_(IntPtr type) => (int)type == 2001 ? "System.Object&" : "System.Object";
                public static void il2cpp_runtime_class_init(IntPtr klass) { }
                public static IntPtr il2cpp_runtime_invoke(IntPtr method, IntPtr instance, void** arguments, ref IntPtr exception) => throw new NotImplementedException();
                public static IntPtr Il2CppObjectBaseToPtr(InteropTypes.Il2CppObjectBase value) => throw new NotImplementedException();
                public static IntPtr Il2CppObjectBaseToPtrNotNull(InteropTypes.Il2CppObjectBase value) => throw new NotImplementedException();
            }
        }
        namespace Il2CppInterop.Runtime.Runtime {
            public static class Il2CppObjectPool { public static T Get<T>(IntPtr pointer) => throw new NotImplementedException(); }
        }
        namespace HarmonyLib {
            public class HarmonyMethod { public HarmonyMethod(MethodInfo method) { if (method == null) throw new ArgumentNullException(nameof(method)); } }
            public class Harmony {
                public static readonly List<string> Patched = new List<string>();
                public Harmony(string id) { }
                public void Patch(MethodBase original, HarmonyMethod prefix = null) { Patched.Add(original.Name); }
                public void Unpatch(MethodBase original, MethodInfo patch) { Patched.Remove(original.Name); }
            }
        }
        """);

    private static readonly byte[] Runtime = Emit("RepairRuntime",
        [NativeEventRepairSource.CreateTree(new CSharpParseOptions(LanguageVersion.CSharp9), default)], Interop);

    private static AtomicEventRepairPlan Plan(byte[] wrapper)
    {
        var plan = AtomicEventRepairPlan.Create(CompilationSupport.Emit("AuthorFixture", """
            namespace Game {
                public delegate void Callback();
                public class Events { public event Callback Changed; }
            }
            """), wrapper);
        Require(plan.Accessors.Count == 2, "The fixture must plan both event accessors.");
        return plan;
    }

    private static byte[] Wrapper(string body, string leadingTypes = "") => Emit("WrapperFixture", $$"""
        namespace Game {
            {{leadingTypes}}
            public class Callback : Il2CppSystem.Delegate { }
            public class Events : Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase {
                public Callback Changed { get; set; }
                public void add_Changed(Callback value) { {{body}} }
                public void remove_Changed(Callback value) { {{body}} }
            }
        }
        """, Interop);

    /// <summary>Loads a mod carrying the plan's initializer next to the given wrapper; returns the patched accessors.</summary>
    private static string Load(AtomicEventRepairPlan plan, byte[] wrapper)
    {
        var options = new CSharpParseOptions(LanguageVersion.Latest);
        byte[] mod = Emit("Probe",
            [
                CSharpSyntaxTree.ParseText("""
                    public static class Probe { public static string Run() {
                        HarmonyLib.Harmony.Patched.Sort(string.CompareOrdinal);
                        return string.Join(",", HarmonyLib.Harmony.Patched);
                    } }
                    """, options),
                EventRepairPreparation.Initializer([plan], options)
            ], Interop, Runtime);
        var context = new AssemblyLoadContext("EventRepairInstall", isCollectible: true);
        try
        {
            foreach (byte[] image in new[] { Interop, Runtime, wrapper }) context.LoadFromStream(new MemoryStream(image));
            return (string)context.LoadFromStream(new MemoryStream(mod)).GetType("Probe")!.GetMethod("Run")!.Invoke(null, null)!;
        }
        finally { context.Unload(); }
    }

    private static byte[] Emit(string name, string source, params byte[][] references) =>
        Emit(name, [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))], references);

    private static byte[] Emit(string name, SyntaxTree[] trees, params byte[][] references)
    {
        using var stream = new MemoryStream();
        var result = CSharpCompilation.Create(name, trees,
            CompilationSupport.PlatformReferences.AddRange(references.Select(image => MetadataReference.CreateFromImage(image))),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)).Emit(stream);
        Require(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return stream.ToArray();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
