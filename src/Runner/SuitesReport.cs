using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace LiveTests.Runner;

/// <summary>A suite that ran: its report, the zip of that report, and its games, whose logs the run's zip takes.</summary>
internal sealed record SuiteRun(Report Report, string Zip, IReadOnlyList<Peer> Peers);

/// <summary>How one suite of a run ended. <paramref name="Run"/> is null for a suite that never reached its cases.</summary>
internal sealed record SuiteOutcome(string Suite, string Status, string? Message, SuiteRun? Run, double Seconds);

/// <summary>
/// The report of a run of several suites. Each suite keeps its own report in its folder; this one lists them and holds
/// them all, with every game's log, in the run's report.zip.
/// </summary>
internal sealed class SuitesReport
{
    private static readonly (string Status, string Word)[] Words =
    [
        ("PASS", "passed"), ("FAIL", "failed"), ("ERROR", "stopped by an error"), ("BLOCKED", "blocked"), ("SETUP ERROR", "not set up"),
        ("INTERRUPTED", "interrupted"), ("NOT RUN", "not run"),
    ];

    public required string Name { get; init; }
    public string? Issues { get; init; }
    public required string RunDir { get; init; }
    public required IReadOnlyList<SuiteOutcome> Suites { get; init; }
    public double Seconds { get; set; }

    /// <summary>
    /// Interrupted, then a failure or an unexpected error, then a suite that could not be set up, then a blocked one,
    /// else PASS.
    /// </summary>
    public string Status =>
        Has("INTERRUPTED") || Has("NOT RUN") ? "INTERRUPTED"
        : Has("FAIL") || Has("ERROR") ? "FAIL"
        : Has("SETUP ERROR") ? "SETUP ERROR"
        : Has("BLOCKED") ? "BLOCKED"
        : "PASS";

    private bool Has(string status) => Suites.Any(s => s.Status == status);

    public int ExitCode => Status switch
    {
        "PASS" => ExitCodes.Pass,
        "SETUP ERROR" => ExitCodes.Setup,
        "INTERRUPTED" => ExitCodes.Interrupted,
        "BLOCKED" => ExitCodes.Blocked,
        _ => ExitCodes.Fail,
    };

    /// <summary>How many suites ended which way, such as "2 passed, 1 failed".</summary>
    public string Summary() => string.Join(", ", Words
        .Select(w => (Count: Suites.Count(s => s.Status == w.Status), w.Word))
        .Where(w => w.Count > 0).Select(w => $"{w.Count} {w.Word}"));

    /// <summary>Every suite's log errors, each named by its suite and game.</summary>
    public IReadOnlyList<LogError> LogErrors =>
        Suites.Where(s => s.Run != null)
            .SelectMany(s => s.Run!.Report.LogErrors.Select(e => e with { Peer = $"{s.Suite}/{e.Peer}" })).ToList();

    private string SuiteTable()
    {
        var md = new StringBuilder("| Suite | Result | Cases | Time |\n|---|---|---|---|\n");
        foreach (var s in Suites)
            md.AppendLine($"| {s.Suite} | {s.Status} | {Report.Cell(s.Run?.Report.Summary() is { Length: > 0 } cases ? cases : s.Message ?? "")} | "
                + $"{(s.Seconds > 0 ? ConsoleText.Duration(s.Seconds) : "")} |");
        return md.ToString();
    }

    public string Markdown()
    {
        var md = new StringBuilder($"# {Name} live tests: {Status}\n\n").Append(SuiteTable());
        foreach (var s in Suites)
        {
            md.AppendLine().AppendLine($"## {s.Suite}: {s.Status}").AppendLine();
            if (s.Run != null) md.Append(s.Run.Report.Body());
            else if (s.Message != null) md.AppendLine(s.Message);
        }
        return md.ToString();
    }

    public JsonObject Json() => new()
    {
        ["status"] = Status,
        ["duration_seconds"] = Math.Round(Seconds, 1),
        ["suites"] = new JsonArray(Suites.Select(s => (JsonNode)new JsonObject
        {
            ["name"] = s.Suite, ["status"] = s.Status, ["message"] = s.Message,
            ["duration_seconds"] = Math.Round(s.Seconds, 1), ["report"] = s.Run?.Report.Json(),
        }).ToArray()),
    };

    /// <summary>Writes report.md/json and report.zip with every suite's reports and logs, with personal paths removed.</summary>
    public string Write()
    {
        var scrubber = Scrubber.ForCurrentUser();
        File.WriteAllText(Path.Combine(RunDir, "report.md"), scrubber.Apply(Markdown()));
        File.WriteAllText(Path.Combine(RunDir, "report.json"),
            scrubber.Apply(Json().ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true })));
        var zipPath = Path.Combine(RunDir, "report.zip");
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        Report.AddScrubbed(zip, scrubber, Path.Combine(RunDir, "report.md"), "report.md");
        Report.AddScrubbed(zip, scrubber, Path.Combine(RunDir, "report.json"), "report.json");
        foreach (var s in Suites)
            if (s.Run != null)
                s.Run.Report.AddFiles(zip, scrubber, s.Run.Peers, s.Suite + "/");
            else
                AddGameFiles(zip, scrubber, s.Suite);
        return zipPath;
    }

    /// <summary>
    /// The logs and mod lists of a suite that stopped before its report, such as when a game did not load: what is
    /// needed to see why. A suite stopped before its games started has none.
    /// </summary>
    private void AddGameFiles(ZipArchive zip, Scrubber scrubber, string suite)
    {
        var dir = Path.Combine(RunDir, suite);
        if (!Directory.Exists(dir)) return;
        foreach (var log in Directory.EnumerateFiles(dir, "*.log").Order())
            Report.AddScrubbed(zip, scrubber, log, $"{suite}/{Path.GetFileName(log)}");
        var profiles = Path.Combine(dir, "profiles");
        if (!Directory.Exists(profiles)) return;
        foreach (var profile in Directory.EnumerateDirectories(profiles).Order())
            Report.AddScrubbed(zip, scrubber, Path.Combine(profile, "Config", "ModsConfig.xml"),
                $"{suite}/{Path.GetFileName(profile)}-ModsConfig.xml");
    }

    /// <summary>A prefilled "new issue" link, if the repo takes reports: the suites, and the cases of each that did not pass.</summary>
    public string? IssueUrl()
    {
        if (Issues == null) return null;
        // The environment of the first suite that did not pass, which the issue is about; mods differ between suites.
        var described = Suites.FirstOrDefault(s => s.Run != null && s.Status != "PASS") ?? Suites.FirstOrDefault(s => s.Run != null);
        var environment = described?.Run!.Report.Environment;
        var title = $"Live tests ({Suites.Count} suites) {Status}"
            + (environment == null ? "" : $": {environment["tested"]} on {environment["os"]}, DLC: {environment["dlc"]}");
        var body = new StringBuilder().AppendLine(SuiteTable());
        foreach (var s in Suites.Where(s => s.Status != "PASS" && s.Run != null))
        {
            body.AppendLine($"**{s.Suite}**").AppendLine().AppendLine(s.Run!.Report.CaseTable());
            if (s.Run.Report.Error != null) body.AppendLine("Stopped: " + Report.Cell(s.Run.Report.Error)).AppendLine();
        }
        if (described != null) body.AppendLine(described.Run!.Report.EnvironmentTable());
        body.AppendLine("<!-- Please drag report.zip from the results folder into this issue. -->");
        var text = Scrubber.ForCurrentUser().Apply(body.ToString());
        if (text.Length > 5000) text = text[..5000] + "\n…";
        return $"https://github.com/{Issues}/issues/new?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(text)}";
    }
}
