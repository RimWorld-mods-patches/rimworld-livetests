using System.Collections.Generic;
using HarmonyLib;
using LudeonTK;
using Multiplayer.Client;
using Multiplayer.Common;
using UnityEngine;
using Verse;
using MP = Multiplayer.Client.Multiplayer;

namespace LiveTests;

// A synchronized command of the test mod carries the ID of the request that sent it, so its event names that request in
// every game. That goes for the case pack's synchronized methods too, which need nothing for it.
public static partial class Actions
{
    private const float HoldSeconds = 20f;

    private static bool commandsHooked;
    private static float heldSince = -1f;
    private static string[] heldCommands;

    private static void RegisterRequestIds()
    {
        var harmony = new Harmony("rwmt.live-tests.command-request-ids");
        // Multiplayer writes the context right before the arguments, and reads it right before it handles them.
        harmony.Patch(AccessTools.Method(typeof(SyncUtil), nameof(SyncUtil.WriteContext)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(SendRequestId)));
        harmony.Patch(AccessTools.Method(typeof(SyncMethod), nameof(SyncMethod.Handle)),
            prefix: new HarmonyMethod(typeof(Actions), nameof(CommandStarts)),
            finalizer: new HarmonyMethod(typeof(Actions), nameof(CommandEnds)));
    }

    private static bool IsTestMods(SyncMethod method) => method.method.DeclaringType?.Assembly == typeof(Actions).Assembly;

    private static void SendRequestId(SyncHandler handler, ByteWriter data)
    {
        if (handler is SyncMethod method && IsTestMods(method)) data.WriteString(RequestId ?? "");
    }

    private static void CommandStarts(SyncMethod __instance, ByteReader data)
    {
        if (IsTestMods(__instance)) RequestId = data.ReadString() is { Length: > 0 } id ? id : null;
    }

    private static void CommandEnds() => RequestId = null;

    /// <summary>
    /// For testing the harness only: holds this game back, as a slow connection does. Commands wait in it until one that
    /// its own player sent waits too. Then all of them run, in their order. It gives up with an error after 20 seconds.
    /// </summary>
    [DebugAction(Category, "Live: hold commands", allowedGameStates = AllowedGameStates.Playing)]
    public static void HoldCommands()
    {
        Require(MP.Client?.State == ConnectionStateEnum.ClientPlaying, "No playing connection");
        Require(heldSince < 0f, "This game is held back already");
        if (!commandsHooked)
        {
            new Harmony("rwmt.live-tests.hold-commands").Patch(
                AccessTools.Method(typeof(LongEventHandler), nameof(LongEventHandler.LongEventsUpdate)),
                postfix: new HarmonyMethod(typeof(Actions), nameof(ReleaseCommands)));
            commandsHooked = true;
        }
        heldCommands = null;
        heldSince = Time.realtimeSinceStartup;
        // Multiplayer's own switch: its timer stands still, and a command only runs at its tick.
        TickPatch.doSimulate = false;
        Emit("commands_held", new { timer = TickPatch.Timer });
    }

    /// <summary>
    /// The synchronized calls that waited when the last hold ended, in their order: "own" or "other" by the player who sent
    /// them. Null while the game is still held back, and after a hold that gave up.
    /// </summary>
    [DebugAction(Category, "Live: held commands", allowedGameStates = AllowedGameStates.Playing)]
    public static void HeldCommands() => Emit("held_commands", new { waited = heldCommands });

    // Every frame. A loop, not a lambda over ScheduledCommand (see RegisterModules).
    private static void ReleaseCommands()
    {
        if (heldSince < 0f) return;
        var waiting = new List<string>();
        if (MP.Client != null && MP.game != null && Current.Game != null)
            foreach (var tickable in TickPatch.AllTickables)
                foreach (var command in tickable.Cmds)
                    if (command.type == CommandType.Sync) waiting.Add(command.IsIssuedBySelf() ? "own" : "other");
        if (waiting.Contains("own")) heldCommands = waiting.ToArray();
        else if (Time.realtimeSinceStartup - heldSince < HoldSeconds) return;
        else Log.Error($"[LIVE] This game was held back for {HoldSeconds} s and its player sent no command");
        heldSince = -1f;
        TickPatch.doSimulate = true;
    }
}
