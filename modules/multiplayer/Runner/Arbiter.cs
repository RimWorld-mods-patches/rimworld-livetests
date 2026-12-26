using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LiveTests.Runner;

// Multiplayer's arbiter: a third game without a window, for a suite defined with Define(arbiter: true).
internal abstract partial class MultiplayerSuite
{
    /// <summary>
    /// The arbiter's game; null in a suite without one. It is not a player: <see cref="Both"/> and the pairs the waits
    /// return leave it out, while the waits themselves check it too.
    /// </summary>
    protected Peer? Arbiter { get; private set; }

    /// <summary>How long one answer of the arbiter may take before it counts as none, and is asked for again.</summary>
    private const int ArbiterAnswerSeconds = 10;

    /// <summary>How long the arbiter may take to load the host's game once its own game has started.</summary>
    private const int ArbiterJoinSeconds = 180;

    private static readonly Dictionary<string, string> ArbiterEnvironment = new()
    {
        ["arbiter"] = "started by the runner from Multiplayer's own arguments, with -headless when Multiplayer does not pass it",
        ["long_events"] = "run without waiting for the loading window; the arbiter waits for it, as in a player's game",
    };

    protected override IReadOnlyList<Peer> LoggingPeers => Arbiter == null ? Peers : [.. Peers, Arbiter];

    /// <summary>Starts the arbiter the host asked for, and waits until it plays.</summary>
    private async Task StartArbiterAsync()
    {
        string? command = null;
        await Until(async () => (command = (string?)(await host.SnapshotAsync(ct))["arbiter_command"]) != null, 30,
            "The host did not start its arbiter");
        Arbiter!.LaunchLater(ArbiterCommand.Arguments(command!),
            new Dictionary<string, string> { ["LIVETEST_DESYNC_TRACES"] = DesyncTraces ? "1" : "0" });
        await Arbiter.WaitReadyAsync(playing: false, TimeSpan.FromMinutes(6), ct);
        Arbiter.RequireTestMod();
        var deadline = DateTime.UtcNow.AddSeconds(ArbiterJoinSeconds);
        while (true)
        {
            var onHost = await host.SnapshotAsync(ct);
            var problem = await ArbiterProblemAsync(onHost, deadline)
                ?? ((bool?)onHost["arbiter_playing"] == true ? null : "The host does not see the arbiter playing");
            if (problem == null) return;
            if (DateTime.UtcNow >= deadline)
                throw new CaseFailure($"The arbiter did not start to play in {ArbiterJoinSeconds} s: {problem}");
            await Task.Delay(500, ct);
        }
    }

    /// <summary>
    /// Why the arbiter is not healthy, or null. An arbiter whose game has ended fails the case at once; one that does not
    /// answer may only be busy, so the caller asks again until its deadline.
    /// </summary>
    private async Task<string?> ArbiterProblemAsync(JsonObject onHost, DateTime deadline)
    {
        var (own, silence) = await AskArbiterAsync(limit => Arbiter!.SnapshotAsync(limit), deadline);
        return own == null ? silence : MultiplayerAcceptance.ArbiterProblem(onHost, own, FixtureKeys);
    }

    /// <summary>
    /// The entries in which a report of the paused arbiter differs from the host's, or the one reason it gave none.
    /// <paramref name="part"/> picks what is compared from both reports.
    /// </summary>
    private async Task<List<string>> ArbiterDifferencesAsync(string action, string phase, JsonObject request, JsonObject onHost,
        DateTime deadline, Func<JsonObject, JsonObject>? part = null)
    {
        var (own, silence) = await AskArbiterAsync(
            limit => Arbiter!.RequestAsync(action, phase, (JsonObject)request.DeepClone(), limit), deadline);
        if (own == null) return [silence!];
        part ??= report => report;
        return Acceptance.Differences(part(onHost), part(own), host.Role, Arbiter!.Role);
    }

    private async Task<(JsonObject? Answer, string? Silence)> AskArbiterAsync(Func<CancellationToken, Task<JsonObject>> ask,
        DateTime deadline)
    {
        if (Arbiter!.HasExited)
            throw new CaseFailure($"The arbiter's game exited. See {Arbiter.LogPath}");
        // A little past the deadline, so the last question can still be answered.
        var seconds = Math.Clamp((deadline - DateTime.UtcNow).TotalSeconds, 3, ArbiterAnswerSeconds);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            return (await ask(limit.Token), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, $"The arbiter stopped responding: no answer in {seconds:0} s");
        }
        catch (Exception e) when (e is TimeoutException or InvalidOperationException)
        {
            return (null, "The arbiter stopped responding: " + e.Message);
        }
    }

    /// <summary>
    /// Waits until every game, the arbiter's too, reports the same game: its tick, and each map with its ticks and pawns
    /// (the test mod's "game report"). A difference that outlasts the timeout fails with the entries that differ, or with
    /// the game that had none to report, as while it loads. The game must be paused, as for <see cref="WaitState"/>, since
    /// the reports are taken one after another. Returns each game's report by role.
    /// </summary>
    protected async Task<JsonObject> WaitSameGame(int timeoutSeconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (true)
        {
            await WaitPair(p => p.All(MultiplayerAcceptance.Paused), PauseGraceSeconds);
            var reports = new JsonObject();
            foreach (var peer in Peers) reports[peer.Role] = (await peer.EventAsync("game report", "game_report", ct)).DeepClone();
            var onHost = (JsonObject)reports[host.Role]!;
            var differences = MultiplayerAcceptance.GameDifferences(onHost, (JsonObject)reports[client.Role]!, host.Role, client.Role);
            if (Arbiter != null)
            {
                var (own, silence) = await AskArbiterAsync(limit => Arbiter.EventAsync("game report", "game_report", limit), deadline);
                reports[Arbiter.Role] = own?.DeepClone();
                differences.AddRange(own == null ? [silence!] : MultiplayerAcceptance.GameDifferences(onHost, own, host.Role, Arbiter.Role));
            }
            if (differences.Count == 0) return reports;
            if (DateTime.UtcNow >= deadline)
                throw new CaseFailure("The games are not the same: " + string.Join("; ", differences.Distinct().Take(10)), reports);
            await Task.Delay(500, ct);
        }
    }
}

/// <summary>Turns the command line Multiplayer builds for its arbiter into arguments for the runner's own start.</summary>
internal static partial class ArbiterCommand
{
    /// <summary>
    /// Multiplayer's arguments without the two that name the host's folders, the profile and the log, which the runner
    /// gives. RimWorld 1.7 ignores Unity's -batchmode and -nographics and opens a window without -headless, so that is
    /// added when Multiplayer does not pass it.
    /// </summary>
    public static string[] Arguments(string command)
    {
        // As Windows splits it: at spaces outside quotes, without the quotes.
        var all = Word().Matches(command).Select(m => m.Value.Replace("\"", "")).ToList();
        var kept = new List<string>();
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i].Equals("-logfile", StringComparison.OrdinalIgnoreCase)) i++;
            else if (!all[i].StartsWith("-savedatafolder=", StringComparison.OrdinalIgnoreCase)) kept.Add(all[i]);
        }
        if (!kept.Contains("-headless", StringComparer.OrdinalIgnoreCase)) kept.Add("-headless");
        return [.. kept];
    }

    [GeneratedRegex("""(?:[^\s"]|"[^"]*")+""")]
    private static partial Regex Word();
}
