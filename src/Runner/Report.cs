using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LiveTests.Runner;

/// <param name="ExpectedIn">The case that declared this error expected and logged it (<see cref="SuiteBase.ExpectError"/>).</param>
internal sealed record LogError(string Peer, string Line, KnownIssue? Known, string? ExpectedIn = null)
{
    /// <summary>A known issue or an error its own case expected: it does not fail the run.</summary>
    public bool Excused => Known != null || ExpectedIn != null;
}

internal sealed class Report
{
    /// <summary>What is tested, as the repo's manifest names it.</summary>
    public required string Name { get; init; }

    /// <summary>The GitHub repository a tester reports to, if any.</summary>
    public string? Issues { get; init; }

    public required string RunDir { get; init; }
    public required List<CaseResult> Cases { get; init; }
    public required JsonObject Environment { get; init; }
    public required JsonArray Evidence { get; init; }
    public List<LogError> LogErrors { get; } = [];
    public string? Error { get; set; }
    public bool Interrupted { get; set; }

    /// <summary>Why the batch stopped at a case this machine could not run; later cases stay NOT RUN.</summary>
    public string? Blocked { get; set; }
    public double Seconds { get; set; }

    /// <summary>How many cases ended which way, such as "15 passed, 2 blocked"; empty before any case.</summary>
    public string Summary() => string.Join(", ",
        new[] { ("PASS", "passed"), ("FAIL", "failed"), ("BLOCKED", "blocked"), ("NOT RUN", "not run") }
            .Select(s => (Count: Cases.Count(c => c.Status == s.Item1), Word: s.Item2))
            .Where(s => s.Count > 0).Select(s => $"{s.Count} {s.Word}"));

    public bool HasUnknownErrors => LogErrors.Any(e => !e.Excused);

    public string Status =>
        Interrupted ? "INTERRUPTED"
        : Error != null || HasUnknownErrors || Cases.Any(c => c.Status == "FAIL") ? "FAIL"
        : Blocked != null ? "BLOCKED"
        : "PASS";

    /// <summary>
    /// Each game's log errors, with the known issue each matches. An error a case expected (<see cref="SuiteBase.ExpectError"/>)
    /// is excused only inside that case: from the line the case started at in that game's log to the line it ended at.
    /// </summary>
    public void CollectLogErrors(IEnumerable<Peer> peers, IReadOnlyList<KnownIssue> known, IReadOnlyCollection<string> errorMarkers)
    {
        foreach (var peer in peers.Where(p => File.Exists(p.LogPath)))
            foreach (var (index, line) in Acceptance.NumberedErrors(File.ReadAllText(peer.LogPath), errorMarkers))
            {
                var expectedIn = CaseAt(peer.Role, index) is { } owner && owner.Expects(line) ? owner.Id : null;
                LogErrors.Add(new LogError(peer.Role, line, expectedIn == null ? KnownIssue.Match(known, line) : null, expectedIn));
            }
    }

    /// <summary>The case that was running when a game logged the line at <paramref name="index"/>, if any.</summary>
    private CaseResult? CaseAt(string peer, int index) =>
        Cases.FirstOrDefault(c => c.LogLines.TryGetValue(peer, out var lines) && lines.Start <= index && index < lines.End);

    public string Markdown() => $"# {Name} live tests: {Status}\n\n" + Body();

    /// <summary>The report without its title: the cases, why the batch stopped, log errors and the environment.</summary>
    public string Body()
    {
        var md = new StringBuilder();
        md.Append(CaseTable()).AppendLine();
        if (Error != null) md.AppendLine("**Stopped:** " + Error).AppendLine();
        if (Blocked != null) md.AppendLine("**Stopped, blocked:** " + Blocked).AppendLine();
        var unknown = LogErrors.Where(e => !e.Excused).ToList();
        if (unknown.Count > 0)
        {
            md.AppendLine("**Unexpected log errors** (these fail the run):").AppendLine().AppendLine("```");
            foreach (var e in unknown.Take(20)) md.AppendLine($"[{e.Peer}] {e.Line}");
            if (unknown.Count > 20) md.AppendLine($"... {unknown.Count - 20} more in report.json");
            md.AppendLine("```").AppendLine();
        }
        foreach (var group in LogErrors.Where(e => e.Known != null).GroupBy(e => e.Known!.Id))
            md.AppendLine($"Known issue `{group.Key}` seen {group.Count()}x: {group.First().Known!.Description}");
        foreach (var group in LogErrors.Where(e => e.ExpectedIn != null).GroupBy(e => e.ExpectedIn))
            md.AppendLine($"Expected by case {group.Key}, seen {group.Count()}x: `{group.First().Line}`");
        md.AppendLine().Append(EnvironmentTable());
        return md.ToString();
    }

    public string CaseTable()
    {
        var md = new StringBuilder("| Case | Result | Time | Description |\n|---|---|---|---|\n");
        foreach (var c in Cases)
            md.AppendLine($"| {c.Id} | {c.Status} | {(c.Seconds > 0 ? c.Seconds + "s" : "")} | {c.Name}{(c.Detail == null ? "" : ": " + Cell(c.Detail))} |");
        return md.ToString();
    }

    public static string Cell(string text)
    {
        text = text.Replace("|", "\\|").Replace("\n", " ");
        return text.Length > 300 ? text[..300] + "…" : text;
    }

    public string EnvironmentTable()
    {
        var md = new StringBuilder("| Environment | |\n|---|---|\n");
        foreach (var (key, value) in Environment) md.AppendLine($"| {key} | {value} |");
        return md.ToString();
    }

    public JsonObject Json() => new()
    {
        ["status"] = Status,
        ["duration_seconds"] = Math.Round(Seconds, 1),
        ["error"] = Error, ["blocked"] = Blocked,
        ["environment"] = Environment.DeepClone(),
        ["cases"] = new JsonArray(Cases.Select(c => (JsonNode)new JsonObject
        {
            ["id"] = c.Id, ["name"] = c.Name, ["status"] = c.Status, ["detail"] = c.Detail,
            ["seconds"] = c.Seconds, ["evidence"] = c.Evidence?.DeepClone()
        }).ToArray()),
        ["log_errors"] = new JsonArray(LogErrors.Select(e => (JsonNode)new JsonObject
        {
            ["peer"] = e.Peer, ["line"] = e.Line, ["known_issue"] = e.Known?.Id, ["expected_in"] = e.ExpectedIn
        }).ToArray()),
        ["evidence"] = Evidence.DeepClone(),
    };

    /// <summary>Writes report.md/json and report.zip (with logs and mod lists), with personal paths removed.</summary>
    public string Write(IEnumerable<Peer> peers)
    {
        var scrubber = Scrubber.ForCurrentUser();
        File.WriteAllText(Path.Combine(RunDir, "report.md"), scrubber.Apply(Markdown()));
        File.WriteAllText(Path.Combine(RunDir, "report.json"),
            scrubber.Apply(Json().ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })));
        var zipPath = Path.Combine(RunDir, "report.zip");
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        AddFiles(zip, scrubber, peers, "");
        return zipPath;
    }

    /// <summary>Puts report.md/json, each game's log and its mod list into a zip, under <paramref name="prefix"/>.</summary>
    public void AddFiles(ZipArchive zip, Scrubber scrubber, IEnumerable<Peer> peers, string prefix)
    {
        AddScrubbed(zip, scrubber, Path.Combine(RunDir, "report.md"), prefix + "report.md");
        AddScrubbed(zip, scrubber, Path.Combine(RunDir, "report.json"), prefix + "report.json");
        foreach (var peer in peers)
        {
            AddScrubbed(zip, scrubber, peer.LogPath, prefix + peer.Role + ".log");
            AddScrubbed(zip, scrubber, Path.Combine(peer.Profile, "Config", "ModsConfig.xml"), prefix + peer.Role + "-ModsConfig.xml");
        }
    }

    public static void AddScrubbed(ZipArchive zip, Scrubber scrubber, string file, string name)
    {
        if (!File.Exists(file)) return;
        var entry = zip.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open());
        using var reader = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        writer.Write(scrubber.Apply(new StreamReader(reader).ReadToEnd()));
    }

    /// <summary>A prefilled "new issue" link, if the repo takes reports; the body stays well under browsers' URL limits.</summary>
    public string? IssueUrl()
    {
        if (Issues == null) return null;
        var title = $"Live tests ({Environment["suite"]}) {Status}: {Environment["tested"]} on {Environment["os"]}, DLC: {Environment["dlc"]}";
        var body = new StringBuilder()
            .AppendLine(CaseTable())
            .AppendLine(Error == null ? "" : "Stopped: " + Cell(Error))
            .AppendLine(EnvironmentTable())
            .AppendLine("<!-- Please drag report.zip from the results folder into this issue. -->")
            .ToString();
        body = Scrubber.ForCurrentUser().Apply(body);
        if (body.Length > 5000) body = body[..5000] + "\n…";
        return $"https://github.com/{Issues}/issues/new?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(body)}";
    }
}

/// <summary>Game logs contain the home folder and the OS user name; reports are meant to be shared.</summary>
internal sealed partial class Scrubber(string home, string user)
{
    [GeneratedRegex(@"\b7656119\d{10}\b")]
    private static partial Regex SteamId();

    public static Scrubber ForCurrentUser() =>
        new(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), System.Environment.UserName);

    public string Apply(string text)
    {
        if (home.Length > 1)
        {
            text = text.Replace(home, "~", StringComparison.OrdinalIgnoreCase);
            // JSON escapes Windows backslashes.
            text = text.Replace(home.Replace("\\", "\\\\"), "~", StringComparison.OrdinalIgnoreCase);
        }
        // Short names would also match ordinary words.
        if (user.Length >= 4) text = text.Replace(user, "<user>", StringComparison.OrdinalIgnoreCase);
        // The Steam API prints the player's Steam ID into each game's log.
        return SteamId().Replace(text, "<steam id>");
    }
}
