using System.Text.Json.Nodes;
using LiveTests.Runner;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class ArbiterTests
{
    // As HostUtil.StartArbiter builds it.
    private const string Command =
        "-batchmode -nographics -arbiter -logfile arbiter_log.txt -connect=127.0.0.1:50123 \"-savedatafolder=C:\\Test runs\\host\"";

    [Test]
    public void TheArbiterKeepsMultiplayersArgumentsButNotTheHostsFolders() =>
        Assert.That(ArbiterCommand.Arguments(Command),
            Is.EqualTo(new[] { "-batchmode", "-nographics", "-arbiter", "-connect=127.0.0.1:50123", "-headless" }));

    [Test]
    public void HeadlessIsNotAddedTwice() =>
        Assert.That(ArbiterCommand.Arguments("-Headless -arbiter"), Is.EqualTo(new[] { "-Headless", "-arbiter" }));

    private static SuiteDefinition Suite(bool arbiter) =>
        MultiplayerSuite.Define("suite", "", [], (_, _, _) => throw new NotSupportedException(), arbiter: arbiter);

    [Test]
    public void OnlyASuiteWithTheOptionHasAThirdGameWhichStartsLater()
    {
        Assert.That(Suite(false).Peers.Select(p => p.Role), Is.EqualTo(new[] { "host", "client" }));
        Assert.That(Suite(false).Peers.Any(p => p.StartedLater), Is.False);
        Assert.That(Suite(false).Environment, Is.Empty);
        Assert.That(Suite(true).Peers.Select(p => (p.Role, p.StartedLater)),
            Is.EqualTo(new[] { ("host", false), ("client", false), ("arbiter", true) }));
        Assert.That(Suite(true).Environment, Contains.Key("arbiter"));
    }

    private static JsonObject Snapshot(string changes = "{}")
    {
        var snapshot = JsonNode.Parse("""
            {"connected":true,"desynced":false,"simulating":false,"players":["client","host"],"arbiter_playing":true,
             "long_event":null,"timer":500,"thing_id":42}
            """)!.AsObject();
        foreach (var (key, value) in JsonNode.Parse(changes)!.AsObject()) snapshot[key] = value?.DeepClone();
        return snapshot;
    }

    [Test]
    public void APairNeedsTheArbiterOnlyInASuiteWithOne()
    {
        JsonObject[] with = [Snapshot(), Snapshot()], without = [Snapshot(), Snapshot("""{"arbiter_playing":false}""")];
        Assert.DoesNotThrow(() => MultiplayerAcceptance.AssertPair(with, ["thing_id"], arbiter: true));
        Assert.DoesNotThrow(() => MultiplayerAcceptance.AssertPair(without, ["thing_id"]));
        var e = Assert.Throws<CaseFailure>(() => MultiplayerAcceptance.AssertPair(without, ["thing_id"], arbiter: true));
        Assert.That(e!.Message, Does.StartWith("The arbiter must be playing"));
    }

    [TestCase("{}", null)]
    [TestCase("""{"connected":false}""", "The arbiter must be playing, caught up")]
    [TestCase("""{"desynced":true}""", "The arbiter must be playing, caught up")]
    [TestCase("""{"simulating":true}""", "The arbiter must be playing, caught up")]
    [TestCase("""{"thing_id":7}""", "The arbiter's fixtures differ")]
    [TestCase("""{"long_event":"GeneratingMap","timer":320}""",
        "The arbiter is in the long event \"GeneratingMap\", its timer at 320 and the host's at 500")]
    public void TheArbitersProblemIsNamed(string changes, string? expected)
    {
        var problem = MultiplayerAcceptance.ArbiterProblem(Snapshot(), Snapshot(changes), ["thing_id"]);
        if (expected == null) Assert.That(problem, Is.Null);
        else Assert.That(problem, Does.StartWith(expected));
    }

    private static JsonObject Report(string json) => JsonNode.Parse(json)!.AsObject();

    private const string Playing = """{"game_tick":500,"maps":[{"id":0,"ticks":480}]}""", NoGame = """{"game_tick":-1,"maps":null}""";

    [TestCase(Playing, Playing, new string[0])]
    [TestCase(NoGame, NoGame, new[] { "the host had no game to report", "the client had no game to report" })]
    [TestCase(Playing, NoGame, new[] { "the client had no game to report" })]
    [TestCase(NoGame, Playing, new[] { "the host had no game to report" })]
    public void GamesWithoutAReportAreNotTheSame(string onHost, string onClient, string[] expected) =>
        Assert.That(MultiplayerAcceptance.GameDifferences(Report(onHost), Report(onClient), "host", "client"), Is.EqualTo(expected));

    [Test]
    public void GamesThatDifferAreNotTheSame() =>
        Assert.That(MultiplayerAcceptance.GameDifferences(Report(Playing), Report(Playing.Replace("480", "481")), "host", "client"),
            Has.Count.EqualTo(1).And.Some.Contains("481"));

    [Test]
    public void AGameThatWasNotPreparedCannotBeStartedLater()
    {
        var root = Path.Combine(Path.GetTempPath(), "livetest-" + Guid.NewGuid().ToString("N"));
        using var peer = new Peer("arbiter", root, new Journal(Path.Combine(root, "journal.json"), TextWriter.Null), []);
        Assert.Throws<InvalidOperationException>(() => peer.LaunchLater([], new Dictionary<string, string>()));
        // Never started: stopping it at the end of a run that failed before the host asked for it does nothing.
        Assert.DoesNotThrow(() => peer.Stop(TimeSpan.Zero));
    }
}
