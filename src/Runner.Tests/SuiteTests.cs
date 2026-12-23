using System.Text.Json.Nodes;
using LiveTests.Runner;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class SuiteTests
{
    private string root = null!;
    private GameInstall game = null!;

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "livetest-" + Guid.NewGuid().ToString("N"));
        var gameRoot = Path.Combine(root, "steamapps", "common", "RimWorld");
        Directory.CreateDirectory(Path.Combine(gameRoot, "Mods"));
        Directory.CreateDirectory(Path.Combine(root, "steamapps", "workshop", "content", GameInstall.SteamAppId));
        game = new GameInstall(gameRoot, "", Path.Combine(gameRoot, "Mods"), "1.7", []);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    private string Mod(string dir, string packageId, string version = "1.7")
    {
        Directory.CreateDirectory(Path.Combine(dir, "About"));
        File.WriteAllText(Path.Combine(dir, "About", "About.xml"),
            $"<ModMetaData><packageId>{packageId}</packageId><supportedVersions><li>{version}</li></supportedVersions></ModMetaData>");
        return dir;
    }

    private static ModRequirement[] Needs(params string[] ids) =>
        ids.Select(id => new ModRequirement(id, id, "https://example.invalid/" + id)).ToArray();

    private const string Pins = """[{"packageId": "pinned", "url": "https://example.invalid/p.zip", "sha256": "00"}]""";

    private ModResolver Resolver(IReadOnlyList<ModFolder> explicitMods, string? repo = null) =>
        new(Manifest.Parse(Pins, repo), explicitMods, null, Path.Combine(root, "cache"), http: null, game);

    [Test]
    public async Task ModsComeFromArgumentsThenModsThenWorkshopInSuiteOrder()
    {
        var workshop = game.WorkshopDir!;
        Mod(Path.Combine(game.ModsDir, "LocalB"), "b");
        Mod(Path.Combine(workshop, "111"), "a");
        Mod(Path.Combine(workshop, "222"), "b");
        Mod(Path.Combine(workshop, "333"), "c");
        var explicitC = ModFolder.Read(Mod(Path.Combine(root, "mine-c"), "c"))!;

        var mods = await Resolver([explicitC]).ResolveAsync(Needs("a", "b", "c"), CancellationToken.None);

        Assert.That(mods.Select(m => m.PackageId), Is.EqualTo(new[] { "a", "b", "c" }));
        Assert.That(mods[0].Path, Does.StartWith(workshop));
        Assert.That(mods[1].Path, Does.StartWith(game.ModsDir));
        Assert.That(mods[2].Path, Is.EqualTo(explicitC.Path));
    }

    // A suite may write a package ID as About.xml does (RIMW-142).
    [Test]
    public async Task MixedCasePackageIdMatchesItsModFolder()
    {
        var given = ModFolder.Read(Mod(Path.Combine(root, "mine"), "Mixed.CaseMod"))!;

        var mods = await Resolver([given]).ResolveAsync(Needs("Mixed.CaseMod"), CancellationToken.None);

        Assert.That(mods.Single().Path, Is.EqualTo(given.Path));
    }

    [Test]
    public async Task InstalledCopiesForAnotherGameVersionAreSkipped()
    {
        Mod(Path.Combine(game.WorkshopDir!, "111"), "a", "1.6");
        var e = Assert.ThrowsAsync<SetupException>(() => Resolver([]).ResolveAsync(Needs("a"), CancellationToken.None));
        Assert.That(e!.Message, Does.Contain("not for RimWorld 1.7"));
        Mod(Path.Combine(game.WorkshopDir!, "222"), "a");
        Assert.That((await Resolver([]).ResolveAsync(Needs("a"), CancellationToken.None))[0].FolderName, Is.EqualTo("222"));
    }

    [Test]
    public void OwnLinksAreNotTakenForInstalledMods()
    {
        Mod(Path.Combine(game.ModsDir, ModStager.Prefix + "a"), "a");
        var e = Assert.ThrowsAsync<SetupException>(() => Resolver([]).ResolveAsync(Needs("a"), CancellationToken.None));
        Assert.That(e!.Message, Does.Contain("https://example.invalid/a"));
    }

    [Test]
    public async Task TheRepositorysOwnModIsNeverTakenFromTheGame()
    {
        Mod(Path.Combine(game.ModsDir, "Installed"), "own");
        const string repo = """{"name": "Own", "mods": [{"packageId": "own", "source": "self"}]}""";
        var e = Assert.ThrowsAsync<SetupException>(() => Resolver([], repo).ResolveAsync(Needs("own"), CancellationToken.None));
        Assert.That(e!.Message, Does.Contain("pass the folder you built with --mod"));
        var built = ModFolder.Read(Mod(Path.Combine(root, "built"), "own"))!;
        Assert.That((await Resolver([built], repo).ResolveAsync(Needs("own"), CancellationToken.None))[0].Path, Is.EqualTo(built.Path));
    }

    [Test]
    public void TheRepositoryManifestComesFirstAndMayRepinHarnessMods()
    {
        var manifest = Manifest.Parse(Pins, """
            {"name": "Own", "issues": "owner/repo", "mods": [
              {"packageId": "own", "source": "self"},
              {"packageId": "pinned", "version": "2", "url": "https://example.invalid/p2.zip", "sha256": "11", "embed": true}]}
            """);
        Assert.That(manifest.Name, Is.EqualTo("Own"));
        Assert.That(manifest.Issues, Is.EqualTo("owner/repo"));
        Assert.That(manifest.Mods.Select(m => m.PackageId), Is.EqualTo(new[] { "own", "pinned" }));
        Assert.That(manifest.Find("own"), Is.EqualTo(new PinnedMod("own", "own", null, null, null, Embed: true, Self: true)));
        Assert.That(manifest.Find("pinned")!.Sha256, Is.EqualTo("11"));
    }

    [Test]
    public void AFloatingPinTakesTheMatchingAssetAndItsDigest()
    {
        var manifest = Manifest.Parse("[]", """
            {"mods": [{"packageId": "rwmt.Multiplayer", "release": "owner/repo@integration-latest", "asset": "Mod-*.zip"}]}
            """);
        var pin = manifest.Find("rwmt.multiplayer")!;
        const string release = """
            {"assets": [
              {"name": "Server-1.zip", "browser_download_url": "https://example.invalid/Server-1.zip", "digest": "sha256:aa"},
              {"name": "Mod-1+abc.zip", "browser_download_url": "https://example.invalid/Mod-1%2Babc.zip", "digest": "sha256:bb"}]}
            """;
        var resolved = Downloads.PickAsset(pin, release);
        Assert.That((resolved.Url, resolved.Sha256, resolved.Version),
            Is.EqualTo(("https://example.invalid/Mod-1%2Babc.zip", "bb", "Mod-1+abc.zip")));
        Assert.Throws<SetupException>(() => Downloads.PickAsset(pin with { Asset = "*.zip" }, release), "two assets match");
        Assert.Throws<SetupException>(() => Downloads.PickAsset(pin,
            """{"assets": [{"name": "Mod-2.zip", "browser_download_url": "https://example.invalid/Mod-2.zip"}]}"""), "no digest");
    }

    [Test]
    public void APinNeedsItsDownloadAndHash() =>
        Assert.Throws<InvalidDataException>(() => Manifest.Parse("""[{"packageId": "x", "url": "https://example.invalid"}]""", null));

    [Test]
    public void AFloatingPinNeedsItsAssetPattern() =>
        Assert.Throws<InvalidDataException>(() => Manifest.Parse("""[{"packageId": "x", "release": "o/r@t"}]""", null));

    [Test]
    public void TheEmbeddedManifestPinsTheHarnessMods()
    {
        foreach (var id in new[] { Manifest.HarmonyId, Manifest.RimApiId })
            Assert.That(Manifest.Embedded.Find(id)?.Url, Does.StartWith("https://github.com/"), id);
        Assert.That(Manifest.Embedded.Find(Manifest.RimApiId)!.Embed, Is.False, "RIMAPI is GPL-3.0 and downloaded on first run");
    }

    [Test]
    public void ActiveDlcComesFromTheSnapshotAndIgnoresUnknownNames()
    {
        var snapshot = new JsonObject { ["dlc"] = new JsonArray("Royalty", "Biotech", "SomeFutureDlc") };
        Assert.That(DlcGate.Active(snapshot), Is.EqualTo(new[] { Dlc.Royalty, Dlc.Biotech }));
        Assert.That(DlcGate.Active(new JsonObject()), Is.Empty);
    }

    [Test]
    public void BlockedDetailNamesEveryMissingDlc()
    {
        Assert.That(DlcGate.Detail([Dlc.Royalty]), Is.EqualTo("needs Royalty, which is not loaded"));
        Assert.That(DlcGate.Detail([Dlc.Royalty, Dlc.Biotech]), Is.EqualTo("needs Royalty and Biotech, which are not loaded"));
    }

    private const string Workshop = "https://steamcommunity.com/sharedfiles/filedetails/?id=";

    /// <summary>Downloads by creating the mod in a folder of its own, as Steam reports one.</summary>
    private sealed class FakeWorkshop(Func<ulong, string?> download) : IWorkshop
    {
        public List<ulong> Asked { get; } = [];

        public Task<WorkshopResult> DownloadAsync(IReadOnlyList<(ulong Id, string Name)> items, CancellationToken ct)
        {
            Asked.AddRange(items.Select(i => i.Id));
            var folders = items.Select(i => (i.Id, Folder: download(i.Id))).ToList();
            return Task.FromResult(new WorkshopResult(
                folders.Where(f => f.Folder != null).ToDictionary(f => f.Id, f => f.Folder!),
                folders.Where(f => f.Folder == null).ToDictionary(f => f.Id, _ => "no such item")));
        }
    }

    [Test]
    public void WorkshopIdsComeFromWorkshopPages()
    {
        Assert.That(new ModRequirement("a", "A", Workshop + "123").WorkshopId, Is.EqualTo(123UL));
        Assert.That(new ModRequirement("a", "A", "https://steamcommunity.com/workshop/filedetails/?searchtext=&id=45").WorkshopId,
            Is.EqualTo(45UL));
        Assert.That(new ModRequirement("a", "A", "1.7: " + Workshop + "3512466087 (source: https://github.com/pkp24/QualityBuilder)")
            .WorkshopId, Is.EqualTo(3512466087UL));
        Assert.That(new ModRequirement("a", "A", "https://github.com/owner/a").WorkshopId, Is.Null);
        Assert.That(new ModRequirement("a", "A", "pinned").WorkshopId, Is.Null);
    }

    [Test]
    public async Task MissingWorkshopModsAreDownloadedAndKeepTheirOrder()
    {
        Mod(Path.Combine(game.ModsDir, "LocalB"), "b");
        var downloads = Path.Combine(root, "elsewhere");
        var workshop = new FakeWorkshop(id => Mod(Path.Combine(downloads, id.ToString()), id == 1 ? "a" : "c"));
        var resolver = new ModResolver(Manifest.Parse(Pins, null), [], null, Path.Combine(root, "cache"), http: null, game, workshop);

        var mods = await resolver.ResolveAsync(
            [new("a", "A", Workshop + "1"), new("b", "B", Workshop + "2"), new("c", "C", Workshop + "3")], CancellationToken.None);

        Assert.That(mods.Select(m => m.PackageId), Is.EqualTo(new[] { "a", "b", "c" }));
        Assert.That(mods[0].Path, Does.StartWith(downloads));
        Assert.That(mods.Select(resolver.Downloaded), Is.EqualTo(new[] { true, false, true }));
        Assert.That(workshop.Asked, Is.EqualTo(new[] { 1UL, 3UL }), "an installed mod is not downloaded");
    }

    [Test]
    public void AModThatCouldNotBeDownloadedSaysWhy()
    {
        var workshop = new FakeWorkshop(_ => null);
        var resolver = new ModResolver(Manifest.Parse(Pins, null), [], null, Path.Combine(root, "cache"), http: null, game, workshop);

        var e = Assert.ThrowsAsync<SetupException>(() =>
            resolver.ResolveAsync([new("a", "A", Workshop + "1"), new("b", "B", "https://example.invalid/b")], CancellationToken.None));

        Assert.That(e!.Message, Does.Contain("could not download it: no such item"));
        Assert.That(e.Message, Does.Contain("https://example.invalid/b"));
        Assert.That(workshop.Asked, Is.EqualTo(new[] { 1UL }), "only Workshop pages are downloaded");
    }

    [Test]
    public async Task ADownloadedCopyForAnotherGameVersionIsTakenOnlyForAnyGameVersion()
    {
        var workshop = new FakeWorkshop(id => Mod(Path.Combine(game.WorkshopDir!, id.ToString()), "a", "1.6"));
        var resolver = new ModResolver(Manifest.Parse(Pins, null), [], null, Path.Combine(root, "cache"), http: null, game, workshop);

        var e = Assert.ThrowsAsync<SetupException>(() => resolver.ResolveAsync([new("a", "A", Workshop + "1")], CancellationToken.None));
        Assert.That(e!.Message, Does.Contain("not for RimWorld 1.7"));
        Assert.That((await resolver.ResolveAsync([new("a", "A", Workshop + "1", AnyGameVersion: true)], CancellationToken.None))[0]
            .FolderName, Is.EqualTo("1"));
    }

    [Test]
    public void TheSteamLibraryIsTheGamesOwnNotAMods()
    {
        var name = OperatingSystem.IsWindows() ? "steam_api64.dll" : OperatingSystem.IsMacOS() ? "libsteam_api.dylib" : "libsteam_api.so";
        void Touch(params string[] parts)
        {
            var path = Path.Combine([game.Root, .. parts]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
        }
        Touch("Mods", "x", name);
        // As in the old macOS layout, where the game folder's Mods can be a link to the bundle's.
        Touch("Game.app", "Mods", "x", name);
        Touch("Game.app", "Data", "x", name);
        Assert.That(SteamWorkshop.FindLibrary(game.Root), Is.Null);
        Touch("Game.app", "Contents", "MacOS", "x64", name);
        Touch("Game.app", "Contents", "MacOS", name);
        Assert.That(SteamWorkshop.FindLibrary(game.Root), Is.EqualTo(Path.Combine(game.Root, "Game.app", "Contents", "MacOS", name)));
    }

    [Test]
    public void OnlyJsonLiveLinesAreEvents()
    {
        Assert.That((string?)Peer.ParseEvent("[LIVE] {\"phase\": \"snapshot\", \"data\": {}}")?["phase"], Is.EqualTo("snapshot"));
        Assert.That((string?)Peer.ParseEvent("12:00 [LIVE]  {\"phase\": \"gui\"}")?["phase"], Is.EqualTo("gui"));
        Assert.That(Peer.ParseEvent("[LIVE] gui request failed: No method Foo:Bar"), Is.Null);
        Assert.That(Peer.ParseEvent("Some other log line"), Is.Null);
    }
}
