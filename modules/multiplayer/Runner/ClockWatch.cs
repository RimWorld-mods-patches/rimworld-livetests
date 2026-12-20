using System.Text.Json.Nodes;

namespace LiveTests.Runner;

/// <summary>
/// Watches a game the runner has resumed for a map whose clock stopped. Multiplayer's timer goes on while a map is
/// paused, deliberately or not, so a map whose ticks stay flat for <c>stall</c> while the host's timer advances has
/// stopped, from a letter (pauseOnLetter), a pausing session, or Multiplayer pausing for a desync. Only for waits that
/// expect the game to run: in a paused wait the same signature is normal. When
/// the timer stops too, the session itself is not updating (a long event, a frozen server): no map stopped, and the
/// wait runs to its own timeout. A map that appears during the wait starts paused, so it is judged only once its
/// ticks have moved.
/// </summary>
internal sealed class ClockWatch(TimeSpan stall)
{
    private readonly Dictionary<int, MapClock> maps = new();
    private int? lastTimer;
    private bool started;

    /// <summary>
    /// Takes one sample, the host's snapshot and, when there is one, the client's, at <paramref name="now"/>. Returns
    /// the failure once a map has stood still for the stall time while the host's timer ran, otherwise null.
    /// </summary>
    public string? Observe(JsonObject host, JsonObject? client, DateTime now)
    {
        var timer = (int?)host["timer"];
        // The timer stood still: the session is not updating, so no map's clock can be said to have stopped.
        if (timer == null || timer == lastTimer)
            foreach (var clock in maps.Values)
                clock.Since = now;
        lastTimer = timer;
        var stopped = new List<JsonObject>();
        foreach (var map in (host["maps"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var id = (int?)map["id"];
            var ticks = (int?)map["ticks"];
            if (id is not { } key || ticks == null) continue;
            if (!maps.TryGetValue(key, out var clock))
            {
                maps[key] = new MapClock(ticks.Value, now, Judged: !started);
                continue;
            }
            if (ticks != clock.Ticks)
            {
                maps[key] = new MapClock(ticks.Value, now, Judged: true);
                continue;
            }
            if (clock.Judged && now - clock.Since >= stall) stopped.Add(map);
        }
        started = true;
        return stopped.Count == 0 ? null : Failure(stopped, host, client);
    }

    private string Failure(List<JsonObject> stopped, JsonObject host, JsonObject? client)
    {
        var ids = string.Join(", ", stopped.Select(m => (int?)m["id"]));
        var mapsText = string.Join("; ", stopped.Select(m =>
            $"map {m["id"]} at tick {m["ticks"]}, speed {m["speed"]}, paused {m["paused"]}, pausing sessions "
            + Sessions(m)));
        var text = $"{(stopped.Count == 1 ? "Map" : "Maps")} {ids}'s clock stopped for {stall.TotalSeconds:0} s while "
            + $"the game ran: {mapsText}, while the host's timer ran on to {host["timer"]}. Host: long event "
            + $"{Show(host["long_event"])}, world paused "
            + $"{Show(host["world_paused"])}, last map pause {PauseOrigin((string?)host["last_map_pause"])}";
        if (client == null) return text;
        // The two snapshots are a moment apart, so a client level with the host can read a few ticks ahead.
        var behind = (int?)host["timer"] - (int?)client["timer"];
        var lag = behind > 0 ? $"{behind} behind the host's" : "not behind the host's";
        var desync = (bool?)client["desynced"] == true
            ? $"desynced ({Show(client["desync"]?["message"])}) after last valid tick {client["last_valid_tick"]}"
            : "not desynced";
        return text + $". Client: {desync}, timer {client["timer"]}, {lag}";
    }

    private static string Sessions(JsonObject map) =>
        map["pausing_sessions"] is JsonArray { Count: > 0 } sessions ? string.Join(", ", sessions.Select(s => (string?)s)) : "none";

    private static string Show(JsonNode? value) => value == null ? "none" : value.ToJsonString();

    /// <summary>
    /// The last map pause in short: its tick and the first calls that led to it, past the test mod's own recording
    /// frames, such as "tick 580: AsyncTimeComp.set_DesiredTimeSpeed &lt;- AsyncWorldTimeComp.SetTimeEverywhere
    /// &lt;- ...". The snapshots in the failure's evidence hold the whole stack.
    /// </summary>
    internal static string PauseOrigin(string? lastMapPause)
    {
        if (string.IsNullOrEmpty(lastMapPause)) return "none";
        var lines = lastMapPause.Split('\n');
        var header = lines[0].Split(" [Ref")[0].TrimEnd(':', ' ');
        var frames = lines.Skip(1).Select(l => l.Trim()).Where(l => l.StartsWith("at ", StringComparison.Ordinal))
            .Select(l => l[3..].Split(" in ")[0].Split('(')[0])
            .Where(f => !f.StartsWith("System.", StringComparison.Ordinal) && !f.StartsWith("LiveTests.", StringComparison.Ordinal))
            .Select(f => string.Join('.', f.Split('.').TakeLast(2)))
            .Take(4);
        return $"{header}: {string.Join(" <- ", frames)}";
    }

    // A map's last seen ticks, since when, and whether a flat clock counts: a map that appeared mid-wait counts only
    // once it has ticked.
    private sealed record MapClock(int Ticks, DateTime Since, bool Judged)
    {
        public DateTime Since { get; set; } = Since;
    }
}
