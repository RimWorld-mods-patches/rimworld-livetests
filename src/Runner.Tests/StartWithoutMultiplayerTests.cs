using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

/// <summary>
/// The test mod with the multiplayer module also runs in one-game suites, which do not load Multiplayer. RimWorld reads
/// some things of every type at startup, and an error there fails the run. These tests read the same from the built test
/// mod's metadata, which needs neither RimWorld nor Multiplayer.
/// </summary>
public class StartWithoutMultiplayerTests
{
    /// <summary>The path of the built LiveTests.dll. With it set, as in CI, a missing build fails instead of being skipped.</summary>
    private const string TestModVariable = "LIVETESTS_TEST_MOD";

    private static readonly string[] MultiplayerAssemblies = ["Multiplayer", "MultiplayerCommon", "0MultiplayerAPI"];

    [Test]
    public void TheTestModStartsWithoutMultiplayer()
    {
        var given = Environment.GetEnvironmentVariable(TestModVariable);
        var required = !string.IsNullOrEmpty(given);
        var dll = required ? given! : BuiltTestMod();
        var problem = !File.Exists(dll) ? "does not exist"
            : !StartupTypes.References(dll, "Multiplayer") ? "was built without the multiplayer module"
            : null;
        if (problem != null)
        {
            var message = $"{dll} {problem}. Build src/TestMod with -p:LiveTestsModules=multiplayer and -p:MultiplayerAssemblies=<the "
                + $"folder with Multiplayer.dll>, or name such a build in {TestModVariable}.";
            if (required) Assert.Fail(message);
            Assert.Ignore(message);
        }

        Assert.That(StartupTypes.From(dll, MultiplayerAssemblies), Is.Empty,
            $"RimWorld reads these of {dll} at startup, also in a game without Multiplayer. Give a static field the type object, and loop "
            + "over Multiplayer's objects instead of using a lambda, which the compiler keeps in a static field of \"<>c\"");
    }

    [Test]
    public void EverythingRimWorldReadsAtStartupIsFound()
    {
        var found = StartupTypes.From(typeof(Sample).Assembly.Location, ["nunit.framework"])
            .Where(f => f.StartsWith(typeof(Sample).FullName!.Replace('+', '.'), StringComparison.Ordinal))
            .Select(f => f[(typeof(Sample).FullName!.Length + 1)..]).ToArray();
        Assert.That(found, Is.EquivalentTo(new[]
        {
            "Child: base type NUnit.Framework.TestAttribute",
            "Child: interface NUnit.Framework.ITestAction",
            "Marked: attribute NUnit.Framework.CategoryAttribute",
            "Marked.Method: attribute NUnit.Framework.CategoryAttribute",
            "Fields.Plain: static field of type NUnit.Framework.TestDelegate",
            "Fields.InArray: static field of type NUnit.Framework.TestDelegate[]",
            "Fields.InGeneric: static field of type System.Collections.Generic.Dictionary<System.String, NUnit.Framework.TestDelegate[]>",
            "Fields.Value: field of struct type System.Nullable<NUnit.Framework.ActionTargets>",
            "Lambda.<>c.<>9__0_0: static field of type System.Func<NUnit.Framework.TestDelegate, System.Boolean>",
        }));
    }

    private static string BuiltTestMod()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "build", "LiveTests.proj")))
                return Path.Combine(dir.FullName, "artifacts", "testmod", "1.7", "Assemblies", "LiveTests.dll");
        throw new InvalidOperationException("No build/LiveTests.proj above " + AppContext.BaseDirectory);
    }

#pragma warning disable CS0169, CS0649 // Only their metadata is read.
    private static class Sample
    {
        private abstract class Child : TestAttribute, ITestAction
        {
            public ActionTargets Targets => default;
            public void BeforeTest(NUnit.Framework.Interfaces.ITest test) { }
            public void AfterTest(NUnit.Framework.Interfaces.ITest test) { }
        }

        [Category("sample")]
        private class Marked
        {
            [Category("sample")]
            private static void Method() { }

            // Not read: only static methods can be debug actions.
            [Category("sample")]
            private void OnInstance() { }
        }

        private class Fields
        {
            private static TestDelegate? Plain;
            private static TestDelegate[]? InArray;
            private static Dictionary<string, TestDelegate[]>? InGeneric;
            private ActionTargets? Value;
            // Not read before a method uses it.
            private TestDelegate? Instance;
            private static object? Untyped;
        }

        private static class Lambda
        {
            private static bool Any(IEnumerable<TestDelegate> all) => all.Any(d => d != null);
        }
    }
#pragma warning restore CS0169, CS0649
}

/// <summary>
/// The types RimWorld makes the runtime load for each type of a mod's assembly as the game starts. Loading the type itself
/// (GenTypes.AllTypes) needs its base type, its interfaces and the structs and enums among its fields. The searches for
/// attributes need those of types and static methods, and the check for textures (StaticConstructorOnStartupUtility) the type
/// of every static field, generic arguments included. The runtime may load more, such as a generic parameter's constraint.
/// </summary>
internal static class StartupTypes
{
    public static bool References(string dll, string assembly)
    {
        using var file = new PEReader(File.OpenRead(dll));
        var reader = file.GetMetadataReader();
        return reader.AssemblyReferences.Any(r => reader.GetString(reader.GetAssemblyReference(r).Name) == assembly);
    }

    /// <summary>Which of them come from these assemblies: where, and the type.</summary>
    public static List<string> From(string dll, string[] assemblies)
    {
        using var file = new PEReader(File.OpenRead(dll));
        var reader = file.GetMetadataReader();
        var names = new TypeNames(assemblies);
        var found = new List<string>();
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            var name = names.GetTypeFromDefinition(reader, handle, 0).Name;
            Check(name, "base type", Named(type.BaseType));
            foreach (var i in type.GetInterfaceImplementations())
                Check(name, "interface", Named(reader.GetInterfaceImplementation(i).Interface));
            foreach (var a in type.GetCustomAttributes()) Check(name, "attribute", Attribute(a));
            foreach (var m in type.GetMethods())
            {
                var method = reader.GetMethodDefinition(m);
                if ((method.Attributes & MethodAttributes.Static) == 0) continue;
                foreach (var a in method.GetCustomAttributes()) Check($"{name}.{reader.GetString(method.Name)}", "attribute", Attribute(a));
            }

            foreach (var f in type.GetFields())
            {
                var field = reader.GetFieldDefinition(f);
                var fieldType = field.DecodeSignature(names, null);
                var isStatic = (field.Attributes & FieldAttributes.Static) != 0;
                if (isStatic || fieldType.IsValue)
                    Check($"{name}.{reader.GetString(field.Name)}", isStatic ? "static field of type" : "field of struct type", fieldType);
            }
        }

        return found;

        void Check(string where, string what, TypeName type)
        {
            if (type.Found) found.Add($"{where}: {what} {type.Name}");
        }

        TypeName Attribute(CustomAttributeHandle handle)
        {
            var constructor = reader.GetCustomAttribute(handle).Constructor;
            return Named(constructor.Kind == HandleKind.MemberReference
                ? reader.GetMemberReference((MemberReferenceHandle)constructor).Parent
                : reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType());
        }

        TypeName Named(EntityHandle handle) => handle.IsNil ? new("", false) : handle.Kind switch
        {
            HandleKind.TypeDefinition => names.GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0),
            HandleKind.TypeReference => names.GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0),
            _ => names.GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)handle, 0),
        };
    }

    // Found: the type or one of its generic arguments is from the assemblies looked for.
    private sealed record TypeName(string Name, bool Found, bool IsValue = false);

    private sealed class TypeNames(string[] assemblies) : ISignatureTypeProvider<TypeName, object?>
    {
        public TypeName GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeDefinition(handle);
            var outer = type.GetDeclaringType();
            var name = outer.IsNil ? Full(reader, type.Namespace, type.Name)
                : GetTypeFromDefinition(reader, outer, 0).Name + "." + Short(reader, type.Name);
            return new(name, false, IsValueType(rawTypeKind));
        }

        public TypeName GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeReference(handle);
            if (type.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                var outer = GetTypeFromReference(reader, (TypeReferenceHandle)type.ResolutionScope, 0);
                return new(outer.Name + "." + Short(reader, type.Name), outer.Found, IsValueType(rawTypeKind));
            }

            var found = type.ResolutionScope.Kind == HandleKind.AssemblyReference && assemblies.Contains(
                reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name));
            return new(Full(reader, type.Namespace, type.Name), found, IsValueType(rawTypeKind));
        }

        public TypeName GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, context);

        public TypeName GetGenericInstantiation(TypeName type, ImmutableArray<TypeName> arguments) =>
            new($"{type.Name}<{string.Join(", ", arguments.Select(a => a.Name))}>", type.Found || arguments.Any(a => a.Found), type.IsValue);

        public TypeName GetFunctionPointerType(MethodSignature<TypeName> signature) =>
            new("function pointer", signature.ReturnType.Found || signature.ParameterTypes.Any(p => p.Found));

        public TypeName GetModifiedType(TypeName modifier, TypeName type, bool isRequired) => type with { Found = type.Found || modifier.Found };

        public TypeName GetSZArrayType(TypeName type) => new(type.Name + "[]", type.Found);
        public TypeName GetArrayType(TypeName type, ArrayShape shape) => new($"{type.Name}[{new string(',', shape.Rank - 1)}]", type.Found);
        public TypeName GetPointerType(TypeName type) => new(type.Name + "*", type.Found);
        public TypeName GetByReferenceType(TypeName type) => new(type.Name + "&", type.Found);
        public TypeName GetPinnedType(TypeName type) => type;
        public TypeName GetPrimitiveType(PrimitiveTypeCode code) => new("System." + code, false);
        public TypeName GetGenericTypeParameter(object? context, int index) => new("T" + index, false);
        public TypeName GetGenericMethodParameter(object? context, int index) => new("T" + index, false);

        private static bool IsValueType(byte rawTypeKind) => rawTypeKind == (byte)SignatureTypeKind.ValueType;

        private static string Full(MetadataReader reader, StringHandle space, StringHandle name) =>
            space.IsNil ? Short(reader, name) : reader.GetString(space) + "." + Short(reader, name);

        // Without the number of generic parameters: "Func`2" is "Func".
        private static string Short(MetadataReader reader, StringHandle name) => reader.GetString(name).Split('`')[0];
    }
}
