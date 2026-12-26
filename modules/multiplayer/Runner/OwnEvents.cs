using System.Text.Json.Nodes;

namespace LiveTests.Runner;

// Checks the harness itself: a request returns its own event, not that of the other player's command.
internal abstract partial class MultiplayerSuite
{
    private int holds;

    /// <summary>
    /// Both players ask for a thing at nearly the same time, with the game of <paramref name="held"/> held back. That game
    /// has the other player's command, but runs it only once its own player's command waits behind it, so after its own
    /// player asked it always writes the other's "spawned" event first. Each request must return the thing it asked for.
    /// </summary>
    protected async Task<JsonNode> AskWhileCommandWaitsAsync(Peer held)
    {
        var other = held == host ? client : host;
        // A name is taken for the whole game.
        var hold = ++holds;
        await held.EventAsync("hold commands", "commands_held", ct);
        var first = await SpawnFor(other);
        var second = await SpawnFor(held);
        var waited = (await held.EventAsync("held commands", "held_commands", ct))["waited"];
        // Otherwise the case would pass without having tested anything.
        if (waited is not JsonArray order || !order.Select(w => (string?)w).SequenceEqual(["other", "own"]))
            throw new CaseFailure($"setup: the {held.Role} should have held back the {other.Role}'s command and then its own, "
                + $"not {waited?.ToJsonString() ?? "none"}");
        await WaitPair();
        return new JsonObject { [other.Role] = first, [held.Role] = second, ["waited"] = waited.DeepClone() };

        async Task<JsonNode> SpawnFor(Peer peer)
        {
            var name = $"asked by {peer.Role} in hold {hold}, of the {held.Role}";
            var spawned = await peer.RequestAsync("spawn", "spawned", new JsonObject { ["name"] = name, ["def"] = "WoodLog" }, ct);
            if ((string?)spawned["name"] != name)
                throw new CaseFailure($"The {peer.Role} asked for \"{name}\" and got the event of another command: {spawned.ToJsonString()}");
            return spawned.DeepClone();
        }
    }
}
