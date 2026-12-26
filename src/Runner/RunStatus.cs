using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace LiveTests.Runner;

/// <summary>
/// What a run is doing now, for the dashboard: its phase, its games, its cases, every line it printed, and its result.
/// The run writes it and the dashboard reads snapshots of it from other threads. A process runs one run, so suites and
/// games report through <see cref="Current"/> and case packs need no change.
/// </summary>
internal sealed class RunStatus
{
    public static RunStatus Current { get; set; } = new();

    /// <summary>The phases of a run, in order.</summary>
    public static readonly string[] Phases = ["setup", "games", "cases", "teardown", "done"];

    private const int FeedLimit = 1000;

    /// <summary>Tells this run from the next one a runner serves on the same port, so an open page starts over.</summary>
    public string Id { get; } = Guid.NewGuid().ToString("N")[..12];

    private readonly object gate = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly DateTime startedAt = DateTime.UtcNow;
    private readonly Queue<JsonObject> feed = new();
    private long nextLine = 1;
    private string phase = "setup";
    private string? name, resultsDir;
    private bool headless;
    private readonly List<(string Role, string State, double? Seconds)> games = [];
    private readonly List<SuiteState> suites = [];
    private CaseResult? running;
    private Stopwatch? runningFor;
    private JsonObject? environment, result;
    private double? seconds;

    public bool Done
    {
        get { lock (gate) return result != null; }
    }

    private sealed class SuiteState(string name, string description)
    {
        public string Name { get; } = name;
        public string Description { get; } = description;
        public IReadOnlyList<CaseResult> Cases { get; set; } = [];
        public string? Status { get; set; }
        public string? Detail { get; set; }
    }

    /// <summary>What is tested, as the repo's manifest names it, and whether its games start without windows.</summary>
    public void Describe(string name, bool headless = false)
    {
        lock (gate) (this.name, this.headless) = (name, headless);
    }

    /// <summary>A suite of the run, listed before its cases are known.</summary>
    public void AddSuite(string suite, string description)
    {
        lock (gate)
            if (suites.All(s => s.Name != suite))
                suites.Add(new SuiteState(suite, description));
    }

    public void SetResultsDir(string dir)
    {
        lock (gate) resultsDir = dir;
    }

    public void SetPhase(string value)
    {
        lock (gate) phase = value;
    }

    /// <summary>Forgets the last suite's games before the next suite starts its own.</summary>
    public void ResetGames()
    {
        lock (gate) games.Clear();
    }

    /// <summary>How a suite ended, with why it stopped, if it did.</summary>
    public void SuiteFinished(string suite, string result, string? detail)
    {
        lock (gate)
            if (suites.FirstOrDefault(s => s.Name == suite) is { } state)
                (state.Status, state.Detail) = (result, detail);
    }

    public void SetGame(string role, string state, double? readySeconds = null)
    {
        lock (gate)
        {
            var i = games.FindIndex(g => g.Role == role);
            var entry = (role, state, readySeconds ?? (i < 0 ? null : games[i].Seconds));
            if (i < 0) games.Add(entry);
            else games[i] = entry;
        }
    }

    public void SetCases(string suite, IReadOnlyList<CaseResult> list)
    {
        lock (gate)
        {
            if (suites.All(s => s.Name != suite)) suites.Add(new SuiteState(suite, ""));
            suites.First(s => s.Name == suite).Cases = list;
        }
    }

    public void SetEnvironment(JsonObject value)
    {
        lock (gate) environment = (JsonObject)value.DeepClone();
    }

    public void CaseStarted(CaseResult c)
    {
        lock (gate) (running, runningFor) = (c, Stopwatch.StartNew());
    }

    public void CaseEnded()
    {
        lock (gate) (running, runningFor) = (null, null);
    }

    public void Finish(Report report, string? reportZip, string? issueUrl, int exitCode) =>
        Finish(report.Status, report.Summary(), report.Error, report.Blocked, report.RunDir, reportZip, issueUrl,
            report.LogErrors, report.Seconds, exitCode);

    public void Finish(SuitesReport report, string? reportZip, string? issueUrl) =>
        Finish(report.Status, $"{report.Summary()} of {report.Suites.Count} suites", null, null, report.RunDir, reportZip, issueUrl,
            report.LogErrors, report.Seconds, report.ExitCode);

    private void Finish(string status, string summary, string? error, string? blocked, string resultsDir, string? reportZip,
        string? issueUrl, IEnumerable<LogError> logErrors, double totalSeconds, int exitCode)
    {
        var json = new JsonObject
        {
            ["status"] = status, ["summary"] = summary, ["exit_code"] = exitCode,
            ["error"] = error, ["blocked"] = blocked,
            ["results_dir"] = resultsDir, ["report_zip"] = reportZip, ["issue_url"] = issueUrl,
            ["log_errors"] = new JsonArray(logErrors.Select(e => (JsonNode)new JsonObject
            {
                ["peer"] = e.Peer, ["line"] = e.Line, ["known_issue"] = e.Known?.Id, ["expected_in"] = e.ExpectedIn,
            }).ToArray()),
        };
        lock (gate) (result, phase, seconds, running) = (json, "done", totalSeconds, null);
    }

    /// <summary>Ends a run that stopped before it had a report. Returns the exit code.</summary>
    public int Abort(string status, string message, int exitCode)
    {
        lock (gate)
        {
            if (result != null) return exitCode;
            result = new JsonObject
            {
                ["status"] = status, ["summary"] = null, ["exit_code"] = exitCode, ["error"] = message,
                ["results_dir"] = resultsDir, ["log_errors"] = new JsonArray(),
            };
            (phase, seconds, running) = ("done", clock.Elapsed.TotalSeconds, null);
        }
        return exitCode;
    }

    /// <summary>A line the run printed; <paramref name="stream"/> is out or err.</summary>
    public void Print(string stream, string text)
    {
        lock (gate)
        {
            feed.Enqueue(new JsonObject
            {
                ["n"] = nextLine++, ["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1), ["stream"] = stream, ["text"] = text,
            });
            while (feed.Count > FeedLimit) feed.Dequeue();
        }
    }

    /// <summary>The whole state, with the printed lines numbered above <paramref name="afterLine"/>.</summary>
    public JsonObject Snapshot(long afterLine = 0)
    {
        lock (gate)
        {
            return new JsonObject
            {
                ["run_id"] = Id, ["name"] = name, ["headless"] = headless, ["phase"] = phase, ["phases"] = new JsonArray(Phases.Select(p => (JsonNode)p).ToArray()),
                ["done"] = result != null,
                ["started_at"] = startedAt.ToString("O"),
                ["elapsed_seconds"] = Math.Round(seconds ?? clock.Elapsed.TotalSeconds, 1),
                ["results_dir"] = resultsDir,
                ["games"] = new JsonArray(games.Select(g => (JsonNode)new JsonObject
                {
                    ["role"] = g.Role, ["state"] = g.State, ["ready_seconds"] = g.Seconds is { } s ? Math.Round(s, 1) : null,
                }).ToArray()),
                ["suites"] = new JsonArray(suites.Select(s => (JsonNode)new JsonObject
                {
                    ["name"] = s.Name, ["description"] = s.Description, ["status"] = s.Status, ["detail"] = s.Detail,
                    ["cases"] = new JsonArray(s.Cases.Select(c => (JsonNode)new JsonObject
                    {
                        ["id"] = c.Id, ["name"] = c.Name,
                        ["status"] = ReferenceEquals(c, running) ? "RUNNING" : c.Status,
                        ["seconds"] = ReferenceEquals(c, running) ? Math.Round(runningFor!.Elapsed.TotalSeconds, 1) : c.Seconds,
                        ["detail"] = c.Detail,
                    }).ToArray()),
                }).ToArray()),
                ["environment"] = environment?.DeepClone(),
                ["result"] = result?.DeepClone(),
                ["lines"] = new JsonArray(feed.Where(l => (long)l["n"]! > afterLine).Select(l => l.DeepClone()).ToArray()),
            };
        }
    }
}

/// <summary>Passes console output through unchanged, and hands each complete line to the run's status.</summary>
internal sealed class ConsoleTee(TextWriter inner, RunStatus status, string stream) : TextWriter
{
    private readonly StringBuilder line = new();

    public override Encoding Encoding => inner.Encoding;

    public override void Write(char value) => Write([value]);

    public override void Write(string? value) => Write(value.AsSpan());

    public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));

    public override void Write(ReadOnlySpan<char> buffer)
    {
        lock (line)
        {
            inner.Write(buffer);
            foreach (var c in buffer)
            {
                if (c == '\n')
                {
                    status.Print(stream, line.ToString());
                    line.Clear();
                }
                else if (c != '\r') line.Append(c);
            }
        }
    }

    public override void Flush() => inner.Flush();
}

internal static class ConsoleText
{
    /// <summary>
    /// A person at a console: a case's result goes on its own line. Otherwise every line is complete when written, so a
    /// script or agent reading the output line by line sees a case start.
    /// </summary>
    public static bool Live => !Console.IsOutputRedirected;

    public static string Duration(double seconds) =>
        seconds < 60 ? $"{seconds:0}s" : $"{(int)(seconds / 60)}m {(int)(seconds % 60):00}s";
}
