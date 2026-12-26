using System.Text.Json.Nodes;

namespace LiveTests.Runner;

// Several colonies in one game, for a suite that hosts with Connect(multifaction: true).
internal abstract partial class MultiplayerSuite
{
    /// <summary>How long both games may take to generate a new colony's map.</summary>
    private const int FoundSeconds = 300;

    /// <summary>
    /// The client, a spectator, founds a colony and takes it, as a player does, and closes the opening text. Its home
    /// map gets the name <paramref name="map"/>, for actions that take a map. Each type of <paramref name="work"/>, such
    /// as Hauling, is one that a starting pawn can do. The pawns land in drop pods once the game runs. The evidence is
    /// the colony_requested event, with the pawns. In a game without threats call <see cref="NoThreatsAsync"/> first.
    /// </summary>
    protected async Task<JsonObject> FoundColonyAsync(string name, string map, params string[] work)
    {
        var asked = (JsonObject)(await client.RequestAsync("found colony", "colony_requested", new JsonObject
        {
            ["name"] = name, ["work"] = new JsonArray(work.Select(w => (JsonNode)w).ToArray()),
        }, ct, timeoutSeconds: 120)).DeepClone();
        // Each peer generates the map in a long event of its own, and the client then takes the colony.
        await Until(async () =>
        {
            foreach (var peer in new[] { host, client })
                if ((await peer.SnapshotAsync(ct))["long_event"] != null) return false;
            var own = await ColoniesAsync(client);
            return ColonyId(own, name) is { } id && (int?)own["own"]!["colony"] == id && ColonyId(await ColoniesAsync(host), name) == id;
        }, FoundSeconds, $"The client's new colony {name} did not appear on both peers");
        await client.EventAsync("close opening text", "opening_text_closed", ct);
        await client.RequestAsync("name colony map", "map_named", new JsonObject { ["name"] = map }, ct);
        return asked;
    }

    /// <summary>The peer takes over a colony, as a client must after every join: it comes back as a spectator.</summary>
    protected async Task TakeColonyAsync(Peer peer, string name)
    {
        var taken = (int)(await peer.RequestAsync("take colony", "colony_taken", new JsonObject { ["name"] = name }, ct))["id"]!;
        await Until(async () => (int?)(await ColoniesAsync(peer))["own"]!["colony"] == taken, 20, $"The {peer.Role} did not get the colony {name}");
    }

    /// <summary>
    /// Turns threats off for every colony and the spectators in every game, the arbiter's too; the harness does it for
    /// the active colony only. A suite without threats calls it before a colony is founded, or the games generate
    /// different maps, and again after every load.
    /// </summary>
    protected async Task NoThreatsAsync()
    {
        foreach (var peer in LoggingPeers)
            await peer.EventAsync("no threats", "no_threats", ct);
    }

    /// <summary>
    /// Runs one map at Normal, Fast, Superfast or Ultrafast speed, or stops it with Paused. The map is the first colony's
    /// without a name. Needs a game hosted with async time.
    /// </summary>
    protected Task MapSpeedAsync(Peer peer, string? map, string speed) =>
        peer.RequestAsync("map speed", "map_speed_requested", new JsonObject { ["map"] = map, ["speed"] = speed }, ct);

    /// <summary>
    /// What one game holds of the colonies: "own", this player's side, and "shared", which is equal on both peers once
    /// the game is paused. A suite whose test mod adds values to either asks for them with <see cref="ColoniesRequest"/>.
    /// </summary>
    protected async Task<JsonObject> ColoniesAsync(Peer peer)
    {
        // A game that is leaving or loading reports none.
        JsonObject? report = null;
        await Until(async () => (report = (JsonObject)(await peer.RequestAsync("colonies", "colonies", ColoniesRequest, ct)).DeepClone())["shared"] != null,
            30, $"The {peer.Role} had no game to report colonies of");
        return report!;
    }

    /// <summary>The request of every colonies report, for the case pack's own values; empty by default.</summary>
    protected virtual JsonObject ColoniesRequest => new();

    /// <summary>
    /// Waits until the paused game's colonies are equal on both peers and the condition holds on the host's report,
    /// which it returns. A difference that lasts 30 s fails with the entries that differ.
    /// </summary>
    protected async Task<JsonObject> WaitColoniesAsync(Func<JsonObject, bool>? condition = null, string? otherwise = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await WaitPair(p => p.All(MultiplayerAcceptance.Paused), PauseGraceSeconds);
            var (onHost, onClient) = (await ColoniesAsync(host), await ColoniesAsync(client));
            var differences = Acceptance.Differences((JsonObject)onHost["shared"]!, (JsonObject)onClient["shared"]!, host.Role, client.Role);
            if (differences.Count == 0 && Arbiter != null)
                differences = await ArbiterDifferencesAsync("colonies", "colonies", ColoniesRequest, onHost, deadline, r => (JsonObject)r["shared"]!);
            if (differences.Count == 0 && condition?.Invoke(onHost) != false) return onHost;
            if (DateTime.UtcNow >= deadline)
                throw new CaseFailure(differences.Count > 0 ? "Peers differ: " + string.Join("; ", differences.Take(10))
                    : otherwise ?? "The condition was not met", new JsonObject { ["host"] = onHost, ["client"] = onClient });
            await Task.Delay(500, ct);
        }
    }

    /// <summary>The ID of the colony with this name in a colonies report; null when there is none.</summary>
    protected static int? ColonyId(JsonObject report, string name) =>
        (int?)report["shared"]!["colonies"]!.AsArray().FirstOrDefault(c => (string?)c!["name"] == name)?["id"];

    /// <summary>Each map's ticks in a colonies report, by the map's ID.</summary>
    protected static Dictionary<int, int> MapTicks(JsonObject report) =>
        report["shared"]!["maps"]!.AsArray().ToDictionary(m => (int)m!["id"]!, m => (int)m!["ticks"]!);
}
