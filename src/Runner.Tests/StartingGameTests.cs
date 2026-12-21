using System.Text.Json.Nodes;
using LiveTests.Runner;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class StartingGameTests
{
    private static readonly PeerSpec Host = new("host", "Host", StartInGame: true);
    private static readonly PeerSpec Client = new("client", "Client", StartInGame: false);

    private static SuiteDefinition Suite(StartingGame? startingGame)
    {
        var suite = new SuiteDefinition("my-suite", "", [], [Host, Client], (_, _) => throw new NotSupportedException());
        return startingGame == null ? suite : suite with { StartingGame = startingGame };
    }

    [Test]
    public void SuiteStartsFromItsNameWithNoThreatsOnASterileMapByDefault() =>
        Assert.That(Suite(null).GameArguments(Host),
            Is.EqualTo(new[] { "-quicktest", "-livetests-seed=my-suite", "-livetests-no-threats", "-livetests-sterile" }));

    [Test]
    public void SuiteCanKeepTheGeneratedMap() =>
        Assert.That(Suite(StartingGame.For("my-suite") with { Sterile = false }).GameArguments(Host),
            Is.EqualTo(new[] { "-quicktest", "-livetests-seed=my-suite", "-livetests-no-threats" }));

    [Test]
    public void MultiplayerSuiteKeepsTheDefaultUnlessGivenOne()
    {
        static SuiteDefinition Define(StartingGame? startingGame = null) =>
            MultiplayerSuite.Define("mp-suite", "", [], (_, _, _) => throw new NotSupportedException(), startingGame: startingGame);
        Assert.That(Define().StartingGame, Is.EqualTo(new StartingGame("mp-suite", NoThreats: true, Sterile: true)));
        Assert.That(Define(StartingGame.Vanilla).StartingGame, Is.EqualTo(StartingGame.Vanilla));
    }

    [Test]
    public void VanillaStartsPlainQuicktest() =>
        Assert.That(Suite(StartingGame.Vanilla).GameArguments(Host), Is.EqualTo(new[] { "-quicktest" }));

    [Test]
    public void EachOptionAddsItsOwnArgument()
    {
        Assert.That(Suite(new StartingGame(Seed: "livetests")).GameArguments(Host),
            Is.EqualTo(new[] { "-quicktest", "-livetests-seed=livetests" }));
        Assert.That(Suite(new StartingGame(NoThreats: true)).GameArguments(Host),
            Is.EqualTo(new[] { "-quicktest", "-livetests-no-threats" }));
        Assert.That(Suite(new StartingGame(Sterile: true)).GameArguments(Host),
            Is.EqualTo(new[] { "-quicktest", "-livetests-sterile" }));
        Assert.That(Suite(new StartingGame("a1", true)).GameArguments(Host),
            Is.EqualTo(new[] { "-quicktest", "-livetests-seed=a1", "-livetests-no-threats" }));
    }

    [Test]
    public void GameThatJoinsGetsNoStartingGameArguments() =>
        Assert.That(Suite(new StartingGame("a1", true, true)).GameArguments(Client), Is.Empty);

    [TestCase("")]
    [TestCase("a=b")]
    [TestCase("two words")]
    public void SeedTheGameCannotReadIsRefused(string seed) =>
        Assert.That(() => new StartingGame(seed).Arguments(), Throws.ArgumentException.With.Message.Contains("seed"));

    private static JsonObject Snapshot(JsonObject? left, JsonObject? defs = null) => new()
    {
        ["world"] = new JsonObject
        {
            ["sterile"] = left == null ? null : new JsonObject { ["cleared"] = new JsonObject(), ["census"] = left.DeepClone(), ["defs"] = defs },
        },
    };

    private static JsonObject Empty() => new() { ["animals"] = 0, ["plants"] = 0, ["mineables"] = 0, ["items"] = 0, ["triggers"] = 0 };

    [Test]
    public void SterileMapWithNothingLeftPasses() =>
        Assert.That(StartingGame.For("s").Refusal(Snapshot(Empty())), Is.Null);

    [Test]
    public void SterileMapWithSomethingLeftNamesWhat()
    {
        var left = Empty();
        left["plants"] = 3;
        left["triggers"] = 1;
        Assert.That(StartingGame.For("s").Refusal(Snapshot(left)), Is.EqualTo("The sterile start map still holds 3 plants, 1 triggers"));
        var defs = new JsonObject { ["Plant_Grass"] = 3, ["RectTrigger"] = 1 };
        Assert.That(StartingGame.For("s").Refusal(Snapshot(left, defs)),
            Is.EqualTo("The sterile start map still holds 3 plants, 1 triggers (Plant_Grass 3, RectTrigger 1)"));
    }

    [Test]
    public void SterileStartTheGameDoesNotReportIsRefused() =>
        Assert.That(StartingGame.For("s").Refusal(Snapshot(null)), Does.Contain("reports no sterile start"));

    [Test]
    public void StartThatIsNotSterileIsNotChecked() =>
        Assert.That(StartingGame.Vanilla.Refusal(Snapshot(new JsonObject { ["plants"] = 900 })), Is.Null);
}
