using System;
using System.Collections.Generic;
using System.Text.Json;
using LudeonTK;
using RimWorld;
using Verse;

namespace LiveTests;

// Saving a game and loading the save, as a player does from the menu, with the state groups a case asks for reported
// before the save and after the load. A mod that saves part of its state through Scribe, or none of it, loads back
// different, and the comparison names the entry.
public static partial class Actions
{
    private const string SaveLoadName = "LiveTests-SaveLoad";

    /// <summary>
    /// Why this game cannot save and load as one game, or null when it can. A module whose games share a session,
    /// such as multiplayer, names its own way.
    /// </summary>
    internal static Func<string> SaveLoadRefusal = () => null;

    /// <summary>The state request, the report before the save and the request's ID, until the load reports.</summary>
    internal static (JsonElement Request, Dictionary<string, object> Before, string RequestId)? PendingLoad;

    /// <summary>
    /// Pauses, reports the state groups "state" names (a request as the "state" action takes it, optional), saves the
    /// game in the run's profile and loads the save. Emits save_load_requested before the load starts, then loaded
    /// once the game has loaded, before it runs a tick, with "before" and "after": the same groups, with the tick.
    /// </summary>
    [DebugAction(Category, "Live: save load", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void SaveLoad()
    {
        var refusal = SaveLoadRefusal();
        Require(refusal == null, refusal);
        Require(PendingLoad == null, "A save and load is already under way");
        var request = Request();
        var state = request.TryGetProperty("state", out var value) ? value.Clone() : default;
        SetSpeed(TimeSpeed.Paused);
        PendingLoad = (state, StateOf(state), RequestId);
        GameDataSaveLoader.SaveGame(SaveLoadName);
        Emit("save_load_requested", new { tick = Find.TickManager.TicksGame });
        GameDataSaveLoader.CheckVersionAndLoadGame(SaveLoadName);
    }

    internal static void ReportLoaded()
    {
        if (PendingLoad is not { } pending) return;
        PendingLoad = null;
        Emit("loaded", new Dictionary<string, object> { ["before"] = pending.Before, ["after"] = StateOf(pending.Request) },
            pending.RequestId);
    }
}

/// <summary>Reports a load that <see cref="Actions.SaveLoad"/> asked for, as soon as the game has loaded.</summary>
public sealed class SaveLoadReport : GameComponent
{
    public SaveLoadReport(Game game)
    {
    }

    public override void LoadedGame() => Actions.ReportLoaded();
}
