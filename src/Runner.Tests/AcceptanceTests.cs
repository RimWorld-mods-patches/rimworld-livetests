using System.Text.Json.Nodes;
using LiveTests.Runner;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class AcceptanceTests
{
    private static readonly string[] FixtureKeys =
        ["map_id", "thing_id", "zone_id", "sequence", "stack_count", "allows_steel", "pawns", "generated_pawn", "second_map_id"];

    private static readonly string[] MultiplayerMarkers = ["INFO MpServerLog Error:"];

    private static JsonObject Peer() => JsonNode.Parse("""
        {"connected":true,"desynced":false,"simulating":false,"players":["client","host"],
         "map_id":0,"thing_id":42,"zone_id":1,"sequence":3,"stack_count":19,"allows_steel":true,
         "pawns":[{"id":2,"name":"Test Pawn"}],"generated_pawn":null,"second_map_id":-1}
        """)!.AsObject();

    [Test]
    public void MatchingPeersAreAccepted() => Assert.DoesNotThrow(() => MultiplayerAcceptance.AssertPair([Peer(), Peer()], FixtureKeys));

    [TestCase("connected", "false")]
    [TestCase("desynced", "true")]
    [TestCase("simulating", "true")]
    [TestCase("players", """["host"]""")]
    public void LocalSuccessIsInsufficient(string field, string value)
    {
        var other = Peer();
        other[field] = JsonNode.Parse(value);
        Assert.Throws<CaseFailure>(() => MultiplayerAcceptance.AssertPair([Peer(), other], FixtureKeys));
    }

    [TestCase("thing_id", "99")]
    [TestCase("zone_id", "99")]
    [TestCase("sequence", "0")]
    [TestCase("allows_steel", "false")]
    [TestCase("pawns", """[{"id":2,"name":"Different Pawn"}]""")]
    public void EqualCountsCannotHideDifferentObjects(string field, string value)
    {
        var other = Peer();
        other[field] = JsonNode.Parse(value);
        Assert.Throws<CaseFailure>(() => MultiplayerAcceptance.AssertPair([Peer(), other], FixtureKeys));
    }

    [TestCase("""{"world_paused":true,"maps":[{"paused":true},{"paused":true}]}""", true)]
    [TestCase("""{"world_paused":false,"maps":[{"paused":true}]}""", false)]
    [TestCase("""{"world_paused":true,"maps":[{"paused":true},{"paused":false}]}""", false)]
    [TestCase("""{"world_paused":null,"maps":null}""", false)]
    public void StateIsComparedOnlyWhenEveryClockIsStopped(string snapshot, bool paused) =>
        Assert.That(MultiplayerAcceptance.Paused(JsonNode.Parse(snapshot)!.AsObject()), Is.EqualTo(paused));

    [Test]
    public void NetworkErrorsInsideInfoAreNotHidden()
    {
        string[] lines =
        [
            "01:00:00 ERROR unexpected exception",
            "01:00:01  INFO MpServerLog Error: No handler for packet Server_Cursor in state ClientLoading",
            "01:00:02  INFO MPLiveClient Desynced after last valid tick 100: Wrong random state for the world",
        ];
        Assert.That(Acceptance.LoggedErrors(string.Join("\r\n", lines), MultiplayerMarkers), Is.EqualTo(lines[..2]));
    }

    [Test]
    public void ErrorsCarryTheirFirstStackFrame()
    {
        var log = "01:00:00 ERROR Root level exception in OnGUI(): System.NullReferenceException: boom\n"
            + "[Ref 1234]\n   at Verse.Prefs.get_UIScale() in Assembly-CSharp.dll\n   at Verse.UI.ApplyUIScale()\n";
        var error = Acceptance.LoggedErrors(log, []).Single();
        Assert.That(error, Does.EndWith(" | at Verse.Prefs.get_UIScale() in Assembly-CSharp.dll"));
        Assert.That(KnownIssue.Match(KnownIssue.LoadEmbedded(), error)?.Id, Is.EqualTo("startup-scroll-before-prefs"));
        Assert.That(KnownIssue.Match(KnownIssue.LoadEmbedded(),
            "01:00:00 ERROR Root level exception in OnGUI(): System.NullReferenceException: boom | at Mod.Draw()"), Is.Null);
    }

    private static JsonObject State() => JsonNode.Parse("""
        {"tick":100,"bills":{"stove":[{"load_id":"Bill_CookMealSimple_1","suspended":false}]},
         "work":{"cook":{"Cooking":1,"Hauling":3}},"designations":{"tree":["CutPlant"]},
         "jobs":{"cook":{"def":"DoBill","load_id":7,"targets":["stove",null,null]}},"components":{"X":{"game":"<x/>"}}}
        """)!.AsObject();

    [Test]
    public void EqualStateHasNoDifferences() => Assert.That(Acceptance.Differences(State(), State(), "host", "client"), Is.Empty);

    [TestCase("bills.stove[0].suspended", "true", "bills.stove[0].suspended: host false, client true")]
    [TestCase("work.cook.Cooking", "0", "work.cook.Cooking: host 1, client 0")]
    [TestCase("jobs.cook.targets[0]", "\"(10, 0, 12)\"", "jobs.cook.targets[0]: host \"stove\", client \"(10, 0, 12)\"")]
    [TestCase("components.X.game", "\"<x a=\\\"1\\\"/>\"", "components.X.game: host \"<x/>\", client \"<x a=\\\"1\\\"/>\"")]
    public void DifferencesNameTheEntry(string path, string value, string expected)
    {
        var client = State();
        var parts = path.Replace("[", ".[").Split('.');
        JsonNode node = client;
        foreach (var part in parts[..^1])
            node = part.StartsWith('[') ? node[int.Parse(part[1..^1])]! : node[part]!;
        var last = parts[^1];
        if (last.StartsWith('[')) node[int.Parse(last[1..^1])] = JsonNode.Parse(value);
        else node[last] = JsonNode.Parse(value);
        Assert.That(Acceptance.Differences(State(), client, "host", "client"), Is.EqualTo(new[] { expected }));
    }

    private static JsonObject Loaded(JsonObject after) => new() { ["before"] = State(), ["after"] = after };

    [Test]
    public void AnUnchangedLoadPasses() => Assert.DoesNotThrow(() => Acceptance.AssertLoadedUnchanged(Loaded(State())));

    [Test]
    public void ALoadThatChangesAnEntryFailsNamingIt()
    {
        var after = State();
        after["work"]!["cook"]!["Cooking"] = 0;
        after["my_ledger"] = JsonNode.Parse("""{"steel":75}""");
        var failure = Assert.Throws<CaseFailure>(() => Acceptance.AssertLoadedUnchanged(Loaded(after)))!;
        Assert.That(failure.Message, Is.EqualTo("The save and load changed 2 entries: "
            + "work.cook.Cooking: before the save 1, after the load 0; "
            + "my_ledger: before the save missing, after the load {\"steel\":75}"));
    }

    [Test]
    public void SavedXmlDifferencesNameTheFirstLine()
    {
        var (host, client) = (State(), State());
        host["components"]!["X"]!["game"] = "<x>\r\n  <a>1</a>\r\n  <b>2</b>\r\n</x>";
        client["components"]!["X"]!["game"] = "<x>\r\n  <a>1</a>\r\n  <b>3</b>\r\n</x>";
        Assert.That(Acceptance.Differences(host, client, "host", "client"),
            Is.EqualTo(new[] { "components.X.game line 3: host \"  <b>2</b>\", client \"  <b>3</b>\"" }));
    }

    [TestCase("<x>\n  <a/>\n</x>", "<x>\n<a/>\n</x>", "components.X.game line 2: host \"  <a/>\", client \"<a/>\"")]
    [TestCase("<x>\n<a/> \n</x>", "<x>\n<a/>\n</x>", "components.X.game line 2: host \"<a/> \", client \"<a/>\"")]
    [TestCase("<x>\n<a/>\n</x>", "<x>\n<a/>\n</x>\n", "components.X.game line 4: host missing, client \"\"")]
    [TestCase("<x>\r\n<a/>\r\n</x>", "<x>\n<a/>\n</x>", "components.X.game: host \"<x>\\r\\n<a/>\\r\\n</x>\", client \"<x>\\n<a/>\\n</x>\"")]
    public void SavedXmlDifferingOnlyInWhitespaceIsReported(string hostXml, string clientXml, string expected)
    {
        var (host, client) = (State(), State());
        host["components"]!["X"]!["game"] = hostXml;
        client["components"]!["X"]!["game"] = clientXml;
        Assert.That(Acceptance.Differences(host, client, "host", "client"), Is.EqualTo(new[] { expected }));
    }

    [Test]
    public void NullAndMissingDiffer()
    {
        var (host, client) = (JsonNode.Parse("""{"jobs":{"cook":null}}"""), JsonNode.Parse("""{"jobs":{}}"""));
        Assert.That(Acceptance.Differences(host, client, "host", "client"), Is.EqualTo(new[] { "jobs.cook: host null, client missing" }));
    }

    [Test]
    public void DifferencesNameEntriesOnOnePeerOnly()
    {
        var client = State();
        client["designations"]!["tree"] = new JsonArray();
        client["bills"]!["stove"]!.AsArray().Add(JsonNode.Parse("""{"load_id":"Bill_CookMealSimple_2","suspended":false}"""));
        client["work"]!.AsObject().Remove("cook");
        Assert.That(Acceptance.Differences(State(), client, "host", "client"), Is.EqualTo(new[]
        {
            "bills.stove: host [{\"load_id\":\"Bill_CookMealSimple_1\",\"suspended\":false}], client "
                + "[{\"load_id\":\"Bill_CookMealSimple_1\",\"suspended\":false},{\"load_id\":\"Bill_CookMealSimple_2\",\"suspended\":false}]",
            "work.cook: host {\"Cooking\":1,\"Hauling\":3}, client missing",
            "designations.tree: host [\"CutPlant\"], client []",
        }));
    }

    [Test]
    public void AnsiColorsDoNotHideErrors() =>
        Assert.That(Acceptance.LoggedErrors("\u001b[31m01:00:00 ERROR boom\u001b[0m", []), Is.EqualTo(new[] { "01:00:00 ERROR boom" }));

    [Test]
    public void WithoutMarkersOnlyErrorLevelsCount()
    {
        var line = "01:00:01  INFO MpServerLog Error: No handler for packet Server_Cursor in state ClientLoading";
        Assert.That(Acceptance.LoggedErrors(line, []), Is.Empty);
    }

    [Test]
    public void UnknownErrorsFailTheRunButKnownOnesDoNot()
    {
        var report = new Report { Name = "Test", RunDir = "", Cases = [], Environment = [], Evidence = [] };
        var known = new KnownIssue("k", new("Server_Cursor"), "known");
        report.LogErrors.Add(new LogError("client", "Server_Cursor", known));
        Assert.That(report.Status, Is.EqualTo("PASS"));
        report.LogErrors.Add(new LogError("client", "ERROR other", null));
        Assert.That(report.Status, Is.EqualTo("FAIL"));
    }

    [Test]
    public void ABlockedBatchIsBlockedUnlessSomethingFailed()
    {
        var report = new Report { Name = "Test", RunDir = "", Cases = [], Environment = [], Evidence = [], Blocked = "no OnGUI" };
        Assert.That(report.Status, Is.EqualTo("BLOCKED"));
        report.LogErrors.Add(new LogError("client", "ERROR other", null));
        Assert.That(report.Status, Is.EqualTo("FAIL"));
    }

    [Test]
    public void ErrorStacksReadExceptionUnityAndTimestampedFrames()
    {
        string[] lines =
        [
            "01:00:00  INFO fine",
            // An exception inside the message, as Multiplayer's server logs it: [Ref …], then bare frames.
            "01:00:01  INFO MpServerLog Error: Exception ticking the server: System.NullReferenceException",
            "[Ref 2AF6A5FC]",
            "   at Multiplayer.Common.Networking.Packet.PacketWriter.BindRemaining(Byte[]& obj, Int32 maxLength) in MultiplayerCommon.dll:token 0x60003b2+0x0",
            "   (wrapper dynamic-method) Verse.Thing.Verse.Thing.Tick_Patch1(Verse.Thing)",
            // A plain Log.Error on the 1.7 .NET build, from a result's host.log: each frame carries the timestamp.
            "22:46:04 ERROR Anri started 10 jobs in one tick. newJob=DoBill (Job_1350)",
            "22:46:04    at Verse.Log.Error(String text) [0x20]",
            "22:46:04    at Verse.AI.Pawn_JobTracker.TryFindAndStartJob() [0x95]",
            "22:46:05  INFO next",
            // Unity's own stack, as Mono builds write it.
            "01:00:03 ERROR Something broke",
            "UnityEngine.StackTraceUtility:ExtractStackTrace ()",
            "Verse.Log:Error (string)",
            "MyMod.Comp:CompTick ()",
            "",
            "01:00:04 ERROR No stack",
            "01:00:05  INFO after",
        ];
        var errors = Acceptance.ErrorStacks(lines, ["INFO MpServerLog Error:"]);
        Assert.That(errors.Select(e => e.Line), Is.EqualTo(new[] { lines[1], lines[5], lines[9], lines[14] }));
        Assert.That(errors[0].Frames, Is.EqualTo(new[]
        {
            "at Multiplayer.Common.Networking.Packet.PacketWriter.BindRemaining(Byte[]& obj, Int32 maxLength) in MultiplayerCommon.dll:token 0x60003b2+0x0",
            "(wrapper dynamic-method) Verse.Thing.Verse.Thing.Tick_Patch1(Verse.Thing)",
        }));
        Assert.That(errors[1].Frames, Is.EqualTo(new[] { "at Verse.Log.Error(String text) [0x20]", "at Verse.AI.Pawn_JobTracker.TryFindAndStartJob() [0x95]" }));
        Assert.That(errors[2].Frames, Is.EqualTo(new[] { "UnityEngine.StackTraceUtility:ExtractStackTrace ()", "Verse.Log:Error (string)", "MyMod.Comp:CompTick ()" }));
        Assert.That(errors[3].Frames, Is.Empty);
        // A case matches known issues on the report's key, not on its first frame: the timestamped trace of the second
        // error and Unity's stack of the third give the report no frame.
        Assert.That(errors.Select(e => e.Key),
            Is.EqualTo(Acceptance.LoggedErrors(string.Join("\n", lines), ["INFO MpServerLog Error:"])));
        Assert.That(errors[1].Key, Is.EqualTo(lines[5]));
        Assert.That(errors[2].Key, Is.EqualTo(lines[9]));
    }
}
