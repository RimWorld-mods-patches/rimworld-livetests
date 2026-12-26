using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using LudeonTK;
using Multiplayer.Client;
using Multiplayer.Client.AsyncTime;
using RimWorld;
using RimWorld.Planet;
using Verse;
using MP = Multiplayer.Client.Multiplayer;

namespace LiveTests;

// The Dialogs button Multiplayer draws under a group of the colonist bar, a map's colonists or a caravan's: it lists the
// open sessions of that group, such as a caravan split, and brings back a window the player closed.
public static partial class Actions
{
    private sealed class BarGroup
    {
        public Map Map;
        public Caravan Caravan;
        public List<FloatMenuOption> Options;
        public string Name => Caravan != null ? WorldObjectName(Caravan) : MapName(Map) ?? "map " + Map?.uniqueID;
    }

    // Private to Multiplayer: what the button lists for a group. Null in a build that has it no more, or in another form:
    // every snapshot asks for it, and calling a changed method would fail them all.
    private static MethodInfo DialogsButtonOptions() =>
        AccessTools.Method(typeof(ColonistBarTimeControl), "GetBlockingWindowOptions", [typeof(ColonistBar.Entry), typeof(ITickable)])
            is { IsStatic: true } method && method.ReturnType == typeof(List<FloatMenuOption>) ? method : null;

    // Each group on this player's colonist bar with what its button offers; without options no button is drawn.
    private static List<BarGroup> BarGroups()
    {
        var groups = new List<BarGroup>();
        // Multiplayer hides a spectator's bar, and the game hides everyone's in a window that is too small.
        var bar = Find.ColonistBar;
        if (MP.RealPlayerFaction == MP.WorldComp.spectatorFaction
            || !(bool)AccessTools.PropertyGetter(typeof(ColonistBar), "Visible").Invoke(bar, null)) return groups;
        var offered = DialogsButtonOptions();
        Require(offered != null, "This Multiplayer has no ColonistBarTimeControl.GetBlockingWindowOptions(Entry, ITickable), "
            + "which lists what the button offers");
        var group = -1;
        foreach (var entry in bar.Entries)
        {
            // As the button does, which asks for the first entry of each group.
            if (entry.group == group) continue;
            group = entry.group;
            groups.Add(new BarGroup
            {
                Map = entry.map, Caravan = entry.map == null ? entry.pawn?.GetCaravan() : null,
                Options = (List<FloatMenuOption>)offered.Invoke(null,
                    [entry, entry.map == null ? MP.AsyncWorldTime : (object)entry.map.AsyncTime()]),
            });
        }
        return groups;
    }

    // Null rather than an error without that method, so that the suites that don't need the button still run.
    private static object DialogsButtonSnapshot() => DialogsButtonOptions() == null ? null : BarGroups().Select(g => new
    {
        group = g.Name, map = g.Map?.uniqueID ?? -1,
        options = g.Options.Select(o => new { text = o.Label, keys = OptionKeys(o.Label), disabled = o.Disabled }).ToArray(),
    }).ToArray();

    /// <summary>
    /// Opens a window from the Dialogs button on this peer, as a player's clicks on it and on an option do: the button
    /// of the caravan "world_object", or of the map named "map", by default the home map. "pick" is the label key of
    /// the option, and "text" tells apart options of the same key. It reports the windows this opened. The snapshot's
    /// dialogs_button lists every group's options and their keys.
    /// For example {"world_object": "caravan", "pick": "MpCaravanSplittingSession"}.
    /// </summary>
    [DebugAction(Category, "Live: dialogs button", allowedGameStates = AllowedGameStates.Playing)]
    public static void DialogsButton()
    {
        RequireInterface("Open a dialog from the interface, like a player");
        Require(MP.Client != null && MP.game != null, "No Multiplayer game is running");
        var request = Request();
        var worldObject = Str(request, "world_object");
        Require(worldObject == null || Str(request, "map") == null, "Give \"world_object\" or \"map\", not both");
        var caravan = worldObject == null ? null : NamedWorldObject(worldObject);
        var map = worldObject == null ? MapByName(Str(request, "map")) : null;
        var groups = BarGroups();
        var group = groups.FirstOrDefault(g => caravan != null ? g.Caravan == caravan : g.Map == map);
        Require(group != null, $"This player's colonist bar has no group for {worldObject ?? MapName(map) ?? "map " + map.uniqueID}; "
            + $"its groups are: {LabelledOptions.Names(groups.Select(g => g.Name))}");
        var option = group.Options[PickOption(request, group.Options.Select(o => o.Label).ToArray(), $"on the Dialogs button of {group.Name}")];
        Require(!option.Disabled, $"\"{option.Label}\" is disabled");
        var before = Find.WindowStack.Windows.ToList();
        option.Chosen(colonistOrdering: false, null);
        Emit("dialogs_button", new
        {
            group = group.Name, picked = option.Label,
            opened = Find.WindowStack.Windows.Except(before).Select(w => w.GetType().FullName).ToArray(),
        });
    }
}
