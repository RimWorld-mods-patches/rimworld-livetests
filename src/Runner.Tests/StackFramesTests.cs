using NUnit.Framework;

namespace LiveTests.Runner.Tests;

/// <summary>The type the "attribute" action resolves for each shape of frame a log or a desync trace holds.</summary>
public class StackFramesTests
{
    // The types the "game" has loaded; MyMod is a namespace, never a type.
    private static readonly HashSet<string> Loaded =
    [
        "Verse.Thing", "MyMod.Comp", "MyMod.Comp+<>c", "MyMod.Comp+<Work>d__3", "MyMod.Outer+Inner", "MyMod.Box`1",
        "MyMod.Patches.Thing_Tick",
    ];

    private static string? TypeOf(string frame)
    {
        return StackFrames.TypeName(frame, Loaded.Contains);
    }

    [TestCase("at MyMod.Comp.CompTick () [0x00012] in <abc>:0", "MyMod.Comp")]
    [TestCase("  at MyMod.Comp.CompTick () [0x00012] in <abc>:0", "MyMod.Comp")]
    [TestCase("at Verse.Thing.Tick ()", "Verse.Thing")]
    public void ExceptionFrame(string frame, string type)
    {
        Assert.That(TypeOf(frame), Is.EqualTo(type));
    }

    [TestCase("(wrapper dynamic-method) Verse.Thing.Verse.Thing.Tick_Patch1(Verse.Thing)", "Verse.Thing")]
    [TestCase("at (wrapper dynamic-method) Verse.Thing.Verse.Thing.Tick_Patch1(Verse.Thing)", "Verse.Thing")]
    [TestCase("(wrapper managed-to-native) MyMod.Comp.Native(intptr)", "MyMod.Comp")]
    [TestCase("at (wrapper remoting-invoke-with-check) MyMod.Comp.CompTick ()", "MyMod.Comp")]
    public void WrapperFrame(string frame, string type)
    {
        Assert.That(TypeOf(frame), Is.EqualTo(type));
    }

    [TestCase("MyMod.Comp.Void CompTick()", "MyMod.Comp")]
    [TestCase("MyMod.Comp.Boolean TryWork(Verse.Thing, Int32 ByRef)", "MyMod.Comp")]
    [TestCase("MyMod.Patches.Thing_Tick.Void Postfix(Verse.Thing)", "MyMod.Patches.Thing_Tick")]
    public void DesyncTraceFrame(string frame, string type)
    {
        Assert.That(TypeOf(frame), Is.EqualTo(type));
    }

    [TestCase("MyMod.Comp:CompTick ()", "MyMod.Comp")]
    [TestCase("MyMod.Outer/Inner:Run (Verse.Thing)", "MyMod.Outer+Inner")]
    public void UnityFrame(string frame, string type)
    {
        Assert.That(TypeOf(frame), Is.EqualTo(type));
    }

    [TestCase("at MyMod.Outer+Inner.Run ()", "MyMod.Outer+Inner")]
    [TestCase("at MyMod.Outer/Inner.Run ()", "MyMod.Outer+Inner")]
    public void NestedType(string frame, string type)
    {
        Assert.That(TypeOf(frame), Is.EqualTo(type));
    }

    [TestCase("at MyMod.Comp+<>c.<CompTick>b__1_0 (Verse.Thing t)", "MyMod.Comp+<>c")]
    [TestCase("at MyMod.Comp+<Work>d__3.MoveNext ()", "MyMod.Comp+<Work>d__3")]
    [TestCase("MyMod.Comp+<>c.Boolean <CompTick>b__1_0(Verse.Thing)", "MyMod.Comp+<>c")]
    public void CompilerGeneratedType(string frame, string type)
    {
        Assert.That(TypeOf(frame), Is.EqualTo(type));
    }

    [TestCase("at MyMod.Box`1[T].Open ()", "MyMod.Box`1")]
    [TestCase("at MyMod.Box`1[System.Collections.Generic.List`1[Verse.Thing]].Open ()", "MyMod.Box`1")]
    public void GenericType(string frame, string type)
    {
        Assert.That(TypeOf(frame), Is.EqualTo(type));
    }

    [TestCase("at MyMod.Missing.Run ()")]
    [TestCase("at MyMod.Run ()")]
    [TestCase("(wrapper dynamic-method) DMD<Tick>(Verse.Thing)")]
    [TestCase("")]
    public void NoLoadedType(string frame)
    {
        // "MyMod.Run" would need the namespace "MyMod" to be a type: a bare segment never matches.
        Assert.That(TypeOf(frame), Is.Null);
    }
}
