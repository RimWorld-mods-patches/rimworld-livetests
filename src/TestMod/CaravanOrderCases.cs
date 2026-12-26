using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace LiveTests;

// Orders to a caravan on the world map, given as a player's right click gives them: on a tile, or an option of a world
// object's menu, such as an attack. Multiplayer must turn each into a command.
public static partial class Actions
{
    // The options that dev mode adds, which put the caravan there at once. The game does not translate this text.
    private const string DevOptionSuffix = " (Dev: instantly)";

    /// <summary>
    /// Orders the named caravan "caravan" to travel, from the interface of the player who asks, who then looks at the
    /// world with the caravan selected. It goes to one of these: the tile with the ID "tile"; with "neighbour": true, the
    /// free tile next to it with the lowest ID, one it can reach with no world object on it; or the tile of the named world
    /// object "to". With "to", "pick" chooses an arrival action: the option of the object's right-click menu whose
    /// label is the translation of that key ("text", when given, must also be in the label). Without "pick" the caravan
    /// only goes to the object's tile. Dev mode's instant options are never offered. An option that asks first, such as an
    /// attack on a neutral settlement, opens its dialog, which "opened" reports, and gives the order once it is confirmed.
    /// The action fails when the caravan belongs to another colony, has no path there, or is not offered the option.
    /// "arrivals" is how often the caravan had arrived before the order; the snapshot's caravans count on from it.
    /// For example {"caravan": "caravan", "to": "base", "pick": "AttackSettlement"}.
    /// </summary>
    [DebugAction(Category, "Live: send caravan", allowedGameStates = AllowedGameStates.Playing)]
    public static void SendCaravan()
    {
        RequireInterface("Send a caravan from the interface, like a player");
        var request = Request();
        var name = Str(request, "caravan");
        Require(name != null, "Say which named caravan to send with \"caravan\"");
        var caravan = NamedWorldObject(name) as Caravan;
        Require(caravan != null, $"{name} is not a caravan");
        Require(caravan.IsPlayerControlled, $"{name} belongs to {caravan.Faction?.Name ?? "no faction"}, not to this player's colony");
        var to = Str(request, "to");
        var neighbour = Flag(request, "neighbour");
        var hasTile = request.TryGetProperty("tile", out var tileValue) && tileValue.ValueKind != JsonValueKind.Null;
        Require((to != null ? 1 : 0) + (neighbour ? 1 : 0) + (hasTile ? 1 : 0) == 1,
            "Say where to send the caravan with one of \"tile\", \"neighbour\" and \"to\"");
        var pick = Str(request, "pick");
        Require(pick == null || to != null, "\"pick\" chooses an arrival action at a world object, named with \"to\"");
        var target = to == null ? null : NamedWorldObject(to);
        var tile = target != null ? target.Tile
            : neighbour ? FreeNeighbourOf(caravan) : new PlanetTile(Int(request, "tile", -1), caravan.Tile.Layer);
        Require(tile.Valid && tile.tileId < tile.Layer.TilesCount, $"There is no tile {tile.tileId}");
        // The game would send the caravan to the nearest tile it can reach, or drop the order without a word.
        Require(caravan.CanReach(tile), $"{name} has no path from tile {caravan.Tile.tileId} to {(to == null ? "" : $"{to} on ")}tile {tile.tileId}"
            + (Find.World.Impassable(tile) ? ", which is impassable" : ""));

        SelectAlone(caravan);
        var arrivals = ArrivalsOf(name)?.Count ?? 0;
        var before = Find.WindowStack.Windows.ToList();
        string picked = null;
        if (pick == null)
        {
            Require(tile != caravan.Tile || caravan.pather.Moving, $"{name} already stands on tile {tile.tileId}");
            // Then the game asks whether to leave them behind, rather than give the order.
            Require(!caravan.autoJoinable || !CaravanExitMapUtility.AnyoneTryingToJoinCaravan(caravan), $"Someone is still on the way to join {name}");
            AccessTools.Method(typeof(WorldSelector), "AutoOrderToTile").Invoke(Find.WorldSelector, [caravan, tile]);
        }
        else
        {
            var options = target.GetFloatMenuOptions(caravan).Where(o => !o.Label.EndsWith(DevOptionSuffix)).ToList();
            var option = PickOption(request, options, $"for {name} at {to}");
            option.Chosen(colonistOrdering: true, null);
            picked = option.Label;
        }
        Emit("caravan_sent", new
        {
            caravan = name, to, tile = tile.tileId, picked, arrivals,
            opened = Find.WindowStack.Windows.Except(before).Select(w => w.GetType().FullName).ToArray(),
        });
    }

    private static PlanetTile FreeNeighbourOf(Caravan caravan)
    {
        var neighbours = new List<PlanetTile>();
        Find.WorldGrid.GetTileNeighbors(caravan.Tile, neighbours);
        var tile = FreeTile.Pick(neighbours.Select(t => (t.tileId, !caravan.CanReach(t) ? "no path"
            : Find.WorldObjects.ObjectsAt(t).FirstOrDefault() is { } taken ? $"{taken.def.defName} is there" : null)),
            $"the caravan's tile {caravan.Tile.tileId}", out var refusal);
        Require(tile >= 0, refusal);
        return neighbours.First(t => t.tileId == tile);
    }

    /// <summary>A named caravan's arrivals: how many, and the tile and arrival action of the last.</summary>
    public sealed class CaravanArrivals : IExposable
    {
        public int Count;
        public int Tile = -1;
        /// <summary>The type of the arrival action that ran; null for none, as when the attacked base was gone.</summary>
        public string Action;

        public void ExposeData()
        {
            Scribe_Values.Look(ref Count, "count");
            Scribe_Values.Look(ref Tile, "tile", -1);
            Scribe_Values.Look(ref Action, "action");
        }
    }

    // A caravan that attacks or enters a map is gone once it arrives, so its arrival is counted by name. It happens in
    // the simulation, so every peer counts the same.
    private static void CountCaravanArrivals() => new Harmony("rwmt.live-tests.caravan-arrivals").Patch(
        AccessTools.Method(typeof(Caravan_PathFollower), "PatherArrived"),
        prefix: new HarmonyMethod(typeof(Actions), nameof(CaravanArrives)));

    private static void CaravanArrives(Caravan ___caravan, CaravanArrivalAction ___arrivalAction)
    {
        var name = Named?.worldObjects.FirstOrDefault(p => p.Value == ___caravan.ID).Key;
        if (name == null) return;
        if (!Named.arrivals.TryGetValue(name, out var arrivals)) Named.arrivals[name] = arrivals = new CaravanArrivals();
        arrivals.Count++;
        arrivals.Tile = ___caravan.Tile.tileId;
        // The game makes the same check before it runs the action.
        arrivals.Action = ___arrivalAction != null && ___arrivalAction.StillValid(___caravan, ___caravan.Tile).Accepted
            ? ___arrivalAction.GetType().FullName : null;
    }

    private static CaravanArrivals ArrivalsOf(string name) => Named.arrivals.TryGetValue(name, out var arrivals) ? arrivals : null;

    // Each named caravan's order and arrivals, also once it is gone. Null outside a game.
    private static Dictionary<string, object> CaravanOrders()
    {
        if (Current.ProgramState != ProgramState.Playing || Find.World == null || Named == null) return null;
        var orders = new Dictionary<string, object>();
        foreach (var (name, id) in Named.worldObjects.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, p.Value)))
        {
            var caravan = WorldObjectById(id) as Caravan;
            var arrivals = ArrivalsOf(name);
            if (caravan == null && arrivals == null) continue;
            var moving = caravan?.pather.Moving ?? false;
            orders[name] = new
            {
                exists = caravan != null, tile = caravan?.Tile.tileId ?? -1, moving,
                destination = moving ? caravan.pather.Destination.tileId : -1,
                arrival_action = caravan?.pather.ArrivalAction?.GetType().FullName,
                arrivals = arrivals?.Count ?? 0, arrived_at = arrivals?.Tile ?? -1, arrived_with = arrivals?.Action,
            };
        }
        return orders;
    }
}
