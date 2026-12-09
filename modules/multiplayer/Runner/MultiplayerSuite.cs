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

    /// <summary>A suite that loads Multiplayer first, then <paramref name="mods"/>.</summary>
    public static SuiteDefinition Define(string name, string description, ModRequirement[] mods,
        Func<Peer, Peer, CancellationToken, SuiteBase> create) =>
        new(name, description, [Multiplayer, .. mods.Where(m => m.PackageId != Multiplayer.PackageId)],
            [new("host", "MPLiveHost", StartInGame: true), new("client", "MPLiveClient", StartInGame: false)],
            (peers, ct) => create(peers[0], peers[1], ct))
        {
            Preflight = () => Peer.RequireFreeUdpPort(Port),
            // Multiplayer's logger writes network errors inside INFO lines.
            ErrorMarkers = ["INFO MpServerLog Error:"],
        };

    protected readonly Peer host = hostPeer, client = clientPeer;

    /// <summary>Snapshot fields both peers must agree on in every pair check.</summary>
    protected virtual string[] FixtureKeys => [];

    protected bool FixturesEqual(JsonObject a, JsonObject b) => MultiplayerAcceptance.FixturesEqual(a, b, FixtureKeys);

    protected Task<JsonObject[]> Both(Func<Peer, Task<JsonObject>> work) => Each(work);

    protected async Task<JsonNode> Connect()
    {
        await host.InvokeAsync("host", ct);
        // Hosting is asynchronous: wait for the actual playing state before joining.
        await Until(async () => (bool?)(await host.SnapshotAsync(ct))["connected"] == true, 60, "Host did not start");
        await client.InvokeAsync("join", ct);
        return Arr(await WaitPair());
    }

    protected async Task<JsonObject[]> WaitPair(Func<JsonObject[], bool>? condition = null, int timeoutSeconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        string? last = null;
        while (true)
        {
            var pair = new[] { await host.SnapshotAsync(ct), await client.SnapshotAsync(ct) };
            if (pair.Any(v => (bool?)v["desynced"] == true))
                throw new CaseFailure("Desync detected: " + Acceptance.Show(pair));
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
    /// Waits until both peers are healthy and report the same state groups (the test mod's "state" action), and the
    /// condition holds on the host's report. A difference that outlasts the timeout fails with the entries that differ.
    /// </summary>
    /// <param name="request">The groups to report, such as <c>{"bills": ["stove"], "jobs": ["cook"]}</c>.</param>
    protected async Task<JsonObject[]> WaitState(JsonObject request, Func<JsonObject, bool>? condition = null, int timeoutSeconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (true)
        {
            await WaitPair(timeoutSeconds: timeoutSeconds);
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

internal static class MultiplayerAcceptance
{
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
