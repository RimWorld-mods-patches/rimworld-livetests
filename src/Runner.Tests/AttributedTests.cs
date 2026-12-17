using System.Text.Json.Nodes;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

/// <summary>AttributedAsync with two peers that never start a game: only their logs are read.</summary>
public class AttributedTests
{
    private sealed class Probe(Peer host, Peer client) : MultiplayerSuite(host, client, CancellationToken.None)
    {
        public override List<CaseResult> Cases { get; } = [new("MAP02", "a refused map")];

        public override Task RunAsync() => Task.CompletedTask;

        public Task<JsonNode> RunAttributedAsync(Func<Task<JsonNode>> work) => AttributedAsync(work);

        /// <summary>The work as case MAP02, which expects <paramref name="pattern"/>.</summary>
        public Task RunExpectingAsync(string pattern, Func<Task<JsonNode>> work) =>
            Step("MAP02", () => AttributedAsync(() =>
            {
                ExpectError(pattern);
                return work();
            }));
    }

    [Test]
    public void AnErrorTheCaseExpectsDoesNotFailIt()
    {
        var run = Path.Combine(Path.GetTempPath(), "livetest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        var journal = new Journal(Path.Combine(run, "journal.json"), TextWriter.Null);
        using var host = new Peer("host", run, journal, []);
        using var client = new Peer("client", run, journal, []);
        try
        {
            var suite = new Probe(host, client);
            Assert.DoesNotThrowAsync(() => suite.RunExpectingAsync("No map named nowhere", () =>
            {
                File.AppendAllText(host.LogPath, "01:00:00 ERROR No map named nowhere\n");
                return Task.FromResult<JsonNode>(new JsonObject());
            }));
            Assert.That(suite.Cases[0].Status, Is.EqualTo("PASS"));
        }
        finally
        {
            Directory.Delete(run, recursive: true);
        }
    }

    [Test]
    public void ACaseWhoseWorkPassesWithAnArrayAndLogsAnErrorFailsOnTheError()
    {
        var run = Path.Combine(Path.GetTempPath(), "livetest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        var journal = new Journal(Path.Combine(run, "journal.json"), TextWriter.Null);
        using var host = new Peer("host", run, journal, []);
        using var client = new Peer("client", run, journal, []);
        try
        {
            var suite = new Probe(host, client);
            var failure = Assert.ThrowsAsync<CaseFailure>(() => suite.RunAttributedAsync(() =>
            {
                File.AppendAllText(host.LogPath, "01:00:00 ERROR Something broke\n");
                return Task.FromResult<JsonNode>(new JsonArray(1, 2));
            }));
            Assert.That(failure!.Message, Is.EqualTo("The host logged an error (1 new in all; the case's own checks "
                + "passed): 01:00:00 ERROR Something broke; "
                + "no mod could be attributed: the host's error has no stack"));
            // The work's own result stays the evidence.
            Assert.That(failure.Evidence?.ToJsonString(), Is.EqualTo("[1,2]"));
        }
        finally
        {
            Directory.Delete(run, recursive: true);
        }
    }
}
