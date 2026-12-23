using LiveTests.Runner;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

/// <summary>
/// Where RimWorld keeps its files. On macOS, 1.7.5041 moved Version.txt, Data and Mods from the game folder into the app
/// bundle, and Steam left the old bundle's Mods folder and the link to it behind.
/// </summary>
public class GameInstallTests
{
    private string root = null!;
    private string folder = null!;

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "livetest-" + Guid.NewGuid().ToString("N"));
        folder = Directory.CreateDirectory(Path.Combine(root, "steamapps", "common", "RimWorld")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "steamapps", "workshop", "content", GameInstall.SteamAppId));
    }

    [TearDown]
    public void TearDown()
    {
        // Remove links first so a recursive delete can never follow them.
        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Where(FsLinks.IsLink).ToList())
            FsLinks.RemoveLink(dir);
        Directory.Delete(root, recursive: true);
    }

    private static string Touch(string text, params string[] parts)
    {
        var path = Path.Combine(parts);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private string App(string name, string executable)
    {
        var app = Path.Combine(folder, name);
        Touch($"<dict><key>CFBundleExecutable</key>\n<string>{executable}</string></dict>", app, "Contents", "Info.plist");
        Touch("", app, "Contents", "MacOS", executable);
        return app;
    }

    // Version.txt, Core and a DLC, as they are in the folder the game reads them from.
    private static void Files(string dir, string version)
    {
        Touch(version + "\n", dir, "Version.txt");
        foreach (var name in new[] { "RimWorld", "RimWorld.Royalty" })
            Touch($"<ModMetaData><packageId>Ludeon.{name}</packageId></ModMetaData>", dir, "Data", name, "About", "About.xml");
    }

    private void AssertGame(GameInstall game, string at, string app, string executable, string version)
    {
        Assert.That(game.Root, Is.EqualTo(at));
        Assert.That(game.ModsDir, Is.EqualTo(Path.Combine(at, "Mods")));
        Assert.That(Directory.Exists(game.ModsDir), Is.True);
        Assert.That(game.Executable, Is.EqualTo(Path.Combine(app, "Contents", "MacOS", executable)));
        Assert.That(game.Version, Is.EqualTo(version));
        Assert.That(game.Dlc.Select(d => d.PackageId), Is.EqualTo(new[] { "ludeon.rimworld.royalty" }));
        Assert.That(game.WorkshopDir, Is.EqualTo(Path.Combine(root, "steamapps", "workshop", "content", GameInstall.SteamAppId)));
    }

    // The path given to --game, from the game folder.
    [TestCase]
    [TestCase("RimWorld.app")]
    [TestCase("RimWorld.app", "Version.txt")]
    [TestCase("RimWorld.app", "Contents", "MacOS", "RimWorld")]
    public void TheNewMacAppHoldsTheGame(params string[] given)
    {
        var app = App("RimWorld.app", "RimWorld");
        Files(app, "1.7.5041 rev1065");
        // What Steam may leave of the old layout, and files that look like the older game.
        Touch("1.7.5028 rev893\n", folder, "Version.txt");
        Touch("<ModMetaData><packageId>Ludeon.RimWorld.Ideology</packageId></ModMetaData>", folder, "Data", "RimWorld.Ideology", "About", "About.xml");
        var oldMods = Directory.CreateDirectory(Path.Combine(folder, "RimWorldMac.app", "Mods")).FullName;
        Touch("", folder, "RimWorldMac.app", "Contents", "MacOS", "steam_appid.txt");
        FsLinks.CreateDirectoryLink(Path.Combine(folder, "Mods"), oldMods);

        AssertGame(GameInstall.Locate(Path.Combine([folder, .. given])), app, app, "RimWorld", "1.7.5041 rev1065");
        Assert.That(Directory.EnumerateFileSystemEntries(oldMods), Is.Empty);
    }

    [TestCase]
    [TestCase("RimWorldMac.app")]
    [TestCase("RimWorldMac.app", "Contents", "MacOS", "RimWorld by Ludeon Studios")]
    [TestCase("Version.txt")]
    public void TheOldMacFolderHoldsTheGame(params string[] given)
    {
        // Windows takes its executable from the game folder, where this layout has none.
        if (OperatingSystem.IsWindows()) Assert.Ignore("the old macOS layout");
        var app = App("RimWorldMac.app", "RimWorld by Ludeon Studios");
        Files(folder, "1.7.5028 rev893");
        Directory.CreateDirectory(Path.Combine(folder, "Mods"));

        AssertGame(GameInstall.Locate(Path.Combine([folder, .. given])), folder, app, "RimWorld by Ludeon Studios", "1.7.5028 rev893");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void SteamsGameFolderIsFoundInBothLayouts(bool inApp)
    {
        Files(inApp ? App("RimWorld.app", "RimWorld") : folder, "1.7.5041 rev1065");
        Assert.That(GameInstall.FindSteamInstall([Path.Combine(root, "elsewhere"), root]), Is.EqualTo(folder));
    }

    [Test]
    public void AGameFolderWithoutModsIsNotChanged()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("the old macOS layout");
        App("RimWorldMac.app", "RimWorld");
        Files(folder, "1.7.5028 rev893");
        Assert.That(() => GameInstall.Locate(folder), Throws.TypeOf<SetupException>().With.Message.Contains("Start RimWorld once"));
        Assert.That(Directory.Exists(Path.Combine(folder, "Mods")), Is.False);
    }

    [Test]
    public void AModsFolderThatCannotBeMadeIsNamed()
    {
        var app = App("RimWorld.app", "RimWorld");
        Files(app, "1.7.5041 rev1065");
        // A file in its place: the container's root user may write anywhere, so permissions would refuse nothing.
        var mods = Touch("", app, "Mods");
        Assert.That(() => GameInstall.Locate(folder), Throws.TypeOf<SetupException>()
            .With.Message.Contains(mods).And.Message.Contains("Start RimWorld once"));
    }

    [Test]
    public void WhatSteamLeavesOfTheOldAppIsNoGame()
    {
        Directory.CreateDirectory(Path.Combine(folder, "RimWorldMac.app", "Mods"));
        Assert.That(() => GameInstall.Locate(folder), Throws.TypeOf<SetupException>().With.Message.Contains("no Version.txt"));
        Assert.That(() => GameInstall.Locate(Path.Combine(folder, "missing")), Throws.TypeOf<SetupException>().With.Message.Contains("does not exist"));
    }
}
