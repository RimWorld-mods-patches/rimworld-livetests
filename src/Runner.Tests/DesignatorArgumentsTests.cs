using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class DesignatorArgumentsTests
{
    // Stand-ins for BuildableDef and its subclasses, and for designators with each kind of constructor.
    private class BuildableDef;

    private class ThingDef : BuildableDef;

    private class Plain
    {
        private Plain()
        {
        }
    }

    private class Build
    {
        private ThingDef? stuffDef;

        public ThingDef? Stuff => stuffDef;

        public bool SetterCalled { get; private set; }

        public Build(BuildableDef def)
        {
        }

        public void SetStuffDef(ThingDef stuffDef)
        {
            this.stuffDef = stuffDef;
            SetterCalled = true;
        }
    }

    private class BuildSubclass(BuildableDef def) : Build(def);

    private class ThingOnly
    {
        public ThingOnly(ThingDef def)
        {
        }
    }

    private abstract class Abstract;

    private class WrongSetter
    {
        public BuildableDef? stuffDef = null;

        public int count = 0;

        public void SetStuffDef(ThingDef stuffDef)
        {
        }

        public void SetCount(long count)
        {
        }
    }

    [Test]
    public void WithoutADefTheParameterlessConstructorIsUsedEvenIfPrivate()
    {
        Assert.That(DesignatorArguments.Constructor(typeof(Plain), false, typeof(BuildableDef)).GetParameters(), Is.Empty);
    }

    [Test]
    public void WithADefTheConstructorTakingABuildableDefIsUsed()
    {
        var constructor = DesignatorArguments.Constructor(typeof(Build), true, typeof(BuildableDef));
        Assert.That(constructor.GetParameters().Select(p => p.ParameterType), Is.EqualTo(new[] { typeof(BuildableDef) }));
        Assert.That(constructor.Invoke([new ThingDef()]), Is.InstanceOf<Build>());
        Assert.That(DesignatorArguments.Constructor(typeof(BuildSubclass), true, typeof(BuildableDef)).DeclaringType, Is.EqualTo(typeof(BuildSubclass)));
    }

    [Test]
    public void ADefForATypeWithNoBuildableDefConstructorIsRefusedWithTheTypeName()
    {
        foreach (var type in new[] { typeof(Plain), typeof(ThingOnly) })
            Assert.That(() => DesignatorArguments.Constructor(type, true, typeof(BuildableDef)),
                Throws.InvalidOperationException.With.Message.EqualTo($"{type.FullName} has no constructor taking a BuildableDef; drop \"def\""));
    }

    [Test]
    public void ATypeThatNeedsADefIsRefusedWithoutOne()
    {
        Assert.That(() => DesignatorArguments.Constructor(typeof(Build), false, typeof(BuildableDef)),
            Throws.InvalidOperationException.With.Message.EqualTo($"{typeof(Build).FullName} needs \"def\": it has no parameterless constructor"));
    }

    [Test]
    public void AnAbstractTypeIsRefused()
    {
        Assert.That(() => DesignatorArguments.Constructor(typeof(Abstract), false, typeof(BuildableDef)),
            Throws.InvalidOperationException.With.Message.EqualTo($"{typeof(Abstract).FullName} is abstract"));
    }

    [Test]
    public void APrivateFieldOfABaseTypeIsFound()
    {
        Assert.That(DesignatorArguments.Field(typeof(BuildSubclass), "stuffDef")?.DeclaringType, Is.EqualTo(typeof(Build)));
        Assert.That(DesignatorArguments.Field(typeof(BuildSubclass), "nothing"), Is.Null);
    }

    [Test]
    public void TheSetterSetsTheFieldOfASubclass()
    {
        var designator = new BuildSubclass(new ThingDef());
        var field = DesignatorArguments.Field(typeof(BuildSubclass), "stuffDef")!;
        var stuff = new ThingDef();
        DesignatorArguments.Setter(typeof(BuildSubclass), "stuffDef", field.FieldType)!.Invoke(designator, [stuff]);
        Assert.That(designator.SetterCalled, Is.True);
        Assert.That(designator.Stuff, Is.SameAs(stuff));
    }

    [Test]
    public void ASetterWhoseParameterIsNotExactlyTheFieldsTypeIsNotUsed()
    {
        Assert.That(DesignatorArguments.Setter(typeof(WrongSetter), "stuffDef", typeof(BuildableDef)), Is.Null);
        Assert.That(DesignatorArguments.Setter(typeof(WrongSetter), "count", typeof(int)), Is.Null);
        Assert.That(DesignatorArguments.Setter(typeof(WrongSetter), "", typeof(int)), Is.Null);
    }
}
