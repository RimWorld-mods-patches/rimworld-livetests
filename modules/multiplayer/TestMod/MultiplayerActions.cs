using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using LudeonTK;
using Multiplayer.API;
using Multiplayer.Client;
using Multiplayer.Client.Util;
using Multiplayer.Common;
using RimWorld;
using Verse;
using MP = Multiplayer.Client.Multiplayer;

namespace LiveTests;

// The multiplayer module: hosting, joining, Multiplayer's session state in the snapshot, and time control through
// Multiplayer's commands. The generic actions that change the game become synced methods, so they run on both peers.
public static partial class Actions
{
    /// <summary>The package ID of the mod this module drives.</summary>
    private const string MultiplayerPackageId = "rwmt.multiplayer";

    // A runner built with this module also runs one-game suites, whose games do not load Multiplayer: the module then
    // stays out of the way, and its actions are never called. Its registration is a method of its own, so the runtime
    // only resolves Multiplayer's types once it knows Multiplayer is loaded. No static field may have a Multiplayer type
    // either: RimWorld reads every static field's type at startup. That includes the fields the compiler caches a lambda
    // in, so module code loops over Multiplayer's objects rather than passing them to a lambda. StartWithoutMultiplayerTests
    // checks the built test mod for this.
    static partial void RegisterModules()
    {
        if (ModsConfig.IsActive(MultiplayerPackageId)) RegisterMultiplayer();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void RegisterMultiplayer()
    {
        Sync.RegisterSyncMethod(typeof(Actions), nameof(SpawnNamed));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(NameExisting));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(SpawnNamedPawn));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(MakeColonist));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(FinishResearch));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(MakeMap));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(MakeCaravan));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(NameWorldObject));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(NameColonyMap));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(FireMapIncident));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(FireWorldIncident));
        RequireSynchronized = message => Require(MP.ExecutingCmds, message);
        RequireInterface = message => Require(!MP.ExecutingCmds, message);
        SetSpeed = SendSpeed;
        SaveLoadRefusal = () => "A Multiplayer game reloads through a join point: use \"save reload\" (the module's), not \"save load\"";
        SnapshotFields.Add(MultiplayerSnapshot);
        new Harmony("rwmt.live-tests.commands").Patch(
            AccessTools.Method(typeof(ClientPlayingState), nameof(ClientPlayingState.HandleCommand)),
            prefix: new HarmonyMethod(typeof(Actions), nameof(CountCommand)));
        IgnoreHarnessConfigs();
        RegisterRequestIds();
        RegisterDesyncs();
        RegisterTimeSpeeds();
    }

    // The request of an action the runner may also invoke without one: a request file left by another action is not
    // this action's, so only this action's own keys are read.
    private static System.Text.Json.JsonElement OptionalRequest()
    {
        var path = System.Environment.GetEnvironmentVariable("LIVETEST_REQUEST");
        return string.IsNullOrEmpty(path) || !System.IO.File.Exists(path) ? default : Request();
    }

    // Set once per game process: a warm join keeps the host's and starts the client with a new one, as it starts the
    // client's mods with empty static fields.
    private static readonly string ProcessStamp = System.Guid.NewGuid().ToString("N");

    private static void MultiplayerSnapshot(System.Collections.Generic.Dictionary<string, object> snapshot)
    {
        snapshot["process_stamp"] = ProcessStamp;
        // A joining game is playing a moment before its world and maps have their clocks; until then it is loading.
        var playing = MP.Client?.State == ConnectionStateEnum.ClientPlaying && MP.game != null && Current.Game != null
            && MP.AsyncWorldTime != null && Find.Maps.All(m => m.AsyncTime() != null);
        snapshot["connected"] = playing;
        // Only the host runs a server; a client that joins before it accepts connections is turned away.
        snapshot["accepting"] = MP.LocalServer?.AcceptingConnections;
        // Whether the host sends its mod settings to joining clients, as it was hosted.
        snapshot["sync_configs"] = MP.LocalServer?.settings.syncConfigs;
        // A long event queued while ticking freezes the session until it ends: which one runs, by its text key.
        var longEvent = Traverse.Create(typeof(LongEventHandler)).Field("currentEvent").GetValue();
        snapshot["last_map_pause"] = lastMapPause;
        snapshot["last_map_time_comp"] = lastMapTimeComp;
        snapshot["long_event"] = longEvent == null ? null : Traverse.Create(longEvent).Field<string>("eventTextKey").Value ?? "";
        snapshot["desynced"] = MP.session?.desynced ?? false;
        // Only the client finds a desync; the host's game goes on reporting none. With an arbiter the server sends the
        // arbiter's random states to both, so the host can find one too.
        snapshot["desync"] = DesyncSnapshot();
        snapshot["players"] = PlayingUsernames();
        // Not one of the players: Multiplayer's own third game, which the host starts when it is hosted with one.
        snapshot["arbiter_playing"] = MP.session?.ArbiterPlaying ?? false;
        snapshot["arbiter_command"] = arbiterCommand;
        snapshot["player_id"] = MP.session?.playerId ?? -1;
        snapshot["simulating"] = TickPatch.Simulating;
        snapshot["timer"] = TickPatch.Timer;
        // What this game tells the server about its speed: the slowest game's frame time sets everyone's pace.
        snapshot["frame_ms"] = System.Math.Round(TickPatch.avgFrameTime, 1);
        snapshot["last_valid_tick"] = MP.game?.sync.lastValidTick ?? -1;
        // Counts every command this peer has received, so a case can tell that an action sent none.
        snapshot["received_commands"] = MP.session?.receivedCmds ?? -1;
        // The same, by command type, so a case can tell Multiplayer's own commands, such as the PlayerCount a view
        // change sends, from those an action caused.
        snapshot["received_command_types"] = MP.session == null ? null
            : MP.session != countedSession ? new Dictionary<string, int>()
            : commandTypes.OrderBy(p => p.Key).ToDictionary(p => p.Key, p => p.Value);
        // Only a joined game's tick is compared; a client still loading reports none.
        if (!playing) snapshot["game_tick"] = -1;
        snapshot["maps"] = !playing || MP.game == null || Current.Game == null ? null : Find.Maps.OrderBy(m => m.uniqueID)
            .Select(m => new { id = m.uniqueID, ticks = m.AsyncTime().mapTicks,
                speed = m.AsyncTime().DesiredTimeSpeed.ToString(), paused = m.AsyncTime().Paused,
                viewers = m.AsyncTime().CurrentPlayerCount,
                // Persistent sessions (synced dialogs such as a ritual or a trade) that hold this map's time.
                pausing_sessions = PausingSessions(m) }).ToArray();
        // What each colonist bar group's Dialogs button offers this player; empty for a spectator, who has no bar.
        snapshot["dialogs_button"] = playing ? DialogsButtonSnapshot() : null;
        // Forced pauses (a dialog, a joining player) count: the clock is stopped either way.
        snapshot["world_paused"] = !playing || MP.game == null ? (bool?)null
            : MP.AsyncWorldTime.ActualRateMultiplier(MP.AsyncWorldTime.DesiredTimeSpeed) == 0f;
        snapshot["rejoin_reconstructed"] = gameBeforeRejoin != null && Current.Game != null && !ReferenceEquals(gameBeforeRejoin, Current.Game);
        snapshot["reload_reconstructed"] = gameBeforeReload != null && Current.Game != null && !ReferenceEquals(gameBeforeReload, Current.Game);
        snapshot["snapshot_tick"] = MP.session?.dataSnapshot?.CachedAtTime ?? -1;
    }

    // Sorted usernames of the session's playing players, without the arbiter; a loop, not a lambda over PlayerInfo (see
    // RegisterModules).
    private static string[] PlayingUsernames()
    {
        if (MP.session == null) return null;
        var names = new List<string>();
        foreach (var player in MP.session.players)
            if (player.status == PlayerStatus.Playing && !player.IsArbiter) names.Add(player.username);
        return names.OrderBy(n => n).ToArray();
    }

    // A MultiplayerSession, but no static field may have that type (see RegisterModules).
    private static object countedSession;
    private static readonly Dictionary<string, int> commandTypes = new();

    // Counts each command this peer receives by type, from the first of its session on.
    private static void CountCommand(Multiplayer.Common.Networking.Packet.ServerCommandPacket packet)
    {
        if (MP.session != countedSession)
        {
            countedSession = MP.session;
            commandTypes.Clear();
        }
        var type = packet.type.ToString();
        commandTypes[type] = commandTypes.TryGetValue(type, out var count) ? count + 1 : 1;
    }

    // The type names of the sessions that pause this map; a loop, not a lambda over Session (see RegisterModules).
    private static string[] PausingSessions(Map map)
    {
        var names = new List<string>();
        foreach (var session in map.MpComp().sessionManager.AllSessions.Concat(MP.WorldComp.sessionManager.AllSessions))
            if (session.IsCurrentlyPausing(map)) names.Add(session.GetType().Name);
        return names.ToArray();
    }

    private static void SendSpeed(TimeSpeed speed)
    {
        Require(MP.Client?.State == ConnectionStateEnum.ClientPlaying, "No playing connection");
        if (speed == TimeSpeed.Paused)
            MP.Client.SendCommand(CommandType.PauseAll, ScheduledCommand.Global);
        else
        {
            foreach (var map in Find.Maps)
                MP.Client.SendCommand(CommandType.MapTimeSpeed, map.uniqueID, (byte)speed);
            MP.Client.SendCommand(CommandType.GlobalTimeSpeed, ScheduledCommand.Global, (byte)speed);
        }
    }

    /// <summary>
    /// Hosts the colony on port 30512. With {"sync_configs": true} the server sends the host's mod settings to a
    /// joining client, which then has to match them; by default it sends none. With {"desync_traces": true} the games
    /// record desync traces, with their stacks; the client's join must ask for them too. With {"multifaction": true} the
    /// game holds several colonies: a joining client is a spectator until it founds or takes one. {"async_time": false}
    /// runs every map at one speed; by default each has its own. With {"arbiter": true} Multiplayer runs its arbiter; the
    /// snapshot's arbiter_command then holds the arguments to start it with, which the runner does. The game pauses when a
    /// player joins and on a desync; letters never pause it, so a suite that wants a pause sends one.
    /// </summary>
    [DebugAction(Category, "Live: host", allowedGameStates = AllowedGameStates.Playing)]
    public static void Host()
    {
        var request = OptionalRequest();
        Require(MP.Client == null, "Already connected; refusing a second host request");
        var isObject = request.ValueKind == System.Text.Json.JsonValueKind.Object;
        var traces = isObject && Flag(request, "desync_traces");
        var arbiter = isObject && Flag(request, "arbiter");
        if (arbiter) HookArbiter();
        Require(Find.Maps.Count == 1, "Host requires a loaded one-map test colony");
        var settings = new ServerSettings
        {
            gameName = "Multiplayer API live tests", direct = true,
            directAddress = "127.0.0.1:30512", lan = false, steam = false,
            syncConfigs = isObject && Flag(request, "sync_configs"), debugMode = true, devModeScope = DevModeScope.Everyone,
            // The suites set the speed themselves: a threat letter, such as a map's ancient danger trigger, must not pause
            // a case's clock behind its back.
            desyncTraces = traces, pauseOnJoin = true, pauseOnDesync = true, pauseOnLetter = PauseOnLetter.Never,
            autosaveInterval = 0, autoJoinPoint = AutoJoinPointFlags.Autosave,
            multifaction = isObject && Flag(request, "multifaction"), arbiter = arbiter,
            // On unless the request turns it off.
            asyncTime = !(isObject && request.TryGetProperty("async_time", out var wanted) && wanted.ValueKind == System.Text.Json.JsonValueKind.False)
        };
        if (traces) TraceDesyncs();
        Require(HostWindow.HostProgrammatically(settings), "Host startup was rejected");
        Emit("host_requested", new
        {
            port = 30512, sync_configs = settings.syncConfigs, desync_traces = traces, multifaction = settings.multifaction,
            async_time = settings.asyncTime, arbiter,
        });
    }

    /// <summary>
    /// Joins the host on port 30512. {"configs": "accept"} or {"configs": "decline"} answers the window shown when the
    /// host syncs configs and this game's mod settings differ, and a join_configs event reports the comparison: decline
    /// connects anyway with this game's settings; accept saves the host's settings and reports, in "restart", what
    /// Multiplayer hands the game it restarts, for the runner to restart this one. {"desync_traces": true} records
    /// desync traces with their stacks, as the host's does; a restarted game must ask again.
    /// </summary>
    [DebugAction(Category, "Live: join", allowedGameStates = AllowedGameStates.Invalid)]
    public static void Join()
    {
        Require(MP.Client == null, "Already connected; refusing a second join request");
        var request = OptionalRequest();
        var isObject = request.ValueKind == System.Text.Json.JsonValueKind.Object;
        AnswerConfigs(isObject ? Str(request, "configs") : null);
        var traces = isObject && Flag(request, "desync_traces");
        if (traces) TraceDesyncs();
        ClientUtil.DoubleLongEvent(() =>
            ClientUtil.TryConnectWithWindow(ConnectorRegistry.LiteNet("127.0.0.1", 30512), false), "MpConnecting");
        Emit("join_requested", new { port = 30512, desync_traces = traces });
    }
}
