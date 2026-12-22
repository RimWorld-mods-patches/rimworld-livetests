using System.IO.Compression;
using System.Reflection;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LiveTests.Runner;

/// <summary>
/// A mod the runner can load without the tester installing it: built by the repo under test (<paramref name="Self"/>,
/// embedded by its bundle), pinned to a download checked against its SHA-256, or floating: the asset of a GitHub
/// release whose name matches <paramref name="Asset"/>, checked against the SHA-256 GitHub reports for it.
/// </summary>
/// <param name="Embed">The bundle carries it; otherwise it is downloaded on first run (RIMAPI is GPL-3.0).</param>
/// <param name="Release">owner/repo@tag, such as a rolling integration release.</param>
/// <param name="Asset">The asset's name, with * and ? as wildcards.</param>
internal sealed record PinnedMod(string PackageId, string Name, string? Version, string? Url, string? Sha256, bool Embed, bool Self,
    string? Release = null, string? Asset = null);

/// <summary>
/// The dependency manifest: the repo's livetests.json, which names the repo, where its issues go, and the mods it
/// tests or needs, followed by the harness's own mods (pins.json).
/// </summary>
internal sealed class Manifest(string name, string? issues, IReadOnlyList<PinnedMod> mods)
{
    // Normalized package IDs (PackageIds.Normalize).
    public const string HarmonyId = "brrainz.harmony", RimApiId = "redeyedev.rimapi";
    public const string TestModId = "livetests.testmod";

    public static readonly Manifest Embedded = LoadEmbedded();

    public string Name { get; } = name;
    public string? Issues { get; } = issues;
    public IReadOnlyList<PinnedMod> Mods { get; } = mods;

    public PinnedMod? Find(string packageId) => Mods.FirstOrDefault(m => m.PackageId == packageId);

    public static Manifest Parse(string pins, string? repo)
    {
        var mods = JsonNode.Parse(pins)!.AsArray().Select(n => ParseMod(n!)).ToList();
        if (repo == null) return new Manifest("RimWorld", null, mods);
        var node = JsonNode.Parse(repo)!;
        var repoMods = node["mods"]?.AsArray().Select(n => ParseMod(n!)).ToList() ?? [];
        // A repo may pin its own version of a harness mod.
        mods.RemoveAll(m => repoMods.Any(r => r.PackageId == m.PackageId));
        return new Manifest((string?)node["name"] ?? "RimWorld", (string?)node["issues"], [.. repoMods, .. mods]);
    }

    private static PinnedMod ParseMod(JsonNode n)
    {
        var self = (string?)n["source"] == "self";
        var id = PackageIds.Normalize((string)n["packageId"]!);
        var mod = new PinnedMod(id, (string?)n["name"] ?? id, (string?)n["version"],
            (string?)n["url"], (string?)n["sha256"], self || ((bool?)n["embed"] ?? false), self,
            (string?)n["release"], (string?)n["asset"]);
        if (!self && (mod.Url == null || mod.Sha256 == null) && (mod.Release == null || mod.Asset == null))
            throw new InvalidDataException(
                $"{mod.PackageId} needs a url and a sha256, a release and an asset, or \"source\": \"self\".");
        return mod;
    }

    private static Manifest LoadEmbedded() => Parse(Resource("pins.json")!, Resource("livetests.json"));

    public static string? Resource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        return stream == null ? null : new StreamReader(stream).ReadToEnd();
    }
}

internal static class Downloads
{
    /// <summary>Written into a downloaded mod's folder, so the bundle and the report say where it came from.</summary>
    public const string SourceFile = "livetests-source.json";

    /// <summary>A cached download of a pinned mod, fetched and checked on first use.</summary>
    public static async Task<ModFolder> EnsureAsync(PinnedMod mod, string cacheDir, HttpClient http, CancellationToken ct)
    {
        if (mod.Release != null) mod = await ResolveReleaseAsync(mod, http, ct);
        // Keyed by hash, so a new pin or a new build of a floating one never reuses an old download.
        var dir = Path.Combine(cacheDir, $"{mod.PackageId}-{mod.Sha256![..12]}");
        var cached = FindMod(dir, mod.PackageId);
        if (cached != null) return cached;

        // Progress goes to stderr: fetch prints only the folder on stdout.
        Console.Error.WriteLine($"Downloading {mod.Name} {mod.Version}...");
        Directory.CreateDirectory(cacheDir);
        byte[] bytes;
        try
        {
            bytes = await http.GetByteArrayAsync(mod.Url, ct);
        }
        catch (HttpRequestException e)
        {
            throw new SetupException($"Could not download {mod.Url}: {e.Message}. Check your internet connection.");
        }
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (hash != mod.Sha256)
            throw new SetupException($"{mod.Url} has SHA-256 {hash}, expected {mod.Sha256}. Refusing to use it.");

        // Extract beside the final folder and rename, so an interrupted extraction is never mistaken for a cache hit.
        var temp = dir + ".partial";
        if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        using (var archive = new ZipArchive(new MemoryStream(bytes)))
            archive.ExtractToDirectory(temp);
        var extracted = FindMod(temp, mod.PackageId) ?? throw new SetupException($"{mod.Url} does not contain {mod.PackageId}.");
        File.WriteAllText(Path.Combine(extracted.Path, SourceFile), new JsonObject
        {
            ["url"] = mod.Url, ["sha256"] = mod.Sha256, ["release"] = mod.Release, ["asset"] = mod.Asset == null ? null : mod.Version,
        }.ToJsonString());
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.Move(temp, dir);
        return FindMod(dir, mod.PackageId)!;
    }

    /// <summary>Where a mod folder was downloaded from, if it was: the asset or URL and the start of its SHA-256.</summary>
    public static string? Describe(ModFolder mod)
    {
        var path = Path.Combine(mod.Path, SourceFile);
        if (!File.Exists(path)) return null;
        var source = JsonNode.Parse(File.ReadAllText(path))!;
        var what = (string?)source["asset"] is { } asset ? $"{source["release"]} {asset}" : (string?)source["url"];
        return $"{what} (sha256 {((string?)source["sha256"])?[..12]})";
    }

    /// <summary>
    /// The pin with the URL and SHA-256 of the release asset matching its pattern. GitHub reports each asset's digest, so
    /// the download is still checked. GITHUB_TOKEN or GH_TOKEN, when set, lifts the API's limit of 60 requests an hour.
    /// </summary>
    public static async Task<PinnedMod> ResolveReleaseAsync(PinnedMod mod, HttpClient http, CancellationToken ct)
    {
        var at = mod.Release!.LastIndexOf('@');
        if (at <= 0) throw new SetupException($"{mod.PackageId}: release must be owner/repo@tag, not {mod.Release}.");
        var url = $"https://api.github.com/repos/{mod.Release[..at]}/releases/tags/{Uri.EscapeDataString(mod.Release[(at + 1)..])}";
        var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? Environment.GetEnvironmentVariable("GH_TOKEN");
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            if (!string.IsNullOrEmpty(token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, ct);
            }
            catch (HttpRequestException e)
            {
                throw new SetupException($"Could not look up release {mod.Release}: {e.Message}. Check your internet connection.");
            }
            using (response)
            {
                // A rolling release is deleted and published again on every build, so it is missing for a moment.
                if (response.StatusCode == HttpStatusCode.NotFound && attempt < 4)
                {
                    Console.Error.WriteLine($"Release {mod.Release} not found; retrying in 15 s...");
                    await Task.Delay(TimeSpan.FromSeconds(15), ct);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    throw new SetupException($"Could not look up release {mod.Release}: HTTP {(int)response.StatusCode}.");
                return PickAsset(mod, await response.Content.ReadAsStringAsync(ct));
            }
        }
    }

    /// <summary>The one asset of a release (GitHub's JSON) whose name matches the pin's pattern.</summary>
    public static PinnedMod PickAsset(PinnedMod mod, string releaseJson)
    {
        var pattern = new Regex("^" + Regex.Escape(mod.Asset!).Replace(@"\*", ".*").Replace(@"\?", ".") + "$");
        var matches = JsonNode.Parse(releaseJson)!["assets"]!.AsArray()
            .Where(a => pattern.IsMatch((string)a!["name"]!)).ToList();
        if (matches.Count != 1)
            throw new SetupException($"Release {mod.Release} has {matches.Count} assets named {mod.Asset}; the pin needs exactly one.");
        var asset = matches[0]!;
        var name = (string)asset["name"]!;
        var digest = (string?)asset["digest"];
        if (digest == null || !digest.StartsWith("sha256:"))
            throw new SetupException($"GitHub reports no SHA-256 for {name} in {mod.Release}; refusing to use it.");
        return mod with { Url = (string)asset["browser_download_url"]!, Sha256 = digest["sha256:".Length..], Version = name };
    }

    // Release zips differ: some have the mod at the root, some in one subfolder.
    public static ModFolder? FindMod(string dir, string packageId)
    {
        if (!Directory.Exists(dir)) return null;
        return new[] { dir }.Concat(Directory.EnumerateDirectories(dir))
            .Select(ModFolder.Read)
            .FirstOrDefault(m => m?.PackageId == packageId);
    }
}

/// <summary>
/// The mods a published runner embeds (bundle.zip), unpacked once per content hash, in mods/&lt;package ID&gt;.
/// Developer builds have no bundle and take --mod/--test-mod instead.
/// </summary>
internal sealed class Bundle(string dir)
{
    public string Dir { get; } = dir;

    public ModFolder? Find(string packageId) => Downloads.FindMod(Path.Combine(Dir, "mods", packageId), packageId);

    public static Bundle? Extract(string workDir)
    {
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("bundle.zip");
        if (resource == null) return null;
        var bytes = new byte[resource.Length];
        resource.ReadExactly(bytes);
        var hash = Convert.ToHexString(SHA256.HashData(bytes))[..16].ToLowerInvariant();
        var root = Path.Combine(workDir, "bundle");
        var dir = Path.Combine(root, hash);
        if (!Directory.Exists(dir))
        {
            Console.WriteLine("Unpacking the mods this runner carries...");
            var temp = dir + ".partial";
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            using (var archive = new ZipArchive(new MemoryStream(bytes)))
                archive.ExtractToDirectory(temp);
            Directory.Move(temp, dir);
        }
        // Other bundles are never linked again once their run's journal is replayed.
        foreach (var old in Directory.EnumerateDirectories(root).Where(d => !FsLinks.SamePath(d, dir)))
            Directory.Delete(old, recursive: true);
        return new Bundle(dir);
    }

    /// <summary>
    /// Writes the bundle a published runner embeds: the repo's own mods (from --mod), the test mod, the pinned mods
    /// marked embed (or the --mod folder given for one), the harness's license and notice, and the third-party notices.
    /// </summary>
    public static async Task WriteAsync(string zipPath, Manifest manifest, IReadOnlyList<ModFolder> mods, ModFolder testMod,
        string cacheDir, HttpClient http, CancellationToken ct)
    {
        var entries = new List<(string PackageId, ModFolder Folder)> { (Manifest.TestModId, testMod) };
        foreach (var pin in manifest.Mods.Where(m => m.Embed))
        {
            // A --mod folder replaces any entry, such as a Multiplayer you patched locally.
            var folder = mods.FirstOrDefault(m => m.PackageId == pin.PackageId)
                ?? (pin.Self
                    ? throw new SetupException($"{pin.Name} is this repo's own mod; pass its packaged folder with --mod.")
                    : await Downloads.EnsureAsync(pin, cacheDir, http, ct));
            entries.Add((pin.PackageId, folder));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(zipPath))!);
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var (packageId, folder) in entries)
        {
            var root = FsLinks.Resolve(folder.Path);
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                zip.CreateEntryFromFile(file, $"mods/{packageId}/{Path.GetRelativePath(root, file).Replace('\\', '/')}");
        }
        // The runner is the harness, redistributed: Apache-2.0 asks for its license and notice to travel with it.
        foreach (var name in new[] { "LICENSE", "NOTICE" })
        {
            await using var harness = new StreamWriter(zip.CreateEntry("rimworld-livetests-" + name + ".txt").Open());
            await harness.WriteAsync(Manifest.Resource(name));
        }
        var notices = zip.CreateEntry("THIRD-PARTY-NOTICES.txt");
        await using (var writer = new StreamWriter(notices.Open()))
            await writer.WriteAsync(string.Join("\n", new[] { "THIRD-PARTY-NOTICES.txt", "casepack-THIRD-PARTY-NOTICES.txt" }
                .Select(Manifest.Resource).OfType<string>()));
        foreach (var (packageId, folder) in entries)
            Console.WriteLine($"Bundled {packageId}: {Downloads.Describe(folder) ?? folder.Path}");
    }
}

/// <summary>
/// Finds each mod a run needs. A mod comes from --mod when given there, otherwise from the bundle, otherwise from its
/// pinned download; a mod nothing pins comes from the game's Mods folder, otherwise from the Steam Workshop folder.
/// A mod still missing whose source is a Steam Workshop page is downloaded through Steam, then looked for again.
/// </summary>
internal sealed class ModResolver(Manifest manifest, IReadOnlyList<ModFolder> explicitMods, Bundle? bundle, string cacheDir,
    HttpClient? http, GameInstall game, IWorkshop? workshop = null)
{
    private readonly HashSet<string> downloaded = [];

    /// <summary>Whether this run downloaded the mod from the Steam Workshop.</summary>
    public bool Downloaded(ModFolder mod) => downloaded.Contains(mod.Path);

    public async Task<ModFolder> ResolveAsync(ModRequirement required, CancellationToken ct) =>
        (await ResolveAsync([required], ct))[0];

    /// <summary>The mods, in the given order; a missing one is a setup error that lists every missing mod.</summary>
    public async Task<List<ModFolder>> ResolveAsync(IReadOnlyList<ModRequirement> requirements, CancellationToken ct)
    {
        List<ModFolder>? installed = null;
        var resolved = new ModFolder?[requirements.Count];
        var missing = new SortedDictionary<int, string>();
        for (var i = 0; i < requirements.Count; i++)
        {
            var required = requirements[i];
            var mod = explicitMods.FirstOrDefault(m => m.PackageId == required.PackageId) ?? bundle?.Find(required.PackageId);
            var pin = manifest.Find(required.PackageId);
            if (mod == null && pin is { Self: false } && http != null)
                mod = await Downloads.EnsureAsync(pin, cacheDir, http, ct);
            if (mod == null && pin is { Self: true })
                missing[i] = $"  {required.Name} ({required.PackageId}): this build has no bundled copy; pass the folder you built with --mod";
            else if (mod != null)
                resolved[i] = mod;
            else if ((resolved[i] = FromInstalled(installed ??= Installed(), required, out var why)) == null)
                missing[i] = why!;
        }

        var downloadable = missing.Keys.Where(i => requirements[i].WorkshopId != null && manifest.Find(requirements[i].PackageId) == null)
            .ToList();
        if (workshop != null && downloadable.Count > 0)
        {
            var result = await workshop.DownloadAsync(
                downloadable.Select(i => (requirements[i].WorkshopId!.Value, requirements[i].Name)).DistinctBy(item => item.Item1).ToList(), ct);
            var fetched = result.Folders.Values.Select(ModFolder.Read).OfType<ModFolder>().ToList();
            downloaded.UnionWith(fetched.Select(m => m.Path));
            installed = fetched.Concat(Installed()).DistinctBy(m => m.Path).ToList();
            foreach (var i in downloadable)
            {
                if ((resolved[i] = FromInstalled(installed, requirements[i], out var why)) != null)
                    missing.Remove(i);
                else
                    missing[i] = why + (result.Failed.TryGetValue(requirements[i].WorkshopId!.Value, out var failure)
                        ? $"\n    could not download it: {failure}"
                        : "");
            }
        }

        if (missing.Count > 0)
            throw new SetupException("These mods are needed but not installed for this game version:\n"
                + string.Join("\n", missing.Values)
                + "\nSubscribe to them on the Steam Workshop, or pass a mod folder with --mod.");
        return resolved.Select(m => m!).ToList();
    }

    private ModFolder? FromInstalled(List<ModFolder> installed, ModRequirement required, out string? missing)
    {
        var copies = installed.Where(m => m.PackageId == required.PackageId).ToList();
        // An installed copy for another game version would not load.
        var mod = copies.FirstOrDefault(m => m.Supports(game.Version));
        if (mod == null && required.AnyGameVersion && copies.Count > 0)
        {
            mod = copies[0];
            Console.WriteLine($"Using {required.Name} from {mod.Path}, which does not list RimWorld {game.Version}.");
        }
        missing = mod != null ? null : $"  {required.Name} ({required.PackageId}): {required.Source}"
            + (copies.Count > 0 ? $"\n    installed at {copies[0].Path}, but not for RimWorld {game.Version}" : "");
        return mod;
    }

    private List<ModFolder> Installed() =>
        ModFolder.Scan(game.ModsDir).Where(m => !m.FolderName.StartsWith(ModStager.Prefix))
            .Concat(game.WorkshopDir == null ? [] : ModFolder.Scan(game.WorkshopDir)).ToList();
}
