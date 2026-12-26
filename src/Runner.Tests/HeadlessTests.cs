using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

/// <summary>Runs without windows: --headless.</summary>
public class HeadlessTests
{
    private string run = "";
    private Journal journal = null!;

    [SetUp]
    public void CreateRun()
    {
        run = Path.Combine(Path.GetTempPath(), "livetest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        journal = new Journal(Path.Combine(run, "journal.json"), TextWriter.Null);
    }

    [TearDown]
    public void DeleteRun() => Directory.Delete(run, recursive: true);

    private Peer NewPeer(string role, bool headless) => new(role, run, journal, []) { Headless = headless };

    [Test]
    public void HeadlessIsOffUnlessAsked()
    {
        Assert.That(Options.Parse([]).Headless, Is.False);
        Assert.That(Options.Parse(["--headless"]).Headless, Is.True);
        Assert.That(Options.Usage, Does.Contain("--headless"));
    }

    [Test]
    public void AGameWithAWindowGetsTheArgumentsItAlwaysGot()
    {
        using var peer = NewPeer("host", headless: false);
        Assert.That(peer.Arguments("MPLiveHost", ["-quicktest", "-livetests-seed=s"]), Is.EqualTo(new[]
        {
            "-savedatafolder=" + Path.Combine(run, "profiles", "host"), "-logFile", Path.Combine(run, "host.engine.log"),
            "-NoFileLog", "-username=MPLiveHost", "-quicktest", "-livetests-seed=s",
        }));
    }

    [Test]
    public void AHeadlessGameGetsOneArgumentMore()
    {
        using var windowed = NewPeer("host", headless: false);
        using var headless = NewPeer("host", headless: true);
        Assert.That(headless.Arguments("MPLiveHost", ["-quicktest"]),
            Is.EqualTo(windowed.Arguments("MPLiveHost", ["-quicktest"]).Append("-headless")));
        Assert.That(headless.Arguments("MPLiveClient", []), Does.Contain("-headless"));
    }

    // The arbiter's arguments hold it in every run.
    [TestCase(true)]
    [TestCase(false)]
    public void TheArbiterGetsHeadlessOnce(bool headless)
    {
        using var arbiter = NewPeer("arbiter", headless);
        var args = arbiter.Arguments("MPLiveArbiter", ArbiterCommand.Arguments("-batchmode -nographics -arbiter"));
        Assert.That(args.Count(a => a == "-headless"), Is.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ARestartedGameKeepsItsMode(bool headless)
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("The stand-in for the game is a shell script.");
        var script = Path.Combine(run, "game.sh");
        // One line of arguments for each start.
        File.WriteAllText(script, "#!/bin/sh\necho \"$*\" >> \"$(dirname \"$0\")/starts\"\nexec sleep 120\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var game = new GameInstall(run, script, Path.Combine(run, "Mods"), "1.7", []);
        var starts = Path.Combine(run, "starts");
        using var peer = NewPeer("client", headless);
        using var api = new HttpListener();
        api.Prefixes.Add($"http://localhost:{peer.ApiPort}/");
        api.Start();
        var answer = Task.Run(async () =>
        {
            var context = await api.GetContextAsync();
            // The restarted game is only stopped once it has written its line.
            while (File.ReadAllLines(starts).Length < 2) await Task.Delay(50);
            context.Response.Close(Encoding.UTF8.GetBytes("""{"success":true}"""), willBlock: true);
        });
        peer.Launch(game, run, "Client", []);
        try
        {
            for (var i = 0; i < 200 && !File.Exists(starts); i++) await Task.Delay(50);
            await peer.RestartAsync(new Dictionary<string, string>(), CancellationToken.None);
            await answer;
        }
        finally
        {
            Run.StopGames([peer], journal, TimeSpan.FromSeconds(10));
        }
        var lines = File.ReadAllLines(starts);
        Assert.That(lines, Has.Length.EqualTo(2));
        Assert.That(lines.Select(l => l.Split(' ').Contains("-headless")), Is.All.EqualTo(headless));
    }

    /// <summary>A case that changes a window between two that only read the game's state.</summary>
    private sealed class WindowSuite(Peer game) : SuiteBase([game], CancellationToken.None)
    {
        public override List<CaseResult> Cases { get; } =
            [new("W01", "a state"), new("W02", "a window") { NeedsWindow = true }, new("W03", "another state")];

        public List<string> Ran { get; } = [];

        public override async Task RunAsync()
        {
            foreach (var c in Cases)
                await Step(c.Id, () =>
                {
                    Ran.Add(c.Id);
                    return Task.FromResult<JsonNode>(new JsonObject());
                });
        }

        /// <summary>A case that waits for a draw but is not marked.</summary>
        public Task RunUnmarked() => Step("W01", async () => await GuiRequest(Peers[0], []));
    }

    [Test]
    public async Task ACaseThatNeedsAWindowIsBlockedAndTheSuiteGoesOn()
    {
        using var game = NewPeer("game", headless: true);
        var suite = new WindowSuite(game);
        await suite.RunAsync();
        Assert.That(suite.Ran, Is.EqualTo(new[] { "W01", "W03" }));
        Assert.That(suite.Cases.Select(c => c.Status), Is.EqualTo(new[] { "PASS", "BLOCKED", "PASS" }));
        Assert.That(suite.Cases[1].Detail, Does.Contain("needs a drawn window").And.Contain("without --headless"));
    }

    [Test]
    public async Task ACaseThatNeedsAWindowRunsInARunWithWindows()
    {
        using var game = NewPeer("game", headless: false);
        var suite = new WindowSuite(game);
        await suite.RunAsync();
        Assert.That(suite.Cases.Select(c => c.Status), Is.All.EqualTo("PASS"));
    }

    // The game is not even asked: nothing answers this peer's port.
    [Test]
    public void AnUnmarkedCaseThatWaitsForADrawIsBlockedAtOnce()
    {
        using var game = NewPeer("game", headless: true);
        var suite = new WindowSuite(game);
        var e = Assert.ThrowsAsync<CaseBlocked>(suite.RunUnmarked);
        Assert.That(e!.Message, Does.Contain("'gui' waits for the game game to draw").And.Contain("without --headless"));
        Assert.That(suite.Cases[0].Status, Is.EqualTo("BLOCKED"));
    }

    [Test]
    public void TheDashboardSaysThatTheRunIsHeadless()
    {
        var status = new RunStatus();
        status.Describe("My Mod");
        Assert.That((bool)status.Snapshot()["headless"]!, Is.False);
        status.Describe("My Mod", headless: true);
        Assert.That((bool)status.Snapshot()["headless"]!, Is.True);
    }

    [Test]
    public void TheReportSaysThatTheRunWasHeadless()
    {
        JsonObject environment = new() { ["suite"] = "s" };
        Run.DescribeMode(environment, headless: false);
        Assert.That(environment.ContainsKey("headless"), Is.False);
        Run.DescribeMode(environment, headless: true);
        var report = new Report { Name = "My Mod", RunDir = run, Cases = [], Environment = environment, Evidence = [] };
        Assert.That(report.Markdown(), Does.Contain("| headless | yes (--headless)"));
        Assert.That((string)report.Json()["environment"]!["headless"]!, Does.StartWith("yes"));
    }
}
