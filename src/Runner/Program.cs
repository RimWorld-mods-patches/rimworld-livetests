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
            using var _ = AcquireLock(workDir);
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
            if (options.Port is { } port)
            {
                dashboard = Dashboard.Start(port, status);
                Console.WriteLine($"Dashboard: {dashboard.Url}");
                if (!options.NoOpen && !Console.IsOutputRedirected) Run.Open(dashboard.Url);
            }
            return await new Run(options, workDir, journal, status).ExecuteAsync(cts.Token);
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

internal sealed class Run(Options options, string workDir, Journal journal, RunStatus status)
{
    private static readonly string[] DlcOrder = ["royalty", "ideology", "biotech", "anomaly", "odyssey"];

    public async Task<int> ExecuteAsync(CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        var manifest = Manifest.Embedded;
        var game = GameInstall.Locate(options.Game);
        var dlc = options.SelectDlc(game.Dlc)
            .OrderBy(d => Array.IndexOf(DlcOrder, d.PackageId.Split('.').Last()) is var i && i < 0 ? 99 : i).ToList();
        var suiteDefinition = options.Suite == null ? Suites.Default : Suites.Get(options.Suite);
        status.Describe(manifest.Name);
        status.AddSuite(suiteDefinition.Name, suiteDefinition.Description);
        Console.WriteLine($"{manifest.Name} live tests, suite {suiteDefinition.Name}: RimWorld {game.Version}, "
            + (dlc.Count == 0 ? "no DLC" : "DLC " + string.Join(", ", dlc.Select(d => d.FolderName))));
        var bundle = Bundle.Extract(workDir);
        var explicitMods = Program.ReadMods(options.Mods);
        var testMod = options.TestMod != null ? Program.RequireMod(options.TestMod, "--test-mod")
            : bundle?.Find(Manifest.TestModId) ?? throw new SetupException("This build has no bundled test mod. Pass --test-mod <folder>.");
        suiteDefinition.Preflight();

        using var http = Program.CreateHttp();
        Console.WriteLine("Finding the mods the suite needs...");
        var resolver = new ModResolver(manifest, explicitMods, bundle, Path.Combine(workDir, "cache"), http, game,
            new SteamWorkshop(game, Path.Combine(workDir, "state", "steam")));
        var suiteMods = await resolver.ResolveAsync(suiteDefinition.Mods, ct);
        var extraMods = explicitMods.Where(m => suiteMods.All(r => r.PackageId != m.PackageId)
            && m.PackageId is not (Manifest.RimApiId or Manifest.DebugActionsId or Manifest.HarmonyId)).ToList();
        var rimApi = await resolver.ResolveAsync(new ModRequirement(Manifest.RimApiId, "RIMAPI", "pinned"), ct);
        var debugActions = await resolver.ResolveAsync(new ModRequirement(Manifest.DebugActionsId, "RIMAPI Debug Actions", "pinned"), ct);
        var stager = new ModStager(game.ModsDir, journal, Console.Out);
        stager.SweepStaleLinks();
        // A local Harmony is used as it is: other mods in the tester's game rely on it.
        var harmonyFolder = explicitMods.Any(m => m.PackageId == Manifest.HarmonyId) ? null : stager.FindInstalled(Manifest.HarmonyId);
        var harmony = harmonyFolder == null
            ? await resolver.ResolveAsync(new ModRequirement(Manifest.HarmonyId, "Harmony", "pinned"), ct)
            : null;

        var runDir = Path.Combine(workDir, "results", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(runDir);
        status.SetResultsDir(runDir);
        Console.WriteLine($"Results and game logs go to {runDir}");
        var evidence = new JsonArray();
        var peers = suiteDefinition.Peers.Select(spec => new Peer(spec.Role, runDir, journal, evidence)).ToList();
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
            foreach (var mod in mods) stager.Stage(mod, "mod-" + mod.PackageId);
            var rimApiFolder = stager.Stage(rimApi, "rimapi");
            stager.Stage(debugActions, "debugactions");
            stager.Stage(testMod, "testmod");

            string[] active =
            [
                Manifest.HarmonyId, "ludeon.rimworld", .. dlc.Select(d => d.PackageId),
                .. mods.Select(m => m.PackageId), rimApi.PackageId, debugActions.PackageId, testMod.PackageId
            ];
            for (var i = 0; i < peers.Count; i++)
                peers[i].WriteProfile(game, active, rimApiFolder, windowX: 30 + i * 1050);

            string Describe(IEnumerable<ModFolder> list) =>
                list.Any() ? string.Join(", ", list.Select(m => $"{m.Name} {m.Version}".Trim())) : "none";
            // Where each mod came from, so a run against a floating pin can be repeated with the same build.
            string Source(ModFolder m) =>
                explicitMods.Any(e => FsLinks.SamePath(e.Path, m.Path)) ? "--mod folder"
                : resolver.Downloaded(m) ? "downloaded from the Steam Workshop"
                : Downloads.Describe(m) ?? (bundle != null && m.Path.StartsWith(bundle.Dir) ? "bundled" : "installed");
            var loaded = mods.Concat([rimApi, debugActions]).Concat(harmony == null ? [] : [harmony]);
            report = new Report
            {
                Name = manifest.Name,
                Issues = manifest.Issues,
                RunDir = runDir,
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
            status.SetEnvironment(report.Environment);

            status.SetPhase("games");
            Console.WriteLine($"Starting {peers.Count} RimWorld {game.Version} game{(peers.Count == 1 ? "" : "s")} (muted, about 1-3 minutes)...");
            for (var i = 0; i < peers.Count; i++)
                peers[i].Launch(game, runDir, suiteDefinition.Peers[i].Username, suiteDefinition.Peers[i].StartInGame);
            for (var i = 0; i < peers.Count; i++)
                await peers[i].WaitReadyAsync(playing: suiteDefinition.Peers[i].StartInGame, TimeSpan.FromMinutes(6), ct);
            foreach (var peer in peers)
                if (!peer.LogContains("[LIVE] registered"))
                    throw new SetupException($"The test mod did not load in the {peer.Role} game. See {peer.LogPath}");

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
                var grace = TimeSpan.FromSeconds(ct.IsCancellationRequested ? 2 : 10);
                foreach (var peer in peers) peer.Stop(grace);
                journal.Replay();
                stager.RemoveEmptyParkDir();
            }
            foreach (var peer in peers) peer.Dispose();
        }

        report.Seconds = started.Elapsed.TotalSeconds;
        Console.WriteLine("Checking the game logs for errors...");
        report.CollectLogErrors(peers, KnownIssue.LoadEmbedded(), suiteDefinition.ErrorMarkers);
        var zip = report.Write(peers);
        Console.WriteLine();
        Console.WriteLine($"Result: {report.Status} ({report.Summary()}{(report.Summary() == "" ? "" : ", ")}{ConsoleText.Duration(report.Seconds)})");
        if (report.Error != null) Console.WriteLine(report.Error);
        if (report.Blocked != null) Console.WriteLine(report.Blocked);
        foreach (var error in report.LogErrors.Where(e => e.Known == null).Take(5))
            Console.WriteLine($"Log error [{error.Peer}]: {error.Line}");
        Console.WriteLine($"Results: {runDir}");
        var issueUrl = report.IssueUrl();
        if (issueUrl != null)
        {
            Console.WriteLine($"Send this run: open the link below, then drag {zip} into the issue.");
            Console.WriteLine(issueUrl);
        }
        // Only for a person at a console: a run whose output a script or agent captures opens nothing, since the
        // window it opens may belong to a sandbox that cannot see the results folder ("Location is not available").
        if (!options.NoOpen && !Console.IsOutputRedirected)
        {
            Open(runDir);
            if (issueUrl != null) Open(issueUrl);
        }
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

    /// <summary>Opens a folder or URL with the desktop's default handler.</summary>
    internal static void Open(string target)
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
