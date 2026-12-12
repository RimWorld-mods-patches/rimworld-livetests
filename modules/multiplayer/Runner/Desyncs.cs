using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LiveTests.Runner;

/// <summary>
/// Reads a desync as the test mod reports it: the "desync" snapshot field of the game that found it, and the
/// "desync traces" event, which holds that game's traces and the host's in Multiplayer's text format.
/// </summary>
internal static partial class Desyncs
{
    /// <summary>Frames of Multiplayer's tracing, of the random number generator and of Harmony's patched copies.</summary>
    private static readonly string[] TracingFrames = ["Multiplayer.Client.Desyncs.", "Verse.Rand.", "HarmonyLib.", "MonoMod."];

    /// <summary>
    /// Where the games part, from their traces: the first trace that one game recorded and the other did not, or that
    /// records a different random state, game tick, thing or faction. Multiplayer's own diff_at is the first trace
    /// whose hash differs, and in slow tracing the hash includes the stack, which differs between games where the JIT
    /// inlined differently: diff_at can then be too early, never too late, since the hash includes the random state
    /// too. Without a differing hash it is -1 when the games have as many traces, or their last shared trace when one
    /// has more (the local traces then carry <see cref="UnequalCountNote"/>). Both games write the same traces around
    /// diff_at, so the headers there are compared. When a game's traces are missing or hold no headers, diff_at is
    /// taken unconfirmed: in those two cases the shorter game's trace count.
    /// </summary>
    public static Divergence DivergingTrace(int diffAt, string? clientTraces, string? hostTraces)
    {
        if (Comparable(clientTraces) && Comparable(hostTraces))
        {
            var client = Headers(clientTraces);
            var host = Headers(hostTraces);
            var indexes = client.Keys.Union(host.Keys).Order().ToList();
            foreach (var index in indexes)
                if (!client.TryGetValue(index, out var c) || !host.TryGetValue(index, out var h) || c != h)
                    return new Divergence(index, Confirmed: true, indexes.FirstOrDefault(), indexes.LastOrDefault());
            return new Divergence(null, Confirmed: false, indexes.FirstOrDefault(), indexes.LastOrDefault());
        }
        var sharedEqual = diffAt < 0 || (clientTraces?.Contains(UnequalCountNote) ?? false);
        var fallback = sharedEqual ? Math.Min(TraceCount(clientTraces) ?? 0, TraceCount(hostTraces) ?? 0) : diffAt;
        return new Divergence(fallback, Confirmed: false, fallback, fallback);
    }

    /// <summary>Traces whose headers can be compared: some headers, or a game that recorded none.</summary>
    private static bool Comparable(string? traces) => traces != null && (Headers(traces).Count > 0 || TraceCount(traces) == 0);

    /// <summary>What SaveableDesyncInfo writes above the local traces when one game has more and the shared ones are equal.</summary>
    private const string UnequalCountNote = "Note: traces differ in amount, but the existing ones are equal";

    /// <summary>
    /// Each trace's header by index, without its hash and stack depth: "&lt;tick&gt; '&lt;game tick&gt; &lt;thing&gt;
    /// &lt;faction&gt; &lt;random state&gt; &lt;more&gt;'". Multiplayer writes the traces around diff_at, the same range
    /// for both games.
    /// </summary>
    private static Dictionary<int, string> Headers(string? traces)
    {
        var headers = new Dictionary<int, string>();
        if (traces == null) return headers;
        foreach (var line in traces.Replace("\r\n", "\n").Split('\n'))
        {
            var match = TraceHeader().Match(line.Trim());
            if (match.Success)
                headers.TryAdd(int.Parse(match.Groups["index"].Value),
                    $"{match.Groups["tick"].Value} '{match.Groups["info"].Value} {match.Groups["rng"].Value} {match.Groups["more"].Value}'");
        }
        return headers;
    }

    /// <summary>
    /// How many traces a game recorded, from Multiplayer's "Trace count: N", or from "No traces (remote: R, local: N)"
    /// when neither game's traces reach the first differing one.
    /// </summary>
    public static int? TraceCount(string? traces)
    {
        if (traces == null) return null;
        var match = TraceCountLine().Match(traces);
        return match.Success ? int.Parse(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value) : null;
    }

    /// <summary>
    /// The first frame of the trace with that index that is not Multiplayer's tracing, the random number generator or
    /// a patch: the method that drew the number. Null when the traces do not hold that trace, or hold no stack, as in
    /// Multiplayer's fast tracing mode.
    /// </summary>
    public static string? Frame(string? traces, int index) => Frames(traces, index).FirstOrDefault();

    /// <summary>
    /// The frames of the trace with that index, top first, without Multiplayer's tracing, the random number generator
    /// and patches: what a mod attribution reads. Empty when the traces do not hold that trace or hold no stack.
    /// </summary>
    public static List<string> Frames(string? traces, int index)
    {
        var frames = new List<string>();
        if (traces == null) return frames;
        var lines = traces.Replace("\r\n", "\n").Split('\n');
        // Each trace is "<index> Tick:… Hash:… '…'", then its frames, one per line, up to a blank line.
        var start = Array.FindIndex(lines, l => l.StartsWith(index + " Tick:"));
        if (start < 0) return frames;
        foreach (var line in lines.Skip(start + 1).TakeWhile(l => l.Trim().Length > 0))
        {
            var frame = line.Trim();
            // A frame is "<declaring type>.<return type> <method>(<parameters>)"; a dynamic method, such as a Harmony
            // replacement, has no type. Fast tracing puts one line of text in place of the frames.
            if (!frame.EndsWith(')') || frame.StartsWith('.') || frame.Contains("DMD<") || TracingFrames.Any(frame.StartsWith)) continue;
            frames.Add(frame);
        }
        return frames;
    }

    /// <summary>
    /// The failure detail: the timer at which the games parted, the last tick they agreed on, Multiplayer's message
    /// and, from each game's traces, the first frame where they part.
    /// </summary>
    /// <param name="desync">The "desync" snapshot field of the game that found it.</param>
    /// <param name="traces">The "desync traces" event, or null when the suite records no traces.</param>
    public static string Detail(string peer, JsonObject desync, JsonObject? traces)
    {
        var text = $"Desync at timer {desync["timer"]} (last valid tick {desync["last_valid_tick"]}), found by the {peer}: "
            + desync["message"];
        if (traces == null) return text + "; no traces (the suite records none: DesyncTraces is off)";
        var own = (string?)traces["local_traces"];
        var hostTraces = (string?)traces["host_traces"];
        var diffAt = (int?)desync["diff_at"] ?? -1;
        var divergence = DivergingTrace(diffAt, own, hostTraces);
        if (divergence.Index is not { } index)
            return text + $"; no differing trace among traces {divergence.First}..{divergence.Last} (Multiplayer's diff_at {diffAt} "
                + "may come from a stack difference)";
        var basis = divergence.Confirmed ? $"trace {index}" : $"trace {index}, Multiplayer's diff_at, unconfirmed";
        text += $"; first diverging frame ({basis}) on the {peer}: {Describe(own, index)}";
        return text + (hostTraces == null ? "; the host's traces did not arrive" : $", on the host: {Describe(hostTraces, index)}");
    }

    /// <summary>The trace's frame, or why there is none: the game has no such trace, or it holds no stack.</summary>
    private static string Describe(string? traces, int index) =>
        Frame(traces, index) ?? (Headers(traces).ContainsKey(index) ? "no stack" : "no such trace");

    // StackTraceLogItemRaw's "Tick:{tick} Hash:{hash} '{ticksGame} {thing} {faction} {depth} {rngState} {moreInfo}'".
    [GeneratedRegex(@"^(?<index>\d+) Tick:(?<tick>\d+) Hash:-?\d+ '(?<info>.*) \d+ (?<rng>\d+) (?<more>[^']*)'$")]
    private static partial Regex TraceHeader();

    [GeneratedRegex(@"Trace count: (\d+)|No traces \(remote: \d+, local: (\d+)\)")]
    private static partial Regex TraceCountLine();
}

/// <summary>
/// The trace where two games part, or null when none of the compared traces, <paramref name="First"/> to
/// <paramref name="Last"/>, differ. Unconfirmed when it is Multiplayer's diff_at, not read from both games' traces.
/// </summary>
internal sealed record Divergence(int? Index, bool Confirmed, int First, int Last);
