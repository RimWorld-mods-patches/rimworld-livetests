using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LiveTests.Runner;

internal static partial class Acceptance
{
    public static string Show(IEnumerable<JsonObject> pair) => string.Join(" | ", pair.Select(p => p.ToJsonString()));

    // Saved XML and cells stay readable in a message.
    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The entries two reports disagree on, by path, such as <c>bills.stove[0].suspended: host false, client true</c>.
    /// An entry one report lacks shows as <c>missing</c>; a long value is cut short.
    /// </summary>
    public static List<string> Differences(JsonNode? a, JsonNode? b, string nameA, string nameB)
    {
        var found = new List<string>();
        Walk(a, b, "");
        return found;

        void Walk(JsonNode? x, JsonNode? y, string path)
        {
            if (JsonNode.DeepEquals(x, y)) return;
            if (x is JsonObject ox && y is JsonObject oy)
                foreach (var key in ox.Select(p => p.Key).Union(oy.Select(p => p.Key)))
                {
                    var keyPath = path.Length == 0 ? key : path + "." + key;
                    // An absent key and a JSON null read the same through the indexer.
                    if (ox.ContainsKey(key) != oy.ContainsKey(key))
                        found.Add($"{keyPath}: {nameA} {(ox.ContainsKey(key) ? Brief(ox[key]) : "missing")}, "
                            + $"{nameB} {(oy.ContainsKey(key) ? Brief(oy[key]) : "missing")}");
                    else
                        Walk(ox[key], oy[key], keyPath);
                }
            else if (x is JsonArray ax && y is JsonArray ay && ax.Count == ay.Count)
                for (var i = 0; i < ax.Count; i++)
                    Walk(ax[i], ay[i], $"{path}[{i}]");
            else if (x?.GetValueKind() == JsonValueKind.String && y?.GetValueKind() == JsonValueKind.String
                     && ((string)x!).Contains('\n') && ((string)y!).Contains('\n'))
            {
                // Saved XML: the first line that differs, whitespace included. Strings that differ only in line
                // endings have no such line and show whole.
                var (lx, ly) = (Lines((string)x!), Lines((string)y!));
                var line = Enumerable.Range(0, Math.Max(lx.Length, ly.Length))
                    .Where(i => i >= lx.Length || i >= ly.Length || lx[i] != ly[i]).DefaultIfEmpty(-1).First();
                found.Add(line < 0
                    ? $"{path}: {nameA} {Brief(x)}, {nameB} {Brief(y)}"
                    : $"{path} line {line + 1}: {nameA} {LineAt(lx, line)}, {nameB} {LineAt(ly, line)}");
            }
            else
                found.Add($"{(path.Length == 0 ? "value" : path)}: {nameA} {Brief(x)}, {nameB} {Brief(y)}");
        }

        // Untrimmed: two strings that differ only in indentation or a trailing space still differ on a line.
        static string[] Lines(string text) => text.Replace("\r", "").Split('\n');

        static string LineAt(string[] lines, int i) => i < lines.Length ? Brief(lines[i]) : "missing";

        // A value inside an array or a missing array element; object keys are told apart in Walk.
        static string Brief(JsonNode? value)
        {
            var text = value?.ToJsonString(Readable) ?? "null";
            return text.Length > 200 ? text[..200] + "…" : text;
        }
    }

    /// <summary>
    /// Fails with the entries a load changed: <paramref name="loaded"/> is the test mod's "loaded" event, whose "before"
    /// and "after" hold the same state groups, taken before the save and after the load.
    /// </summary>
    public static void AssertLoadedUnchanged(JsonObject loaded)
    {
        var differences = Differences(loaded["before"], loaded["after"], "before the save", "after the load");
        if (differences.Count > 0)
            throw new CaseFailure($"The save and load changed {differences.Count} entries: " + string.Join("; ", differences.Take(10)));
    }

    /// <summary>
    /// ERROR/FATAL lines, plus lines with one of the suite's error markers, such as errors a mod's own logger writes
    /// inside INFO lines. An exception's first stack frame is appended after " | ", so a known issue can tell apart
    /// errors whose message is generic.
    /// </summary>
    public static IEnumerable<string> LoggedErrors(string text, IReadOnlyCollection<string> markers) =>
        NumberedErrors(text, markers).Select(e => e.Key);

    /// <summary>As <see cref="LoggedErrors"/>, each with the index of its line in the log, counted from 0.</summary>
    public static IEnumerable<(int Index, string Key)> NumberedErrors(string text, IReadOnlyCollection<string> markers)
    {
        var lines = Peer.Ansi().Replace(text, "").Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!IsError(lines[i], markers)) continue;
            yield return (i, ErrorKey(lines, i));
        }
    }

    /// <summary>
    /// What a known issue is matched against for the error on line <paramref name="index"/>, by the report and by a
    /// case alike: the line, with the exception's first "at …" frame after " | " when one of the next two lines is
    /// one. RimWorld puts a [Ref …] line between the message and the trace.
    /// </summary>
    public static string ErrorKey(IReadOnlyList<string> lines, int index)
    {
        var frame = lines.Skip(index + 1).Take(2).Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("at "));
        return frame == null ? lines[index] : lines[index] + " | " + frame;
    }

    /// <summary>
    /// As <see cref="LoggedErrors"/>, each error line with its known-issue key (<see cref="ErrorKey"/>) and its stack
    /// frames, up to 40, without their timestamps. A frame is an exception's "at …" or "(wrapper …)" line, or a line
    /// of Unity's own stack, "Ns.Type:Method (…)". The frames may follow the message after RimWorld's [Ref …] line
    /// and a few lines of exception text.
    /// </summary>
    public static List<(string Line, string Key, List<string> Frames)> ErrorStacks(IReadOnlyList<string> lines,
        IReadOnlyCollection<string> markers)
    {
        var errors = new List<(string, string, List<string>)>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!IsError(lines[i], markers)) continue;
            var frames = new List<string>();
            for (var j = i + 1; j < lines.Count && frames.Count < 40; j++)
            {
                var line = Timestamp().Replace(lines[j], "").Trim();
                if (line.StartsWith("at ") || line.StartsWith("(wrapper ") || UnityFrame().IsMatch(line))
                    frames.Add(line);
                // Before the first frame: the [Ref …] line and exception text. After it, or at the next entry, the stack ends.
                else if (frames.Count > 0 || j - i > 4 || LevelLine().IsMatch(lines[j]))
                    break;
            }
            errors.Add((lines[i], ErrorKey(lines, i), frames));
        }
        return errors;
    }

    private static bool IsError(string line, IReadOnlyCollection<string> markers) =>
        ErrorLine().IsMatch(line) || markers.Any(line.Contains);

    [GeneratedRegex(@"^\d\d:\d\d:\d\d\s+")]
    private static partial Regex Timestamp();

    [GeneratedRegex(@"^\d\d:\d\d:\d\d\s+(INFO|WARN|ERROR|FATAL|DEBUG)\b")]
    private static partial Regex LevelLine();

    [GeneratedRegex(@"^[\w.+`<>]+:[\w.`<>]+ \(")]
    private static partial Regex UnityFrame();

    [GeneratedRegex(@"^\d\d:\d\d:\d\d\s+(ERROR|FATAL)\b")]
    private static partial Regex ErrorLine();
}

/// <summary>A case's failure. <paramref name="evidence"/>, such as a desync's traces, goes in the report with it.</summary>
internal sealed class CaseFailure(string message, JsonNode? evidence = null) : Exception(message)
{
    public JsonNode? Evidence { get; } = evidence;
}

/// <summary>A case this machine cannot run, such as one that needs a game window shown. Stops the batch without failing it.</summary>
internal sealed class CaseBlocked(string message) : Exception(message);

internal sealed record KnownIssue(string Id, Regex Pattern, string Description)
{
    /// <summary>The harness's known issues, then those of the repo under test.</summary>
    public static IReadOnlyList<KnownIssue> LoadEmbedded() =>
        new[] { "known-issues.json", "casepack-known-issues.json" }
            .Select(name => Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            .Where(stream => stream != null)
            .SelectMany(stream =>
            {
                using (stream) return Parse(new StreamReader(stream!).ReadToEnd());
            })
            .ToList();

    public static IReadOnlyList<KnownIssue> Parse(string json) =>
        JsonNode.Parse(json)!.AsArray().Select(n => new KnownIssue((string)n!["id"]!,
            new Regex((string)n["pattern"]!), (string)n["description"]!)).ToList();

    public static KnownIssue? Match(IEnumerable<KnownIssue> issues, string line) =>
        issues.FirstOrDefault(i => i.Pattern.IsMatch(line));
}
