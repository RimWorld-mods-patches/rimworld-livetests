using System;
using HarmonyLib;
using Multiplayer.Client;
using Verse;

namespace LiveTests;

// Who stops a map's clock: the stack of the last write of Paused to a map's time speed, and of the last time component
// made for a map, which starts paused. Commands are not the only writers; mods can be too.
public static partial class Actions
{
    private static readonly Harmony TimeSpeedHarmony = new("rwmt.live-tests.time-speed");
    private static string lastMapPause;
    private static string lastMapTimeComp;

    private static void RegisterTimeSpeeds()
    {
        TimeSpeedHarmony.Patch(AccessTools.PropertySetter(typeof(AsyncTimeComp), nameof(AsyncTimeComp.DesiredTimeSpeed)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(MapTimeSpeedSet)));
        TimeSpeedHarmony.Patch(AccessTools.Constructor(typeof(AsyncTimeComp), [typeof(Map), typeof(int)]),
            postfix: new HarmonyMethod(typeof(Actions), nameof(MapTimeCompMade)));
    }

    private static void MapTimeSpeedSet(TimeSpeed value)
    {
        if (value == TimeSpeed.Paused)
        {
            lastMapPause = $"tick {Find.TickManager?.TicksGame}: {Environment.StackTrace}";
        }
    }

    private static void MapTimeCompMade()
    {
        lastMapTimeComp = $"tick {Find.TickManager?.TicksGame}: {Environment.StackTrace}";
    }
}
