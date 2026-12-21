using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace LiveTests.Runner;

/// <summary>
/// The settings files a game starts with. RimWorld keeps a mod's settings in Config/Mod_&lt;folder&gt;_&lt;class&gt;.xml,
/// named for the folder the game loads the mod from and the mod's <c>Verse.Mod</c> class, which is found in its
/// assemblies. A key names the mod by package ID, or as &lt;package ID&gt;:&lt;class&gt; when it has several such classes.
/// </summary>
internal static class ModConfigs
{
    /// <summary>Splits &lt;mod&gt;=&lt;file&gt;, as --client-config takes it.</summary>
    public static (string Mod, string File) ParseOption(string value)
    {
        var at = value.IndexOf('=');
        if (at <= 0 || at == value.Length - 1)
            throw new SetupException($"--client-config takes <mod>=<file>, such as author.mod=Mod_settings.xml, not {value}");
        return (value[..at].Trim(), value[(at + 1)..].Trim());
    }

    /// <summary>
    /// The Config file names and contents for settings keyed by package ID (or &lt;package ID&gt;:&lt;class&gt;), for
    /// mods loaded from <paramref name="folders"/>: the folder each package ID is loaded from, and its source folder.
    /// </summary>
    public static Dictionary<string, string> Files(IReadOnlyDictionary<string, string> settings,
        IReadOnlyDictionary<string, (string Loaded, string Source)> folders)
    {
        var files = new Dictionary<string, string>();
        foreach (var (key, contents) in settings)
        {
            var colon = key.IndexOf(':');
            var packageId = PackageIds.Normalize(colon < 0 ? key : key[..colon]);
            if (!folders.TryGetValue(packageId, out var folder))
                throw new SetupException($"Settings are given for {packageId}, which the suite does not load");
            var handle = colon >= 0 ? key[(colon + 1)..] : OnlyHandle(packageId, folder.Source);
            files[FileName(folder.Loaded, handle)] = contents;
        }
        return files;
    }

    private static string OnlyHandle(string packageId, string source)
    {
        var handles = Handles(source);
        return handles.Count switch
        {
            1 => handles[0],
            0 => throw new SetupException($"{packageId} has no Mod class, so no settings of its own"),
            _ => throw new SetupException($"{packageId} has several Mod classes; name one as {packageId}:<class>, of "
                + string.Join(", ", handles)),
        };
    }

    /// <summary>As <c>LoadedModManager.GetSettingsFilename</c> names it.</summary>
    public static string FileName(string folder, string handle) => Sanitize($"Mod_{folder}_{handle}.xml");

    // GenText.SanitizeFilename: each run of characters it rejects becomes one underscore.
    private static string Sanitize(string name) =>
        string.Join("_", name.Split([.. Path.GetInvalidFileNameChars(), .. "/\\{}<>:*|!@#$%^&*?"], StringSplitOptions.RemoveEmptyEntries))
            .TrimEnd('.');

    /// <summary>
    /// The names of the classes deriving directly from Verse.Mod in the assemblies RimWorld 1.7 loads from a mod folder:
    /// the 1.7 folders of its LoadFolders.xml, or else its root, Common and 1.7 folders. A mod whose assemblies lie
    /// elsewhere is searched whole.
    /// </summary>
    public static List<string> Handles(string modFolder)
    {
        var loaded = LoadFolders(modFolder).Select(f => Path.Combine(f, "Assemblies")).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.dll")).ToList();
        return HandlesIn(loaded.Count > 0 ? loaded : Directory.EnumerateFiles(modFolder, "*.dll", SearchOption.AllDirectories));
    }

    private static IEnumerable<string> LoadFolders(string modFolder)
    {
        var file = Path.Combine(modFolder, "LoadFolders.xml");
        var listed = File.Exists(file)
            ? System.Xml.Linq.XDocument.Load(file).Root?.Elements()
                .FirstOrDefault(e => e.Name.LocalName.Equals("v1.7", StringComparison.OrdinalIgnoreCase))?.Elements("li")
                .Select(li => li.Value.Trim().TrimStart('/', '\\')).ToList()
            : null;
        return (listed ?? ["", "Common", "1.7"]).Select(f => Path.Combine(modFolder, f));
    }

    private static List<string> HandlesIn(IEnumerable<string> dlls)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var dll in dlls)
        {
            try
            {
                using var stream = File.OpenRead(dll);
                using var pe = new PEReader(stream);
                if (!pe.HasMetadata) continue;
                var reader = pe.GetMetadataReader();
                foreach (var handle in reader.TypeDefinitions)
                {
                    var type = reader.GetTypeDefinition(handle);
                    if (!type.Attributes.HasFlag(System.Reflection.TypeAttributes.Abstract) && IsVerseMod(reader, type.BaseType))
                        names.Add(reader.GetString(type.Name));
                }
            }
            catch (BadImageFormatException)
            {
                // A native library.
            }
        }
        return names.ToList();
    }

    private static bool IsVerseMod(MetadataReader reader, EntityHandle baseType)
    {
        if (baseType.IsNil) return false;
        var (ns, name) = baseType.Kind switch
        {
            HandleKind.TypeReference => (reader.GetTypeReference((TypeReferenceHandle)baseType).Namespace,
                reader.GetTypeReference((TypeReferenceHandle)baseType).Name),
            HandleKind.TypeDefinition => (reader.GetTypeDefinition((TypeDefinitionHandle)baseType).Namespace,
                reader.GetTypeDefinition((TypeDefinitionHandle)baseType).Name),
            _ => (default(StringHandle), default(StringHandle)),
        };
        return !name.IsNil && reader.GetString(ns) == "Verse" && reader.GetString(name) == "Mod";
    }
}
