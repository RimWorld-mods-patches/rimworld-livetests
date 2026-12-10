using System.Linq;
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
    static partial void RegisterModules()
    {
        Sync.RegisterSyncMethod(typeof(Actions), nameof(SpawnNamed));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(NameExisting));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(SpawnNamedPawn));
        Sync.RegisterSyncMethod(typeof(Actions), nameof(FinishResearch));
        RequireSynchronized = message => Require(MP.ExecutingCmds, message);
        RequireInterface = message => Require(!MP.ExecutingCmds, message);
        SetSpeed = SendSpeed;
        SnapshotFields.Add(MultiplayerSnapshot);
    }

    private static void MultiplayerSnapshot(System.Collections.Generic.Dictionary<string, object> snapshot)
    {
        var playing = MP.Client?.State == ConnectionStateEnum.ClientPlaying;
        snapshot["connected"] = playing;
        snapshot["desynced"] = MP.session?.desynced ?? false;
        snapshot["players"] = MP.session?.players.Where(p => p.status == PlayerStatus.Playing).Select(p => p.username).OrderBy(n => n).ToArray();
        snapshot["player_id"] = MP.session?.playerId ?? -1;
        snapshot["simulating"] = TickPatch.Simulating;
        snapshot["timer"] = TickPatch.Timer;
        snapshot["last_valid_tick"] = MP.game?.sync.lastValidTick ?? -1;
        // Counts every command this peer has received, so a case can tell that an action sent none.
        snapshot["received_commands"] = MP.session?.receivedCmds ?? -1;
        // Only a joined game's tick is compared; a client still loading reports none.
        if (!playing) snapshot["game_tick"] = -1;
        snapshot["maps"] = !playing || MP.game == null || Current.Game == null ? null : Find.Maps.OrderBy(m => m.uniqueID)
            .Select(m => new { id = m.uniqueID, ticks = m.AsyncTime().mapTicks,
                speed = m.AsyncTime().DesiredTimeSpeed.ToString(), paused = m.AsyncTime().Paused,
                viewers = m.AsyncTime().CurrentPlayerCount }).ToArray();
        // Forced pauses (a dialog, a joining player) count: the clock is stopped either way.
        snapshot["world_paused"] = !playing || MP.game == null ? (bool?)null
            : MP.AsyncWorldTime.ActualRateMultiplier(MP.AsyncWorldTime.DesiredTimeSpeed) == 0f;
        snapshot["rejoin_reconstructed"] = gameBeforeRejoin != null && Current.Game != null && !ReferenceEquals(gameBeforeRejoin, Current.Game);
        snapshot["reload_reconstructed"] = gameBeforeReload != null && Current.Game != null && !ReferenceEquals(gameBeforeReload, Current.Game);
        snapshot["snapshot_tick"] = MP.session?.dataSnapshot?.CachedAtTime ?? -1;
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

    [DebugAction(Category, "Live: host", allowedGameStates = AllowedGameStates.Playing)]
    public static void Host()
    {
        Require(MP.Client == null, "Already connected; refusing a second host request");
        Require(Find.Maps.Count == 1, "Host requires a loaded one-map test colony");
        var settings = new ServerSettings
        {
            gameName = "Multiplayer API live tests", direct = true,
            directAddress = "127.0.0.1:30512", lan = false, steam = false,
            syncConfigs = false, debugMode = true, devModeScope = DevModeScope.Everyone,
            desyncTraces = false, pauseOnJoin = true, pauseOnDesync = true,
            autosaveInterval = 0, autoJoinPoint = AutoJoinPointFlags.Autosave, asyncTime = true
        };
        Require(HostWindow.HostProgrammatically(settings), "Host startup was rejected");
        Emit("host_requested", new { port = 30512 });
    }

    [DebugAction(Category, "Live: join", allowedGameStates = AllowedGameStates.Invalid)]
    public static void Join()
    {
        Require(MP.Client == null, "Already connected; refusing a second join request");
        ClientUtil.DoubleLongEvent(() =>
            ClientUtil.TryConnectWithWindow(ConnectorRegistry.LiteNet("127.0.0.1", 30512), false), "MpConnecting");
        Emit("join_requested", new { port = 30512 });
    }
}
