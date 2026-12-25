using System;
using System.Collections;
using HarmonyLib;
using Verse;

namespace LiveTests;

/// <summary>
/// RIMAPI looks for debug actions in every method of every loaded assembly, once to list them and again to run one, and
/// it does so on the game's main thread. Each scan is a frame of about 100 ms. Multiplayer takes such frames for a slow
/// player and slows the game down for everyone, so a suite that asked each game for its state about once a second ran
/// them at 37 ticks per second instead of 57. The test profiles remember what the scan found. RIMAPI still checks on every
/// run whether the action is allowed in the game's current state.
/// </summary>
internal static class ActionScanPatch
{
    private const string Service = "RIMAPI.Services.DebugActionService", Scan = "Discover";

    private static readonly RememberedScan Remembered = new();

    public static void Apply()
    {
        var type = AccessTools.TypeByName(Service);
        var scan = type == null ? null : AccessTools.Method(type, Scan);
        if (scan == null)
        {
            // An error, so the run fails: the pinned RIMAPI has the method, and a new pin without it must not bring the
            // slow games back unnoticed.
            Log.Error($"[LIVE] RIMAPI has no {Service}.{Scan}, so its scan for debug actions is not remembered and slows "
                + "the games down. Adapt or remove ActionScanPatch for this RIMAPI version");
            return;
        }
        new Harmony("rwmt.live-tests.action-scan").Patch(scan, postfix: new HarmonyMethod(typeof(ActionScanPatch), nameof(Remember)));
    }

    // The scan is an iterator: it does no work until its result is read, so not reading it is enough to skip it. Its
    // element type is private to RIMAPI, hence the object.
    private static void Remember(ref object __result) =>
        __result = Remembered.Get(AppDomain.CurrentDomain.GetAssemblies(), (IEnumerable)__result);
}
