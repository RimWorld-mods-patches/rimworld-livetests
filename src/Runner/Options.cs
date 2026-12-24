using System.Net;

namespace LiveTests.Runner;

internal sealed class Options
{
    public static string Usage => UsageText.Replace("{exe}", Program.Name).Replace("{name}", Manifest.Embedded.Name)
        + "\nSuites (the first is the default):\n" + string.Join("\n", Suites.All.Select(s =>
            $"  {s.Name,-28} {s.Description}{(s.Mods.Length == 0 ? "" : "; needs " + string.Join(", ", s.Mods.Select(m => m.Name)))}")) + "\n";

    private const string UsageText = """
        Runs the {name} live tests against your RimWorld 1.7 install.

        Usage:
          {exe} [options]
                                 run the tests
          {exe} cleanup
                                 undo what an interrupted run left behind

        Options:
          --suite <names>        the suites to run, one after another: names separated by commas, or all (default:
                                 the first below). Each starts its own games; a suite that fails does not stop the next
          --game <path>          RimWorld folder (default: found through Steam)
          --dlc <list>           all (default), none, or e.g. Royalty,Ideology
          --mod <dir>            a mod folder to load; repeat in load order. It replaces the copy of the same mod that
                                 this program carries, downloads or finds in the Mods and Workshop folders, and a mod
                                 the suite does not need is loaded after the suite's mods
          --client-config <mod>=<file>
                                 start the client game with this settings file for a mod, by package ID (or
                                 <package ID>:<class> for a mod with several Mod classes); repeat for more mods
          --test-mod <dir>       test mod folder (default: the one built into this program)
          --work-dir <dir>       where downloads, state and results go (default: a per-user folder)
          --keep-open            leave the games running afterwards; run `{exe} cleanup` when done
          --no-open              do not open the results folder at the end (never opened when output is
                                 redirected; links are only printed)
          --port <n>             serve a live dashboard of the run at http://127.0.0.1:<n>/ (localhost on
                                 Windows) while it runs (default: the LIVETESTS_PORT environment variable, if set)
          --dashboard-host <address>
                                 serve that dashboard at this IPv4 address of this computer instead, such as its VPN
                                 address, so that another device can watch the run (default: the LIVETESTS_HOST
                                 environment variable, if set). The page has no password: whoever reaches the address
                                 can read the run's status and log
          --verbose              show stack traces for unexpected errors

        Build commands:
          {exe} bundle --out <zip> --test-mod <dir> --mod <dir>...
                                 write the mods a published runner embeds; --mod gives this repository's own mods
          {exe} fetch <package ID> [--mod <dir>]...
                                 print the folder of a mod from the manifest, downloading it if pinned
        """;

    public string Command { get; private set; } = "run";
    public string? Game { get; private set; }
    public string Dlc { get; private set; } = "all";
    /// <summary>The suites named on the command line, lowercase and in order; all stands for every suite.</summary>
    public List<string> SuiteNames { get; } = [];
    public string? TestMod { get; private set; }
    public List<string> Mods { get; } = [];
    /// <summary>Settings files the client game starts with, by mod: --client-config.</summary>
    public List<(string Mod, string File)> ClientConfigs { get; } = [];
    public string? WorkDir { get; private set; }
    public string? Out { get; private set; }
    public string? PackageId { get; private set; }
    public int? Port { get; private set; }
    /// <summary>The address given with --dashboard-host.</summary>
    public IPAddress? Host { get; private set; }
    public bool KeepOpen { get; private set; }
    public bool NoOpen { get; private set; }
    public bool Verbose { get; private set; }
    public bool Help { get; private set; }

    /// <param name="suites">The suites names are checked against: this build's, unless a test gives others.</param>
    public static Options Parse(string[] args, IReadOnlyList<SuiteDefinition>? suites = null)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new SetupException($"{args[i]} needs a value");
            switch (args[i])
            {
                case "run" or "cleanup" or "bundle" or "fetch" when i == 0: o.Command = args[i]; break;
                case "--game": o.Game = Value(); break;
                case "--dlc": o.Dlc = Value(); break;
                case "--suite":
                    o.SuiteNames.AddRange(Value().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        .Select(n => n.ToLowerInvariant()));
                    break;
                case "--test-mod": o.TestMod = Value(); break;
                case "--mod": o.Mods.Add(Value()); break;
                case "--client-config":
                    var config = ModConfigs.ParseOption(Value());
                    if (!File.Exists(config.File)) throw new SetupException($"--client-config: no file {config.File}");
                    o.ClientConfigs.Add(config);
                    break;
                case "--work-dir": o.WorkDir = Value(); break;
                case "--out": o.Out = Value(); break;
                case "--port": o.Port = CheckedPort(Value(), "--port"); break;
                case "--dashboard-host": o.Host = CheckedHost(Value(), "--dashboard-host"); break;
                case "--keep-open": o.KeepOpen = true; break;
                case "--no-open": o.NoOpen = true; break;
                case "--verbose": o.Verbose = true; break;
                case "-h" or "--help": o.Help = true; break;
                case var id when o.Command == "fetch" && o.PackageId == null && !id.StartsWith('-'): o.PackageId = PackageIds.Normalize(id); break;
                default: throw new SetupException("Unknown argument: " + args[i]);
            }
        }
        if (o.SuiteNames.Count > 0 && o.SelectSuites(suites ?? Suites.All).Count > 1 && o.KeepOpen)
            throw new SetupException("--keep-open works with one suite: the next suite needs the Mods folder back.");
        if (o.Command == "bundle" && (o.Out == null || o.TestMod == null))
            throw new SetupException("bundle needs --out and --test-mod");
        if (o.Command == "fetch" && o.PackageId == null)
            throw new SetupException("fetch needs a package ID");
        return o;
    }

    /// <summary>The environment variable that gives the dashboard's port when --port does not.</summary>
    public const string PortVariable = "LIVETESTS_PORT";

    /// <summary>
    /// The dashboard's port: --port, else <paramref name="variable"/>, the value of LIVETESTS_PORT, which a tester sets
    /// on their own machine to keep the dashboard at one address run after run. Null serves none.
    /// </summary>
    public int? DashboardPort(string? variable) =>
        Port ?? (string.IsNullOrWhiteSpace(variable) ? null : CheckedPort(variable.Trim(), PortVariable));

    /// <summary>The environment variable that gives the dashboard's address when --dashboard-host does not.</summary>
    public const string HostVariable = "LIVETESTS_HOST";

    /// <summary>
    /// The address the dashboard listens on: --dashboard-host, else <paramref name="variable"/>, the value of
    /// LIVETESTS_HOST. Null keeps it on this machine only.
    /// </summary>
    public IPAddress? DashboardHost(string? variable) =>
        Host ?? (string.IsNullOrWhiteSpace(variable) ? null : CheckedHost(variable.Trim(), HostVariable));

    // One computer's IPv4 address, written in full: .NET also reads 10.1 as 10.0.0.1. Not a name, which could stand for
    // another address than the one meant, and not 0.x.x.x, a multicast or the broadcast address.
    private static IPAddress CheckedHost(string value, string source) =>
        IPAddress.TryParse(value, out var address) && address.ToString() == value
            && address.GetAddressBytes() is { Length: 4 } bytes && bytes[0] is > 0 and < 224
            ? address
            : throw new SetupException($"{source} needs one IPv4 address of this computer, such as 10.0.0.3, not {value}. "
                + "Without it the dashboard stays on this machine only.");

    private static int CheckedPort(string value, string source) =>
        int.TryParse(value, out var port) && port is > 0 and < 65536 ? port
            : throw new SetupException($"{source} needs a port number from 1 to 65535, not {value}");

    /// <summary>The suites to run, in the order named, each once: the first suite when none is named.</summary>
    public IReadOnlyList<SuiteDefinition> SelectSuites(IReadOnlyList<SuiteDefinition> all)
    {
        string Known() => string.Join(", ", all.Select(s => s.Name));
        foreach (var name in SuiteNames.Where(n => n != "all" && all.All(s => s.Name != n)))
            throw new SetupException($"Unknown suite {name}. Suites: {Known()}");
        if (all.Count == 0) throw new SetupException("This build has no suites.");
        if (SuiteNames.Count == 0) return [all[0]];
        if (SuiteNames.Contains("all")) return all;
        return SuiteNames.Distinct().Select(n => all.First(s => s.Name == n)).ToList();
    }

    /// <summary>The DLC to enable, by folder name under Data/ (Royalty, Ideology, ...).</summary>
    public IReadOnlyList<ModFolder> SelectDlc(IReadOnlyList<ModFolder> installed)
    {
        if (Dlc.Equals("all", StringComparison.OrdinalIgnoreCase)) return installed;
        if (Dlc.Equals("none", StringComparison.OrdinalIgnoreCase)) return [];
        var wanted = Dlc.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return wanted.Select(name => installed.FirstOrDefault(d => d.FolderName.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new SetupException($"DLC {name} is not installed. Installed: {string.Join(", ", installed.Select(d => d.FolderName))}"))
            .ToList();
    }
}
