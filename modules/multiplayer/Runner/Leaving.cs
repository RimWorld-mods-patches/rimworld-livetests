using System.Text.Json.Nodes;

namespace LiveTests.Runner;

// Checks the harness itself: a client answers for its state at every moment while it leaves, joins and rejoins.
internal abstract partial class MultiplayerSuite
{
    private const int LeaveSeconds = 60, LoadSeconds = 120;

    /// <summary>
    /// The client leaves, joins, rejoins, then leaves and joins again, and is asked for its state all along. The test mod
    /// stops it at each moment in which RimWorld empties or loads its game, so none is met or missed by luck, and asks it
    /// there; the runner asks on without a pause as well. No answer may be an error, a moment without a game must say so in
    /// the snapshot, and a real error must still come through. <paramref name="state"/> is a request of the state action.
    /// The game must be paused, and stays paused.
    /// </summary>
    protected async Task<JsonNode> AskWhileLeavingAsync(JsonObject state)
    {
        const string onPurpose = "A snapshot field failed on purpose";
        ExpectError(onPurpose);
        var before = await WaitPair();
        await client.EventAsync("break snapshot", "snapshot_broken", ct);
        string? broken = null;
        try
        {
            await client.SnapshotAsync(ct);
        }
        catch (InvalidOperationException e)
        {
            broken = e.Message;
        }
        if (broken?.Contains(onPurpose) != true)
            throw new CaseFailure("A snapshot field failed, and the snapshot did not report it: " + (broken ?? "no error"));

        var left = await AskThrough(state,
            () => client.EventAsync("disconnect", "main_menu", ct, LeaveSeconds),
            "game being replaced (Playing)", "maps emptied (Playing)", "maps cleared (Playing)", "all cleared (Playing)",
            "no game (Playing)", "no game (Entry)");
        var atTheMenu = await AskAtTheMenu(state);
        FailOn("leaving", left.Problems.Concat(atTheMenu), left.Moments);
        await HostIsAlone();

        var joined = await AskThrough(state, async () =>
        {
            await client.RequestAsync("join", "join_requested", JoinRequest(), ct);
            await AskUntilPlaying();
        }, "all cleared (Entry)", "initialized (Playing)");
        FailOn("joining", joined.Problems, joined.Moments);
        await WaitPair();

        var rejoined = await AskThrough(state, async () =>
        {
            await client.EventAsync("rejoin", "rejoin_requested", ct);
            await AskUntil(s => (bool?)s["rejoin_reconstructed"] == true && (bool?)s["connected"] == true, LoadSeconds,
                "The client did not rejoin");
        }, "game being replaced (Playing)", "maps emptied (Playing)", "maps cleared (Playing)", "all cleared (Playing)",
            "no game (Playing)", "all cleared (Entry)", "initialized (Playing)");
        FailOn("rejoining", rejoined.Problems, rejoined.Moments);
        await WaitPair();

        // Once more at full speed, with nothing held.
        await client.EventAsync("disconnect", "disconnected", ct);
        await AskUntil(s => (bool?)s["entry_scene"] == true && (bool?)s["loading"] == false, LeaveSeconds, "The client did not get to the main menu");
        await HostIsAlone();
        await client.RequestAsync("join", "join_requested", JoinRequest(), ct);
        await AskUntilPlaying();
        var after = await WaitPair();
        if (!FixturesEqual(before[0], after[0]))
            throw new CaseFailure("Leaving and joining changed the fixture");
        return new JsonObject
        {
            ["before"] = Arr(before), ["left"] = left.Moments, ["joined"] = joined.Moments, ["rejoined"] = rejoined.Moments, ["after"] = Arr(after),
        };
    }

    // All of a step's problems at once, so that one does not hide another.
    private static void FailOn(string during, IEnumerable<string> problems, JsonNode moments)
    {
        if (problems.ToList() is { Count: > 0 } found)
            throw new CaseFailure($"The client's answers while {during}: {string.Join("; ", found)}", moments.DeepClone());
    }

    // Asks the client at each moment of the work, and returns what it answered.
    private async Task<(JsonArray Moments, List<string> Problems)> AskThrough(JsonObject state, Func<Task> work, params string[] expected)
    {
        await client.RequestAsync("ask while leaving", "asking_while_leaving", (JsonObject)state.DeepClone(), ct);
        // Also after a failure: a client that went on asking would answer the next cases' snapshots.
        var asked = await WorkThenAsync(work, () => client.EventAsync("asked while leaving", "asked_while_leaving", ct), ct);
        var moments = (JsonArray)asked["moments"]!.DeepClone();
        return (moments, ProblemsOf(moments.Select(m => m!.AsObject()).ToList(), expected));
    }

    /// <summary>
    /// Does the work, then <paramref name="finish"/>, also when the work failed. The work's failure is the one reported: when
    /// finish fails after it too, as it does on a game that closed or hangs, that is only added to it.
    /// </summary>
    internal static async Task<T> WorkThenAsync<T>(Func<Task> work, Func<Task<T>> finish, CancellationToken ct)
    {
        try
        {
            await work();
        }
        catch (Exception first)
        {
            try
            {
                await finish();
            }
            catch (Exception second) when (!ct.IsCancellationRequested)
            {
                throw new CaseFailure($"{first.Message} (and then: {second.Message})", (first as CaseFailure)?.Evidence);
            }
            throw;
        }
        return await finish();
    }

    // Through RIMAPI, which refuses an action the game's state does not allow.
    private async Task<List<string>> AskAtTheMenu(JsonObject state)
    {
        var problems = new List<string>();
        async Task Ask(string action, string phase, JsonObject request, Func<JsonObject, bool> empty)
        {
            try
            {
                var answer = await client.RequestAsync(action, phase, (JsonObject)request.DeepClone(), ct);
                if (!empty(answer)) problems.Add($"{action} at the main menu has values: {answer.ToJsonString()}");
            }
            catch (InvalidOperationException e)
            {
                problems.Add($"at the main menu: {e.Message}");
            }
        }

        await Ask("state", "state", state, s => (int?)s["tick"] == -1 && state.All(group => s[group.Key] == null));
        await Ask("inspect", "inspected", new JsonObject(), s => (int?)s["tick"] == -1);
        await Ask("colonies", "colonies", new JsonObject(), s => s["own"] == null && s["shared"] == null);
        await Ask("game report", "game_report", new JsonObject(), s => (int?)s["game_tick"] == -1 && s["maps"] == null);
        return problems;
    }

    private Task HostIsAlone() => Until(async () => (await host.SnapshotAsync(ct))["players"]?.AsArray().Count == 1, 30,
        "The host did not see the client leave");

    private Task AskUntilPlaying() => AskUntil(s => (bool?)s["connected"] == true, LoadSeconds, "The client did not join");

    // One snapshot right after the other; one that fails fails the case.
    private async Task AskUntil(Func<JsonObject, bool> condition, int timeoutSeconds, string otherwise)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!condition(await client.SnapshotAsync(ct)))
            if (DateTime.UtcNow >= deadline) throw new CaseFailure(otherwise);
    }

    // Every expected moment must have come, and none may have given an error or a value it cannot know.
    private static List<string> ProblemsOf(List<JsonObject> moments, string[] expected)
    {
        var problems = expected.Where(name => moments.All(m => (string?)m["name"] != name)).Select(name => $"{name}: never came").ToList();
        foreach (var moment in moments)
        {
            var name = (string)moment["name"]!;
            problems.AddRange(moment["errors"]!.AsObject().Select(e => $"{name}: {e.Key} failed: {e.Value}"));
            // A snapshot that failed before the broken field was asked has said so above.
            if (!moment["errors"]!.AsObject().ContainsKey("snapshot") && (bool?)moment["real_error_reported"] != true)
                problems.Add($"{name}: an error made on purpose was not reported");
            // Only a loaded game that nothing replaces has values.
            if (name == "game (Playing)" || moment["snapshot"] is not JsonObject s) continue;
            foreach (var field in new[] { "game_tick", "current_map" })
                if ((int?)s[field] != -1) problems.Add($"{name}: {field} is {s[field]?.ToJsonString() ?? "null"}, not -1");
            foreach (var field in new[] { "view", "selected", "world", "maps", "world_paused" })
                if (s[field] != null) problems.Add($"{name}: {field} is {s[field]!.ToJsonString()}, not null");
            if ((bool?)s["connected"] != false) problems.Add($"{name}: connected is not false");
        }
        return problems;
    }
}
