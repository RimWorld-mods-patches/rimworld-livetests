using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace LiveTests.Runner;

internal sealed class CaseResult(string id, string name)
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Status { get; set; } = "NOT RUN";
    public string? Detail { get; set; }
    public double Seconds { get; set; }
    public JsonNode? Evidence { get; set; }

    /// <summary>The log errors the case declared it expects (<see cref="SuiteBase.ExpectError"/>).</summary>
    public List<Regex> ExpectedErrors { get; } = [];

    /// <summary>
    /// The lines each game logged during the case, by role: from the line count its log had when the case started to
    /// the count when it ended.
    /// </summary>
    public Dictionary<string, (int Start, int End)> LogLines { get; } = [];

    /// <summary>Whether the case expects an error, matched on its known-issue key (<see cref="Acceptance.ErrorKey"/>).</summary>
    public bool Expects(string key) => ExpectedErrors.Any(p => p.IsMatch(key));
}

/// <param name="Source">
/// Where a tester gets it, shown when it is missing. A Steam Workshop page in it also lets the runner download a missing mod.
/// </param>
/// <param name="AnyGameVersion">
/// Takes an installed copy whose About.xml does not list this game version, as RimWorld itself loads it with a warning:
/// for a suite that reproduces a player's own mod list.
/// </param>
internal sealed record ModRequirement(string PackageId, string Name, string Source, bool AnyGameVersion = false)
{
    /// <summary>Normalized, as a suite may write it as About.xml does: CH4AcKO3.SearchAndRescue.</summary>
    public string PackageId { get; } = PackageIds.Normalize(PackageId);

    public ulong? WorkshopId =>
        Regex.Match(Source, @"https://steamcommunity\.com/(?:sharedfiles|workshop)/filedetails/\?(?:\S*?&)?id=(\d+)") is { Success: true } m
            ? ulong.Parse(m.Groups[1].Value)
            : null;
}

/// <summary>One game of a run.</summary>
/// <param name="StartInGame">Starts in a quicktest colony; otherwise the game waits in the main menu.</param>
internal sealed record PeerSpec(string Role, string Username, bool StartInGame)
{
    /// <summary>
    /// Mod settings the game starts with, as the XML of a settings file (a <c>SettingsBlock</c>), by the package ID of
    /// a mod the suite loads, or &lt;package ID&gt;:&lt;class&gt; for one with several <c>Verse.Mod</c> classes. Every
    /// game has its own Config folder, so settings given to one game only are that game's.
    /// </summary>
    public IReadOnlyDictionary<string, string> Configs { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// A game the runner does not start with the others: a case starts it with <see cref="Peer.LaunchLater"/>. It has its
    /// own profile, port and log like them, and is stopped with them.
    /// </summary>
    public bool StartedLater { get; init; }
}

/// <summary>
/// How the game that starts in a colony builds it. A suite starts by default from its own name as the seed, with no
/// threats, on a sterile map; <see cref="Vanilla"/> starts vanilla's quicktest, which picks a new world, map and colonists
/// every run and turns threats on. A game that joins gets the colony from the game it joins.
/// </summary>
/// <param name="Seed">
/// Builds the world, the starting tile, the colonists and the map from this seed, so every run with the same mod list
/// and game version starts on the same map.
/// </param>
/// <param name="NoThreats">
/// Fires no incident at all: no raids, and no traders, wanderers or quests either. Every map is generated without cave
/// hives or violent temples, and the first is cleared of hostile and dormant pawns, hives and hostile buildings before
/// play.
/// </param>
/// <param name="Sterile">
/// Clears the first map to plain soil with only the starting colonists on it: no animals or other pawns, plants, rock,
/// ore, items, buildings, ruins or map triggers, and no roofs, fog, water or floors. No plants grow back and no animals
/// wander in, on any map. A suite spawns what its cases need.
/// </param>
internal sealed record StartingGame(string? Seed = null, bool NoThreats = false, bool Sterile = false)
{
    /// <summary>Vanilla's quicktest: a new map every run, and the storyteller's incidents.</summary>
    public static readonly StartingGame Vanilla = new();

    /// <summary>
    /// The default: the same colonists every run for the same mod list and game version, on a sterile map, and no
    /// incidents.
    /// </summary>
    public static StartingGame For(string suite) => new(suite, NoThreats: true, Sterile: true);

    /// <summary>The test mod's command-line arguments, after -quicktest.</summary>
    public string[] Arguments()
    {
        // GenCommandLine splits an argument at '=' and drops one with more than two parts.
        if (Seed != null && (Seed.Length == 0 || Seed.Contains('=') || Seed.Any(char.IsWhiteSpace)))
            throw new ArgumentException($"A starting game's seed must be a word without '=', not \"{Seed}\"");
        return
        [
            .. Seed == null ? [] : new[] { "-livetests-seed=" + Seed },
            .. NoThreats ? new[] { "-livetests-no-threats" } : [],
            .. Sterile ? new[] { "-livetests-sterile" } : [],
        ];
    }

    /// <summary>
    /// Why the game that started in a colony did not start as asked: a sterile start whose map still holds something
    /// besides its colonists, by the counts its snapshot's <c>world.sterile.census</c> reports. Null when it did.
    /// </summary>
    public string? Refusal(JsonNode? snapshot)
    {
        if (!Sterile) return null;
        if (snapshot?["world"]?["sterile"]?["census"] is not JsonObject census)
            return "The game reports no sterile start: is the test mod older than the runner?";
        var found = census.Where(k => k.Value?.GetValue<int>() is > 0).Select(k => $"{k.Value} {k.Key}").ToList();
        if (found.Count == 0) return null;
        var defs = snapshot["world"]?["sterile"]?["defs"] as JsonObject;
        return "The sterile start map still holds " + string.Join(", ", found)
            + (defs is { Count: > 0 } ? " (" + string.Join(", ", defs.Select(d => $"{d.Key} {d.Value}")) + ")" : "");
    }
}

/// <summary>A named suite: the mods it loads after the DLC, in load order, and the games it starts.</summary>
internal sealed record SuiteDefinition(string Name, string Description, ModRequirement[] Mods, PeerSpec[] Peers,
    Func<IReadOnlyList<Peer>, CancellationToken, SuiteBase> Create)
{
    public static readonly PeerSpec[] SingleGame = [new("game", "LiveTest", true)];

    /// <summary>Checks this machine before anything is changed, such as a port the suite needs.</summary>
    public Action Preflight { get; init; } = () => { };

    /// <summary>Text that marks a log line as an error even below ERROR level.</summary>
    public string[] ErrorMarkers { get; init; } = [];

    /// <summary>How the game that starts in a colony builds it: by default from the suite's name, with no threats.</summary>
    public StartingGame StartingGame { get; init; } = StartingGame.For(Name);

    /// <summary>Entries for the report's environment table, over the runner's own of the same name.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>The arguments a game of this suite starts with after its own.</summary>
    public string[] GameArguments(PeerSpec peer) =>
        peer.StartInGame ? ["-quicktest", .. StartingGame.Arguments()] : [];
}

/// <summary>
/// A list of cases, run in order. A failure stops the batch; later cases stay NOT RUN. Invocation success alone never
/// passes a case: fresh log events and the state the games report do.
/// </summary>
internal abstract class SuiteBase(IReadOnlyList<Peer> peers, CancellationToken ct)
{
    protected readonly CancellationToken ct = ct;

    protected IReadOnlyList<Peer> Peers { get; } = peers;

    /// <summary>The games whose logs belong to the cases: every game, also one that a case starts later.</summary>
    protected virtual IReadOnlyList<Peer> LoggingPeers => Peers;

    public abstract List<CaseResult> Cases { get; }

    public abstract Task RunAsync();

    protected CaseResult Case(string id) => Cases.First(c => c.Id == id);

    /// <summary>
    /// Text that marks a log line as an error even below ERROR level, for the wait on expected errors: the same as the
    /// suite definition's <see cref="SuiteDefinition.ErrorMarkers"/>, which the report reads.
    /// </summary>
    protected virtual IReadOnlyCollection<string> ErrorMarkers => [];

    /// <summary>How long a case that passed waits for the errors it expects to reach the logs.</summary>
    protected virtual TimeSpan ExpectedErrorWait => TimeSpan.FromSeconds(5);

    private CaseResult? running;

    /// <summary>
    /// Declares that the running case makes a game log an error, such as a refusal the case checks: a regex matched
    /// against the error line, with the exception's first frame after " | " as a known issue is. The error does not fail
    /// the run when any game logs it while the case runs, but still does when another case does, or the suite between
    /// cases. A case that passes without logging it fails, so the declaration cannot outlive the error.
    /// </summary>
    protected void ExpectError(string pattern) =>
        (running ?? throw new InvalidOperationException("ExpectError is called from a case's work")).ExpectedErrors.Add(new Regex(pattern));

    /// <summary>Whether the running case expects this error.</summary>
    protected bool Expected(string key) => running?.Expects(key) == true;

    protected async Task Step(string id, Func<Task<JsonNode>> work, params Dlc[] needs)
    {
        var result = Case(id);
        var number = $"[{Cases.IndexOf(result) + 1}/{Cases.Count}]";
        // At a console the result ends the same line; otherwise each line is whole, so a reader sees the case start.
        if (ConsoleText.Live) Console.Write($"{number} {id} {result.Name} ... ");
        else Console.WriteLine($"{number} {id} {result.Name} ...");
        void End(string outcome) => Console.WriteLine(ConsoleText.Live ? outcome : $"{number} {id} {outcome}");
        RunStatus.Current.CaseStarted(result);
        var starts = LoggingPeers.ToDictionary(p => p.Role, p => LineCount(p.LogPath));
        // The case's lines end here: what a game logs between cases, or after the last, belongs to none.
        void EndLines()
        {
            running = null;
            foreach (var peer in LoggingPeers) result.LogLines[peer.Role] = (starts[peer.Role], LineCount(peer.LogPath));
        }
        running = result;
        if (await Blocked(result, needs))
        {
            EndLines();
            RunStatus.Current.CaseEnded();
            End("BLOCKED: " + result.Detail);
            return;
        }
        var watch = Stopwatch.StartNew();
        try
        {
            result.Evidence = await work();
            await AwaitExpectedErrors(result, starts);
            result.Status = "PASS";
        }
        catch (CaseBlocked e)
        {
            result.Status = "BLOCKED";
            result.Detail = e.Message;
            throw new CaseBlocked($"{id} blocked: {e.Message}");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            result.Status = "FAIL";
            result.Detail = e.Message;
            if (e is CaseFailure { Evidence: { } evidence }) result.Evidence = evidence.DeepClone();
            throw new CaseFailure($"{id} failed: {e.Message}");
        }
        finally
        {
            EndLines();
            result.Seconds = Math.Round(watch.Elapsed.TotalSeconds, 1);
            RunStatus.Current.CaseEnded();
            End($"{(result.Status == "NOT RUN" ? "INTERRUPTED" : result.Status)} {result.Seconds}s");
        }
    }

    /// <summary>
    /// Fails a case that passed when an error it expects has not reached any game's log since the case started, after
    /// <see cref="ExpectedErrorWait"/>: a refused request's error may be written after the request returns.
    /// </summary>
    private async Task AwaitExpectedErrors(CaseResult result, Dictionary<string, int> starts)
    {
        if (result.ExpectedErrors.Count == 0) return;
        var deadline = DateTime.UtcNow + ExpectedErrorWait;
        while (true)
        {
            var logged = LoggingPeers.SelectMany(p => Acceptance.NumberedErrors(ReadLog(p.LogPath), ErrorMarkers)
                .Where(e => e.Index >= starts[p.Role]).Select(e => e.Key)).ToList();
            var missing = result.ExpectedErrors.Where(p => !logged.Any(p.IsMatch)).ToList();
            if (missing.Count == 0) return;
            if (DateTime.UtcNow >= deadline)
                throw new CaseFailure($"No game logged the expected {(missing.Count == 1 ? "error" : "errors")} "
                    + string.Join(", ", missing.Select(p => $"/{p}/")) + $" in {ExpectedErrorWait.TotalSeconds:0.#} s");
            await Task.Delay(250, ct);
        }
    }

    // Shared read: the game still writes its log.
    private static string ReadLog(string path)
    {
        if (!File.Exists(path)) return "";
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd();
    }

    // The lines a log has so far: its line breaks, as the report splits it.
    private static int LineCount(string path) => ReadLog(path).Count(c => c == '\n');

    /// <summary>Marks the case BLOCKED, without running it, when a DLC it needs is not active in every game.</summary>
    protected async Task<bool> Blocked(CaseResult result, Dlc[] needs)
    {
        if (needs.Length == 0) return false;
        IEnumerable<Dlc>? active = null;
        foreach (var peer in Peers)
        {
            var dlc = DlcGate.Active(await peer.SnapshotAsync(ct));
            active = active == null ? dlc.ToList() : active.Intersect(dlc).ToList();
        }
        var missing = needs.Except(active ?? []).ToList();
        if (missing.Count == 0) return false;
        result.Status = "BLOCKED";
        result.Detail = DlcGate.Detail(missing);
        return true;
    }

    protected async Task Until(Func<Task<bool>> probe, int timeoutSeconds, string failure)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!await probe())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException(failure);
            await Task.Delay(500, ct);
        }
    }

    /// <summary>
    /// Saves one game and loads the save, as a player does from the menu, and fails with the entries of the state groups
    /// <paramref name="state"/> names (a request as the test mod's "state" action takes it) that differ before the save
    /// and after the load. Returns the "loaded" event, with both reports. The game is paused afterwards. Not for a game in a
    /// Multiplayer session, which reloads through a join point.
    /// </summary>
    protected async Task<JsonObject> SaveLoadAsync(Peer peer, JsonObject? state = null, int timeoutSeconds = 300)
    {
        var loaded = await peer.RequestAsync("save load", "loaded",
            new JsonObject { ["state"] = state?.DeepClone() ?? new JsonObject() }, ct, timeoutSeconds);
        await peer.WaitReadyAsync(playing: true, TimeSpan.FromSeconds(timeoutSeconds), ct);
        Acceptance.AssertLoadedUnchanged(loaded);
        return loaded;
    }

    /// <summary>
    /// Names the mod a stack points at, as a failure detail: "likely culprit: &lt;mod&gt; (&lt;package ID&gt;), at
    /// &lt;frame&gt;", the mod whose assembly holds the first of the frames outside the game, the runtime, Harmony and the
    /// harness, as the game resolves it; or why no mod could be attributed. <paramref name="source"/> says what the frames
    /// come from.
    /// </summary>
    protected async Task<string> AttributeAsync(Peer peer, IReadOnlyList<string> frames, string source)
    {
        if (frames.Count == 0) return $"no mod could be attributed: {source} has no stack";
        try
        {
            var found = await peer.RequestAsync("attribute", "attributed",
                new JsonObject { ["frames"] = new JsonArray(frames.Select(f => (JsonNode)f).ToArray()) }, ct);
            return found["mod"] == null
                ? $"no mod could be attributed: every frame of {source} is the game's, Harmony's or the harness's"
                : $"likely culprit: {found["mod"]} ({found["package_id"]}), at {Frame((string?)found["frame"])}, from {source}";
        }
        catch (TimeoutException)
        {
            return $"no mod could be attributed: the {peer.Role} game did not answer";
        }
    }

    // A stack line without its leading "at ", so it reads after "at" in a message.
    private static string Frame(string? frame) => frame is { } f && f.StartsWith("at ") ? f[3..] : frame ?? "";

    /// <summary>Runs the work on every game in turn.</summary>
    protected async Task<JsonObject[]> Each(Func<Peer, Task<JsonObject>> work)
    {
        var results = new List<JsonObject>();
        foreach (var peer in Peers) results.Add(await work(peer));
        return results.ToArray();
    }

    /// <summary>Replaces one game's selection with the named things, as a player's clicks would; none clears it.</summary>
    protected Task<JsonObject> Select(Peer peer, params string[] things) =>
        peer.RequestAsync("select", "selected", new JsonObject { ["things"] = new JsonArray(things.Select(t => (JsonNode)t).ToArray()) }, ct);

    /// <summary>
    /// Right-clicks a named thing with one game's selected pawns and chooses the option labelled with the translation
    /// of a key; <paramref name="text"/> tells apart options of the same key.
    /// </summary>
    protected Task<JsonObject> RightClick(Peer peer, string at, string pick, string? text = null) =>
        peer.RequestAsync("right click", "right_clicked", new JsonObject { ["at"] = at, ["pick"] = pick, ["text"] = text }, ct);

    /// <summary>Opens the right-click menu at a named thing and closes it unchosen; reports its options and their keys.</summary>
    protected Task<JsonObject> OpenRightClickMenu(Peer peer, string at) =>
        peer.RequestAsync("right click", "right_clicked", new JsonObject { ["at"] = at, ["open_only"] = true }, ct);

    /// <summary>
    /// Opens an inspect tab for a named thing on one game, as a player does, and inside its draw changes a field,
    /// presses a button or calls a method: <paramref name="change"/> holds "field", "on" and "value", "button", or
    /// "invoke" and "args". <paramref name="draw"/> names the method compat or Multiplayer watches, when that is not the
    /// tab's FillTab, as "Type:Method".
    /// </summary>
    protected Task<JsonObject> GuiTab(Peer peer, string thing, string tab, JsonObject change, string? draw = null)
    {
        var request = new JsonObject { ["target"] = "tab", ["thing"] = thing, ["tab"] = tab, ["draw"] = draw };
        foreach (var (key, value) in change) request[key] = value?.DeepClone();
        return GuiRequest(peer, request);
    }

    /// <summary>
    /// Sets a mod's setting on one game only and writes its settings file, as a player does in its settings window:
    /// <paramref name="field"/> is a dotted path on the mod's <c>ModSettings</c>, static fields included. With
    /// <paramref name="window"/>, the mod's settings window then opens, draws once, as for mods that apply settings while
    /// it draws, and closes. Reports the value before and after.
    /// </summary>
    protected Task<JsonObject> SetSetting(Peer peer, string mod, string field, JsonNode value, bool window = false)
    {
        var request = new JsonObject { ["mod"] = mod, ["field"] = field, ["value"] = value.DeepClone(), ["window"] = window };
        return window ? WaitDrawn(peer, "setting", "setting", request) : peer.RequestAsync("setting", "setting", request, ct);
    }

    /// <summary>A mod's setting on one game, in "after".</summary>
    protected Task<JsonObject> ReadSetting(Peer peer, string mod, string field) =>
        peer.RequestAsync("setting", "setting", new JsonObject { ["mod"] = mod, ["field"] = field }, ct);

    /// <summary>
    /// Sets, or with no value reads, a setting XML Extensions keeps for a mod (by its mod ID there) on one game.
    /// </summary>
    protected Task<JsonObject> XmlSetting(Peer peer, string xmlMod, string key, string? value = null)
    {
        var request = new JsonObject { ["xml_mod"] = xmlMod, ["key"] = key };
        if (value != null) request["value"] = value;
        return peer.RequestAsync("setting", "setting", request, ct);
    }

    /// <summary>A gui request on one game, which waits for the game to draw it.</summary>
    protected Task<JsonObject> GuiRequest(Peer peer, JsonObject request) => WaitDrawn(peer, "gui", "gui_set", request);

    /// <summary>
    /// An action that waits for the game to draw something: BLOCKED when the game draws nothing until the timeout.
    /// <paramref name="status"/> then tells what the request waits for: an action that answers with a "gui_status"
    /// event as "gui status" does. A case pack's own one can also drop the request, so that the next can start.
    /// </summary>
    protected async Task<JsonObject> WaitDrawn(Peer peer, string action, string phase, JsonObject request,
        int timeoutSeconds = 15, string status = "gui status")
    {
        try
        {
            return await peer.RequestAsync(action, phase, request, ct, timeoutSeconds);
        }
        catch (TimeoutException e)
        {
            JsonObject report;
            try
            {
                report = await peer.EventAsync(status, "gui_status", ct);
            }
            catch (Exception again) when (again is TimeoutException or InvalidOperationException)
            {
                // The game may hang or be gone: the request's own failure comes first.
                throw new CaseFailure($"{peer.Role} did not make the change: {e.Message}; then '{status}' failed: {again.Message}");
            }
            if ((string?)report["error"] is { } error)
                throw new CaseFailure($"{peer.Role} did not make the change: {error}");
            // RimWorld 1.7's engine runs no OnGUI for a window that is not shown. No events prove that only while the
            // request waits to be drawn: one that never started counts none either.
            if ((int?)report["events"] == 0 && (bool?)report["waiting"] == true)
                throw new CaseBlocked($"the {peer.Role} game drew nothing: 0 OnGUI events in {timeoutSeconds} s while "
                    + $"'{action}' waited. RimWorld 1.7 draws no UI for a window that is not shown. Keep both game windows "
                    + "visible, the session unlocked and the display on, and run the suite again");
            throw new CaseFailure($"{peer.Role} did not make the change: {e.Message}; {report.ToJsonString()}");
        }
    }

    /// <summary>
    /// Runs a case's work, then its cleanup, also after the work failed. Unlike in a <c>finally</c>, a cleanup that fails
    /// too does not replace the work's own outcome and evidence; it is only printed.
    /// </summary>
    protected static async Task<T> WithCleanup<T>(Func<Task<T>> work, Func<Task> cleanup)
    {
        T result;
        try
        {
            result = await work();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            try
            {
                await cleanup();
            }
            catch (Exception again) when (again is not OperationCanceledException)
            {
                Console.WriteLine("The cleanup after a failure failed too: " + again.Message);
            }
            throw;
        }
        await cleanup();
        return result;
    }

    protected static int I(JsonObject value, string key) => (int)value[key]!;

    protected static JsonArray Arr(IEnumerable<JsonObject> values) => new(values.Select(v => (JsonNode)v.DeepClone()).ToArray());
}
