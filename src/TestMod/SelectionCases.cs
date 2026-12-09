using System.Linq;
using LudeonTK;
using RimWorld;
using Verse;

namespace LiveTests;

// What a player has selected. Each peer has its own selection, as each player does: selecting is never synchronized,
// and a mod that acts on the selection acts on that peer's.
public static partial class Actions
{
    /// <summary>
    /// Replaces this peer's selection with the named things in "things", in order; an empty list clears it.
    /// For example {"things": ["cook"]}.
    /// </summary>
    [DebugAction(Category, "Live: select", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void Select()
    {
        RequireInterface("Select from the interface, like a player");
        var names = Request().GetProperty("things").EnumerateArray().Select(n => n.GetString()).ToList();
        var things = names.Select(NamedThing).ToList();
        foreach (var (name, thing) in names.Zip(things, (n, t) => (n, t)))
            Require(thing is { Spawned: true }, $"{name} is not spawned, so it cannot be selected");
        Find.Selector.ClearSelection();
        foreach (var thing in things)
            Find.Selector.Select(thing, playSound: false, forceDesignatorDeselect: false);
        Emit("selected", new { selected = Selected() });
    }

    // Things by name, other selections (zones, plans) by their text. Null outside a game.
    private static string[] Selected() => Current.ProgramState != ProgramState.Playing ? null
        : Find.Selector.SelectedObjects.Select(o => o is Thing thing ? ThingName(thing) : o.ToString()).ToArray();
}
