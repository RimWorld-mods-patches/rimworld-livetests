using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace LiveTests;

// Caravans and other objects on the world map. They are named like things, so that press and gui can use them and
// inspect and state report what they save.
public static partial class Actions
{
    /// <summary>
    /// Forms "name", a caravan of the named pawns in "pawns", at once, on every peer: they leave their map with what they
    /// wear, hold and carry, and the caravan stands on that map's tile. No supplies are packed. The pawns must be on one
    /// map and belong to the colony of the player who asks, whose faction owns the caravan; one of them must be able to
    /// own a caravan, as a free colonist can. For example {"name": "caravan", "pawns": ["walker", "cook"]}.
    /// </summary>
    [DebugAction(Category, "Live: caravan", allowedGameStates = AllowedGameStates.Playing)]
    public static void CaravanRequest()
    {
        var request = Request();
        Require(request.TryGetProperty("pawns", out var list) && list.ValueKind == JsonValueKind.Array, "\"pawns\" lists the named pawns to send");
        var pawns = Names(list).ToArray();
        // Refused here, where the runner sees the failure, rather than inside the command.
        CaravanPawns(Str(request, "name"), pawns);
        MakeCaravan(Str(request, "name"), pawns);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void MakeCaravan(string name, string[] pawnNames)
    {
        RequireSynchronized("Forming a caravan must be synchronized");
        var pawns = CaravanPawns(name, pawnNames);
        var tile = pawns[0].Map.Tile;
        // As pawns who walked off the map. With the map's own tile as the direction, the caravan stays there.
        var caravan = CaravanExitMapUtility.ExitMapAndCreateCaravan(pawns, Faction.OfPlayer, tile, tile, PlanetTile.Invalid, sendMessage: false);
        Require(caravan != null, $"The game formed no caravan at tile {tile}");
        Named.worldObjects[name] = caravan.ID;
        Emit("caravan_formed", new { name, id = caravan.ID, tile = (int)caravan.Tile, faction = caravan.Faction.GetUniqueLoadID(), pawns = pawnNames });
    }

    private static List<Pawn> CaravanPawns(string name, string[] pawnNames)
    {
        RequireNewWorldObjectName(name);
        Require(pawnNames.Length > 0, "A caravan needs a pawn");
        var pawns = pawnNames.Select(NamedPawn).ToList();
        foreach (var (pawnName, pawn) in pawnNames.Zip(pawns, (n, p) => (n, p)))
        {
            Require(pawn.Spawned, $"{pawnName} is not on a map");
            Require(pawn.Map == pawns[0].Map, $"{pawnName} is not on the same map as {pawnNames[0]}");
            Require(pawn.Faction == Faction.OfPlayer || pawn.HostFaction == Faction.OfPlayer, $"{pawnName} does not belong to this player's colony");
        }
        Require(pawns.Any(p => CaravanUtility.IsOwner(p, Faction.OfPlayer)), $"None of {string.Join(", ", pawnNames)} can own a caravan");
        return pawns;
    }

    /// <summary>
    /// Names an existing world object on every peer: the one of def "def" (a WorldObjectDef, such as Site) added to the
    /// world last on the peer that asks, only among those on the tile of the named world object "at", when given. The
    /// name goes with the object's ID, so when a mod made the object on one peer only, or under another ID, the peers'
    /// reports differ. Fails when that object already has a name, as when the case made no new one.
    /// For example {"name": "site", "def": "Site", "at": "caravan"}.
    /// </summary>
    [DebugAction(Category, "Live: name world object", allowedGameStates = AllowedGameStates.Playing)]
    public static void NameWorldObjectRequest()
    {
        var request = Request();
        var name = Str(request, "name");
        RequireNewWorldObjectName(name);
        var def = DefDatabase<WorldObjectDef>.GetNamedSilentFail(Str(request, "def") ?? "");
        Require(def != null, $"Unknown world object def {Str(request, "def")}; is its mod loaded?");
        var at = Str(request, "at");
        var near = at == null ? null : NamedWorldObject(at);
        var found = Find.WorldObjects.AllWorldObjects.LastOrDefault(o => o.def == def && (near == null || o.Tile == near.Tile));
        Require(found != null, $"No {def.defName} {(at == null ? "in the world" : $"on the tile of {at}")}");
        var taken = Named.worldObjects.FirstOrDefault(p => p.Value == found.ID).Key;
        Require(taken == null, $"The last {def.defName} added{(at == null ? "" : $" on the tile of {at}")} is already named {taken}");
        NameWorldObject(name, found.ID);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void NameWorldObject(string name, int id)
    {
        RequireSynchronized("Naming must be synchronized");
        RequireNewWorldObjectName(name);
        Named.worldObjects[name] = id;
        // A peer without the object still takes the name, and reports it missing.
        var named = WorldObjectById(id);
        Emit("world_object_named", new { name, id, exists = named != null, def = named?.def.defName, tile = named == null ? -1 : (int)named.Tile });
    }

    private static void RequireNewWorldObjectName(string name)
    {
        Require(name != null, "The request is missing the world object's name");
        Require(!Named.worldObjects.ContainsKey(name), $"A world object named {name} already exists");
    }

    private static WorldObject WorldObjectById(int id) => Find.WorldObjects.AllWorldObjects.FirstOrDefault(o => o.ID == id);

    private static WorldObject NamedWorldObject(string name)
    {
        Require(Named.worldObjects.TryGetValue(name, out var id),
            $"No world object named {name}; the named ones are: {LabelledOptions.Names(Named.worldObjects.Keys)}");
        var found = WorldObjectById(id);
        Require(found != null, $"The world object named {name} is gone, or was never on this peer");
        return found;
    }

    // A named world object by its name, any other by def and ID.
    private static string WorldObjectName(WorldObject worldObject) =>
        Named.worldObjects.FirstOrDefault(p => p.Value == worldObject.ID).Key ?? $"{worldObject.def.defName}#{worldObject.ID}";

    // What a named world object saves, and a caravan's members by name.
    private static object WorldObjectReport(int id)
    {
        var found = WorldObjectById(id);
        return new
        {
            id, exists = found != null, def = found?.def.defName, tile = found == null ? -1 : (int)found.Tile,
            faction = found?.Faction?.GetUniqueLoadID(), pawns = (found as Caravan)?.PawnsListForReading.Select(ThingName).ToArray(),
            saved = found == null ? null : Scribe.saver.DebugOutputFor(found),
        };
    }

    private static object WorldObjectState(string name)
    {
        Require(Named.worldObjects.TryGetValue(name, out var id), $"No world object named {name}");
        return WorldObjectReport(id);
    }

    // What a press or gui request names: "world_object", or otherwise "thing".
    private static (string Name, ISelectable Target) TargetOf(JsonElement request) => Str(request, "world_object") is { } name
        ? (name, NamedWorldObject(name))
        : (Str(request, "thing"), NamedThing(Str(request, "thing")));

    // The same, when a player could click it now. A world object needs no view: selecting it shows the world.
    private static (string Name, ISelectable Target) ClickableTargetOf(JsonElement request)
    {
        var (name, target) = TargetOf(request);
        if (target is WorldObject) return (name, target);
        Require(target is Thing { Spawned: true }, $"{name} is not spawned");
        Require(!WorldRendererUtility.WorldSelected && Find.CurrentMap != null,
            $"{name} is on a map and this peer looks at the world; switch it to a map with \"view\" first");
        return (name, target);
    }

    private static string DefName(ISelectable target) => target is WorldObject worldObject ? worldObject.def.defName : ((Thing)target).def.defName;

    // The thing's or world object's comp of this type, by full name; null when it has none.
    private static object CompOf(ISelectable target, string typeName) => target is WorldObject worldObject
        ? worldObject.AllComps.FirstOrDefault(c => c.GetType().FullName == typeName)
        : (target as ThingWithComps)?.AllComps.FirstOrDefault(c => c.GetType().FullName == typeName);

    // Selects it alone, as a player's click does: a world object on the world, which this peer then looks at.
    private static void SelectAlone(ISelectable target)
    {
        if (target is WorldObject worldObject)
        {
            CameraJumper.TryJumpAndSelect(worldObject, CameraJumper.MovementMode.Cut);
            Require(WorldRendererUtility.WorldSelected && Find.WorldSelector.SingleSelectedObject == worldObject,
                $"The world did not select {worldObject}");
            return;
        }
        Find.Selector.ClearSelection();
        Find.Selector.Select(target, playSound: false, forceDesignatorDeselect: false);
    }

    // Opens the selected target's inspect tab, as a click on it does. The world has an inspect pane of its own.
    private static InspectTabBase OpenTab(ISelectable target, Type type)
    {
        if (target is not WorldObject) return InspectPaneUtility.OpenTab(type);
        // An open main tab, such as research, hides the pane.
        Find.MainTabsRoot.EscapeCurrentTab(playSound: false);
        var pane = Find.World.UI.inspectPane;
        var tab = pane.CurTabs?.FirstOrDefault(type.IsInstanceOfType);
        if (tab == null || pane.OpenTabType == tab.GetType()) return tab;
        tab.OnOpen();
        pane.OpenTabType = tab.GetType();
        return tab;
    }
}
