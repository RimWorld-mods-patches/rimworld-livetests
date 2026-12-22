#nullable enable
using System;
using System.Reflection;

namespace LiveTests;

// How the designate action builds a designator and sets its fields. Without RimWorld types, so the runner's tests compile
// this file too and test it outside the game: the def's type is passed in.
internal static class DesignatorArguments
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>
    /// The constructor of designator type "designator": with a def, the one taking a single "defType" (BuildableDef), as
    /// Designator_Build's; without, the parameterless one. A type without the one needed is refused, with its name.
    /// </summary>
    public static ConstructorInfo Constructor(Type designator, bool withDef, Type defType)
    {
        if (designator.IsAbstract) throw new InvalidOperationException($"{designator.FullName} is abstract");
        if (!withDef)
            return designator.GetConstructor(Instance, null, Type.EmptyTypes, null)
                ?? throw new InvalidOperationException($"{designator.FullName} needs \"def\": it has no parameterless constructor");
        return designator.GetConstructor(Instance, null, [defType], null)
            ?? throw new InvalidOperationException($"{designator.FullName} has no constructor taking a {defType.Name}; drop \"def\"");
    }

    /// <summary>The field "name" of the type or of a base type, private ones included, or null.</summary>
    public static FieldInfo? Field(Type type, string name)
    {
        for (var declaring = type; declaring != null; declaring = declaring.BaseType)
            if (declaring.GetField(name, Instance | BindingFlags.Static | BindingFlags.DeclaredOnly) is { } field) return field;
        return null;
    }

    /// <summary>
    /// The instance method that sets field "name": "Set" and the capitalised name, with one parameter of exactly the
    /// field's type, such as Designator_Build.SetStuffDef. The designate action calls it in place of writing the field.
    /// </summary>
    public static MethodInfo? Setter(Type type, string name, Type fieldType)
    {
        if (name.Length == 0) return null;
        var setter = type.GetMethod("Set" + char.ToUpperInvariant(name[0]) + name.Substring(1), Instance, null, [fieldType], null);
        return setter != null && setter.GetParameters()[0].ParameterType == fieldType ? setter : null;
    }
}
