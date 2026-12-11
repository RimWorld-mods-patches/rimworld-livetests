using System.Linq;
using LudeonTK;
using RimWorld.Planet;
using Verse;

namespace LiveTests;

// What a player looks at: a map or the world. Each peer has its own view, as each player does, and switching it is never
// synchronized. A mod that reads the viewed map (Find.CurrentMap) inside the game tick then reads a different map on
// each peer.
public static partial class Actions
{
    /// <summary>
    /// Switches this peer's view to the map named "map", or the map whose unique ID is "map_id" (such as a quest site's),
    /// or the home map without either, as a click on the map's tab does; or to the world with "world": true. For example
    /// {"map": "B"}. The snapshot reports each peer's view and current map.
    /// With the multiplayer module, Multiplayer reports the change to the server with its own PlayerCount command, which
    /// counts the players looking at each map; it sends no other.
    /// </summary>
    [DebugAction(Category, "Live: view", allowedGameStates = AllowedGameStates.Playing)]
    public static void View()
    {
        RequireInterface("Switch the view from the interface, like a player");
        var request = Request();
        var world = Flag(request, "world");
        var byId = request.TryGetProperty("map_id", out _);
        var id = Int(request, "map_id", -1);
        Require(new[] { world, Str(request, "map") != null, byId }.Count(given => given) <= 1,
            "Give one of \"map\", \"map_id\" and \"world\"");
        if (world) Require(CameraJumper.TryShowWorld() && WorldRendererUtility.WorldSelected, "The world did not show");
        else
        {
            var map = !byId ? MapByName(Str(request, "map")) : Find.Maps.FirstOrDefault(m => m.uniqueID == id);
            Require(map != null, $"No map with ID {id}");
            CameraJumper.TryJump(map.Center, map, CameraJumper.MovementMode.Cut);
            Require(Find.CurrentMap == map, $"The view stayed on map {Find.CurrentMap?.uniqueID}, not {map.uniqueID}");
        }
        // Multiplayer reports a change to or from the world when it next reads the render mode, a frame later at most.
        Emit("view_requested", new { world, map = world ? -1 : Find.CurrentMap.uniqueID });
    }

    // "world" or "map": what this peer shows. Null outside a game.
    private static string ViewKind() => Current.ProgramState != ProgramState.Playing ? null
        : WorldRendererUtility.WorldSelected ? "world" : "map";
}
