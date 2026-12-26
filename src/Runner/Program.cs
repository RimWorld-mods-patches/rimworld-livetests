using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace LiveTests.Runner;

internal static class ExitCodes
{
    public const int Pass = 0, Fail = 1, Setup = 2, Interrupted = 3, Blocked = 4;
}

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var code = await RunAsync(args);
        if (StartedByDoubleClick())
        {
            Console.WriteLine("\nPress Enter to close this window.");
            Console.ReadLine();
        }
        return code;
    }

    // A console program started from Explorer gets its own window, which closes when it exits.
    private static bool StartedByDoubleClick() =>
        OperatingSystem.IsWindows() && !Console.IsInputRedirected && GetConsoleProcessList(new uint[2], 2) == 1;

    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList(uint[] processList, uint count);

    private static async Task<int> RunAsync(string[] args)
    {
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (SetupException e)
        {
            Console.Error.WriteLine(e.Message + "\n\n" + Options.Usage);
            return ExitCodes.Setup;
        }
        if (options.Help)
        {
            Console.WriteLine(Options.Usage);
            return ExitCodes.Pass;
        }

        using var cts = new CancellationTokenSource();
        void OnSignal(PosixSignalContext context)
        {
            // The first signal cancels and lets cleanup run; a second one terminates as usual.
            if (cts.IsCancellationRequested) return;
            context.Cancel = true;
            Console.Error.WriteLine("\nStopping and cleaning up... (press Ctrl+C again to quit at once)");
            cts.Cancel();
        }
        // SIGHUP also covers closing the console window on Windows.
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);
        using var sighup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnSignal);

        var workDir = Path.GetFullPath(options.WorkDir ?? DefaultWorkDir);
        var status = RunStatus.Current;
        var (stdout, stderr) = (Console.Out, Console.Error);
        Dashboard? dashboard = null;
        try
        {
            switch (options.Command)
            {
                case "bundle":
                    await Bundle.WriteAsync(options.Out!, Manifest.Embedded, ReadMods(options.Mods), RequireMod(options.TestMod!, "--test-mod"),
                        Path.Combine(workDir, "cache"), CreateHttp(), cts.Token);
                    return ExitCodes.Pass;
                case "fetch":
                    Console.WriteLine(await FetchAsync(options, workDir, cts.Token));
                    return ExitCodes.Pass;
            }
            using var runLock = AcquireLock(workDir);
            // Every line from here on also goes to the dashboard.
            Console.SetOut(new ConsoleTee(stdout, status, "out"));
            Console.SetError(new ConsoleTee(stderr, status, "err"));
            var journal = new Journal(Path.Combine(workDir, "state", "journal.json"), Console.Out);
            // Undo whatever a crashed or killed run left behind before touching anything.
            journal.Replay();
            if (options.Command == "cleanup")
            {
                var game = GameInstall.Locate(options.Game);
                var stager = new ModStager(game.ModsDir, journal, Console.Out);
                stager.SweepStaleLinks();
                stager.RemoveEmptyParkDir();
                Console.WriteLine("Clean.");
                return ExitCodes.Pass;
            }
            dashboard = StartDashboard(options, Environment.GetEnvironmentVariable(Options.PortVariable),
                Environment.GetEnvironmentVariable(Options.HostVariable), status, Console.Out);
            return await new Run(options, workDir, journal).ExecuteAsync(cts.Token);
        }
        catch (SetupException e)
        {
            Console.Error.WriteLine("Setup error: " + e.Message);
            return status.Abort("SETUP ERROR", e.Message, ExitCodes.Setup);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Console.Error.WriteLine("Interrupted.");
            return status.Abort("INTERRUPTED", "Interrupted.", ExitCodes.Interrupted);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("Unexpected error: " + (options.Verbose ? e.ToString() : e.Message + " (use --verbose for details)"));
            return status.Abort("ERROR", e.Message, ExitCodes.Fail);
        }
        finally
        {
            if (dashboard != null) await dashboard.DisposeAsync();
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
    }

    /// <summary>
    /// The run's dashboard, with its link printed. Null when no port asks for one, or when the chosen address is not on
    /// this computer now, which prints a warning; the run goes on without it.
    /// </summary>
    internal static Dashboard? StartDashboard(Options options, string? portVariable, string? hostVariable, RunStatus status,
        TextWriter output)
    {
        if (options.DashboardPort(portVariable) is not { } port)
            return options.Host == null ? null
                : throw new SetupException($"--dashboard-host needs --port or the {Options.PortVariable} environment variable.");
        var dashboard = Dashboard.TryStart(port, options.DashboardHost(hostVariable), status, output);
        // A link only: the runner opens no browser tab. A person clicks it; an agent decides whether to show it.
        if (dashboard != null) output.WriteLine($"Dashboard: {dashboard.Url}");
        return dashboard;
    }

    /// <summary>The folder of a mod from the manifest: the --mod folder for this repo's own mods, or the pinned download.</summary>
    private static async Task<string> FetchAsync(Options options, string workDir, CancellationToken ct)
    {
        var id = options.PackageId!;
        if (ReadMods(options.Mods).FirstOrDefault(m => m.PackageId == id) is { } given) return given.Path;
        var pin = Manifest.Embedded.Find(id) ?? throw new SetupException($"{id} is not in the manifest.");
        if (pin.Self) throw new SetupException($"{pin.Name} is this repository's own mod; pass its folder with --mod.");
        return (await Downloads.EnsureAsync(pin, Path.Combine(workDir, "cache"), CreateHttp(), ct)).Path;
    }

    internal static List<ModFolder> ReadMods(IEnumerable<string> paths) =>
        paths.Select(path => RequireMod(path, "--mod")).ToList();

    internal static ModFolder RequireMod(string path, string flag) =>
        ModFolder.Read(FsLinks.Normalize(path)) ?? throw new SetupException($"{flag} {path} is not a mod folder (no About/About.xml).");

    internal static HttpClient CreateHttp()
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd(Name + "/" + Version.Split('+')[0]);
        return http;
    }

    // Replaying the journal of a run that is still going would kill its games.
    private static FileStream AcquireLock(string workDir)
    {
        var path = Path.Combine(workDir, "state", "lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new SetupException("Another live-test run is using " + workDir + ". Wait for it or stop it first.");
        }
    }

    // A per-user folder, so a runner started from Downloads does not scatter folders around it. Every runner built on
    // this harness shares it: its lock keeps two runs from changing the same Mods folder at once.
    private static string DefaultWorkDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
        "rimworld-livetests");

    /// <summary>The executable's name, which the repo under test chooses.</summary>
    internal static string Name => typeof(Program).Assembly.GetName().Name!;

    internal static string Version =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
}

internal sealed class Run(Options options, string workDir, Journal journal)
{
    private readonly RunStatus status = RunStatus.Current;

    private static readonly string[] DlcOrder = ["royalty", "ideology", "biotech", "anomaly", "odyssey"];

    /// <summary>What every suite of a run shares: the game, its DLC, and the mods this runner carries or was given.</summary>
    private sealed record Shared(Manifest Manifest, GameInstall Game, IReadOnlyList<ModFolder> Dlc, Bundle? Bundle,
        IReadOnlyList<ModFolder> ExplicitMods, ModFolder TestMod, ModResolver Resolver);

    public async Task<int> ExecuteAsync(CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        var manifest = Manifest.Embedded;
        var game = GameInstall.Locate(options.Game);
        var dlc = options.SelectDlc(game.Dlc)
            .OrderBy(d => Array.IndexOf(DlcOrder, d.PackageId.Split('.').Last()) is var i && i < 0 ? 99 : i).ToList();
        var definitions = options.SelectSuites(Suites.All);
        status.Describe(manifest.Name);
        foreach (var definition in definitions) status.AddSuite(definition.Name, definition.Description);
        var dlcText = dlc.Count == 0 ? "no DLC" : "DLC " + string.Join(", ", dlc.Select(d => d.FolderName));
        Console.WriteLine(definitions.Count == 1
            ? $"{manifest.Name} live tests, suite {definitions[0].Name}: RimWorld {game.Version}, {dlcText}"
            : $"{manifest.Name} live tests, {definitions.Count} suites ({string.Join(", ", definitions.Select(d => d.Name))}): "
                + $"RimWorld {game.Version}, {dlcText}");
        var bundle = Bundle.Extract(workDir);
        var explicitMods = Program.ReadMods(options.Mods);
        var testMod = options.TestMod != null ? Program.RequireMod(options.TestMod, "--test-mod")
            : bundle?.Find(Manifest.TestModId) ?? throw new SetupException("This build has no bundled test mod. Pass --test-mod <folder>.");

        using var http = Program.CreateHttp();
        var resolver = new ModResolver(manifest, explicitMods, bundle, Path.Combine(workDir, "cache"), http, game,
            new SteamWorkshop(game, Path.Combine(workDir, "state", "steam")));
        var shared = new Shared(manifest, game, dlc, bundle, explicitMods, testMod, resolver);

        var runDir = Path.Combine(workDir, "results", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(runDir);
        status.SetResultsDir(runDir);
        Console.WriteLine($"Results and game logs go to {runDir}");

        return definitions.Count == 1
            ? await RunOneAsync(shared, definitions[0], runDir, ct)
            : await RunSeveralAsync(shared, definitions, runDir, started, ct);
    }

    /// <summary>One suite, its report in the run's folder.</summary>
    private async Task<int> RunOneAsync(Shared shared, SuiteDefinition definition, string runDir, CancellationToken ct)
    {
        var (report, zip, _) = await RunSuiteAsync(shared, definition, runDir, ct);
        status.SuiteFinished(definition.Name, report.Status, report.Error ?? report.Blocked);
        Console.WriteLine();
        Console.WriteLine($"Result: {report.Status} ({report.Summary()}{(report.Summary() == "" ? "" : ", ")}{ConsoleText.Duration(report.Seconds)})");
        if (report.Error != null) Console.WriteLine(report.Error);
        if (report.Blocked != null) Console.WriteLine(report.Blocked);
        var issueUrl = Conclude(report.LogErrors, runDir, zip, report.IssueUrl());
        var code = report.Status switch
        {
            "PASS" => ExitCodes.Pass,
            "INTERRUPTED" => ExitCodes.Interrupted,
            "BLOCKED" => ExitCodes.Blocked,
            _ => ExitCodes.Fail,
        };
        status.Finish(report, zip, issueUrl, code);
        return code;
    }

    /// <summary>
    /// Suites one after another, each in a folder of its own with its own games. A suite that fails or cannot be set
    /// up, such as for a missing mod, does not stop the next; an interruption stops the run.
    /// </summary>
    private async Task<int> RunSeveralAsync(Shared shared, IReadOnlyList<SuiteDefinition> definitions, string runDir,
        Stopwatch started, CancellationToken ct)
    {
        var outcomes = new List<SuiteOutcome>();
        for (var i = 0; i < definitions.Count; i++)
        {
            var definition = definitions[i];
            SuiteOutcome outcome;
            if (ct.IsCancellationRequested)
                outcome = new SuiteOutcome(definition.Name, "NOT RUN", "The run was interrupted before this suite.", null, 0);
            else
            {
                Console.WriteLine();
                Console.WriteLine($"Suite {i + 1} of {definitions.Count}: {definition.Name}"
                    + (definition.Description == "" ? "" : $" ({definition.Description})"));
                var watch = Stopwatch.StartNew();
                try
                {
                    var run = await RunSuiteAsync(shared, definition, Path.Combine(runDir, definition.Name), ct);
                    var report = run.Report;
                    outcome = new SuiteOutcome(definition.Name, report.Status, report.Error ?? report.Blocked, run, report.Seconds);
                    Console.WriteLine($"{definition.Name}: {report.Status} ({report.Summary()}{(report.Summary() == "" ? "" : ", ")}"
                        + $"{ConsoleText.Duration(report.Seconds)})" + (outcome.Message == null ? "" : $": {outcome.Message}"));
                }
                catch (SetupException e)
                {
                    Console.Error.WriteLine($"{definition.Name}: setup error: {e.Message}");
                    outcome = new SuiteOutcome(definition.Name, "SETUP ERROR", e.Message, null, watch.Elapsed.TotalSeconds);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    Console.Error.WriteLine($"{definition.Name}: interrupted.");
                    outcome = new SuiteOutcome(definition.Name, "INTERRUPTED", "Interrupted.", null, watch.Elapsed.TotalSeconds);
                }
                catch (Exception e)
                {
                    // Such as a damaged download, a download that timed out or a file the Mods folder could not take back:
                    // the next suite still runs. The user's own interruption is caught above.
                    Console.Error.WriteLine($"{definition.Name}: unexpected error: "
                        + (options.Verbose ? e.ToString() : e.Message + " (use --verbose for details)"));
                    outcome = new SuiteOutcome(definition.Name, "ERROR", e.Message, null, watch.Elapsed.TotalSeconds);
                }
            }
            outcomes.Add(outcome);
            status.SuiteFinished(definition.Name, outcome.Status, outcome.Message);
        }

        var suites = new SuitesReport
        {
            Name = shared.Manifest.Name, Issues = shared.Manifest.Issues, RunDir = runDir, Suites = outcomes,
            Seconds = started.Elapsed.TotalSeconds,
        };
        var zip = suites.Write();
        Console.WriteLine();
        var width = outcomes.Max(o => o.Suite.Length);
        foreach (var o in outcomes)
            Console.WriteLine($"  {o.Suite.PadRight(width)}  {o.Status}"
                + (o.Run != null ? $" ({o.Run.Report.Summary()}{(o.Run.Report.Summary() == "" ? "" : ", ")}{ConsoleText.Duration(o.Seconds)})"
                    : o.Message != null ? $": {o.Message}" : ""));
        Console.WriteLine($"Result: {suites.Status} ({suites.Summary()} of {outcomes.Count} suites, {ConsoleText.Duration(suites.Seconds)})");
        var issueUrl = Conclude(suites.LogErrors, runDir, zip, suites.IssueUrl());
        status.Finish(suites, zip, issueUrl);
        return suites.ExitCode;
    }

    /// <summary>Prints the log errors, where the results are and how to send them, and opens them for a person.</summary>
    private string? Conclude(IReadOnlyList<LogError> logErrors, string runDir, string zip, string? issueUrl)
    {
        foreach (var error in logErrors.Where(e => !e.Excused).Take(5))
            Console.WriteLine($"Log error [{error.Peer}]: {error.Line}");
        Console.WriteLine($"Results: {runDir}");
        if (issueUrl != null)
        {
            Console.WriteLine($"Send this run: open the link below, then drag {zip} into the issue.");
            Console.WriteLine(issueUrl);
        }
        // The results folder, only for a person at a console: a run whose output a script or agent captures opens
        // nothing, since the window it opens may belong to a sandbox that cannot see the folder ("Location is not
        // available"). Links, the issue's among them, are printed and never opened in a browser.
        if (!options.NoOpen && !Console.IsOutputRedirected) OpenFolder(runDir);
        return issueUrl;
    }

    /// <summary>
    /// One suite from its mods to its report: stages the mods, starts its games, runs its cases, stops the games and
    /// puts the Mods folder back, then writes the report into <paramref name="suiteDir"/>.
    /// </summary>
    private async Task<SuiteRun> RunSuiteAsync(Shared shared, SuiteDefinition suiteDefinition, string suiteDir, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        var (manifest, game, dlc, bundle, explicitMods, testMod, resolver) = shared;
        status.SetPhase("setup");
        status.ResetGames();
        suiteDefinition.Preflight();
        if (options.ClientConfigs.Count > 0 && suiteDefinition.Peers.All(p => p.Role != "client"))
            throw new SetupException($"--client-config sets the client game's settings, and {suiteDefinition.Name} starts no client");
        Console.WriteLine("Finding the mods the suite needs...");
        var suiteMods = await resolver.ResolveAsync(suiteDefinition.Mods, ct);
        var extraMods = explicitMods.Where(m => suiteMods.All(r => r.PackageId != m.PackageId)
            && m.PackageId is not (Manifest.RimApiId or Manifest.HarmonyId)).ToList();
        var rimApi = await resolver.ResolveAsync(new ModRequirement(Manifest.RimApiId, "RIMAPI", "pinned"), ct);
        var stager = new ModStager(game.ModsDir, journal, Console.Out);
        stager.SweepStaleLinks();
        // A local Harmony is used as it is: other mods in the tester's game rely on it.
        var harmonyFolder = explicitMods.Any(m => m.PackageId == Manifest.HarmonyId) ? null : stager.FindInstalled(Manifest.HarmonyId);
        var harmony = harmonyFolder == null
            ? await resolver.ResolveAsync(new ModRequirement(Manifest.HarmonyId, "Harmony", "pinned"), ct)
            : null;

        Directory.CreateDirectory(suiteDir);
        var evidence = new JsonArray();
        var peers = suiteDefinition.Peers.Select(spec => new Peer(spec.Role, suiteDir, journal, evidence)).ToList();
        foreach (var peer in peers) status.SetGame(peer.Role, "not started");
        // The .NET builds of 1.7 also write the player's own Player.log, whatever -logFile says.
        for (var i = 0; i < game.PlayerLogs.Count; i++)
            journal.BackUp(game.PlayerLogs[i], Path.Combine(workDir, "state", "backup"), $"{i}-{Path.GetFileName(game.PlayerLogs[i])}");
        Report? report = null;
        try
        {
            Console.WriteLine($"Linking the mods into {game.ModsDir}...");
            harmonyFolder ??= stager.Stage(harmony!, "harmony");
            var mods = suiteMods.Concat(extraMods).ToList();
            var folders = new Dictionary<string, (string Loaded, string Source)>();
            foreach (var mod in mods) folders[mod.PackageId] = (stager.Stage(mod, "mod-" + mod.PackageId), mod.Path);
            var rimApiFolder = stager.Stage(rimApi, "rimapi");
            stager.Stage(testMod, "testmod");

            string[] active =
            [
                Manifest.HarmonyId, "ludeon.rimworld", .. dlc.Select(d => d.PackageId),
                .. mods.Select(m => m.PackageId), rimApi.PackageId, testMod.PackageId
            ];
            for (var i = 0; i < peers.Count; i++)
            {
                peers[i].ModFolders = folders;
                peers[i].WriteProfile(game, active, rimApiFolder, windowX: 30 + i * 1050,
                    ModConfigs.Files(PeerConfigs(suiteDefinition.Peers[i]), folders));
            }

            string Describe(IEnumerable<ModFolder> list) =>
                list.Any() ? string.Join(", ", list.Select(m => $"{m.Name} {m.Version}".Trim())) : "none";
            // Where each mod came from, so a run against a floating pin can be repeated with the same build.
            string Source(ModFolder m) =>
                explicitMods.Any(e => FsLinks.SamePath(e.Path, m.Path)) ? "--mod folder"
                : resolver.Downloaded(m) ? "downloaded from the Steam Workshop"
                : Downloads.Describe(m) ?? (bundle != null && m.Path.StartsWith(bundle.Dir) ? "bundled" : "installed");
            var loaded = mods.Concat([rimApi]).Concat(harmony == null ? [] : [harmony]);
            report = new Report
            {
                Name = manifest.Name,
                Issues = manifest.Issues,
                RunDir = suiteDir,
                Cases = [],
                Evidence = evidence,
                Environment = new JsonObject
                {
                    ["tested"] = Describe(mods.Where(m => manifest.Find(m.PackageId) is { Self: true })),
                    ["suite"] = suiteDefinition.Name,
                    ["os"] = $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}",
                    ["game"] = game.Version,
                    ["dlc"] = dlc.Count == 0 ? "none" : string.Join(", ", dlc.Select(d => d.FolderName)),
                    ["mods"] = Describe(mods.Where(m => manifest.Find(m.PackageId) is not { Self: true })),
                    ["harmony"] = ModFolder.Read(Path.Combine(game.ModsDir, harmonyFolder))?.Version ?? harmonyFolder,
                    ["rimapi"] = rimApi.Version,
                    ["sources"] = string.Join("; ", loaded.Select(m => $"{m.PackageId}: {Source(m)}")),
                    ["runner"] = Program.Version,
                    // The test mod's LongEventDisplayPatch; players' games still wait for the loading window.
                    ["long_events"] = "run without waiting for the loading window",
                },
            };
            foreach (var (key, value) in suiteDefinition.Environment) report.Environment[key] = value;
            status.SetEnvironment(report.Environment);

            status.SetPhase("games");
            var first = Enumerable.Range(0, peers.Count).Where(i => !suiteDefinition.Peers[i].StartedLater).ToList();
            Console.WriteLine($"Starting {first.Count} RimWorld {game.Version} game{(first.Count == 1 ? "" : "s")} (muted, about 1-3 minutes)...");
            foreach (var i in Enumerable.Range(0, peers.Count).Except(first))
                peers[i].Prepare(game, suiteDir, suiteDefinition.Peers[i].Username);
            foreach (var i in first)
                peers[i].Launch(game, suiteDir, suiteDefinition.Peers[i].Username, suiteDefinition.GameArguments(suiteDefinition.Peers[i]));
            foreach (var i in first)
                await peers[i].WaitReadyAsync(playing: suiteDefinition.Peers[i].StartInGame, TimeSpan.FromMinutes(6), ct);
            foreach (var i in first) peers[i].RequireTestMod();
            // A game plays before its first map is done: the first case waits for the starting map's report and the end of
            // the loading after it. The test mod reports the map only for a -quicktest start, as every game that starts
            // in a colony is today.
            for (var i = 0; i < peers.Count; i++)
                if (suiteDefinition.Peers[i].StartInGame
                    && suiteDefinition.StartingGame.Refusal(await peers[i].StartingGameAsync(TimeSpan.FromMinutes(3), ct)) is { } refusal)
                    throw new SetupException($"{refusal} in the {peers[i].Role} game. See {peers[i].LogPath}");

            var suite = suiteDefinition.Create(peers, ct);
            report.Cases.AddRange(suite.Cases);
            status.SetCases(suiteDefinition.Name, report.Cases);
            status.SetPhase("cases");
            Console.WriteLine($"Running {suite.Cases.Count} cases:");
            try
            {
                await suite.RunAsync();
            }
            catch (CaseFailure e)
            {
                report.Error = e.Message;
            }
            catch (CaseBlocked e)
            {
                report.Blocked = e.Message;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                report.Interrupted = true;
            }
        }
        finally
        {
            status.SetPhase("teardown");
            if (options.KeepOpen && !ct.IsCancellationRequested)
                Console.WriteLine($"Games left running. Close them and run `{Program.Name} cleanup` when done.");
            else
            {
                Console.WriteLine("Stopping the games and putting your Mods folder back...");
                // A game that joined later stops first, before it can log that the host left; the others in order, as ever.
                var order = Enumerable.Range(0, peers.Count).OrderByDescending(i => suiteDefinition.Peers[i].StartedLater);
                StopGames([.. order.Select(i => peers[i])], journal, TimeSpan.FromSeconds(ct.IsCancellationRequested ? 2 : 10));
                stager.RemoveEmptyParkDir();
            }
            foreach (var peer in peers) peer.Dispose();
        }

        report.Seconds = started.Elapsed.TotalSeconds;
        Console.WriteLine("Checking the game logs for errors...");
        report.CollectLogErrors(peers, KnownIssue.LoadEmbedded(), suiteDefinition.ErrorMarkers);
        return new SuiteRun(report, report.Write(peers), peers);
    }

    /// <summary>
    /// Stops a suite's games for good, undoes what the journal holds, and deletes the games' texture caches. A game that
    /// restarts during the suite goes through <see cref="Peer.Stop"/> alone and finds its cache again.
    /// </summary>
    internal static void StopGames(IReadOnlyList<Peer> peers, Journal journal, TimeSpan grace)
    {
        foreach (var peer in peers) peer.Stop(grace);
        journal.Replay();
        foreach (var peer in peers) TextureCache.Delete(peer.Profile, Console.Out);
    }

    /// <summary>The settings a game starts with: its suite's, then the files of --client-config for the client.</summary>
    private Dictionary<string, string> PeerConfigs(PeerSpec spec)
    {
        var configs = new Dictionary<string, string>(spec.Configs);
        if (spec.Role != "client") return configs;
        foreach (var (mod, file) in options.ClientConfigs)
        {
            foreach (var key in configs.Keys.Where(k => k.Split(':')[0].Equals(mod.Split(':')[0], StringComparison.OrdinalIgnoreCase)).ToList())
                configs.Remove(key);
            configs[mod] = File.ReadAllText(file);
        }
        return configs;
    }

    /// <summary>Shows a folder in the desktop's file manager.</summary>
    private static void OpenFolder(string target)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
            else
                Process.Start(new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open", [target]))?.Dispose();
        }
        catch (Exception)
        {
            // Only a convenience.
        }
    }
}
