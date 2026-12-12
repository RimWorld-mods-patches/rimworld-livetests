using System.Text.Json.Nodes;
using LiveTests.Runner;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class DesyncTests
{
    // Multiplayer's format (ClientSyncOpinion.GetFormattedStackTracesForRange) with slow tracing's frames, as a live
    // run's forced desync gave it: the host drew one number more inside a command.
    private const string HostTraces = """
        Trace count: 4
        Trace of first desynced map random state:
        0 Tick:543 Hash:284427799 '333 0 MPLiveHost's faction 27 445435136523 '
        Multiplayer.Client.Desyncs.DesyncTraceCapture.Boolean TryCapture(Multiplayer.Client.DesyncTracingMode, Multiplayer.Client.Desyncs.DesyncTrace ByRef)
        Multiplayer.Client.Desyncs.DeferredStackTracing.Void Postfix()
        .Single DMD<Verse.Rand::get_Value>()
        Verse.Rand.Single get_Value()
        LiveTests.Actions.Void DesyncOnHost()
        MonoMod.Utils.DynamicMethodDefinition.System.Object FastInvoke_DesyncOnHost_indirect(System.Object, System.Object[])
        Multiplayer.Client.SyncMethod.Void Handle(Multiplayer.Common.ByteReader)

        Context traces:
        0 Tick:543 Hash:284427799 '333 0 MPLiveHost's faction 27 445435136523 '
        Verse.Rand.Single get_Value()
        LiveTests.Actions.Void DesyncOnHost()

        1 Tick:566 Hash:77 '336 Human536 MPLiveHost's faction 31 445435136523 '
        Verse.Rand.Single get_Value()
        Verse.HediffGiver_RandomAgeCurved.Void OnIntervalPassed(Verse.Pawn, Verse.Hediff)
        """;

    // The same desync when neither game drew a number before it: the client has no trace, so Multiplayer finds no
    // differing hash (diff_at -1) and the host's one trace is only among the context traces.
    private const string HostOnlyTraces = """
        Trace count: 1
        Trace of first desynced map random state:
        -1 

        Context traces:
        0 Tick:1752 Hash:284427678 '714 0 MPLiveHost's faction 27 947946310155 '
        Multiplayer.Client.Desyncs.DeferredStackTracing.Void Postfix()
        Verse.Rand.Single get_Value()
        LiveTests.Actions.Void DesyncOnHost()
        """;

    private const string FastTraces = """
        Trace count: 2
        Trace of first desynced map random state:
        0 Tick:543 Hash:0 '320 Human597 MPLiveHost's faction 0 10532672783300 '
        Detailed stack not captured (Fast tracing mode).

        Context traces:
        """;

    private static JsonObject Desync(int diffAt = 0) => JsonNode.Parse($$"""
        {"message":"Wrong random state for the world","timer":1230,"last_valid_tick":1200,"diff_at":{{diffAt}},"host_traces_received":true}
        """)!.AsObject();

    [Test]
    public void TheFrameSkipsTracingRandomAndPatches() =>
        Assert.That(Desyncs.Frame(HostTraces, 0), Is.EqualTo("LiveTests.Actions.Void DesyncOnHost()"));

    [Test]
    public void TheFrameIsTheIndexedTraces() =>
        Assert.That(Desyncs.Frame(HostTraces, 1), Is.EqualTo("Verse.HediffGiver_RandomAgeCurved.Void OnIntervalPassed(Verse.Pawn, Verse.Hediff)"));

    [Test]
    public void TracesWithoutThatTraceOrWithoutStacksHaveNoFrame()
    {
        Assert.That(Desyncs.Frame(FastTraces, 0), Is.Null);
        Assert.That(Desyncs.Frame(HostTraces, 5), Is.Null);
        Assert.That(Desyncs.Frame("No traces (remote: 1, local: 0)", 0), Is.Null);
        Assert.That(Desyncs.Frame(null, 0), Is.Null);
    }

    [Test]
    public void TraceCountsAreReadFromEitherForm()
    {
        Assert.That(Desyncs.TraceCount(HostTraces), Is.EqualTo(4));
        Assert.That(Desyncs.TraceCount("No traces (remote: 1, local: 0)"), Is.EqualTo(0));
        Assert.That(Desyncs.TraceCount(null), Is.Null);
    }

    // As a live run gave them: the same draws on both games, with a stack one frame deeper on the client where the
    // JIT did not inline Rand.Range, so Multiplayer's hashes differ at trace 1 (diff_at 1); the host then drew one
    // number more in the test helper's command.
    private const string InlinedClientTraces = """
        Trace count: 2
        Trace of first desynced map random state:
        1 Tick:511 Hash:-1700870038 '319 Human600 MPLiveHost's faction 32 10498313044932 '
        Verse.Rand.Int32 get_Int()
        Verse.Rand.Int32 Range(Int32, Int32)
        Verse.IntRange.Int32 get_RandomInRange()

        Context traces:
        0 Tick:511 Hash:164650839 '319 Human597 MPLiveHost's faction 31 10442478470084 '
        Verse.Rand.Single get_Value()

        1 Tick:511 Hash:-1700870038 '319 Human600 MPLiveHost's faction 32 10498313044932 '
        Verse.Rand.Int32 get_Int()
        Verse.Rand.Int32 Range(Int32, Int32)
        Verse.IntRange.Int32 get_RandomInRange()
        """;

    private const string HostWithExtraTrace = """
        Trace count: 3
        Trace of first desynced map random state:
        1 Tick:511 Hash:-12390696 '319 Human600 MPLiveHost's faction 31 10498313044932 '
        Verse.Rand.Int32 get_Int()
        Verse.IntRange.Int32 get_RandomInRange()

        Context traces:
        0 Tick:511 Hash:164650839 '319 Human597 MPLiveHost's faction 31 10442478470084 '
        Verse.Rand.Single get_Value()

        1 Tick:511 Hash:-12390696 '319 Human600 MPLiveHost's faction 31 10498313044932 '
        Verse.Rand.Int32 get_Int()
        Verse.IntRange.Int32 get_RandomInRange()

        2 Tick:540 Hash:284427799 '333 0 MPLiveHost's faction 27 445435136523 '
        Verse.Rand.Single get_Value()
        LiveTests.Actions.Void DesyncOnHost()
        """;

    [Test]
    public void TheGamesPartAtTheFirstTraceOneLacks()
    {
        Assert.That(Desyncs.DivergingTrace(-1, "No traces (remote: 1, local: 0)", HostOnlyTraces).Index, Is.EqualTo(0));
        Assert.That(Desyncs.DivergingTrace(1, InlinedClientTraces, HostWithExtraTrace).Index, Is.EqualTo(2));
    }

    [Test]
    public void TheGamesPartAtTheFirstTraceWithAnotherRandomState()
    {
        var client = HostWithExtraTrace.Replace("'319 Human600 MPLiveHost's faction 31 10498313044932 '",
            "'319 Human600 MPLiveHost's faction 31 99 '");
        Assert.That(Desyncs.DivergingTrace(-1, client, HostWithExtraTrace).Index, Is.EqualTo(1));
    }

    // Five equal traces on the client and the same five and one more on the host: Multiplayer finds no differing
    // hash and reports the last shared trace, 4, with a note.
    private static string Traces(int count, string note = "") =>
        note + $"Trace count: {count}\nTrace of first desynced map random state:\n4 \n\nContext traces:\n"
        + string.Join("\n\n", Enumerable.Range(0, count).Select(i =>
            $"{i} Tick:511 Hash:{i} '319 Human600 MPLiveHost's faction 32 {1000 + i} '\nVerse.Rand.Single get_Value()\nMod.T{i}.Void Tick()"));

    private const string Note = "Note: traces differ in amount, but the existing ones are equal. This means that a tick has ended sooner on one of the connection sides\n\n";

    [Test]
    public void WithEqualSharedTracesTheGamesPartAfterTheLastShared()
    {
        Assert.That(Desyncs.DivergingTrace(4, Traces(5, Note), Traces(6)).Index, Is.EqualTo(5));
        var traces = new JsonObject { ["local_traces"] = Traces(5, Note), ["host_traces"] = Traces(6) };
        Assert.That(Desyncs.Detail("client", Desync(4), traces),
            Does.EndWith("(trace 5) on the client: no such trace, on the host: Mod.T5.Void Tick()"));
    }

    [Test]
    public void WithoutHeadersTheNoteMovesPastTheLastSharedTrace() =>
        Assert.That(Desyncs.DivergingTrace(4, Note + "Trace count: 5", "Trace count: 6").Index, Is.EqualTo(5));

    [Test]
    public void ATraceWithoutAStackIsToldFromAMissingOne()
    {
        var traces = new JsonObject { ["local_traces"] = FastTraces, ["host_traces"] = HostTraces };
        Assert.That(Desyncs.Detail("client", Desync(), traces), Does.Contain("on the client: no stack"));
    }

    [Test]
    public void WithoutOneGamesTracesDiffAtIsUnconfirmed()
    {
        Assert.That(Desyncs.DivergingTrace(3, InlinedClientTraces, null), Is.EqualTo(new Divergence(3, false, 3, 3)));
        var traces = new JsonObject { ["local_traces"] = InlinedClientTraces, ["host_traces"] = "Traces not available" };
        Assert.That(Desyncs.Detail("client", Desync(1), traces),
            Does.Contain("(trace 1, Multiplayer's diff_at, unconfirmed) on the client: Verse.IntRange.Int32 get_RandomInRange()"));
    }

    [Test]
    public void EqualTracesNameNoFrame()
    {
        Assert.That(Desyncs.DivergingTrace(1, InlinedClientTraces, InlinedClientTraces), Is.EqualTo(new Divergence(null, false, 0, 1)));
        var traces = new JsonObject { ["local_traces"] = InlinedClientTraces, ["host_traces"] = InlinedClientTraces };
        Assert.That(Desyncs.Detail("client", Desync(1), traces),
            Does.EndWith("no differing trace among traces 0..1 (Multiplayer's diff_at 1 may come from a stack difference)"));
    }

    [Test]
    public void TheHeaderAboveTheContextCountsOnce() =>
        Assert.That(Desyncs.DivergingTrace(1, InlinedClientTraces, HostWithExtraTrace), Is.EqualTo(new Divergence(2, true, 0, 2)));

    [Test]
    public void TheDetailNamesTheHelperDespiteADifferentInlining()
    {
        var traces = new JsonObject { ["local_traces"] = InlinedClientTraces, ["host_traces"] = HostWithExtraTrace };
        Assert.That(Desyncs.Detail("client", Desync(1), traces),
            Does.EndWith("first diverging frame (trace 2) on the client: no such trace, on the host: LiveTests.Actions.Void DesyncOnHost()"));
    }

    [Test]
    public void TheDetailNamesTheTimerTheMessageAndBothFrames()
    {
        var traces = new JsonObject { ["local_traces"] = FastTraces, ["host_traces"] = HostTraces };
        var detail = Desyncs.Detail("client", Desync(), traces);
        Assert.That(detail, Does.StartWith("Desync at timer 1230 (last valid tick 1200), found by the client: Wrong random state"));
        Assert.That(detail, Does.EndWith("first diverging frame (trace 0) on the client: no stack, on the host: LiveTests.Actions.Void DesyncOnHost()"));
    }

    [Test]
    public void TheDetailFindsTheHostsExtraTrace()
    {
        var traces = new JsonObject { ["local_traces"] = "No traces (remote: 1, local: 0)", ["host_traces"] = HostOnlyTraces };
        Assert.That(Desyncs.Detail("client", Desync(-1), traces), Does.EndWith("on the client: no such trace, on the host: LiveTests.Actions.Void DesyncOnHost()"));
    }

    [Test]
    public void TheDetailSaysWhenTracesAreMissing()
    {
        Assert.That(Desyncs.Detail("client", Desync(), null), Does.EndWith("no traces (the suite records none: DesyncTraces is off)"));
        var withoutHost = new JsonObject { ["local_traces"] = HostTraces, ["host_traces"] = null };
        Assert.That(Desyncs.Detail("client", Desync(), withoutHost), Does.EndWith("the host's traces did not arrive"));
    }

    [Test]
    public void AFailedCaseKeepsTheFailuresEvidence()
    {
        var suite = new FailingSuite(new JsonObject { ["traces"] = "t" });
        Assert.ThrowsAsync<CaseFailure>(suite.RunAsync);
        Assert.That(suite.Cases[0].Status, Is.EqualTo("FAIL"));
        Assert.That(suite.Cases[0].Detail, Is.EqualTo("diverged"));
        Assert.That(suite.Cases[0].Evidence?["traces"]?.GetValue<string>(), Is.EqualTo("t"));
    }

    private sealed class FailingSuite(JsonNode evidence) : SuiteBase([], CancellationToken.None)
    {
        public override List<CaseResult> Cases { get; } = [new("F01", "fails with evidence")];

        public override Task RunAsync() => Step("F01", () => throw new CaseFailure("diverged", evidence));
    }
}
