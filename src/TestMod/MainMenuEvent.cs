using HarmonyLib;
using Verse;

namespace LiveTests;

/// <summary>
/// Reports main_menu each time the game gets to the main menu: after a player left a game, and also while a Multiplayer
/// client rejoins, which passes through the menu. It does not report the menu a game starts at, which comes before the
/// mods load. The report is the last thing the long event that left the game does, so a request after it finds the menu
/// ready.
/// </summary>
internal static class MainMenuEvent
{
    public static void Apply() => new Harmony("rwmt.live-tests.main-menu-event").Patch(
        AccessTools.Method(typeof(Root_Entry), nameof(Root_Entry.Start)),
        postfix: new HarmonyMethod(typeof(MainMenuEvent), nameof(AtMainMenu)));

    private static void AtMainMenu() => LongEventHandler.ExecuteWhenFinished(Actions.ReportMainMenu);
}
