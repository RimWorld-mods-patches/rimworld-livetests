using System.Text.Json.Nodes;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

/// <summary>Errors a case declares it expects: excused in that case only, and required there.</summary>
public class ExpectedErrorTests
{
    private const string Refusal = "01:00:02 ERROR [RIMAPI] No map named nowhere";

    private string run = "";
    private Journal journal = null!;

    [SetUp]
    public void CreateRun()
    {
        run = Path.Combine(Path.GetTempPath(), "livetest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        journal = new Journal(Path.Combine(run, "journal.json"), TextWriter.Null);
    }

    [TearDown]
    public void DeleteRun() => Directory.Delete(run, recursive: true);

    /// <summary>MAP01 runs without declaring, MAP02 refuses on purpose and declares it, MAP03 is another case.</summary>
    private sealed class MapSuite(Peer game, Func<Peer, string, string?> logs) : SuiteBase([game], CancellationToken.None)
    {
        public override List<CaseResult> Cases { get; } =
            [new("MAP01", "a map"), new("MAP02", "a map that does not exist is refused"), new("MAP03", "another map")];

        protected override TimeSpan ExpectedErrorWait => TimeSpan.FromMilliseconds(300);

        public bool Declare { get; init; } = true;

        /// <summary>A line the suite's own code logs right after MAP02, outside any case.</summary>
        public string? AfterMap02 { get; init; }

        public override async Task RunAsync()
        {
            foreach (var c in Cases)
            {
                if (c.Id == "MAP03" && AfterMap02 != null) File.AppendAllText(game.LogPath, AfterMap02 + "\n");
                await Step(c.Id, () =>
                {
                    if (c.Id == "MAP02" && Declare) ExpectError("No map named nowhere");
                    if (logs(game, c.Id) is { } line) File.AppendAllText(game.LogPath, line + "\n");
                    return Task.FromResult<JsonNode>(new JsonObject());
                });
            }
        }
    }

    private Report Run(MapSuite suite, Peer game)
    {
        File.AppendAllText(game.LogPath, "01:00:00 INFO loading\n");
        suite.RunAsync().GetAwaiter().GetResult();
        var report = new Report { Name = "Test", RunDir = run, Cases = suite.Cases, Environment = [], Evidence = [] };
        report.CollectLogErrors([game], [], []);
        return report;
    }

    [Test]
    public void ARefusalItsCaseExpectsPassesTheRun()
    {
        using var game = new Peer("game", run, journal, []);
        var report = Run(new MapSuite(game, (_, id) => id == "MAP02" ? Refusal : "01:00:01 INFO fine"), game);
        Assert.That(report.Cases.Select(c => c.Status), Is.All.EqualTo("PASS"));
        Assert.That(report.LogErrors.Single(), Is.EqualTo(new LogError("game", Refusal, null, "MAP02")));
        Assert.That(report.Status, Is.EqualTo("PASS"));
        Assert.That(report.Markdown(), Does.Contain($"Expected by case MAP02, seen 1x: `{Refusal}`"));
        Assert.That(report.Markdown(), Does.Not.Contain("Unexpected log errors"));
        Assert.That(report.Json()["log_errors"]![0]!["expected_in"]!.GetValue<string>(), Is.EqualTo("MAP02"));
    }

    [Test]
    public void TheSameErrorInAnotherCaseFailsTheRun()
    {
        using var game = new Peer("game", run, journal, []);
        var report = Run(new MapSuite(game, (_, id) => id is "MAP02" or "MAP03" ? Refusal : null), game);
        Assert.That(report.LogErrors.Select(e => e.ExpectedIn), Is.EqualTo(new[] { "MAP02", null }));
        Assert.That(report.Status, Is.EqualTo("FAIL"));
        Assert.That(report.Markdown(), Does.Contain("**Unexpected log errors**"));
    }

    [Test]
    public void TheSameErrorBeforeTheCaseFailsTheRun()
    {
        using var game = new Peer("game", run, journal, []);
        var report = Run(new MapSuite(game, (_, id) => id == "MAP01" ? Refusal : id == "MAP02" ? Refusal : null), game);
        Assert.That(report.LogErrors.Select(e => e.ExpectedIn), Is.EqualTo(new[] { null, "MAP02" }));
        Assert.That(report.Status, Is.EqualTo("FAIL"));
    }

    [Test]
    public void TheSameErrorBetweenCasesFailsTheRun()
    {
        using var game = new Peer("game", run, journal, []);
        var report = Run(new MapSuite(game, (_, id) => id == "MAP02" ? Refusal : null) { AfterMap02 = Refusal }, game);
        Assert.That(report.LogErrors.Select(e => e.ExpectedIn), Is.EqualTo(new[] { "MAP02", null }));
        Assert.That(report.Status, Is.EqualTo("FAIL"));
    }

    [Test]
    public void TheErrorWithoutADeclarationFailsTheRun()
    {
        using var game = new Peer("game", run, journal, []);
        var report = Run(new MapSuite(game, (_, id) => id == "MAP02" ? Refusal : null) { Declare = false }, game);
        Assert.That(report.LogErrors.Single().Excused, Is.False);
        Assert.That(report.Status, Is.EqualTo("FAIL"));
    }

    [Test]
    public void ACaseThatNeverLogsTheErrorItExpectsFails()
    {
        using var game = new Peer("game", run, journal, []);
        var suite = new MapSuite(game, (_, _) => null);
        var failure = Assert.ThrowsAsync<CaseFailure>(suite.RunAsync)!;
        Assert.That(failure.Message, Is.EqualTo("MAP02 failed: No game logged the expected error /No map named nowhere/ in 0.3 s"));
        Assert.That(suite.Cases.Select(c => c.Status), Is.EqualTo(new[] { "PASS", "FAIL", "NOT RUN" }));
    }

    [Test]
    public void AnExpectedErrorTheCaseLogsLateIsWaitedFor()
    {
        using var game = new Peer("game", run, journal, []);
        var suite = new MapSuite(game, (peer, id) =>
        {
            if (id == "MAP02")
                _ = Task.Delay(100).ContinueWith(_ => File.AppendAllText(peer.LogPath, Refusal + "\n"));
            return null;
        });
        var report = Run(suite, game);
        Assert.That(report.LogErrors.Single().ExpectedIn, Is.EqualTo("MAP02"));
        Assert.That(report.Status, Is.EqualTo("PASS"));
    }

    [Test]
    public void AnErrorOutsideAnyStepIsNotExpected()
    {
        using var game = new Peer("game", run, journal, []);
        var report = new Report { Name = "Test", RunDir = run, Cases = [new("MAP02", "refused")], Environment = [], Evidence = [] };
        report.Cases[0].ExpectedErrors.Add(new("No map named"));
        File.AppendAllText(game.LogPath, Refusal + "\n");
        report.CollectLogErrors([game], [], []);
        Assert.That(report.Status, Is.EqualTo("FAIL"));
    }

    [Test]
    public void ExpectErrorOutsideACaseThrows()
    {
        using var game = new Peer("game", run, journal, []);
        var suite = new Outside(game);
        Assert.Throws<InvalidOperationException>(suite.Declare);
    }

    private sealed class Outside(Peer game) : SuiteBase([game], CancellationToken.None)
    {
        public override List<CaseResult> Cases => [];

        public override Task RunAsync() => Task.CompletedTask;

        public void Declare() => ExpectError("x");
    }
}
