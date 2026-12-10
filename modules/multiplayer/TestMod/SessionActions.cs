using System.Linq;
using LudeonTK;
using Multiplayer.Client;
using Multiplayer.Common;
using RimWorld;
using Verse;
using MP = Multiplayer.Client.Multiplayer;

namespace LiveTests;

// Reload through a production join point, rejoin and disconnect. The snapshot reports whether a reload or rejoin built
// a fresh Game.
public static partial class Actions
{
    private static Game gameBeforeRejoin;
    private static Game gameBeforeReload;

    [DebugAction(Category, "Live: arm reload", allowedGameStates = AllowedGameStates.Playing)]
    public static void ArmReload()
    {
        gameBeforeReload = Current.Game;
        Emit("reload_armed", new { });
    }

    [DebugAction(Category, "Live: save reload", allowedGameStates = AllowedGameStates.Playing)]
    public static void SaveReload()
    {
        Require(MP.LocalServer != null, "The host requests the production join point");
        Require(Find.Maps.All(m => m.AsyncTime().Paused), "Pause every map before local reload");
        Autosaving.SendAutosavingRequest(JoinPointRequestReason.Save);
        Emit("reload_requested", new { });
    }

    // A desynced client may rejoin too, as Multiplayer's desync window offers: the rejoin clears the desync.
    [DebugAction(Category, "Live: rejoin", allowedGameStates = AllowedGameStates.Playing)]
    public static void Rejoin()
    {
        Require(MP.LocalServer == null, "Only the remote client may rejoin");
        Require(MP.Client != null, "A connection is required");
        gameBeforeRejoin = Current.Game;
        Rejoiner.DoRejoin();
        Emit("rejoin_requested", new { });
    }

    [DebugAction(Category, "Live: disconnect", allowedGameStates = AllowedGameStates.Playing)]
    public static void Disconnect()
    {
        Require(MP.LocalServer == null && MP.Client != null, "Disconnect only the remote test peer");
        // Use the normal scene transition; leaving MP map data in a play scene is invalid.
        GenScene.GoToMainMenu();
        Emit("disconnected", new { });
    }
}
