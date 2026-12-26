using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

/// <summary>A request that waits for a game to draw, against a game that answers RIMAPI but may draw nothing.</summary>
public class UndrawnWindowTests
{
    private string run = "";
    private Peer client = null!;
    private HttpListener game = null!;

    /// <summary>The events the game logs for each action, by the action's name; an action not here is accepted and logs none.</summary>
    private readonly Dictionary<string, JsonObject> answers = [];
    private readonly List<string> invoked = [];

    /// <summary>The actions the game refuses.</summary>
    private readonly HashSet<string> refused = [];

    [SetUp]
    public void StartGame()
    {
        answers.Clear();
        invoked.Clear();
        refused.Clear();
        run = Path.Combine(Path.GetTempPath(), "livetest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        client = new Peer("client", run, new Journal(Path.Combine(run, "journal.json"), TextWriter.Null), []);
        Directory.CreateDirectory(client.Profile);
        File.WriteAllText(client.LogPath, "");
        game = new HttpListener();
        game.Prefixes.Add($"http://localhost:{client.ApiPort}/");
        game.Start();
        _ = ServeAsync(game);
    }

    [TearDown]
    public void StopGame()
    {
        game.Close();
        client.Dispose();
        Directory.Delete(run, recursive: true);
    }

    private async Task ServeAsync(HttpListener listener)
    {
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
            {
                return;
            }
            JsonObject answer;
            if (context.Request.HttpMethod == "GET")
            {
                var name = context.Request.QueryString["filter"]!;
                answer = new JsonObject
                {
                    ["success"] = true,
                    ["data"] = new JsonObject
                    {
                        ["actions"] = new JsonArray(new JsonObject
                        {
                            ["name"] = name, ["id"] = name, ["category"] = Peer.Category, ["assembly"] = Peer.Assembly, ["is_runnable"] = true,
                        }),
                    },
                };
            }
            else
            {
                var name = context.Request.QueryString["id"]!["Live: ".Length..];
                invoked.Add(name);
                if (answers.TryGetValue(name, out var logged))
                    File.AppendAllText(client.LogPath, "01:00:00 INFO [LIVE] " + logged.ToJsonString() + "\n");
                answer = new JsonObject { ["success"] = !refused.Contains(name) };
            }
            var body = Encoding.UTF8.GetBytes(answer.ToJsonString());
            context.Response.OutputStream.Write(body);
            context.Response.Close();
        }
    }

    private static JsonObject Event(string phase, JsonObject data) => new() { ["phase"] = phase, ["data"] = data };

    private static JsonObject Status(int events, bool waiting, string? error = null) =>
        Event("gui_status", new JsonObject { ["events"] = events, ["waiting"] = waiting, ["error"] = error, ["next"] = "Fast mode" });

    private sealed class SettingsSuite(Peer client) : SuiteBase([client], CancellationToken.None)
    {
        public override List<CaseResult> Cases { get; } = [new("SET01", "a setting")];

        public override Task RunAsync() => throw new NotSupportedException();

        public Task<JsonObject> Use() =>
            WaitDrawn(Peers[0], "use settings", "settings_used", [], timeoutSeconds: 1, status: "give up settings");

        /// <summary>A case that sets a setting and puts it back.</summary>
        public Task RunCase(Func<Task<JsonNode>> work, Func<Task> cleanup) => Step("SET01", () => WithCleanup(work, cleanup));
    }

    [Test]
    public async Task ADrawnRequestIsAnsweredWithoutAskingForItsStatus()
    {
        answers["use settings"] = Event("settings_used", new JsonObject { ["draws"] = 3 });
        var used = await new SettingsSuite(client).Use();
        Assert.That((int?)used["draws"], Is.EqualTo(3));
        Assert.That(invoked, Is.EqualTo(new[] { "use settings" }));
    }

    [Test]
    public void AGameThatDrawsNothingBlocksTheCaseAndIsNamed()
    {
        answers["give up settings"] = Status(events: 0, waiting: true);
        var e = Assert.ThrowsAsync<CaseBlocked>(() => new SettingsSuite(client).Use());
        Assert.That(e!.Message, Does.Contain("the client game drew nothing: 0 OnGUI events in 1 s"));
        Assert.That(e.Message, Does.Contain("both game windows visible, the session unlocked and the display on"));
        Assert.That(invoked, Is.EqualTo(new[] { "use settings", "give up settings" }));
    }

    // It drew, the request never started, or the game says why: each stays a failure with what is known.
    [TestCase(40, true, null, "No fresh settings_used event from client")]
    [TestCase(40, true, null, "\"next\":\"Fast mode\"")]
    [TestCase(0, false, null, "No fresh settings_used event from client")]
    [TestCase(0, true, "the window broke", "the window broke")]
    public void ATimeoutWithoutProofOfZeroDrawsFails(int events, bool waiting, string? error, string expected)
    {
        answers["give up settings"] = Status(events, waiting, error);
        var e = Assert.ThrowsAsync<CaseFailure>(() => new SettingsSuite(client).Use());
        Assert.That(e!.Message, Does.Contain(expected));
    }

    [Test]
    public void AStatusThatFailsKeepsTheRequestsOwnFailure()
    {
        refused.Add("give up settings");
        var e = Assert.ThrowsAsync<CaseFailure>(() => new SettingsSuite(client).Use());
        Assert.That(e!.Message, Does.Contain("No fresh settings_used event from client; then 'give up settings' failed"));
    }

    [Test]
    public void ACleanupThatIsBlockedTooKeepsTheFailureAndItsEvidence()
    {
        var suite = new SettingsSuite(client);
        var evidence = new JsonObject { ["missing"] = "Fast mode" };
        Assert.ThrowsAsync<CaseFailure>(() => suite.RunCase(
            () => throw new CaseFailure("drew no control \"Fast mode\"", evidence), () => throw new CaseBlocked("drew nothing")));
        var result = suite.Cases.Single();
        Assert.That(result.Status, Is.EqualTo("FAIL"));
        Assert.That(result.Detail, Is.EqualTo("drew no control \"Fast mode\""));
        Assert.That(result.Evidence!.ToJsonString(), Is.EqualTo(evidence.ToJsonString()));
    }

    [Test]
    public void ACleanupThatFailsKeepsBlocked()
    {
        var suite = new SettingsSuite(client);
        Assert.ThrowsAsync<CaseBlocked>(() => suite.RunCase(
            () => throw new CaseBlocked("the client game drew nothing"), () => throw new CaseFailure("A settings window is still open")));
        Assert.That(suite.Cases.Single().Status, Is.EqualTo("BLOCKED"));
        Assert.That(suite.Cases.Single().Detail, Is.EqualTo("the client game drew nothing"));
    }

    [Test]
    public void ACleanupThatFailsAfterAPassingCaseFailsIt()
    {
        var suite = new SettingsSuite(client);
        Assert.ThrowsAsync<CaseFailure>(() => suite.RunCase(
            () => Task.FromResult<JsonNode>(new JsonObject()), () => throw new CaseFailure("not put back")));
        Assert.That(suite.Cases.Single().Detail, Is.EqualTo("not put back"));
    }
}
