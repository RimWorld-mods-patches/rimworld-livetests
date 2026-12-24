using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LiveTests.Runner;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class TextureCacheTests
{
    private string root = null!;
    private StringWriter log = null!;
    private string RunDir => Path.Combine(root, "results", "20261224-120000");
    private string Outside => Path.Combine(root, "outside");
    private string Payload => Path.Combine(Outside, "payload.txt");

    [SetUp]
    public void SetUp()
    {
        root = Path.Combine(Path.GetTempPath(), "livetest-" + Guid.NewGuid().ToString("N"));
        log = new StringWriter();
        Directory.CreateDirectory(RunDir);
        Directory.CreateDirectory(Outside);
        File.WriteAllText(Payload, "keep me");
    }

    [TearDown]
    public void TearDown()
    {
        log.Dispose();
        FsLinks.DeleteFolder(root);
    }

    private Journal NewJournal() => new(Path.Combine(root, "state", "journal.json"), log);

    private Peer NewPeer(string role, Journal journal) => new(role, RunDir, journal, new JsonArray());

    private static string CacheOf(string profile) => Path.Combine(profile, "TextureCache");

    private static string Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "content");
        return path;
    }

    private static void WriteCache(string profile)
    {
        Write(Path.Combine(CacheOf(profile), "one.dds"));
        Write(Path.Combine(CacheOf(profile), "a mod", "two.dds"));
    }

    [Test]
    public void TheEndOfASuiteDeletesEveryGamesCacheAndNothingElse()
    {
        var journal = NewJournal();
        Peer[] peers = [NewPeer("host", journal), NewPeer("client", journal)];
        var kept = new List<string> { Write(Path.Combine(RunDir, "report.md")), Write(Path.Combine(RunDir, "host.log")) };
        foreach (var peer in peers)
        {
            WriteCache(peer.Profile);
            kept.Add(Write(Path.Combine(peer.Profile, "Config", "Prefs.xml")));
            kept.Add(Write(Path.Combine(peer.Profile, "Saves", "colony.rws")));
            kept.Add(Write(Path.Combine(peer.Profile, "Saves", "TextureCache", "not the game's.txt")));
            kept.Add(Write(Path.Combine(peer.Profile, "request.json")));
        }

        Run.StopGames(peers, journal, TimeSpan.Zero);

        Assert.That(Directory.EnumerateFiles(RunDir, "*", SearchOption.AllDirectories), Is.EquivalentTo(kept));
        Assert.That(peers.Where(p => Directory.Exists(CacheOf(p.Profile))), Is.Empty);
    }

    [Test]
    public void AProfileWithoutACacheGivesNoWarning()
    {
        TextureCache.Delete(Path.Combine(RunDir, "profiles", "host"), log);
        Assert.That(log.ToString(), Is.Empty);
    }

    [Test]
    public void LinksInsideTheCacheAreRemovedAndNotFollowed()
    {
        var profile = Path.Combine(RunDir, "profiles", "host");
        WriteCache(profile);
        FsLinks.CreateDirectoryLink(Path.Combine(CacheOf(profile), "link"), Outside);
        FsLinks.CreateDirectoryLink(Path.Combine(CacheOf(profile), "a mod", "link"), Outside);
        var gone = Path.Combine(root, "gone");
        Directory.CreateDirectory(gone);
        FsLinks.CreateDirectoryLink(Path.Combine(CacheOf(profile), "a mod", "link to nothing"), gone);
        Directory.Delete(gone);
        // A deletion that enters the links would remove this one.
        var outsideLink = Path.Combine(Outside, "link");
        FsLinks.CreateDirectoryLink(outsideLink, RunDir);
        // Links to files need elevation on Windows.
        if (!OperatingSystem.IsWindows())
            File.CreateSymbolicLink(Path.Combine(CacheOf(profile), "a mod", "link.txt"), Payload);

        TextureCache.Delete(profile, log);

        // The warning first: it says why a cache is still there.
        Assert.That(log.ToString(), Is.Empty);
        Assert.That(Directory.Exists(CacheOf(profile)), Is.False);
        Assert.That(File.ReadAllText(Payload), Is.EqualTo("keep me"));
        Assert.That(FsLinks.IsLink(outsideLink));
    }

    [Test]
    public void ACacheThatIsALinkLosesOnlyTheLink()
    {
        var profile = Path.Combine(RunDir, "profiles", "host");
        Directory.CreateDirectory(profile);
        FsLinks.CreateDirectoryLink(CacheOf(profile), Outside);

        TextureCache.Delete(profile, log);

        Assert.That(FsLinks.IsLink(CacheOf(profile)), Is.False);
        Assert.That(File.ReadAllText(Payload), Is.EqualTo("keep me"));
    }

    [TestCase("profiles/host", "")]
    [TestCase("profiles", "host")]
    [TestCase("", "profiles/host")]
    public void ALinkOnTheWayToTheCacheIsNotFollowed(string link, string below)
    {
        // The suite's folder, its profiles folder or the profile leads to a folder with a cache of its own.
        var suiteDir = Path.Combine(RunDir, "suite");
        var elsewhere = Path.Combine(Outside, below);
        WriteCache(elsewhere);
        var linkPath = FsLinks.Normalize(Path.Combine(suiteDir, link));
        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        FsLinks.CreateDirectoryLink(linkPath, Outside);
        var profile = Path.Combine(suiteDir, "profiles", "host");
        Assert.That(Directory.Exists(CacheOf(profile)), "the cache is reachable through the link");

        TextureCache.Delete(profile, log);

        Assert.That(File.Exists(Path.Combine(CacheOf(elsewhere), "one.dds")));
        Assert.That(log.ToString(), Does.StartWith("Warning: left ").And.Contain("is a link"));
    }

    [Test]
    public void AWorkFolderBehindALinkIsCleaned()
    {
        var linked = Path.Combine(root, "linked");
        FsLinks.CreateDirectoryLink(linked, Path.Combine(root, "results"));
        var profile = Path.Combine(linked, "20261224-120000", "profiles", "host");
        WriteCache(profile);

        TextureCache.Delete(profile, log);

        Assert.That(Directory.Exists(CacheOf(profile)), Is.False);
        Assert.That(log.ToString(), Is.Empty);
    }

    [Test]
    public void AFileThatCannotBeDeletedIsAWarningAndTheOtherGamesCacheStillGoes()
    {
        var journal = NewJournal();
        Peer[] peers = [NewPeer("host", journal), NewPeer("client", journal)];
        foreach (var peer in peers) WriteCache(peer.Profile);
        var folder = Path.Combine(CacheOf(peers[0].Profile), "a mod");
        var (stdout, output) = (Console.Out, new StringWriter());
        using (Undeletable(folder, "two.dds"))
        {
            Console.SetOut(output);
            try
            {
                Assert.DoesNotThrow(() => Run.StopGames(peers, journal, TimeSpan.Zero));
            }
            finally
            {
                Console.SetOut(stdout);
            }
        }

        Assert.That(File.Exists(Path.Combine(folder, "two.dds")), "the test's file could be deleted after all");
        Assert.That(output.ToString(), Does.StartWith("Warning: could not delete " + CacheOf(peers[0].Profile)));
        Assert.That(output.ToString().Trim().Split('\n'), Has.Length.EqualTo(1));
        Assert.That(Directory.Exists(CacheOf(peers[1].Profile)), Is.False);
    }

    [Test]
    public void ACacheThatCannotBeDeletedDoesNotKeepTheGamesEntry()
    {
        var profile = Path.Combine(RunDir, "profiles", "host");
        WriteCache(profile);
        // No process has this PID: the game was closed by hand.
        NewJournal().Add(new JournalEntry(EntryKind.Process, "RimWorld", Target: profile, Pid: int.MaxValue));

        using (Undeletable(Path.Combine(CacheOf(profile), "a mod"), "two.dds")) NewJournal().Replay();

        Assert.That(Directory.Exists(CacheOf(profile)), "the test's file could be deleted after all");
        Assert.That(log.ToString(), Does.StartWith("Warning: could not delete " + CacheOf(profile)));
        Assert.That(NewJournal().Entries, Is.Empty);
    }

    private sealed class Undo(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    /// <summary>Makes the system refuse to delete a file: Windows for an open file, the others for a read-only folder.</summary>
    private static IDisposable Undeletable(string folder, string file)
    {
        if (OperatingSystem.IsWindows())
            return new FileStream(Path.Combine(folder, file), FileMode.Open, FileAccess.Read, FileShare.None);
        if (Environment.IsPrivilegedProcess) Assert.Ignore("Root can delete from a read-only folder; run this test as another user.");
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return new Undo(() =>
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, mode);
        });
    }

    /// <summary>A program that stands in for the game: it runs until it is stopped.</summary>
    private GameInstall FakeGame()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("The stand-in for the game is a shell script.");
        var script = Path.Combine(root, "game.sh");
        File.WriteAllText(script, "#!/bin/sh\nexec sleep 120\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new GameInstall(root, script, Path.Combine(root, "Mods"), "1.7", []);
    }

    [Test]
    public async Task ARestartedGameFindsItsCacheAndTheEndOfTheSuiteDeletesIt()
    {
        var game = FakeGame();
        var journal = NewJournal();
        using var peer = NewPeer("host", journal);
        WriteCache(peer.Profile);
        // What the runner asks a game to know that it is ready.
        using var api = new HttpListener();
        api.Prefixes.Add($"http://localhost:{peer.ApiPort}/");
        api.Start();
        var answer = Task.Run(async () =>
        {
            var context = await api.GetContextAsync();
            context.Response.Close(Encoding.UTF8.GetBytes("""{"success":true}"""), willBlock: true);
        });
        peer.Launch(game, RunDir, "Host", []);
        try
        {
            await peer.RestartAsync(new Dictionary<string, string>(), CancellationToken.None);
            await answer;
            Assert.That(File.Exists(Path.Combine(CacheOf(peer.Profile), "one.dds")), "the restarted game's cache");
        }
        finally
        {
            Run.StopGames([peer], journal, TimeSpan.FromSeconds(10));
        }
        Assert.That(Directory.Exists(CacheOf(peer.Profile)), Is.False);
    }

    [Test]
    public void CleanupStopsAGameThatWasLeftOpenAndDeletesItsCache()
    {
        var game = FakeGame();
        using var peer = NewPeer("host", NewJournal());
        WriteCache(peer.Profile);
        var save = Write(Path.Combine(peer.Profile, "Saves", "colony.rws"));
        peer.Launch(game, RunDir, "Host", []);
        Assert.That(peer.HasExited, Is.False);

        // A new journal, as in `cleanup` after --keep-open and in the run after a killed one.
        NewJournal().Replay();

        Assert.That(peer.HasExited);
        Assert.That(Directory.Exists(CacheOf(peer.Profile)), Is.False);
        Assert.That(File.Exists(save));
        Assert.That(NewJournal().Entries, Is.Empty);
    }

    [Test]
    public void AnOlderRunnersEntryNamesNoProfileAndDeletesNothing()
    {
        var profile = Path.Combine(RunDir, "profiles", "host");
        WriteCache(profile);
        NewJournal().Add(new JournalEntry(EntryKind.Process, "RimWorld", Pid: int.MaxValue));

        NewJournal().Replay();

        Assert.That(Directory.Exists(CacheOf(profile)));
        Assert.That(log.ToString(), Is.Empty);
        Assert.That(NewJournal().Entries, Is.Empty);
    }
}
