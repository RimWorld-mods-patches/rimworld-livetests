using HarmonyLib;
using LudeonTK;
using Multiplayer.Client;
using Multiplayer.Client.Desyncs;
using Verse;
using MP = Multiplayer.Client.Multiplayer;

namespace LiveTests;

// What Multiplayer reports when the peers desync. Without an arbiter only the client finds a desync: it compares the
// host's random states with its own, opens the desync window with its own traces, and the server asks the host for the host's
// traces, which the window receives a moment later. The test mod keeps both as the window gets them, so a closed
// window loses nothing.
public static partial class Actions
{
    // A MultiplayerSession, but no static field may have that type (see RegisterModules).
    private static object desyncSession;
    private static Desync desync;

    private sealed class Desync
    {
        public string Message;
        public int Timer;
        public int LastValidTick;
        public int DiffAt;
        public string LocalTraces;
        public string HostTraces;
    }

    private static void RegisterDesyncs()
    {
        // The arbiter makes no join request that could ask for traces.
        if (System.Environment.GetEnvironmentVariable("LIVETEST_DESYNC_TRACES") == "1") TraceDesyncs();
        Sync.RegisterSyncMethod(typeof(Actions), nameof(DesyncOnHost));
        var harmony = new Harmony("rwmt.live-tests.desyncs");
        harmony.Patch(AccessTools.Constructor(typeof(DesyncedWindow), [typeof(string), typeof(SaveableDesyncInfo)]),
            postfix: new HarmonyMethod(typeof(Actions), nameof(DesyncWindowOpened)));
        harmony.Patch(AccessTools.Method(typeof(DesyncedWindow), nameof(DesyncedWindow.HandleHostDesyncInfo)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(HostTracesReceived)));
    }

    // The traces are formatted at once: Multiplayer returns an opinion's trace items to a pool when it clears it.
    private static void DesyncWindowOpened(string text, SaveableDesyncInfo desyncInfo)
    {
        desyncSession = MP.session;
        desync = new Desync
        {
            Message = text,
            Timer = desyncInfo.local.startTick,
            LastValidTick = MP.game?.sync.lastValidTick ?? -1,
            DiffAt = desyncInfo.diffAt,
            LocalTraces = Traverse.Create(desyncInfo).Method("GetLocalTraces").GetValue<string>(),
        };
    }

    private static void HostTracesReceived(SaveableDesyncInfo.HostInfo hostInfo)
    {
        if (desync != null && desyncSession == MP.session) desync.HostTraces = hostInfo?.Traces ?? "No host traces";
    }

    private static Desync CurrentDesync() => desyncSession == MP.session ? desync : null;

    // In the snapshot: null until this peer's game finds a desync in its session.
    private static object DesyncSnapshot() => CurrentDesync() is { } d
        ? new { message = d.Message, timer = d.Timer, last_valid_tick = d.LastValidTick, diff_at = d.DiffAt,
            host_traces_received = d.HostTraces != null }
        : null;

    // Records traces on every game: desync traces in the server settings, read once the game is hosted, and
    // Multiplayer's slow tracing mode, which keeps each trace's stack (the default keeps none). The mode is this game's
    // own setting, set in memory only, so a game that restarts reads the default again and must be set again.
    private static void TraceDesyncs()
    {
        MP.settings.desyncTracingMode = DesyncTracingMode.Slow;
    }

    /// <summary>
    /// The traces of the desync this game found: its own and the host's (null until they arrive), around the first
    /// trace whose hash differs (diff_at).
    /// </summary>
    [DebugAction(Category, "Live: desync traces", allowedGameStates = AllowedGameStates.Playing)]
    public static void DesyncTraces()
    {
        var d = CurrentDesync();
        Require(d != null, "This game has found no desync in its session");
        Emit("desync_traces", new { message = d.Message, timer = d.Timer, last_valid_tick = d.LastValidTick,
            diff_at = d.DiffAt, local_traces = d.LocalTraces, host_traces = d.HostTraces });
    }

    /// <summary>
    /// For testing the harness only: a synced call that draws one random number on the host and none on the client,
    /// so the next sync check finds a desync.
    /// </summary>
    [DebugAction(Category, "Live: desync on host", allowedGameStates = AllowedGameStates.Playing)]
    public static void DesyncOnHostRequest()
    {
        RequireInterface("The desync is requested from the interface");
        DesyncOnHost();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static void DesyncOnHost()
    {
        RequireSynchronized("The desync must run as a command");
        if (MP.LocalServer != null) _ = Rand.Value;
        Emit("desync_forced", new { host = MP.LocalServer != null });
    }
}
