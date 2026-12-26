using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

/// <summary>Which event of a game's log answers a request, with a fake RIMAPI that writes the log when the action runs.</summary>
public class RequestTests
{
    private const string Action = "colonist", Phase = "spawned";

    private static string Event(string name, string? request)
    {
        var line = new JsonObject { ["phase"] = Phase, ["peer"] = "client", ["data"] = new JsonObject { ["name"] = name } };
        if (request != null) line["request"] = request;
        return "[LIVE] " + line.ToJsonString();
    }

    /// <summary>
    /// Runs <paramref name="ask"/> on a client whose game writes, for its n-th action, the lines that
    /// <paramref name="answer"/> gives for n and the content of the request file.
    /// </summary>
    private static async Task Ask(Func<Peer, Task> ask, Func<int, JsonNode?, string[]> answer)
    {
        var dir = Path.Combine(Path.GetTempPath(), "livetest-" + Guid.NewGuid().ToString("N"));
        using var peer = new Peer("client", dir, new Journal(Path.Combine(dir, "journal.json"), TextWriter.Null), new JsonArray());
        Directory.CreateDirectory(peer.Profile);
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{peer.ApiPort}/");
        listener.Start();
        var serving = Task.Run(async () =>
        {
            for (var runs = 0;;)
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
                if (context.Request.HttpMethod == "POST")
                {
                    var file = File.Exists(peer.RequestPath) ? JsonNode.Parse(File.ReadAllText(peer.RequestPath)) : null;
                    File.AppendAllLines(peer.LogPath, answer(++runs, file));
                }
                var action = new JsonObject
                {
                    ["id"] = "x", ["name"] = "Live: " + Action, ["category"] = Peer.Category, ["assembly"] = Peer.Assembly, ["is_runnable"] = true,
                };
                var body = new JsonObject { ["success"] = true, ["data"] = new JsonObject { ["actions"] = new JsonArray(action) } };
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body.ToJsonString()));
                context.Response.Close();
            }
        });
        try
        {
            await ask(peer);
        }
        finally
        {
            listener.Stop();
            await serving.WaitAsync(TimeSpan.FromSeconds(10));
            Directory.Delete(dir, true);
        }
    }

    private static Task<JsonObject> Request(Peer peer, string name, int timeoutSeconds = 15) =>
        peer.RequestAsync(Action, Phase, new JsonObject { ["name"] = name }, CancellationToken.None, timeoutSeconds);

    [Test]
    public Task ARequestSkipsTheEventsOfOthers() => Ask(
        async peer => Assert.That((string?)(await Request(peer, "mine"))["name"], Is.EqualTo("mine")),
        (_, file) => [Event("theirs", "host-1"), Event("nobody's", null), Event("mine", (string?)file!["id"])]);

    [Test]
    public Task EachRequestHasAnIdOfItsOwnNextToWhatItAsksFor() => Ask(async peer =>
    {
        var request = new JsonObject { ["name"] = "again" };
        for (var i = 1; i <= 2; i++)
            Assert.That((string?)(await peer.RequestAsync(Action, Phase, request, CancellationToken.None))["name"], Is.EqualTo("client-" + i));
    }, (_, file) =>
    {
        Assert.That(file!["request"]!.ToJsonString(), Is.EqualTo("""{"name":"again"}"""));
        var id = (string)file["id"]!;
        return [Event(id, id)];
    });

    [Test]
    public Task ALateEventOfAnEarlierRequestDoesNotAnswerTheNext() => Ask(async peer =>
    {
        Assert.ThrowsAsync<TimeoutException>(() => Request(peer, "slow", timeoutSeconds: 0));
        Assert.That((string?)(await Request(peer, "next"))["name"], Is.EqualTo("next"));
    }, (run, _) => run == 1 ? [] : [Event("slow", "client-1"), Event("next", "client-2")]);

    [Test]
    public Task ARequestWithoutItsEventTimesOutAndSaysWhich() => Ask(
        peer =>
        {
            var failure = Assert.ThrowsAsync<TimeoutException>(() => Request(peer, "mine", timeoutSeconds: 1));
            Assert.That(failure!.Message, Is.EqualTo("No spawned event from client for request client-1 ('Live: colonist') in 1 s; "
                + "it wrote spawned for: host-1, no request"));
            return Task.CompletedTask;
        },
        (_, _) => [Event("theirs", "host-1"), Event("nobody's", null)]);

    [Test]
    public Task ATimeoutWithoutAnyEventNamesTheRequestToo() => Ask(
        peer =>
        {
            var failure = Assert.ThrowsAsync<TimeoutException>(() => Request(peer, "mine", timeoutSeconds: 0));
            Assert.That(failure!.Message, Is.EqualTo("No spawned event from client for request client-1 ('Live: colonist') in 0 s"));
            return Task.CompletedTask;
        },
        (_, _) => []);

    [Test]
    public Task AnActionWithoutARequestTakesTheFirstEvent() => Ask(
        async peer => Assert.That((string?)(await peer.EventAsync(Action, Phase, CancellationToken.None))["name"], Is.EqualTo("nobody's")),
        (_, file) =>
        {
            Assert.That(file, Is.Null);
            return [Event("nobody's", null), Event("theirs", "host-1")];
        });
}
