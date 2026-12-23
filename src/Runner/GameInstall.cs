using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace LiveTests.Runner;

internal sealed class SetupException(string message) : Exception(message);

internal sealed record ModFolder(string Path, string PackageId, string Name, string? Version)
{
    public string FolderName => System.IO.Path.GetFileName(Path);

    /// <summary>Reads About/About.xml; null when the folder is not a mod.</summary>
    public static ModFolder? Read(string folder)
    {
        var about = System.IO.Path.Combine(folder, "About", "About.xml");
        if (!File.Exists(about)) return null;
        try
        {
            var root = XDocument.Load(about).Root!;
            string? Field(string name) => root.Elements()
                .FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value.Trim();
            var id = Field("packageId");
            return id == null ? null : new ModFolder(folder, PackageIds.Normalize(id), Field("name") ?? id, Field("modVersion"));
        }
        catch (Exception e) when (e is System.Xml.XmlException or IOException)
        {
            return null;
        }
    }

    /// <summary>Whether About.xml lists the game's major.minor version, as RimWorld checks it.</summary>
    public bool Supports(string gameVersion)
    {
        var wanted = string.Join('.', gameVersion.Split('.', ' ').Take(2));
        try
        {
            var root = XDocument.Load(System.IO.Path.Combine(Path, "About", "About.xml")).Root!;
            return root.Elements().Where(e => e.Name.LocalName.Equals("supportedVersions", StringComparison.OrdinalIgnoreCase))
                .Elements().Any(e => e.Value.Trim() == wanted);
        }
        catch (Exception e) when (e is System.Xml.XmlException or IOException)
        {
            return false;
        }
    }

    public static List<ModFolder> Scan(string modsDir) =>
        Directory.Exists(modsDir)
            ? Directory.EnumerateDirectories(modsDir).Select(Read).OfType<ModFolder>().ToList()
            : [];
}

/// <param name="Root">
/// The folder that holds Version.txt, Data and Mods: the game folder, or on macOS since 1.7.5041 the app bundle in it.
/// </param>
internal sealed record GameInstall(string Root, string Executable, string ModsDir, string Version, IReadOnlyList<ModFolder> Dlc)
{
    public const string SteamAppId = "294100";

    /// <summary>The library's Workshop items for RimWorld, beside steamapps/common; null outside Steam.</summary>
    public string? WorkshopDir =>
        Path.GetFullPath(Path.Combine(IsApp(Root) ? Path.GetDirectoryName(Root)! : Root, "..", "..", "workshop", "content", SteamAppId))
            is var dir && Directory.Exists(dir) ? dir : null;

    /// <summary>
    /// The player's own engine logs. The .NET builds of 1.7 rotate Logs/Player.log of the player's data folder to
    /// Player-prev.log and write a new one even when a game is given -logFile and -savedatafolder. Games are launched
    /// with -NoFileLog, which stops that; a run still keeps a copy of both and puts them back, for a build without it.
    /// </summary>
    public IReadOnlyList<string> PlayerLogs
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var logs = OperatingSystem.IsWindows()
                ? Path.Combine(home, "AppData", "LocalLow", "Ludeon Studios", "RimWorld by Ludeon Studios", "Logs")
                : OperatingSystem.IsMacOS()
                    ? Path.Combine(home, "Library", "Application Support", "Ludeon Studios", "RimWorld by Ludeon Studios", "Logs")
                    : null;
            return logs == null ? [] : [Path.Combine(logs, "Player.log"), Path.Combine(logs, "Player-prev.log")];
        }
    }

    public static GameInstall Locate(string? explicitPath) =>
        At(explicitPath != null ? FolderFrom(explicitPath) : FindSteamInstall(SteamRoots())
            ?? throw new SetupException("Could not find RimWorld in your Steam libraries. Pass its folder with --game <path>."));

    /// <summary>The game in <paramref name="folder"/>, a game folder or an app bundle.</summary>
    private static GameInstall At(string folder)
    {
        var root = FindRoot(folder)
            ?? throw new SetupException($"{folder} is not a RimWorld folder (no Version.txt). Pass the game folder with --game.");
        var version = File.ReadAllText(Path.Combine(root, "Version.txt")).Trim();
        if (!version.StartsWith("1.7"))
            throw new SetupException($"These tests need RimWorld 1.7; {root} has {version}.");
        var executable = FindExecutable(root)
            ?? throw new SetupException($"Could not find the RimWorld executable in {root}.");
        var mods = Path.Combine(root, "Mods");
        // A new app bundle has no Mods folder until the game's first start creates it.
        if (IsApp(root) && !Directory.Exists(mods))
        {
            try
            {
                Directory.CreateDirectory(mods);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new SetupException($"Could not create {mods}: {e.Message}. Start RimWorld once normally so it creates its Mods folder.");
            }
        }
        if (!Directory.Exists(mods))
            throw new SetupException($"{mods} does not exist. Start RimWorld once normally so it creates its Mods folder.");
        var dlc = ModFolder.Scan(Path.Combine(root, "Data")).Where(m => m.PackageId != "ludeon.rimworld").ToList();
        return new GameInstall(root, executable, mods, version, dlc);
    }

    private static bool IsApp(string path) => path.EndsWith(".app", StringComparison.OrdinalIgnoreCase);

    // --game takes the game folder, the app bundle, or a file in either, such as the executable.
    private static string FolderFrom(string path)
    {
        path = FsLinks.Normalize(path);
        if (!File.Exists(path) && !Directory.Exists(path)) throw new SetupException($"--game path does not exist: {path}");
        for (var dir = path; dir != null; dir = Path.GetDirectoryName(dir))
            if (IsApp(dir)) return dir;
        return File.Exists(path) ? Path.GetDirectoryName(path)! : path;
    }

    /// <summary>
    /// Which folder holds Version.txt, Data and Mods. On macOS that is the app bundle since 1.7.5041, and the folder
    /// around it before. Steam leaves the old bundle and a link to its Mods folder behind when they hold mods, so an app
    /// bundle with a Version.txt goes first. Null when there is no RimWorld.
    /// </summary>
    private static string? FindRoot(string folder)
    {
        static bool HasVersion(string dir) => File.Exists(Path.Combine(dir, "Version.txt"));
        if (!Directory.Exists(folder)) return null;
        if (IsApp(folder))
        {
            if (HasVersion(folder)) return folder;
            folder = Path.GetDirectoryName(folder)!;
        }
        return Directory.EnumerateDirectories(folder, "*.app").FirstOrDefault(HasVersion) ?? (HasVersion(folder) ? folder : null);
    }

    private static string? FindExecutable(string root)
    {
        if (IsApp(root)) return AppExecutable(root);
        if (OperatingSystem.IsWindows())
            // The Unity builds ship RimWorldWin64.exe; the .NET builds of 1.7 ship RimWorld.exe.
            return Existing(Path.Combine(root, "RimWorldWin64.exe")) ?? Existing(Path.Combine(root, "RimWorld.exe"));
        return Directory.EnumerateDirectories(root, "*.app").Select(AppExecutable).FirstOrDefault(exe => exe != null)
            ?? Existing(Path.Combine(root, "RimWorldLinux"));
    }

    // Launch the bundle binary directly: `open` would only focus an already running instance.
    private static string? AppExecutable(string app)
    {
        var plist = Path.Combine(app, "Contents", "Info.plist");
        if (!File.Exists(plist)) return null;
        var name = Regex.Match(File.ReadAllText(plist),
            @"<key>CFBundleExecutable</key>\s*<string>([^<]+)</string>").Groups[1].Value;
        return name.Length > 0 ? Existing(Path.Combine(app, "Contents", "MacOS", name)) : null;
    }

    private static string? Existing(string path) => File.Exists(path) ? path : null;

    internal static string? FindSteamInstall(IEnumerable<string> steamRoots) =>
        steamRoots.SelectMany(LibraryFolders)
            .Select(lib => Path.Combine(lib, "steamapps", "common", "RimWorld"))
            .FirstOrDefault(dir => FindRoot(dir) != null);

    private static IEnumerable<string> SteamRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            if (Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) is string reg)
                yield return reg;
            yield return @"C:\Program Files (x86)\Steam";
        }
        else if (OperatingSystem.IsMacOS())
            yield return Path.Combine(home, "Library", "Application Support", "Steam");
        else
        {
            yield return Path.Combine(home, ".local", "share", "Steam");
            yield return Path.Combine(home, ".steam", "steam");
        }
    }

    private static IEnumerable<string> LibraryFolders(string steamRoot)
    {
        yield return steamRoot;
        var vdf = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(vdf)) yield break;
        foreach (var path in ParseLibraryFolders(File.ReadAllText(vdf)))
            yield return path;
    }

    public static IEnumerable<string> ParseLibraryFolders(string vdf) =>
        Regex.Matches(vdf, "\"path\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\"")
            .Select(m => Regex.Unescape(m.Groups[1].Value));
}
