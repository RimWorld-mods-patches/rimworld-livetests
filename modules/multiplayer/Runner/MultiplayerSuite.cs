using System.Text.Json.Nodes;

namespace LiveTests.Runner;

/// <summary>
/// A suite that runs Multiplayer: a host in a quicktest colony and a client in the main menu, which joins. Every pair
/// check requires both peers playing, caught up, not desynced and agreeing on the suite's fixture. A suite defined with an
/// arbiter also has <see cref="Arbiter"/>, which the checks then cover too.
/// </summary>
internal abstract partial class MultiplayerSuite(Peer hostPeer, Peer clientPeer, CancellationToken token)
    : SuiteBase([hostPeer, clientPeer], token)
{
    /// <summary>Hardcoded in the test mod's host and join actions.</summary>
    public const int Port = 30512;

    public static readonly ModRequirement Multiplayer = new("rwmt.multiplayer", "Multiplayer", "https://github.com/rwmt/Multiplayer");

    /// <summary>
    /// A suite that loads Multiplayer first, then <paramref name="mods"/>. <paramref name="clientConfigs"/> gives the
    /// client game mod settings the host does not have (see <see cref="PeerSpec.Configs"/>). <paramref name="startingGame"/>
    /// builds the host's colony, by default from the suite's name with no threats; the client gets it when it joins. With
    /// <paramref name="arbiter"/> the host runs Multiplayer's arbiter (see <see cref="Arbiter"/>).
    /// </summary>
    public static SuiteDefinition Define(string name, string description, ModRequirement[] mods,
        Func<Peer, Peer, CancellationToken, SuiteBase> create, IReadOnlyDictionary<string, string>? clientConfigs = null,
        StartingGame? startingGame = null, bool arbiter = false)
    {
        var suite = new SuiteDefinition(name, description, [Multiplayer, .. mods.Where(m => m.PackageId != Multiplayer.PackageId)],
            [
                new("host", "MPLiveHost", StartInGame: true),
                new("client", "MPLiveClient", StartInGame: false) { Configs = clientConfigs ?? new Dictionary<string, string>() },
                .. arbiter ? new[] { new PeerSpec("arbiter", "MPLiveArbiter", StartInGame: false) { StartedLater = true } } : [],
            ],
            (peers, ct) =>
            {
                var created = create(peers[0], peers[1], ct);
                if (arbiter) ((MultiplayerSuite)created).Arbiter = peers[2];
                return created;
            })
        {
            Environment = arbiter ? ArbiterEnvironment : new Dictionary<string, string>(),
            Preflight = () => Peer.RequireFreeUdpPort(Port),
            ErrorMarkers = MultiplayerErrorMarkers,
        };
        return startingGame == null ? suite : suite with { StartingGame = startingGame };
    }

    protected readonly Peer host = hostPeer, client = clientPeer;

    /// <summary>Multiplayer's logger writes network errors inside INFO lines.</summary>
    private static readonly string[] MultiplayerErrorMarkers = ["INFO MpServerLog Error:"];

    protected override IReadOnlyCollection<string> ErrorMarkers => MultiplayerErrorMarkers;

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

    /// <summary>How long a map's ticks may stand still while the game runs and Multiplayer's timer goes on.</summary>
    private const int ClockStallSeconds = 20;

    protected bool FixturesEqual(JsonObject a, JsonObject b) => MultiplayerAcceptance.FixturesEqual(a, b, FixtureKeys);

    /// <summary>The two players' games; not the arbiter.</summary>
    protected Task<JsonObject[]> Both(Func<Peer, Task<JsonObject>> work) => Each(work);

    /// <summary>
    /// Hosts and joins with the defaults: no synced mod settings, one colony, async time. A method without parameters, so
    /// a suite can hand it to <c>Step</c> as it is.
    /// </summary>
    protected Task<JsonNode> Connect() => Connect(ConfigSync.Off);

    /// <summary>
    /// Hosts and joins. By default the host syncs no mod settings, so each game keeps its own. With
    /// <paramref name="configs"/> other than <see cref="ConfigSync.Off"/> it does, and the client answers the mismatch
    /// window Multiplayer shows when its settings differ: Accept takes the host's settings and restarts the client,
    /// which joins again, as "Fix and restart" does; Decline connects anyway with the client's own. The evidence holds
    /// the join_configs event: whether the settings matched, and which mods' differed. With
    /// <paramref name="multifaction"/> the game holds several colonies, and the client joins as a spectator (see
    /// <see cref="FoundColonyAsync"/>). Without <paramref name="asyncTime"/> every map runs at one speed.
    /// In a suite with an arbiter, the arbiter starts and plays before the client joins.
    /// </summary>
    protected async Task<JsonNode> Connect(ConfigSync configs = ConfigSync.Off, bool multifaction = false, bool asyncTime = true)
    {
        await host.RequestAsync("host", "host_requested",
            new JsonObject
            {
                ["sync_configs"] = configs != ConfigSync.Off, ["desync_traces"] = DesyncTraces, ["multifaction"] = multifaction,
                ["async_time"] = asyncTime, ["arbiter"] = Arbiter != null,
            }, ct);
        // Hosting is asynchronous: wait until the host plays and its server accepts connections before joining. The host
        // plays a moment before its server takes joins, longer with many mods, and Multiplayer turns an early join away.
        await Until(async () => await host.SnapshotAsync(ct) is var s && (bool?)s["connected"] == true && (bool?)s["accepting"] == true,
            60, "Host did not start");
        if (Arbiter != null) await StartArbiterAsync();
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
    /// A warm join (see <see cref="WarmJoinAsync()"/>) whose new client game starts with its own mod settings, as a
    /// player who changed them since the last session: the settings the client's game wrote, such as with
    /// <c>setting</c>, and <paramref name="clientConfigs"/>, keyed as <see cref="PeerSpec.Configs"/> keys them, which are
    /// written into the client's Config folder before it starts. The host must sync its settings, as after
    /// <see cref="Connect(ConfigSync, bool, bool)"/> with Accept or Decline, and the client answers the mismatch window with
    /// <paramref name="answer"/>: Accept takes the host's settings and restarts the client, which joins again. The
    /// evidence holds the join_configs event, with the mods whose settings differed, and the files written.
    /// </summary>
    protected async Task<JsonNode> WarmJoinAsync(ConfigSync answer, IReadOnlyDictionary<string, string>? clientConfigs = null)
    {
        if (answer == ConfigSync.Off)
            throw new ArgumentException("A warm join with the client's own settings answers the mismatch window: Accept or Decline", nameof(answer));
        await host.InvokeAsync("pause", ct);
        var before = await WaitPair(p => p.All(MultiplayerAcceptance.Paused), PauseGraceSeconds);
        // Without synced settings the client is never asked, and the join would wait for an answer that never comes.
        if ((bool?)before[0]["sync_configs"] != true)
            throw new CaseFailure("The host does not sync its settings, so the client's own are never compared: connect with "
                + "ConfigSync.Accept or ConfigSync.Decline first");
        return await WarmJoinFromAsync(before, clientConfigs ?? new Dictionary<string, string>(), answer);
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

    private async Task<JsonNode> WarmJoinFromAsync(JsonObject[] before, IReadOnlyDictionary<string, string>? clientConfigs = null,
        ConfigSync answer = ConfigSync.Off)
    {
        await client.EventAsync("disconnect", "disconnected", ct);
        await Until(async () => ((await host.SnapshotAsync(ct))["players"] as JsonArray)?.Count == 1, 60,
            "The host still lists the client after it disconnected");
        await host.EventAsync("arm reload", "reload_armed", ct);
        await host.InvokeAsync("save reload", ct);
        await Until(async () => await host.SnapshotAsync(ct) is var s
            && (bool?)s["reload_reconstructed"] == true && (bool?)s["connected"] == true && (bool?)s["accepting"] == true, 90,
            "The host made no join point");
        var written = clientConfigs == null ? null : client.WriteModConfigs(clientConfigs);
        await client.RestartAsync(new Dictionary<string, string>(), ct);
        JsonObject? configs = null;
        if (answer == ConfigSync.Off)
            await client.RequestAsync("join", "join_requested", JoinRequest(), ct);
        else
        {
            var request = JoinRequest();
            request["configs"] = answer == ConfigSync.Accept ? "accept" : "decline";
            configs = await client.RequestAsync("join", "join_configs", request, ct, timeoutSeconds: 120);
            if (configs["restart"] is JsonObject restart)
                await client.RestartAsync(restart.ToDictionary(v => v.Key, v => (string)v.Value!), ct);
        }
        var after = await WaitPair(timeoutSeconds: configs?["restart"] == null ? 180 : 300);
        if ((string?)after[0]["process_stamp"] != (string?)before[0]["process_stamp"])
            throw new CaseFailure("The host's game restarted during the warm join");
        if ((string?)after[1]["process_stamp"] == (string?)before[1]["process_stamp"])
            throw new CaseFailure("The client's game was not restarted for the warm join");
        var evidence = new JsonObject
        {
            ["join_point_timer"] = after[0]["snapshot_tick"]?.DeepClone(),
            ["before"] = Arr(before),
            ["after"] = Arr(after),
        };
        if (clientConfigs != null)
        {
            evidence["config_files"] = new JsonArray(written!.Select(f => (JsonNode)f).ToArray());
            evidence["join_configs"] = configs?.DeepClone();
        }
        return evidence;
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
    /// <paramref name="speed"/> runs it faster: Fast, Superfast or Ultrafast.
    /// </summary>
    protected async Task<JsonObject[]> RunPairUntil(Func<JsonObject[], bool> condition, int timeoutSeconds = 120, string? speed = null)
    {
        if (speed == null)
            await host.InvokeAsync("resume", ct);
        else
            await host.RequestAsync("resume at", "speed_requested", new JsonObject { ["speed"] = speed }, ct);
        try
        {
            return await WaitPair(condition, timeoutSeconds, new ClockWatch(TimeSpan.FromSeconds(ClockStallSeconds)));
        }
        finally
        {
            await host.InvokeAsync("pause", ct);
        }
    }

    /// <summary>
    /// Waits until both games have the order that <paramref name="sent"/>, the answer of <see cref="SuiteBase.SendCaravan"/>
    /// or <see cref="SuiteBase.SendCaravanToTile"/>, gave: the caravan is on its way there, or has arrived already.
    /// </summary>
    protected Task<JsonObject[]> WaitCaravanSentAsync(JsonObject sent) =>
        WaitPair(p => p.All(v => MultiplayerAcceptance.CaravanSent(v, sent)));

    /// <summary>
    /// Runs the game until the caravan of <paramref name="sent"/> has arrived in both games, then pauses. An arrival counts
    /// even when the caravan is gone after it, as after an attack; the snapshot's <c>caravans</c> say where it arrived and
    /// with which arrival action.
    /// </summary>
    protected Task<JsonObject[]> RunUntilArrivedAsync(JsonObject sent, int timeoutSeconds = 300, string? speed = "Ultrafast") =>
        RunPairUntil(p => p.All(v => MultiplayerAcceptance.CaravanArrived(v, sent)), timeoutSeconds, speed);

    /// <summary>
    /// Waits until both peers are playing, caught up, not desynced and agree on the fixture, and the condition holds.
    /// A desync fails at once: see <see cref="DesyncFailureAsync"/>. So does a map whose clock stopped, when the wait
    /// expects the game to run and passes a <paramref name="clock"/>: see <see cref="ClockWatch"/>.
    /// </summary>
    protected async Task<JsonObject[]> WaitPair(Func<JsonObject[], bool>? condition = null, int timeoutSeconds = 60,
        ClockWatch? clock = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        string? last = null;
        while (true)
        {
            var pair = new[] { await host.SnapshotAsync(ct), await client.SnapshotAsync(ct) };
            if (pair.Any(v => (bool?)v["desynced"] == true))
                throw await DesyncFailureAsync(pair);
            if (clock?.Observe(pair[0], pair[1], DateTime.UtcNow) is { } stopped)
                throw new CaseFailure(stopped, new JsonObject { ["host"] = pair[0].DeepClone(), ["client"] = pair[1].DeepClone() });
            var arbiterProblem = Arbiter == null ? null : await ArbiterProblemAsync(pair[0], deadline);
            try
            {
                if (arbiterProblem != null) throw new CaseFailure(arbiterProblem);
                MultiplayerAcceptance.AssertPair(pair, FixtureKeys, arbiter: Arbiter != null);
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
    /// Runs a case's work for a suite of many mods, so its failure names the mod to look at next. When the work fails,
    /// or either game logs an error the run does not know as an issue and the case does not expect, the case fails with
    /// "likely culprit: &lt;mod&gt;", the mod whose assembly holds the first frame outside the game, Harmony and the
    /// harness: of the desync's diverging trace when the failure is a desync with traces (<see cref="DesyncTraces"/>),
    /// else of the first new logged error's stack. Without a stack to read it says that no mod could be attributed, and why.
    /// </summary>
    protected async Task<JsonNode> AttributedAsync(Func<Task<JsonNode>> work)
    {
        var games = LoggingPeers;
        var tails = games.Select(p => new LogTail(p.LogPath)).ToList();
        Exception? failure = null;
        JsonNode? result = null;
        try
        {
            result = await work();
        }
        // Any failure of the work, not only a CaseFailure or a timeout: a JSON read's cast or a harness error too. A
        // blocked case stays blocked, and a cancelled run stops; an HTTP timeout is a cancellation of its own, and
        // fails.
        catch (Exception e)
            when (e is not CaseBlocked && !(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            failure = e;
        }
        var known = KnownIssue.LoadEmbedded();
        var errors = new List<(Peer Peer, string Line, List<string> Frames)>();
        for (var i = 0; i < games.Count; i++)
            foreach (var (line, key, frames) in
                     Acceptance.ErrorStacks(tails[i].ReadNewLines(), MultiplayerErrorMarkers))
                // On the same key the report matches on.
                if (KnownIssue.Match(known, key) == null && !Expected(key))
                    errors.Add((games[i], line, frames));
        if (failure == null && errors.Count == 0) return result!;

        // The work's own evidence when it passed, so a logged error does not hide what the case found.
        var evidence = (failure == null ? result?.DeepClone() : (failure as CaseFailure)?.Evidence?.DeepClone()) ?? new JsonObject();
        // Another exception keeps its type and stack in the evidence, as the case's detail has only its message.
        if (failure is not null and not CaseFailure and not TimeoutException && evidence is JsonObject withException)
            withException["exception"] = failure.ToString();
        string attribution;
        // The work's result may be any node, such as an array; only an object holds a desync.
        if (evidence is JsonObject withDesync && withDesync["desync"] is JsonObject desync)
        {
            if (withDesync["traces"] is JsonObject traces)
            {
                var own = (string?)traces["local_traces"];
                var hostTraces = (string?)traces["host_traces"];
                var index = Desyncs.DivergingTrace((int?)desync["diff_at"] ?? -1, own, hostTraces).Index;
                List<string> frames = index is { } at ? [.. Desyncs.Frames(hostTraces, at), .. Desyncs.Frames(own, at)] : [];
                attribution = await AttributeAsync(host, frames, "the desync's diverging trace");
            }
            else
                attribution = "no mod could be attributed: Multiplayer recorded no desync traces (DesyncTraces is off)";
        }
        else if (errors.Count > 0)
            attribution = await AttributeAsync(errors[0].Peer, errors[0].Frames, $"the {errors[0].Peer.Role}'s error");
        else
            attribution = "no mod could be attributed: no desync trace or logged error to read";
        if (evidence is JsonObject withErrors && errors.Count > 0)
            withErrors["logged_errors"] = new JsonArray(errors.Select(e => (JsonNode)new JsonObject
            {
                ["peer"] = e.Peer.Role, ["line"] = e.Line, ["frames"] = new JsonArray(e.Frames.Select(f => (JsonNode)f).ToArray()),
            }).ToArray());
        var message = failure switch
        {
            null => $"The {errors[0].Peer.Role} logged an error ({errors.Count} new in all; the case's own checks passed): "
                + errors[0].Line,
            CaseFailure or TimeoutException => failure.Message,
            _ => $"{failure.GetType().Name}: {failure.Message}",
        };
        throw new CaseFailure(message + "; " + attribution, evidence);
    }

    /// <summary>
    /// Waits until both peers are healthy and report the same state groups (the test mod's "state" action), and the
    /// condition holds on the host's report. A difference that outlasts the timeout fails with the entries that differ.
    /// The game must be paused on both peers (<c>InvokeAsync("pause")</c>): the two reports are taken one after the
    /// other, so a running game is never at the same tick on both. A game still running after
    /// <see cref="PauseGraceSeconds"/>, time for a pause command to reach both peers, fails naming the peer.
    /// In a suite with an arbiter, its state is compared with the host's too.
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
            if (differences.Count == 0 && Arbiter != null)
                differences = await ArbiterDifferencesAsync("state", "state", request, pair[0], deadline);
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

    /// <summary>Whether a game's caravan has the order it was sent with: it travels there, or has arrived since.</summary>
    public static bool CaravanSent(JsonObject snapshot, JsonObject sent) => CaravanArrived(snapshot, sent)
        || snapshot["caravans"]?[(string)sent["caravan"]!] is { } caravan && (bool?)caravan["moving"] == true
        && (int?)caravan["destination"] == (int?)sent["tile"] && caravan["arrival_action"] == null == (sent["picked"] == null);

    /// <summary>Whether a game's caravan has arrived since it was sent, whether or not it still exists.</summary>
    public static bool CaravanArrived(JsonObject snapshot, JsonObject sent) =>
        (int?)snapshot["caravans"]?[(string)sent["caravan"]!]?["arrivals"] > (int?)sent["arrivals"];

    public static bool FixturesEqual(JsonObject a, JsonObject b, IEnumerable<string> keys) =>
        keys.All(k => JsonNode.DeepEquals(a[k], b[k]));

    /// <summary>
    /// Both peers playing, caught up, not desynced, and holding identical fixture state. The players are always the two;
    /// with <paramref name="arbiter"/> both must also see the arbiter playing.
    /// </summary>
    public static void AssertPair(IReadOnlyList<JsonObject> pair, IReadOnlyCollection<string> fixtureKeys, bool arbiter = false)
    {
        foreach (var value in pair)
            if ((bool?)value["connected"] != true || (bool?)value["desynced"] != false || (bool?)value["simulating"] != false
                || (value["players"] as JsonArray)?.Count != 2)
                throw new CaseFailure("Peers must both be playing, caught up and not desynced: " + Acceptance.Show(pair));
        if (!JsonNode.DeepEquals(pair[0]["players"], pair[1]["players"]))
            throw new CaseFailure("Player lists differ: " + Acceptance.Show(pair));
        if (arbiter && pair.Any(v => (bool?)v["arbiter_playing"] != true))
            throw new CaseFailure("The arbiter must be playing: " + Acceptance.Show(pair));
        if (!FixturesEqual(pair[0], pair[1], fixtureKeys))
            throw new CaseFailure("Peer fixtures differ: " + Acceptance.Show(pair));
    }

    /// <summary>
    /// Why the arbiter's game is not healthy, by its own snapshot and the host's; null when it plays, is caught up and
    /// agrees on the fixture. A long event is named first: one that waits for a window freezes the arbiter, and the
    /// server then holds everyone back.
    /// </summary>
    public static string? ArbiterProblem(JsonObject host, JsonObject arbiter, IReadOnlyCollection<string> fixtureKeys)
    {
        if (arbiter["long_event"] is { } longEvent)
            return $"The arbiter is in the long event \"{longEvent}\", its timer at {arbiter["timer"]} and the host's at {host["timer"]}";
        if ((bool?)arbiter["connected"] != true || (bool?)arbiter["desynced"] != false || (bool?)arbiter["simulating"] != false)
            return "The arbiter must be playing, caught up and not desynced: " + arbiter.ToJsonString();
        return FixturesEqual(host, arbiter, fixtureKeys) ? null
            : "The arbiter's fixtures differ from the host's: " + Acceptance.Show([host, arbiter]);
    }
}
