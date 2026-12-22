using System.Text;
using LiveTests.Runner;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class MiscTests
{
    [Test]
    public void SteamLibraryFoldersAreParsed()
    {
        const string vdf = """
            "libraryfolders"
            {
                "0" { "path"  "C:\\Program Files (x86)\\Steam" "label" "" }
                "1" { "path"		"D:\\SteamLibrary" }
            }
            """;
        Assert.That(GameInstall.ParseLibraryFolders(vdf), Is.EqualTo(new[] { @"C:\Program Files (x86)\Steam", @"D:\SteamLibrary" }));
    }

    [Test]
    public void ScrubberRemovesHomeAndUserName()
    {
        var scrubber = new Scrubber(@"C:\Users\Alexandra", "Alexandra");
        Assert.That(scrubber.Apply(@"C:\Users\Alexandra\AppData and ""C:\\Users\\Alexandra\\x"" by alexandra"),
            Is.EqualTo(@"~\AppData and ""~\\x"" by <user>"));
        Assert.That(new Scrubber("/home/bob", "bob").Apply("bobcat in /home/bob/x"), Is.EqualTo("bobcat in ~/x"));
        Assert.That(new Scrubber("/home/bob", "bob").Apply("Caching Steam ID:  76561197960287930 [API loaded no]"),
            Is.EqualTo("Caching Steam ID:  <steam id> [API loaded no]"));
    }

    [Test]
    public void LogTailReturnsOnlyCompleteNewLines()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "old line\n");
            var tail = new LogTail(file);
            File.AppendAllText(file, "first\r\nsecond par");
            Assert.That(tail.ReadNewLines(), Is.EqualTo(new[] { "first" }));
            // A multi-byte character split across two writes.
            var euro = Encoding.UTF8.GetBytes("€");
            using (var s = new FileStream(file, FileMode.Append)) s.Write(euro, 0, 1);
            Assert.That(tail.ReadNewLines(), Is.Empty);
            using (var s = new FileStream(file, FileMode.Append)) { s.Write(euro, 1, 2); s.Write("t\n"u8); }
            Assert.That(tail.ReadNewLines(), Is.EqualTo(new[] { "second par€t" }));
            File.WriteAllText(file, "");
            Assert.Throws<InvalidOperationException>(() => tail.ReadNewLines());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Test]
    public void DlcSelection()
    {
        var installed = new[] { "Royalty", "Ideology", "Biotech" }
            .Select(n => new ModFolder("/Data/" + n, "ludeon.rimworld." + n.ToLowerInvariant(), n, null)).ToList();
        Assert.That(Options.Parse([]).SelectDlc(installed), Has.Count.EqualTo(3));
        Assert.That(Options.Parse(["--dlc", "none"]).SelectDlc(installed), Is.Empty);
        Assert.That(Options.Parse(["--dlc", "ideology, Biotech"]).SelectDlc(installed).Select(d => d.Name),
            Is.EqualTo(new[] { "Ideology", "Biotech" }));
        Assert.Throws<SetupException>(() => Options.Parse(["--dlc", "Anomaly"]).SelectDlc(installed));
    }

    [Test]
    public void ModsKeepTheirOrderAndUnknownSuitesAreRejected()
    {
        // The harness alone has no suites: a case pack adds them.
        Assert.That(Options.Parse([]).SuiteNames, Is.Empty);
        var o = Options.Parse(["--mod", "a", "--mod", "b"]);
        Assert.That(o.Mods, Is.EqualTo(new[] { "a", "b" }));
        Assert.Throws<SetupException>(() => Options.Parse(["--suite", "everything"]));
    }

    [Test]
    public void BuildCommandsNeedTheirArguments()
    {
        Assert.Throws<SetupException>(() => Options.Parse(["bundle", "--out", "b.zip"]));
        Assert.Throws<SetupException>(() => Options.Parse(["fetch"]));
        var fetch = Options.Parse(["fetch", "rwmt.multiplayer", "--mod", "built"]);
        Assert.That((fetch.Command, fetch.PackageId), Is.EqualTo(("fetch", "rwmt.multiplayer")));
        Assert.That(Options.Parse(["fetch", "RWMT.Multiplayer"]).PackageId, Is.EqualTo("rwmt.multiplayer"));
    }

    // RimWorld compares package IDs case-insensitively (RIMW-142).
    [Test]
    public void PackageIdsAreNormalizedToLowerCase() =>
        Assert.That(PackageIds.Normalize("CH4AcKO3.SearchAndRescue"), Is.EqualTo("ch4acko3.searchandrescue"));

    [Test]
    public void UnknownArgumentsAreRejected() => Assert.Throws<SetupException>(() => Options.Parse(["--gmae", "x"]));
}
