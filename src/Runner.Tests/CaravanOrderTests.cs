using System.Text.Json.Nodes;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class CaravanOrderTests
{
    private const string Attack = "\"RimWorld.Planet.CaravanArrivalAction_AttackSettlement\"";

    private static JsonObject Sent(string picked = "null") =>
        JsonNode.Parse($$"""{ "caravan": "caravan", "tile": 7, "picked": {{picked}}, "arrivals": 1 }""")!.AsObject();

    private static JsonObject Snapshot(bool moving, int destination, string action, int arrivals) => JsonNode.Parse(
        $$"""{ "caravans": { "caravan": { "moving": {{(moving ? "true" : "false")}}, "destination": {{destination}}, "arrival_action": {{action}}, "arrivals": {{arrivals}} } } }""")!.AsObject();

    [Test]
    public void AnOrderIsThereOnceTheCaravanTravelsWithIt()
    {
        Assert.That(MultiplayerAcceptance.CaravanSent(Snapshot(true, 7, "null", 1), Sent()), Is.True);
        Assert.That(MultiplayerAcceptance.CaravanSent(Snapshot(true, 7, Attack, 1), Sent("\"Attack base\"")), Is.True);
    }

    [Test]
    public void AnEarlierOrderIsNotTheNewOne()
    {
        Assert.That(MultiplayerAcceptance.CaravanSent(Snapshot(false, -1, "null", 1), Sent()), Is.False);
        Assert.That(MultiplayerAcceptance.CaravanSent(Snapshot(true, 8, "null", 1), Sent()), Is.False);
        Assert.That(MultiplayerAcceptance.CaravanSent(Snapshot(true, 7, "null", 1), Sent("\"Attack base\"")), Is.False);
    }

    [Test]
    public void OnlyAnArrivalAfterTheOrderCounts()
    {
        Assert.That(MultiplayerAcceptance.CaravanArrived(Snapshot(false, -1, "null", 1), Sent()), Is.False);
        Assert.That(MultiplayerAcceptance.CaravanArrived(Snapshot(false, -1, "null", 2), Sent()), Is.True);
        // It arrived before a snapshot showed it travelling.
        Assert.That(MultiplayerAcceptance.CaravanSent(Snapshot(false, -1, "null", 2), Sent()), Is.True);
    }

    [Test]
    public void AGameWithoutTheCaravanHasNoArrival()
    {
        Assert.That(MultiplayerAcceptance.CaravanArrived(new JsonObject { ["caravans"] = null }, Sent()), Is.False);
        Assert.That(MultiplayerAcceptance.CaravanSent(new JsonObject { ["caravans"] = new JsonObject() }, Sent()), Is.False);
    }
}
