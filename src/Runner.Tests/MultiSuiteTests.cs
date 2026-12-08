using System.IO.Compression;
using System.Text.Json.Nodes;
using LiveTests.Runner;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class MultiSuiteTests
{
    private static readonly SuiteDefinition[] All = new[] { "first", "second", "third" }.Select(name =>
        new SuiteDefinition(name, "The " + name + " suite", [], SuiteDefinition.SingleGame, (_, _) => null!)).ToArray();

    private static string[] Selected(params string[] args) =>
        Options.Parse(args, All).SelectSuites(All).Select(s => s.Name).ToArray();

    [Test]
    public void SuitesAreChosenInTheOrderNamedEachOnce()
    {
        Assert.That(Selected(), Is.EqualTo(new[] { "first" }));
        Assert.That(Selected("--suite", "third,first", "--suite", "Third"), Is.EqualTo(new[] { "third", "first" }));
        Assert.That(Selected("--suite", " first , second "), Is.EqualTo(new[] { "first", "second" }));
        Assert.That(Selected("--suite", "all"), Is.EqualTo(new[] { "first", "second", "third" }));
        Assert.Throws<SetupException>(() => Selected("--suite", "second,fourth"));
        Assert.Throws<SetupException>(() => Options.Parse([]).SelectSuites([]));
    }

    [Test]
    public void KeepOpenWithSeveralSuitesIsRefusedWhileParsing()
    {
        Assert.That(Selected("--suite", "second", "--keep-open"), Is.EqualTo(new[] { "second" }));
        var e = Assert.Throws<SetupException>(() => Options.Parse(["--suite", "first,second", "--keep-open"], All));
        Assert.That(e!.Message, Does.Contain("--keep-open works with one suite"));
    }

    private string root = null!;

    [SetUp]
    public void SetUp() => Directory.CreateDirectory(root = Path.Combine(Path.GetTempPath(), "livetest-" + Guid.NewGuid().ToString("N")));

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    private SuiteRun Ran(string suite, params (string Id, string Status)[] cases)
    {
        var dir = Path.Combine(root, suite);
        Directory.CreateDirectory(dir);
        var report = new Report
        {
            Name = "My Mod", Issues = "owner/my-mod", RunDir = dir, Evidence = [],
            Cases = cases.Select(c => new CaseResult(c.Id, c.Id + " case") { Status = c.Status, Seconds = 1.5 }).ToList(),
            Environment = new JsonObject { ["tested"] = "My Mod 1.0", ["suite"] = suite, ["os"] = "TestOS", ["dlc"] = "none" },
        };
        if (cases.Any(c => c.Status == "FAIL")) report.Error = "B01 failed: the peers disagree";
        return new SuiteRun(report, report.Write([]), []);
    }

    [Test]
    public void TheRunTakesItsWorstSuite()
    {
        SuitesReport Of(params string[] statuses) => new()
        {
            Name = "My Mod", RunDir = root,
            Suites = statuses.Select((s, i) => new SuiteOutcome("s" + i, s, null, null, 0)).ToList(),
        };
        Assert.That((Of("PASS", "PASS").Status, Of("PASS", "PASS").ExitCode), Is.EqualTo(("PASS", ExitCodes.Pass)));
        Assert.That(Of("PASS", "BLOCKED").ExitCode, Is.EqualTo(ExitCodes.Blocked));
        Assert.That(Of("BLOCKED", "SETUP ERROR").ExitCode, Is.EqualTo(ExitCodes.Setup));
        Assert.That(Of("SETUP ERROR", "FAIL").ExitCode, Is.EqualTo(ExitCodes.Fail));
        Assert.That(Of("FAIL", "INTERRUPTED", "NOT RUN").Status, Is.EqualTo("INTERRUPTED"));
        Assert.That(Of("PASS", "PASS", "FAIL", "SETUP ERROR").Summary(), Is.EqualTo("2 passed, 1 failed, 1 not set up"));
        // An unexpected error in one suite counts as a failure of the run, not as a setup problem.
        Assert.That((Of("PASS", "ERROR", "SETUP ERROR").Status, Of("PASS", "ERROR").ExitCode), Is.EqualTo(("FAIL", ExitCodes.Fail)));
        Assert.That(Of("PASS", "ERROR").Summary(), Is.EqualTo("1 passed, 1 stopped by an error"));
    }

    [Test]
    public void ASuiteStoppedAfterItsGamesStartedStillSendsTheirLogs()
    {
        var dir = Path.Combine(root, "delta");
        Directory.CreateDirectory(Path.Combine(dir, "profiles", "host", "Config"));
        File.WriteAllText(Path.Combine(dir, "host.log"), "loading");
        File.WriteAllText(Path.Combine(dir, "profiles", "host", "Config", "ModsConfig.xml"), "<ModsConfigData />");
        var report = new SuitesReport
        {
            Name = "My Mod", RunDir = root,
            Suites =
            [
                new("delta", "SETUP ERROR", "The test mod did not load in the host game.", null, 30),
                new("epsilon", "SETUP ERROR", "Missing mods: HugsLib", null, 1),
            ],
        };

        using var archive = ZipFile.OpenRead(report.Write());

        Assert.That(archive.Entries.Select(e => e.FullName),
            Is.EquivalentTo(new[] { "report.md", "report.json", "delta/host.log", "delta/host-ModsConfig.xml" }));
    }

    [Test]
    public void TheRunReportHoldsEverySuite()
    {
        var a = Ran("alpha", ("A01", "PASS"), ("A02", "PASS"));
        var b = Ran("beta", ("B01", "FAIL"), ("B02", "NOT RUN"));
        b.Report.LogErrors.Add(new LogError("host", "[ERROR] boom", null));
        var report = new SuitesReport
        {
            Name = "My Mod", Issues = "owner/my-mod", RunDir = root, Seconds = 600,
            Suites =
            [
                new("alpha", "PASS", null, a, 60), new("beta", "FAIL", b.Report.Error, b, 90),
                new("gamma", "SETUP ERROR", "Missing mods: HugsLib", null, 2),
            ],
        };

        var zip = report.Write();

        var md = File.ReadAllText(Path.Combine(root, "report.md"));
        Assert.That(md, Does.StartWith("# My Mod live tests: FAIL"));
        Assert.That(md, Does.Contain("| beta | FAIL | 1 failed, 1 not run | 1m 30s |"));
        Assert.That(md, Does.Contain("| gamma | SETUP ERROR | Missing mods: HugsLib |"));
        Assert.That(md, Does.Contain("## alpha: PASS").And.Contain("## gamma: SETUP ERROR"));
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "report.json")))!;
        Assert.That((string)json["status"]!, Is.EqualTo("FAIL"));
        Assert.That((string)json["suites"]![1]!["report"]!["cases"]![0]!["status"]!, Is.EqualTo("FAIL"));
        using (var archive = ZipFile.OpenRead(zip))
            Assert.That(archive.Entries.Select(e => e.FullName),
                Is.EquivalentTo(new[] { "report.md", "report.json", "alpha/report.md", "alpha/report.json", "beta/report.md", "beta/report.json" }));
        Assert.That(report.LogErrors.Single().Peer, Is.EqualTo("beta/host"));
        var issue = Uri.UnescapeDataString(report.IssueUrl()!);
        Assert.That(issue, Does.Contain("Live tests (3 suites) FAIL: My Mod 1.0 on TestOS"));
        Assert.That(issue, Does.Contain("**beta**").And.Not.Contain("**alpha**"));
        // The environment is the failing suite's, not the first suite's.
        Assert.That(issue, Does.Contain("| suite | beta |").And.Not.Contain("| suite | alpha |"));
    }

    [Test]
    public void TheStatusKeepsEachSuitesResult()
    {
        var status = new RunStatus();
        status.AddSuite("alpha", "The alpha suite");
        status.AddSuite("beta", "The beta suite");
        status.SetGame("host", "ready", 30);
        status.SuiteFinished("alpha", "SETUP ERROR", "Missing mods: HugsLib");
        status.ResetGames();
        var snapshot = status.Snapshot();
        Assert.That(snapshot["games"]!.AsArray(), Is.Empty);
        Assert.That((string)snapshot["suites"]![0]!["status"]!, Is.EqualTo("SETUP ERROR"));
        Assert.That((string)snapshot["suites"]![0]!["detail"]!, Is.EqualTo("Missing mods: HugsLib"));
        Assert.That(snapshot["suites"]![1]!["status"], Is.Null);
    }
}
