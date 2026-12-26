using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace LiveTests.Runner;

/// <summary>One RimWorld process with its own profile, log and RIMAPI port.</summary>
internal sealed partial class Peer : IDisposable
{
    public const string Category = "Live tests";
    public const string Assembly = "LiveTests";

    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false });
    private readonly Journal journal;
    private readonly JsonArray evidence;
    private Process? process;
    private JournalEntry? processEntry;
    private readonly Stopwatch sinceLaunch = new();

    /// <summary>How often a game that is still loading is reported.</summary>
    private static readonly TimeSpan StillLoading = TimeSpan.FromSeconds(30);

    public string Role { get; }
    public string LogPath { get; }
    public string RequestPath => Path.Combine(Profile, "request.json");
    public string Profile { get; }
    public int ApiPort { get; }
    private string BaseUrl => $"http://localhost:{ApiPort}";

    public Peer(string role, string runDir, Journal journal, JsonArray evidence)
    {
        Role = role;
        this.journal = journal;
        this.evidence = evidence;
        Profile = Path.Combine(runDir, "profiles", role);
        LogPath = Path.Combine(runDir, role + ".log");
        ApiPort = FreeTcpPort();
    }

    /// <param name="modConfigs">Mod settings files to start with, by file name under Config.</param>
    public void WriteProfile(GameInstall game, IEnumerable<string> activeMods, string rimApiFolder, int windowX,
        IReadOnlyDictionary<string, string>? modConfigs = null)
    {
        var config = Path.Combine(Profile, "Config");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(Path.Combine(Profile, "Saves"));
        new XDocument(new XElement("PrefsData",
            Fields(("volumeMaster", 0), ("volumeMusic", 0), ("volumeGame", 0), ("volumeAmbient", 0), ("volumeUI", 0),
                ("screenWidth", 1024), ("screenHeight", 768), ("windowPositionX", windowX), ("windowPositionY", 50),
                ("fullscreen", "False"), ("uiScale", 1), ("runInBackground", "True"), ("devMode", "True"),
                ("pauseOnError", "False"), ("openLogOnWarnings", "False"), ("resetModsConfigOnCrash", "False"))))
            .Save(Path.Combine(config, "Prefs.xml"));
        new XDocument(new XElement("ModsConfigData",
            new XElement("version", game.Version),
            new XElement("activeMods", activeMods.Select(id => new XElement("li", id))),
            // Known expansions suppress the new-expansion dialog on first start.
            new XElement("knownExpansions", game.Dlc.Select(d => new XElement("li", d.PackageId)))))
            .Save(Path.Combine(config, "ModsConfig.xml"));
        new XDocument(new XElement("SettingsBlock", new XElement("ModSettings", new XAttribute("Class", "RIMAPI.RIMAPI_Settings"),
            Fields(("serverIP", "localhost"), ("serverPort", ApiPort), ("enableLogging", "true"), ("loggingLevel", 1),
                ("enableCaching", "false"), ("cacheLogStatistics", "false")))))
            .Save(Path.Combine(config, $"Mod_{rimApiFolder}_RIMAPI_Mod.xml"));
        foreach (var (file, contents) in modConfigs ?? new Dictionary<string, string>())
            File.WriteAllText(Path.Combine(config, file), contents);
    }

    /// <summary>
    /// Where the run loads each mod from, by lower-case package ID: the folder name under Mods and the mod's source
    /// folder. Set when the mods are staged, and needed to name a mod's settings file.
    /// </summary>
    public IReadOnlyDictionary<string, (string Loaded, string Source)> ModFolders { get; set; } =
        new Dictionary<string, (string Loaded, string Source)>();

    /// <summary>
    /// Writes mod settings files into this game's Config folder, keyed as <see cref="PeerSpec.Configs"/> keys them; a
    /// game that is running reads them when it next starts. Returns the files written.
    /// </summary>
    public IReadOnlyList<string> WriteModConfigs(IReadOnlyDictionary<string, string> settings)
    {
        var files = ModConfigs.Files(settings, ModFolders);
        foreach (var (file, contents) in files)
            File.WriteAllText(Path.Combine(Profile, "Config", file), contents);
        return files.Keys.ToList();
    }

    private static IEnumerable<XElement> Fields(params (string Name, object Value)[] fields) =>
        fields.Select(f => new XElement(f.Name, f.Value));

    private (GameInstall Game, string RunDir, string Username, string[] GameArgs)? launched;

    /// <summary>
    /// Says how a game that a case starts later (<see cref="PeerSpec.StartedLater"/>) will be started, for
    /// <see cref="LaunchLater"/>.
    /// </summary>
    public void Prepare(GameInstall game, string runDir, string username) => launched = (game, runDir, username, []);

    /// <summary>Starts a game that was only prepared, with these arguments after the runner's own.</summary>
    public void LaunchLater(string[] gameArgs, IReadOnlyDictionary<string, string> environment)
    {
        var (game, runDir, username, _) = launched ?? throw new InvalidOperationException($"The {Role} game was not prepared");
        Launch(game, runDir, username, gameArgs, environment, append: false);
    }

    /// <param name="gameArgs">Arguments after the runner's own, such as -quicktest to start in a colony.</param>
    public void Launch(GameInstall game, string runDir, string username, string[] gameArgs) =>
        Launch(game, runDir, username, gameArgs, new Dictionary<string, string>(), append: false);

    /// <summary>
    /// Stops the game and starts it again as it was first started, with <paramref name="environment"/> added, such as
    /// what a mod hands the game it restarts itself. The log goes on after what the first game wrote.
    /// </summary>
    public async Task RestartAsync(IReadOnlyDictionary<string, string> environment, CancellationToken ct)
    {
        var (game, runDir, username, gameArgs) = launched ?? throw new InvalidOperationException($"The {Role} game was never started");
        Console.WriteLine($"{Role}: restarting...");
        Stop(TimeSpan.FromSeconds(10));
        Launch(game, runDir, username, gameArgs, environment, append: true);
        await WaitReadyAsync(gameArgs.Contains("-quicktest"), TimeSpan.FromMinutes(6), ct);
    }

    private void Launch(GameInstall game, string runDir, string username, string[] gameArgs,
        IReadOnlyDictionary<string, string> environment, bool append)
    {
        launched = (game, runDir, username, gameArgs);
        // Current 1.7 builds ignore -logFile and log to stdout, so stdout becomes the log; older builds write here.
        // -NoFileLog keeps the .NET builds from also rotating and writing the player's own Logs/Player.log.
        string[] args =
        [
            "-savedatafolder=" + Profile, "-logFile", Path.ChangeExtension(LogPath, ".engine.log"), "-NoFileLog",
            "-username=" + username,
            .. gameArgs
        ];
        File.WriteAllText(Path.Combine(runDir, "steam_appid.txt"), GameInstall.SteamAppId);
        ProcessStartInfo info;
        if (OperatingSystem.IsWindows())
        {
            info = new ProcessStartInfo(game.Executable)
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            logWriter = new StreamWriter(new FileStream(LogPath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
                new UTF8Encoding(false)) { AutoFlush = true };
        }
        else
        {
            // The shell points stdout at the log and execs the game under the same PID, so the log keeps
            // filling after the runner exits (--keep-open) or dies; a pipe would close with the runner.
            info = new ProcessStartInfo("/bin/sh");
            var redirect = append ? ">>" : ">";
            foreach (var arg in new[] { "-c", $"exec \"$0\" \"$@\" {redirect}\"$LIVETEST_LOG\" 2>&1", game.Executable }.Concat(args))
                info.ArgumentList.Add(arg);
            info.Environment["LIVETEST_LOG"] = LogPath;
        }
        info.WorkingDirectory = runDir;
        info.UseShellExecute = false;
        info.Environment["SteamAppId"] = GameInstall.SteamAppId;
        info.Environment["LIVETEST_REQUEST"] = RequestPath;
        info.Environment["LIVETEST_ROLE"] = Role;
        foreach (var (name, value) in environment) info.Environment[name] = value;
        process = new Process { StartInfo = info };
        if (logWriter != null)
        {
            process.OutputDataReceived += (_, e) => WriteLogLine(e.Data);
            process.ErrorDataReceived += (_, e) => WriteLogLine(e.Data);
        }
        if (!process.Start()) throw new SetupException("Could not start " + game.Executable);
        sinceLaunch.Restart();
        RunStatus.Current.SetGame(Role, "loading");
        if (logWriter != null)
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        processEntry = new JournalEntry(EntryKind.Process, game.Executable, Target: Profile, Pid: process.Id,
            StartTicks: Processes.StartTicks(process));
        journal.Add(processEntry);
    }

    private StreamWriter? logWriter;
    private readonly object logLock = new();

    private void WriteLogLine(string? line)
    {
        if (line == null) return;
        lock (logLock) logWriter?.WriteLine(line);
    }

    /// <summary>
    /// Asks the game to quit, then kills it after a grace period. On Windows a game without a window cannot be asked, so
    /// it is killed at once. Its profile stays as it is, for a restart.
    /// </summary>
    public void Stop(TimeSpan grace)
    {
        if (process == null) return;
        if (!process.HasExited)
        {
            if (OperatingSystem.IsWindows())
            {
                if (!process.CloseMainWindow()) grace = TimeSpan.Zero;
            }
            else _ = Kill(process.Id, 15 /* SIGTERM */);
            if (!process.WaitForExit(grace))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(10_000);
            }
        }
        // The parameterless wait also drains the redirected output into the log.
        process.WaitForExit();
        journal.Remove(processEntry!);
        process.Dispose();
        process = null;
        RunStatus.Current.SetGame(Role, "stopped");
        lock (logLock)
        {
            logWriter?.Dispose();
            logWriter = null;
        }
    }

    public void Dispose()
    {
        process?.Dispose();
        lock (logLock) logWriter?.Dispose();
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);

    public bool HasExited => process?.HasExited ?? true;

    public async Task WaitReadyAsync(bool playing, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        var answered = false;
        var reported = DateTime.UtcNow;
        while (true)
        {
            if (HasExited)
            {
                RunStatus.Current.SetGame(Role, "exited");
                throw new SetupException($"The {Role} game exited while loading. See {LogPath}");
            }
            try
            {
                using var request = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, request.Token);
                var value = JsonNode.Parse(await Http.GetStringAsync(BaseUrl + "/api/v1/game/state", linked.Token));
                if ((bool?)value?["success"] == true)
                {
                    if (!playing || (string?)value["data"]?["program_state"] == "Playing")
                    {
                        var seconds = sinceLaunch.Elapsed.TotalSeconds;
                        RunStatus.Current.SetGame(Role, "ready", seconds);
                        Console.WriteLine($"{Role}: ready after {ConsoleText.Duration(seconds)}");
                        return;
                    }
                    if (!answered)
                    {
                        (answered, reported) = (true, DateTime.UtcNow);
                        RunStatus.Current.SetGame(Role, "loading the colony");
                        Console.WriteLine($"{Role}: RIMAPI answers after {ConsoleText.Duration(sinceLaunch.Elapsed.TotalSeconds)}; loading the colony...");
                    }
                }
            }
            catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException
                                          || (e is OperationCanceledException && !ct.IsCancellationRequested))
            {
            }
            if (DateTime.UtcNow >= deadline)
                throw new SetupException(playing
                    ? $"The {Role} game did not reach a playing colony in {timeout.TotalMinutes:0} minutes. See {LogPath}"
                    : $"RIMAPI on the {Role} game did not answer in {timeout.TotalMinutes:0} minutes. See {LogPath}");
            if (DateTime.UtcNow - reported >= StillLoading)
            {
                reported = DateTime.UtcNow;
                Console.WriteLine($"{Role}: still loading after {ConsoleText.Duration(sinceLaunch.Elapsed.TotalSeconds)}"
                    + (answered ? ", in the colony" : ", RIMAPI not answering yet") + "...");
            }
            await Task.Delay(1000, ct);
        }
    }

    /// <summary>Fails when the started game did not load the test mod.</summary>
    public void RequireTestMod()
    {
        if (!LogContains("[LIVE] registered"))
            throw new SetupException($"The test mod did not load in the {Role} game. See {LogPath}");
    }

    /// <summary>Invokes one exactly named test action. A POST is never retried: its outcome may be uncertain.</summary>
    public async Task InvokeAsync(string name, CancellationToken ct)
    {
        var fullName = "Live: " + name;
        var listUrl = BaseUrl + "/api/v1/dev/debug-actions?filter=" + Uri.EscapeDataString(fullName);
        JsonNode? discovered;
        try
        {
            using var response = await Http.GetAsync(listUrl, ct);
            discovered = ParseAnswer(response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            if ((bool?)discovered?["success"] != true)
                throw new InvalidOperationException(
                    $"Discovering '{fullName}' on {Role} failed: {ApiError(response.StatusCode, discovered)}");
        }
        catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException($"Discovering '{fullName}' on {Role} failed: {e.Message}");
        }
        // The HTTP client's own timeout, not a cancelled run: a hung game fails the case, and the run writes its report.
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The {Role} game did not answer '{fullName}'");
        }
        var matches = discovered?["data"]?["actions"]?.AsArray()
            .Where(a => (string?)a?["name"] == fullName && (string?)a?["category"] == Category && (string?)a?["assembly"] == Assembly)
            .ToList() ?? [];
        if (matches.Count != 1)
            throw new InvalidOperationException($"Expected one '{fullName}' action on {Role}, found {matches.Count}");
        var action = matches[0]!;
        if ((bool?)action["is_runnable"] != true || string.IsNullOrEmpty((string?)action["id"]))
            throw new InvalidOperationException($"'{fullName}' is not runnable on {Role}");

        var runUrl = BaseUrl + "/api/v1/dev/debug-actions/run?id=" + Uri.EscapeDataString((string)action["id"]!);
        try
        {
            using var content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(runUrl, content, ct);
            // RIMAPI answers a refused or failed action with an error status and its reason in the body.
            var result = ParseAnswer(response.StatusCode, await response.Content.ReadAsStringAsync(ct));
            evidence.Add((JsonNode)new JsonObject { ["peer"] = Role, ["action"] = name, ["result"] = result?.DeepClone() });
            if ((bool?)result?["success"] != true)
                throw new InvalidOperationException($"'{fullName}' failed on {Role}: {ApiError(response.StatusCode, result)}");
        }
        catch (Exception e) when (e is HttpRequestException or System.Text.Json.JsonException)
        {
            throw new InvalidOperationException($"'{fullName}' on {Role}: outcome uncertain, not retried: {e.Message}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The {Role} game did not answer '{fullName}': outcome uncertain, not retried");
        }
    }

    /// <summary>RIMAPI's JSON answer; an answer that is not JSON, such as a proxy's page or an empty body, keeps its status.</summary>
    internal static JsonNode? ParseAnswer(HttpStatusCode status, string body)
    {
        try
        {
            return JsonNode.Parse(body);
        }
        catch (System.Text.Json.JsonException e)
        {
            throw new System.Text.Json.JsonException($"HTTP {(int)status}, answer not JSON: {e.Message}", e);
        }
    }

    /// <summary>
    /// RIMAPI's reason for a failed request: the HTTP status, the error code and the messages, such as
    /// "HTTP 400 validation_error: Request validation failed: id is required".
    /// </summary>
    internal static string ApiError(HttpStatusCode status, JsonNode? body)
    {
        var errors = body?["errors"] is JsonArray list
            ? string.Join("; ", list.Select(e => e?.ToString()).Where(e => !string.IsNullOrEmpty(e)))
            : "";
        var code = body?["error_code"] is JsonValue value && value.TryGetValue<string>(out var text) ? " " + text : "";
        return $"HTTP {(int)status}{code}: {(errors.Length > 0 ? errors : body?.ToJsonString() ?? "no answer")}";
    }

    /// <summary>
    /// Invokes an action and waits for the first new [LIVE] event with the given phase, whoever caused it: for an event of
    /// this game alone, or one that no request asks for, such as at the main menu. An action that sends a synchronized
    /// command needs <see cref="RequestAsync"/>, as the other player's command writes the same event in this game.
    /// </summary>
    public Task<JsonObject> EventAsync(string action, string phase, CancellationToken ct, int timeoutSeconds = 15) =>
        EventAsync(action, phase, null, ct, timeoutSeconds);

    private async Task<JsonObject> EventAsync(string action, string phase, string? requestId, CancellationToken ct, int timeoutSeconds)
    {
        var tail = new LogTail(LogPath);
        await InvokeAsync(action, ct);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(timeoutSeconds);
        var others = new List<string>();
        while (true)
        {
            foreach (var line in tail.ReadNewLines())
            {
                var value = ParseEvent(line);
                if (value == null || (string?)value["phase"] != phase) continue;
                if (requestId != null && (string?)value["request"] != requestId)
                {
                    others.Add((string?)value["request"] ?? "no request");
                    continue;
                }
                evidence.Add((JsonNode)new JsonObject { ["peer"] = Role, ["event"] = value.DeepClone() });
                return value["data"]!.AsObject();
            }
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException(requestId == null ? $"No fresh {phase} event from {Role}"
                    : $"No {phase} event from {Role} for request {requestId} ('Live: {action}') in {timeoutSeconds} s"
                        + (others.Count == 0 ? "" : $"; it wrote {phase} for: {string.Join(", ", others)}"));
            await Task.Delay(100, ct);
        }
    }

    public Task<JsonObject> SnapshotAsync(CancellationToken ct) => EventAsync("snapshot", "snapshot", ct);

    /// <summary>
    /// Waits until a game that starts in a colony has made its starting map and reports it (the snapshot's
    /// <c>world</c>) and no long event runs or waits (<c>loading</c>), and returns that snapshot. The game plays a moment
    /// before its first map is done, and reports the map from inside the long event that makes it, before the events
    /// queued behind it: Multiplayer collects the defs a joining client is checked against in one of those, so a game
    /// hosted earlier turns its clients away.
    /// </summary>
    public async Task<JsonObject> StartingGameAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var snapshot = await SnapshotAsync(ct);
            if (snapshot["world"] != null && snapshot["loading"]?.GetValue<bool>() != true) return snapshot;
            if (DateTime.UtcNow >= deadline)
                throw new SetupException($"The {Role} game did not finish loading its starting map in {timeout.TotalSeconds:0} s. See {LogPath}");
            await Task.Delay(1000, ct);
        }
    }

    private int requests;

    /// <summary>
    /// Invokes an action with its request, and waits for the event of this request: the test mod writes the request's ID,
    /// such as "client-12", on every event the request causes. Another event with the same phase is left alone, such as
    /// the one that the other player's command writes in this game.
    /// </summary>
    public Task<JsonObject> RequestAsync(string action, string phase, JsonObject request, CancellationToken ct, int timeoutSeconds = 15)
    {
        var id = $"{Role}-{++requests}";
        File.WriteAllText(RequestPath, new JsonObject { ["id"] = id, ["request"] = request.DeepClone() }.ToJsonString());
        return EventAsync(action, phase, id, ct, timeoutSeconds);
    }

    private const string EventMarker = "[LIVE] ";

    /// <summary>The event a log line carries, or null for any other line.</summary>
    internal static JsonNode? ParseEvent(string line)
    {
        var index = line.IndexOf(EventMarker, StringComparison.Ordinal);
        // Events are JSON; the test mod's own messages, such as a failed gui request's error, are not.
        if (index < 0 || !line.AsSpan(index + EventMarker.Length).TrimStart().StartsWith("{")) return null;
        return JsonNode.Parse(line[(index + EventMarker.Length)..]);
    }

    public bool LogContains(string text)
    {
        if (!File.Exists(LogPath)) return false;
        // Shared read: the log is still open for writing.
        using var stream = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd().Contains(text);
    }

    private static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static void RequireFreeUdpPort(int port)
    {
        try
        {
            using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
        }
        catch (SocketException)
        {
            throw new SetupException($"UDP port {port} is in use. Close the game or server that uses it and retry.");
        }
    }

    [GeneratedRegex(@"\x1b\[[0-9;]*m")]
    public static partial Regex Ansi();
}

/// <summary>Reads only lines appended after construction; a replaced or truncated log is an error.</summary>
internal sealed class LogTail
{
    private readonly string path;
    private long offset;
    private readonly long length;
    private byte[] pending = [];

    public LogTail(string path)
    {
        this.path = path;
        offset = length = File.Exists(path) ? new FileInfo(path).Length : 0;
    }

    public List<string> ReadNewLines()
    {
        if (!File.Exists(path)) return [];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length < Math.Max(offset, length))
            throw new InvalidOperationException("Log replaced or truncated: " + path);
        stream.Seek(offset, SeekOrigin.Begin);
        var chunk = new byte[stream.Length - offset];
        stream.ReadExactly(chunk);
        offset += chunk.Length;
        // Split on bytes, so a multi-byte character cut by the writer is completed by the next read.
        var data = pending.Concat(chunk).ToArray();
        var end = Array.LastIndexOf(data, (byte)'\n');
        pending = data[(end + 1)..];
        if (end < 0) return [];
        return Encoding.UTF8.GetString(data, 0, end).Split('\n')
            .Select(l => Peer.Ansi().Replace(l.TrimEnd('\r'), "")).ToList();
    }
}
