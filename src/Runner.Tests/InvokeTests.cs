using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

/// <summary>Peer.InvokeAsync against a fake RIMAPI 2.0 on the peer's port: its routes, its envelope and its errors.</summary>
public class InvokeTests
{
    private const string Id = "TGl2ZVRlc3Rz";

    private static JsonObject Action(string name, bool runnable = true) => new()
    {
        ["id"] = Id, ["name"] = name, ["category"] = Peer.Category, ["assembly"] = Peer.Assembly,
        ["declaring_type"] = "LiveTests.Actions", ["signature"] = "LiveTests.Actions.Snapshot()", ["is_runnable"] = runnable,
    };

    private static JsonObject Ok(JsonNode data) => new() { ["success"] = true, ["data"] = data, ["errors"] = new JsonArray() };

    private static JsonObject Fail(string code, string error) =>
        new() { ["success"] = false, ["error_code"] = code, ["errors"] = new JsonArray(error) };

    private static JsonObject List(params JsonNode[] actions) =>
        Ok(new JsonObject { ["count"] = actions.Length, ["filter"] = "Live: snapshot", ["actions"] = new JsonArray(actions) });

    /// <summary>Runs InvokeAsync("snapshot") with one answer for the list and one for the run; returns the requests.</summary>
    private static async Task<(Exception? Failure, List<string> Requests, JsonArray Evidence)> Invoke(
        (int Status, string Body) list, (int Status, string Body)? run = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "livetest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var evidence = new JsonArray();
        var requests = new List<string>();
        using var peer = new Peer("host", dir, new Journal(Path.Combine(dir, "journal.json"), TextWriter.Null), evidence);
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{peer.ApiPort}/");
        listener.Start();
        var serving = Task.Run(async () =>
        {
            foreach (var answer in run == null ? [list] : new[] { list, run.Value })
            {
                var context = await listener.GetContextAsync();
                requests.Add($"{context.Request.HttpMethod} {context.Request.Url!.PathAndQuery}");
                context.Response.StatusCode = answer.Status;
                var bytes = Encoding.UTF8.GetBytes(answer.Body);
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        });
        Exception? failure = null;
        try
        {
            await peer.InvokeAsync("snapshot", CancellationToken.None);
        }
        catch (Exception e)
        {
            failure = e;
        }
        finally
        {
            Directory.Delete(dir, true);
        }
        await serving.WaitAsync(TimeSpan.FromSeconds(10));
        return (failure, requests, evidence);
    }

    [Test]
    public async Task ListsByTheFullNameAndRunsTheActionById()
    {
        var ran = Ok(Action("Live: snapshot")).ToJsonString();
        var (failure, requests, evidence) = await Invoke((200, List(Action("Live: snapshot")).ToJsonString()), (200, ran));
        Assert.That(failure, Is.Null);
        Assert.That(requests, Is.EqualTo(new[]
        {
            "GET /api/v1/dev/debug-actions?filter=Live%3A%20snapshot",
            "POST /api/v1/dev/debug-actions/run?id=" + Id,
        }));
        Assert.That(evidence[0]!["result"]!.ToJsonString(), Is.EqualTo(ran));
    }

    [Test]
    public async Task AnActionTheGameStateDoesNotAllowFailsWithRimapisReason()
    {
        const string reason = "Request validation failed: debug action is not allowed in the current game state "
            + "(allowed: PlayingOnMap, or a DLC it needs is not active)";
        var (failure, _, evidence) = await Invoke((200, List(Action("Live: snapshot")).ToJsonString()),
            (400, Fail("validation_error", reason).ToJsonString()));
        Assert.That(failure, Is.TypeOf<InvalidOperationException>());
        Assert.That(failure!.Message, Is.EqualTo($"'Live: snapshot' failed on host: HTTP 400 validation_error: {reason}"));
        Assert.That(evidence, Has.Count.EqualTo(1), "the refused run is evidence too");
    }

    [Test]
    public async Task AnActionThatThrowsFailsWithItsMessageNotAsUncertain()
    {
        var (failure, _, _) = await Invoke((200, List(Action("Live: snapshot")).ToJsonString()),
            (500, Fail("internal_error", "Debug action failed: boom").ToJsonString()));
        Assert.That(failure!.Message, Is.EqualTo("'Live: snapshot' failed on host: HTTP 500 internal_error: Debug action failed: boom"));
    }

    [Test]
    public async Task ARunAnswerThatIsNotJsonLeavesTheOutcomeUncertain()
    {
        var (failure, _, _) = await Invoke((200, List(Action("Live: snapshot")).ToJsonString()), (502, "<html>Bad gateway</html>"));
        Assert.That(failure!.Message, Does.StartWith("'Live: snapshot' on host: outcome uncertain, not retried: HTTP 502, answer not JSON: "));
    }

    [Test]
    public async Task AnEmptyListAnswerNamesItsStatus()
    {
        var (failure, _, _) = await Invoke((503, ""));
        Assert.That(failure!.Message, Does.StartWith("Discovering 'Live: snapshot' on host failed: HTTP 503, answer not JSON: "));
    }

    [Test]
    public async Task AFailedListNamesRimapisReason()
    {
        var (failure, requests, _) = await Invoke((500, Fail("internal_error", "Failed to list debug actions: x").ToJsonString()));
        Assert.That(failure!.Message,
            Is.EqualTo("Discovering 'Live: snapshot' on host failed: HTTP 500 internal_error: Failed to list debug actions: x"));
        Assert.That(requests, Has.Count.EqualTo(1), "nothing is run");
    }

    [Test]
    public async Task OnlyTheExactNameInTheTestModsCategoryAndAssemblyMatches()
    {
        var other = Action("Live: snapshot");
        other["assembly"] = "SomeMod";
        var (failure, requests, _) = await Invoke((200, List(Action("Live: snapshot extra"), other).ToJsonString()));
        Assert.That(failure!.Message, Is.EqualTo("Expected one 'Live: snapshot' action on host, found 0"));
        Assert.That(requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AnActionThatIsNotRunnableIsNotRun()
    {
        var (failure, requests, _) = await Invoke((200, List(Action("Live: snapshot", runnable: false)).ToJsonString()));
        Assert.That(failure!.Message, Is.EqualTo("'Live: snapshot' is not runnable on host"));
        Assert.That(requests, Has.Count.EqualTo(1));
    }

    [Test]
    public void TheReasonFallsBackToTheBodyWithoutErrors() =>
        Assert.That(Peer.ApiError(HttpStatusCode.NotFound, JsonNode.Parse("""{"success":false}""")),
            Is.EqualTo("""HTTP 404: {"success":false}"""));
}
