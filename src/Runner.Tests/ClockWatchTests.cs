using System.Text.Json.Nodes;
using LiveTests.Runner;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class ClockWatchTests
{
    private static readonly DateTime Start = new(2026, 12, 17, 0, 0, 0, DateTimeKind.Utc);

    // The last map pause as a desync's PauseAll wrote it in compat run 20261216-232529, cut to its first frames.
    private const string DesyncPause = """
        tick 580: [Ref CE040288]
           at System.Environment.get_StackTrace() in System.Private.CoreLib.dll:token 0x6000480+0x0
           at LiveTests.Actions.MapTimeSpeedSet(TimeSpeed value) in LiveTests.dll:token 0x6000311+0x49
           at Multiplayer.Client.AsyncTimeComp.set_DesiredTimeSpeed(TimeSpeed value) in Multiplayer.dll:token 0x600007b+0x7
           at Multiplayer.Client.AsyncTime.AsyncWorldTimeComp.SetTimeEverywhere(TimeSpeed speed) in Multiplayer.dll:token 0x6000d72+0xd
           at Multiplayer.Client.AsyncTime.AsyncWorldTimeComp.ExecuteCmd(ScheduledCommand cmd) in Multiplayer.dll:token 0x6000d70+0xf8
           at Multiplayer.Client.TickPatch.RunCmds() in Multiplayer.dll:token 0x600030e+0x81
           at Multiplayer.Client.TickPatch.Prefix() in Multiplayer.dll:token 0x6000309+0x176
        """;

    private static JsonObject Host(int timer, params (int Id, int Ticks)[] maps) => new()
    {
        ["timer"] = timer,
        ["long_event"] = null,
        ["world_paused"] = false,
        ["last_map_pause"] = DesyncPause,
        ["maps"] = new JsonArray(maps.Select(m => (JsonNode)new JsonObject
        {
            ["id"] = m.Id, ["ticks"] = m.Ticks, ["speed"] = "Paused", ["paused"] = true,
            ["pausing_sessions"] = new JsonArray(),
        }).ToArray()),
    };

    private static JsonObject Client(int timer, bool desynced) => new()
    {
        ["timer"] = timer,
        ["desynced"] = desynced,
        ["last_valid_tick"] = desynced ? 9211 : -1,
        ["desync"] = desynced ? new JsonObject { ["message"] = "Wrong random state on map 0" } : null,
    };

    // Samples every half second, as the wait does, from Start for the given seconds; host(i) gives sample i.
    private static string? Run(ClockWatch watch, double seconds, Func<int, JsonObject> host, Func<int, JsonObject?>? client = null)
    {
        string? result = null;
        for (var i = 0; i * 0.5 <= seconds && result == null; i++)
            result = watch.Observe(host(i), client?.Invoke(i), Start.AddSeconds(i * 0.5));
        return result;
    }

    private static ClockWatch Watch() => new(TimeSpan.FromSeconds(20));

    [Test]
    public void TicksFlatWhileTheTimerRunsFailsAfterTheStallTime()
    {
        var watch = Watch();
        Assert.That(Run(watch, 19.5, i => Host(1000 + (i * 30), (0, 580))), Is.Null);
        var failure = watch.Observe(Host(1000 + (40 * 30), (0, 580)), null, Start.AddSeconds(20));
        Assert.That(failure, Does.StartWith("Map 0's clock stopped for 20 s while the game ran: map 0 at tick 580"));
        Assert.That(failure, Does.Contain("pausing sessions none"));
        Assert.That(failure, Does.Contain("long event none"));
        Assert.That(failure, Does.Contain("last map pause tick 580: AsyncTimeComp.set_DesiredTimeSpeed <- "
            + "AsyncWorldTimeComp.SetTimeEverywhere <- AsyncWorldTimeComp.ExecuteCmd <- TickPatch.RunCmds"));
        Assert.That(failure, Does.Not.EndWith("."));
    }

    [Test]
    public void BothFlatIsNoFailure()
    {
        Assert.That(Run(Watch(), 60, _ => Host(1000, (0, 580))), Is.Null);
    }

    [Test]
    public void TicksMovingIsNoFailure()
    {
        Assert.That(Run(Watch(), 60, i => Host(1000 + (i * 30), (0, 580 + i))), Is.Null);
    }

    [Test]
    public void ATimerStopRestartsTheStallTime()
    {
        // Flat ticks, the timer running for 15 s, standing for a sample, then running again: 15 s more is no stall.
        var watch = Watch();
        Assert.That(Run(watch, 15, i => Host(1000 + (i * 30), (0, 580))), Is.Null);
        Assert.That(watch.Observe(Host(1000 + (30 * 30), (0, 580)), null, Start.AddSeconds(15.5)), Is.Null);
        for (var i = 32; i <= 61; i++)
            Assert.That(watch.Observe(Host(1000 + (i * 30), (0, 580)), null, Start.AddSeconds(i * 0.5)), Is.Null);
        Assert.That(watch.Observe(Host(1000 + (70 * 30), (0, 580)), null, Start.AddSeconds(35.5)), Is.Not.Null);
    }

    [Test]
    public void OneMapStoppingFailsWhileAnotherRuns()
    {
        var failure = Run(Watch(), 30, i => Host(1000 + (i * 30), (0, 580 + i), (1, 200)));
        Assert.That(failure, Does.StartWith("Map 1's clock stopped"));
        Assert.That(failure, Does.Contain("map 1 at tick 200"));
        Assert.That(failure, Does.Not.Contain("map 0"));
    }

    [Test]
    public void AMapThatAppearsMidWaitCountsOnlyOnceItTicks()
    {
        // Map 1 appears after 5 s, paused as a new map starts, and stays so: no failure from it.
        var watch = Watch();
        Assert.That(Run(watch, 60, i => i < 10 ? Host(1000 + (i * 30), (0, 580 + i))
            : Host(1000 + (i * 30), (0, 580 + i), (1, 0))), Is.Null);
        // Once it has ticked, it counts.
        var ticked = Watch();
        var failure = Run(ticked, 60, i => i < 10 ? Host(1000 + (i * 30), (0, 580 + i))
            : Host(1000 + (i * 30), (0, 580 + i), (1, i < 12 ? 0 : 1)));
        Assert.That(failure, Does.Contain("map 1 at tick 1"));
    }

    [Test]
    public void TheClientsDesyncIsNamed()
    {
        var failure = Run(Watch(), 30, i => Host(9131 + (i * 30), (0, 580)), _ => Client(9281, desynced: true));
        Assert.That(failure, Does.Contain("Client: desynced (\"Wrong random state on map 0\") after last valid tick 9211"));
        Assert.That(failure, Does.Contain("timer 9281"));
    }

    [Test]
    public void AClientBehindIsNamed()
    {
        var failure = Run(Watch(), 30, i => Host(9131 + (i * 30), (0, 580)), _ => Client(9000, desynced: false));
        Assert.That(failure, Does.Contain("Client: not desynced, timer 9000, "));
        Assert.That(failure, Does.EndWith("timer 9000, 1331 behind the host's"));
    }

    [Test]
    public void AClientAheadByASampleIsNotBehind()
    {
        var failure = Run(Watch(), 30, i => Host(1000 + (i * 30), (0, 15)), i => Client(1014 + (i * 30), desynced: false));
        Assert.That(failure, Does.EndWith("Client: not desynced, timer 2214, not behind the host's"));
    }

    [Test]
    public void AMissingTimerRestartsTheStallTime()
    {
        var watch = Watch();
        Assert.That(Run(watch, 15, i => Host(1000 + (i * 30), (0, 580))), Is.Null);
        var noTimer = Host(0, (0, 580));
        noTimer.Remove("timer");
        Assert.That(watch.Observe(noTimer, null, Start.AddSeconds(15.5)), Is.Null);
        for (var i = 32; i <= 61; i++)
            Assert.That(watch.Observe(Host(1000 + (i * 30), (0, 580)), null, Start.AddSeconds(i * 0.5)), Is.Null);
    }

    [Test]
    public void APauseWithoutAStackIsNone()
    {
        Assert.That(ClockWatch.PauseOrigin(null), Is.EqualTo("none"));
    }
}
