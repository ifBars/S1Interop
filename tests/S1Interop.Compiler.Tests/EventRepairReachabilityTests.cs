using Microsoft.CodeAnalysis;

namespace S1Interop.Compiler.Tests;

internal static class EventRepairReachabilityTests
{
    private const string Failed = "{ throw new System.NotSupportedException(\"Method unstripping failed\"); }";

    public static void Run()
    {
        byte[] author = CompilationSupport.Emit("Audio", """
            using System;
            public class Clip { public event Action Read; }
            public static class Settings { public static event Action Changed; }
            public class Mixer { public event Action Muted; }
            """);
        byte[] target = CompilationSupport.Emit("Audio", $$"""
            using System;
            public class Clip {
                public Action Read { get; set; }
                public void add_Read(Action value) {{Failed}}
                public void remove_Read(Action value) {{Failed}}
                public static Clip Create(Action read) { var clip = new Clip(); clip.add_Read(read); return clip; }
            }
            public static class Settings {
                public static Action Changed { get; set; }
                public static void add_Changed(Action value) {{Failed}}
                public static void remove_Changed(Action value) {{Failed}}
                public static int Volume => 1;
            }
            public class Mixer {
                public Action Muted { get; set; }
                public void add_Muted(Action value) {{Failed}}
                public void remove_Muted(Action value) {{Failed}}
            }
            public abstract class Channel { public abstract void Attach(Action callback); }
            public class MixerChannel : Channel { public override void Attach(Action callback) { new Mixer().add_Muted(callback); } }
            public class Unrelated { public virtual void Attach(Action callback) { Settings.add_Changed(callback); } }
            """);
        var audio = MetadataReference.CreateFromImage(target);
        byte[] library = Emit("Library", "public static class Library { public static void Stop(System.Action callback) => Settings.remove_Changed(callback); }", audio);
        var images = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["Audio"] = target, ["Library"] = library };
        AtomicEventRepairPlan[] plans = [AtomicEventRepairPlan.Create(author, target)];
        Require(plans[0].Accessors.Count == 6, "The fixture must plan every failed accessor.");

        Expect("a mod that uses none of the events", "public static int Run() => Settings.Volume;");
        Expect("a direct subscription", "public static void Run() => Settings.add_Changed(null);", "add_Changed");
        Expect("a wrapper method that subscribes internally", "public static void Run() => Clip.Create(null);", "add_Read");
        Expect("a delegate to an accessor", "public static System.Action<System.Action> Run() => new Clip().remove_Read;", "remove_Read");
        Expect("a virtual call", "public static void Run(Channel channel) => channel.Attach(null);", "add_Muted");
        Expect("a call through another assembly", "public static void Run() => Library.Stop(null);", "remove_Changed");

        var broken = CompilationSupport.Create("Probe", "public static class Probe { public static int Run() => Missing.Value; }",
            CompilationSupport.PlatformReferences);
        Require(ReferenceEquals(EventRepairPreparation.Reachable(plans, broken, images), plans), "Source that does not emit must keep every plan.");

        void Expect(string scenario, string member, params string[] accessors)
        {
            var mod = CompilationSupport.Create("Probe", "public static class Probe { " + member + " }",
                CompilationSupport.PlatformReferences.Add(audio).Add(MetadataReference.CreateFromImage(library)));
            var selected = EventRepairPreparation.Reachable(plans, mod, images);
            string[] actual = selected.SelectMany(plan => plan.Accessors).Select(a => (a.Add ? "add_" : "remove_") + a.FieldName).ToArray();
            Require(actual.SequenceEqual(accessors) && selected.Count == (accessors.Length == 0 ? 0 : 1),
                $"Expected [{string.Join(", ", accessors)}] for {scenario}, got [{string.Join(", ", actual)}].");
        }
    }

    private static byte[] Emit(string name, string source, MetadataReference reference)
    {
        using var stream = new MemoryStream();
        var result = CompilationSupport.Create(name, source, CompilationSupport.PlatformReferences.Add(reference)).Emit(stream);
        Require(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return stream.ToArray();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
