using System.Text.Json.Nodes;

namespace LiveTests.Runner;

/// <summary>
/// A suite that runs Multiplayer: a host in a quicktest colony and a client in the main menu, which joins. Every pair
/// check requires both peers playing, caught up, not desynced and agreeing on the suite's fixture.
/// </summary>
internal abstract class MultiplayerSuite(Peer hostPeer, Peer clientPeer, CancellationToken token)
    : SuiteBase([hostPeer, clientPeer], token)
{
    /// <summary>Hardcoded in the test mod's host and join actions.</summary>
    public const int Port = 30512;

    public static readonly ModRequirement Multiplayer = new("rwmt.multiplayer", "Multiplayer", "https://github.com/rwmt/Multiplayer");

    /// <summary>
    /// A suite that loads Multiplayer first, then <paramref name="mods"/>. <paramref name="clientConfigs"/> gives the
    /// client game mod settings the host does not have (see <see cref="PeerSpec.Configs"/>). <paramref name="startingGame"/>
    /// builds the host's colony, by default from the suite's name with no threats; the client gets it when it joins.
    /// </summary>
    public static SuiteDefinition Define(string name, string description, ModRequirement[] mods,
        Func<Peer, Peer, CancellationToken, SuiteBase> create, IReadOnlyDictionary<string, string>? clientConfigs = null,
        StartingGame? startingGame = null)
    {
        var suite = new SuiteDefinition(name, description, [Multiplayer, .. mods.Where(m => m.PackageId != Multiplayer.PackageId)],
            [
                new("host", "MPLiveHost", StartInGame: true),
                new("client", "MPLiveClient", StartInGame: false) { Configs = clientConfigs ?? new Dictionary<string, string>() },
            ],
            (peers, ct) => create(peers[0], peers[1], ct))
        {
            Preflight = () => Peer.RequireFreeUdpPort(Port),
            // Multiplayer's logger writes network errors inside INFO lines.
            ErrorMarkers = ["INFO MpServerLog Error:"],
        };
        return startingGame == null ? suite : suite with { StartingGame = startingGame };
    }

    protected readonly Peer host = hostPeer, client = clientPeer;

    /// <summary>Snapshot fields both peers must agree on in every pair check.</summary>
    protected virtual string[] FixtureKeys => [];

    /// <summary>
    /// Records desync traces with their stacks in both games, so a desync fails the case with the method where the
    /// games parted. It slows the games down, so it is off by default.
    /// </summary>
    protected virtual bool DesyncTraces => false;

    /// <summary>How long a desynced game waits for the host's traces.</summary>
    private const int HostTracesSeconds = 10;

    /// <summary>How long <see cref="WaitState"/> waits for a game that still runs to stop.</summary>
    protected const int PauseGraceSeconds = 10;

    protected bool FixturesEqual(JsonObject a, JsonObject b) => MultiplayerAcceptance.FixturesEqual(a, b, FixtureKeys);

    protected Task<JsonObject[]> Both(Func<Peer, Task<JsonObject>> work) => Each(work);

    /// <summary>Hosts and joins; the host syncs no mod settings, so each game keeps its own.</summary>
    protected Task<JsonNode> Connect() => Connect(ConfigSync.Off);

    /// <summary>
    /// Hosts and joins. With <paramref name="configs"/> other than <see cref="ConfigSync.Off"/> the host syncs its mod
    /// settings, and the client answers the mismatch window Multiplayer shows when its settings differ: Accept takes the
    /// host's settings and restarts the client, which joins again, as "Fix and restart" does; Decline connects anyway
    /// with the client's own. The evidence holds the join_configs event: whether the settings matched, and which
    /// mods' differed.
    /// </summary>
    protected async Task<JsonNode> Connect(ConfigSync configs)
    {
        await host.RequestAsync("host", "host_requested",
            new JsonObject { ["sync_configs"] = configs != ConfigSync.Off, ["desync_traces"] = DesyncTraces }, ct);
        // Hosting is asynchronous: wait for the actual playing state before joining.
        await Until(async () => (bool?)(await host.SnapshotAsync(ct))["connected"] == true, 60, "Host did not start");
        if (configs == ConfigSync.Off)
        {
            await client.RequestAsync("join", "join_requested", JoinRequest(), ct);
            return Arr(await WaitPair());
        }
        var request = JoinRequest();
        request["configs"] = configs == ConfigSync.Accept ? "accept" : "decline";
        var answer = await client.RequestAsync("join", "join_configs", request, ct, timeoutSeconds: 120);
        if (answer["restart"] is JsonObject restart)
            await client.RestartAsync(restart.ToDictionary(v => v.Key, v => (string)v.Value!), ct);
        // A restarted client joins by itself, as Multiplayer's restart makes it, and loads the world again.
        var pair = await WaitPair(timeoutSeconds: answer["restart"] == null ? 60 : 300);
        return new JsonObject { ["join_configs"] = answer.DeepClone(), ["peers"] = Arr(pair) };
    }

    /// <summary>
    /// Brings the client back mid-game as a player joining a running colony: the client leaves and its game quits, the
    /// host makes a fresh join point at the current tick, as Multiplayer does when a player joins, and a new client game
    /// joins through it. The host keeps its process, so its mods' static fields keep what they hold, while the new
    /// client's start empty. Making the join point saves and reloads the host's game, as it does for a real join. The
    /// game is paused, and stays paused after the join. The evidence holds both peers' snapshots before and after, and
    /// <c>join_point_timer</c>, Multiplayer's timer (not the game tick) when the join point the client loaded was made.
    /// </summary>
    protected async Task<JsonNode> WarmJoinAsync()
    {
        await host.InvokeAsync("pause", ct);
        var before = await WaitPair(p => p.All(MultiplayerAcceptance.Paused), PauseGraceSeconds);
        return await WarmJoinFromAsync(before);
    }

    /// <summary>
    /// Brings the client back into the host's game after a failed case, whatever state it was left in: desynced, apart
    /// from the host without a desync, or still in sync. It is a warm join, so the next case starts from a fresh join
    /// point at the current tick, with a new client game and the host's game reloaded from it. A rejoin would instead
    /// replay every command since the last join point, which can desync again.
    /// </summary>
    protected async Task<JsonNode> ResyncClientAsync()
    {
        await host.InvokeAsync("pause", ct);
        JsonObject? hostSnapshot = null;
        await Until(async () => MultiplayerAcceptance.Paused(hostSnapshot = await host.SnapshotAsync(ct)), PauseGraceSeconds,
            "The host's game did not pause");
        return await WarmJoinFromAsync([hostSnapshot!, await client.SnapshotAsync(ct)]);
    }

    private async Task<JsonNode> WarmJoinFromAsync(JsonObject[] before)
    {
        await client.EventAsync("disconnect", "disconnected", ct);
        await Until(async () => ((await host.SnapshotAsync(ct))["players"] as JsonArray)?.Count == 1, 60,
            "The host still lists the client after it disconnected");
        await host.EventAsync("arm reload", "reload_armed", ct);
        await host.InvokeAsync("save reload", ct);
        await Until(async () => await host.SnapshotAsync(ct) is var s
            && (bool?)s["reload_reconstructed"] == true && (bool?)s["connected"] == true, 90,
            "The host made no join point");
        await client.RestartAsync(new Dictionary<string, string>(), ct);
        await client.RequestAsync("join", "join_requested", JoinRequest(), ct);
        var after = await WaitPair(timeoutSeconds: 180);
        if ((string?)after[0]["process_stamp"] != (string?)before[0]["process_stamp"])
            throw new CaseFailure("The host's game restarted during the warm join");
        if ((string?)after[1]["process_stamp"] == (string?)before[1]["process_stamp"])
            throw new CaseFailure("The client's game was not restarted for the warm join");
        return new JsonObject
        {
            ["join_point_timer"] = after[0]["snapshot_tick"]?.DeepClone(),
            ["before"] = Arr(before),
            ["after"] = Arr(after),
        };
    }

    /// <summary>
    /// A join request. A game that restarts reads Multiplayer's tracing mode from its settings again, so every join
    /// asks for traces again.
    /// </summary>
    private JsonObject JoinRequest() => new() { ["desync_traces"] = DesyncTraces };

    /// <summary>
    /// Runs the game until the condition holds on both peers' snapshots, then pauses. A desync fails at once, at the
    /// timer where the games parted, with both games' traces when the suite records them (<see cref="DesyncTraces"/>),
    /// rather than later on a compare it causes. The pair check compares <see cref="FixtureKeys"/> while the game
    /// runs, with the client a few ticks behind, so they must be ones that hold while it runs, or none, as here.
    /// </summary>
    protected async Task<JsonObject[]> RunPairUntil(Func<JsonObject[], bool> condition, int timeoutSeconds = 120)
    {
        await host.InvokeAsync("resume", ct);
        try
        {
            return await WaitPair(condition, timeoutSeconds);
        }
        finally
        {
            await host.InvokeAsync("pause", ct);
        }
    }

    /// <summary>
    /// Waits until both peers are playing, caught up, not desynced and agree on the fixture, and the condition holds.
    /// A desync fails at once: see <see cref="DesyncFailureAsync"/>.
    /// </summary>
    protected async Task<JsonObject[]> WaitPair(Func<JsonObject[], bool>? condition = null, int timeoutSeconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        string? last = null;
        while (true)
        {
            var pair = new[] { await host.SnapshotAsync(ct), await client.SnapshotAsync(ct) };
            if (pair.Any(v => (bool?)v["desynced"] == true))
                throw await DesyncFailureAsync(pair);
            try
            {
                MultiplayerAcceptance.AssertPair(pair, FixtureKeys);
                if (condition == null || condition(pair)) return pair;
                last = "condition not met: " + Acceptance.Show(pair);
            }
            catch (CaseFailure e)
            {
                last = e.Message;
            }
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Peers did not converge: " + last);
            await Task.Delay(500, ct);
        }
    }

    /// <summary>
    /// The failure for a desync: where the games parted, and as evidence the desync as the game that found it reports
    /// it, with both games' traces when the suite records them. The host's traces reach that game a moment after the
    /// desync; after <see cref="HostTracesSeconds"/> the failure goes without them.
    /// </summary>
    private async Task<CaseFailure> DesyncFailureAsync(JsonObject[] pair)
    {
        var index = Array.FindIndex(pair, v => (bool?)v["desynced"] == true);
        var peer = index == 0 ? host : client;
        var snapshot = pair[index];
        var deadline = DateTime.UtcNow.AddSeconds(HostTracesSeconds);
        // Multiplayer marks the session desynced before it opens the desync window, which the test mod reads.
        while (snapshot["desync"] is not JsonObject desync || (DesyncTraces && (bool?)desync["host_traces_received"] != true))
        {
            if (DateTime.UtcNow >= deadline) break;
            await Task.Delay(500, ct);
            snapshot = await peer.SnapshotAsync(ct);
        }
        if (snapshot["desync"] is not JsonObject found)
            return new CaseFailure($"Desync found by the {peer.Role}, which reported no details: " + Acceptance.Show(pair),
                new JsonObject { ["peers"] = Arr(pair) });
        var traces = DesyncTraces ? await peer.EventAsync("desync traces", "desync_traces", ct) : null;
        return new CaseFailure(Desyncs.Detail(peer.Role, found, traces), new JsonObject
        {
            ["desync"] = found.DeepClone(),
            ["traces"] = traces?.DeepClone(),
            ["peers"] = Arr(pair),
        });
    }

    /// <summary>
    /// Waits until both peers are healthy and report the same state groups (the test mod's "state" action), and the
    /// condition holds on the host's report. A difference that outlasts the timeout fails with the entries that differ.
    /// The game must be paused on both peers (<c>InvokeAsync("pause")</c>): the two reports are taken one after the
    /// other, so a running game is never at the same tick on both. A game still running after
    /// <see cref="PauseGraceSeconds"/>, time for a pause command to reach both peers, fails naming the peer.
    /// </summary>
    /// <param name="request">The groups to report, such as <c>{"bills": ["stove"], "jobs": ["cook"]}</c>.</param>
    protected async Task<JsonObject[]> WaitState(JsonObject request, Func<JsonObject, bool>? condition = null, int timeoutSeconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        var pauseDeadline = DateTime.UtcNow.AddSeconds(Math.Min(PauseGraceSeconds, timeoutSeconds));
        while (true)
        {
            var remaining = Math.Max(1, (int)Math.Ceiling((deadline - DateTime.UtcNow).TotalSeconds));
            var snapshots = await WaitPair(timeoutSeconds: remaining);
            var running = new[] { host, client }.Where((_, i) => !MultiplayerAcceptance.Paused(snapshots[i])).Select(p => p.Role).ToList();
            if (running.Count > 0)
            {
                if (DateTime.UtcNow >= pauseDeadline)
                    throw new CaseFailure($"WaitState compares a paused game, but it runs on the {string.Join(" and the ", running)}; "
                        + "pause before comparing state: " + Acceptance.Show(snapshots));
                await Task.Delay(500, ct);
                continue;
            }
            var pair = new[]
            {
                await host.RequestAsync("state", "state", (JsonObject)request.DeepClone(), ct),
                await client.RequestAsync("state", "state", (JsonObject)request.DeepClone(), ct),
            };
            var differences = Acceptance.Differences(pair[0], pair[1], host.Role, client.Role);
            string last;
            if (differences.Count > 0)
                last = "peers differ: " + string.Join("; ", differences.Take(10));
            else if (condition == null || condition(pair[0]))
                return pair;
            else
                last = "condition not met: " + pair[0].ToJsonString();
            if (DateTime.UtcNow >= deadline)
                throw new CaseFailure("Peer state did not converge: " + last);
            await Task.Delay(500, ct);
        }
    }
}

/// <summary>Whether the host syncs its mod settings, and how a client whose settings differ answers.</summary>
internal enum ConfigSync
{
    /// <summary>The host sends no settings, so a client never compares them: each game keeps its own.</summary>
    Off,
    /// <summary>The client takes the host's settings and restarts.</summary>
    Accept,
    /// <summary>The client connects anyway, keeping its own settings.</summary>
    Decline,
}

internal static class MultiplayerAcceptance
{
    /// <summary>The world clock and every map's clock are stopped.</summary>
    public static bool Paused(JsonObject snapshot) =>
        (bool?)snapshot["world_paused"] == true && snapshot["maps"] is JsonArray maps
        && maps.All(m => (bool?)m?["paused"] == true);

    public static bool FixturesEqual(JsonObject a, JsonObject b, IEnumerable<string> keys) =>
        keys.All(k => JsonNode.DeepEquals(a[k], b[k]));

    /// <summary>Both peers playing, caught up, not desynced, and holding identical fixture state.</summary>
    public static void AssertPair(IReadOnlyList<JsonObject> pair, IReadOnlyCollection<string> fixtureKeys)
    {
        foreach (var value in pair)
            if ((bool?)value["connected"] != true || (bool?)value["desynced"] != false || (bool?)value["simulating"] != false
                || (value["players"] as JsonArray)?.Count != 2)
                throw new CaseFailure("Peers must both be playing, caught up and not desynced: " + Acceptance.Show(pair));
        if (!JsonNode.DeepEquals(pair[0]["players"], pair[1]["players"]))
            throw new CaseFailure("Player lists differ: " + Acceptance.Show(pair));
        if (!FixturesEqual(pair[0], pair[1], fixtureKeys))
            throw new CaseFailure("Peer fixtures differ: " + Acceptance.Show(pair));
    }
}
