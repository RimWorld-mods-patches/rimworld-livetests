using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LudeonTK;
using Multiplayer.Client;
using Verse;

namespace LiveTests;

// Multiplayer's arbiter: a third game without a window, which the host starts itself with its own profile folder and
// environment. The harness lets Multiplayer build the command line and hands it to the runner instead of starting it: the
// runner starts the arbiter from it with a profile, RIMAPI port, role and log of its own, and stops it with the others.
public static partial class Actions
{
    /// <summary>The arguments Multiplayer starts the arbiter with; null until a host with an arbiter has asked for it.</summary>
    private static string arbiterCommand;
    private static bool arbiterHooked;

    private static void HookArbiter()
    {
        if (arbiterHooked) return;
        var start = AccessTools.Method("Multiplayer.Client.HostUtil:StartArbiter");
        Require(start != null, "Multiplayer has no HostUtil.StartArbiter; the arbiter option needs an update for this build");
        new Harmony("rwmt.live-tests.arbiter").Patch(start, transpiler: new HarmonyMethod(typeof(Actions), nameof(HandOverArbiter)));
        arbiterHooked = true;
    }

    private static IEnumerable<CodeInstruction> HandOverArbiter(IEnumerable<CodeInstruction> instructions)
    {
        var processStart = AccessTools.Method(typeof(Process), nameof(Process.Start), [typeof(string), typeof(string)]);
        var replaced = 0;
        foreach (var instruction in instructions)
        {
            if (instruction.operand is MethodInfo method && method == processStart)
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.Method(typeof(Actions), nameof(KeepArbiterCommand));
                replaced++;
            }
            yield return instruction;
        }
        Require(replaced == 1, $"Multiplayer's StartArbiter starts {replaced} processes with a path and arguments, not one");
    }

    // In place of Process.Start. Multiplayer only keeps the process to kill it when the session ends, and takes null.
    private static Process KeepArbiterCommand(string path, string arguments)
    {
        arbiterCommand = arguments;
        return null;
    }

    /// <summary>
    /// What this game holds, to compare games with: the game's tick, and each map's ID, tile, size, ticks and pawns (ID,
    /// name, kind, faction, position and health). Equal in every game of a session once the game is paused.
    /// Without a game to read, such as while the client joins again, the tick is -1 and the maps are null.
    /// </summary>
    [DebugAction(Category, "Live: game report", allowedGameStates = AllowedGameStates.Invalid)]
    public static void GameReport()
    {
        var ready = GameReady;
        Emit("game_report", new
        {
            game_tick = ready ? Find.TickManager.TicksGame : -1,
            maps = !ready ? null : Find.Maps.OrderBy(m => m.uniqueID).Select(m => new
            {
                id = m.uniqueID, tile = m.Tile.ToString(), size = m.Size.ToString(), ticks = m.AsyncTime()?.mapTicks,
                pawns = m.mapPawns.AllPawnsSpawned.OrderBy(p => p.thingIDNumber).Select(p => new
                {
                    id = p.thingIDNumber, name = p.Name?.ToStringFull, kind = p.kindDef.defName, faction = p.Faction?.loadID,
                    position = p.Position.ToString(), health = Math.Round(p.health.summaryHealth.SummaryHealthPercent, 4),
                }).ToArray(),
            }).ToArray(),
        });
    }

    /// <summary>
    /// For testing the harness only: queues a long event with a label on this game alone, as a map's generation does. A
    /// game that waits for its loading window and never draws one stops there; any other runs it at once.
    /// </summary>
    [DebugAction(Category, "Live: long event", allowedGameStates = AllowedGameStates.Playing)]
    public static void LabelledLongEvent()
    {
        LongEventHandler.QueueLongEvent(() => Emit("long_event_ran", new { }), "GeneratingMap", false, null);
        Emit("long_event_queued", new { });
    }
}
