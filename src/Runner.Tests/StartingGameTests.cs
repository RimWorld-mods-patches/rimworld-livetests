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
    public void SuiteStartsFromItsNameWithNoThreatsByDefault() =>
        Assert.That(Suite(null).GameArguments(Host),
            Is.EqualTo(new[] { "-quicktest", "-livetests-seed=my-suite", "-livetests-no-threats" }));

    [Test]
    public void MultiplayerSuiteKeepsTheDefaultUnlessGivenOne()
    {
        static SuiteDefinition Define(StartingGame? startingGame = null) =>
            MultiplayerSuite.Define("mp-suite", "", [], (_, _, _) => throw new NotSupportedException(), startingGame: startingGame);
        Assert.That(Define().StartingGame, Is.EqualTo(new StartingGame("mp-suite", NoThreats: true)));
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
        Assert.That(Suite(new StartingGame("a1", true)).GameArguments(Host),
            Is.EqualTo(new[] { "-quicktest", "-livetests-seed=a1", "-livetests-no-threats" }));
    }

    [Test]
    public void GameThatJoinsGetsNoStartingGameArguments() =>
        Assert.That(Suite(new StartingGame("a1", true)).GameArguments(Client), Is.Empty);

    [TestCase("")]
    [TestCase("a=b")]
    [TestCase("two words")]
    public void SeedTheGameCannotReadIsRefused(string seed) =>
        Assert.That(() => new StartingGame(seed).Arguments(), Throws.ArgumentException.With.Message.Contains("seed"));
}
