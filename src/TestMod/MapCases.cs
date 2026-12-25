using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace LiveTests;

// A second player map, for mods that read the map the local player looks at inside the game tick: with two maps the
// peers can look at different ones. Maps are named like things, and spawn, colonist and spawn pawn take a map's name.
public static partial class Actions
{
    /// <summary>
    /// Generates "name", a new player map at a free tile next to the home tile, on every peer. Optional "generator" is
    /// the MapGeneratorDef to make it with (by default Base_Player, as a new colony's) and "size" its width and length
    /// (by default the home map's). A tile is free when a base can stand on its biome, it is not impassable mountains and
    /// no world object is on it; vanilla's rule against settling next to a base does not apply. With no free tile the
    /// action fails with each neighbour's reason. The map starts paused, and nobody looks at it. In a sterile game the map
    /// is generated sterile whatever the generator: soil and nothing else, without the generator's structures.
    /// </summary>
    [DebugAction(Category, "Live: new map", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void NewMapRequest()
    {
        var request = Request();
        var name = Str(request, "name");
        Require(name != null, "The request is missing the map's name");
        Require(!Named.maps.ContainsKey(name), $"A map named {name} already exists");
        var generator = Str(request, "generator") ?? MapGeneratorDefOf.Base_Player.defName;
        Require(DefDatabase<MapGeneratorDef>.GetNamedSilentFail(generator) != null, $"Unknown map generator {generator}; is its mod loaded?");
        var size = Int(request, "size", 0);
        Require(size >= 0, $"size is the map's width in cells, not {size}");
        // Refused here, where the runner sees the failure, rather than inside the command.
        FreeTileNextTo(Find.Maps.First().Tile);
        MakeMap(name, generator, size);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void MakeMap(string name, string generator, int size)
    {
        RequireSynchronized("Making a map must be synchronized");
        Require(!Named.maps.ContainsKey(name), $"A map named {name} already exists");
        var home = Find.Maps.First();
        var tile = FreeTileNextTo(home.Tile);
        var settlement = (Settlement)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Settlement);
        settlement.Tile = tile;
        settlement.SetFaction(Faction.OfPlayer);
        // A fixed name: the generated one would draw from Rand.
        settlement.Name = "Live map " + name;
        Find.WorldObjects.Add(settlement);
        var width = size > 0 ? size : home.Size.x;
        // As Game.InitNewGame makes the first map. Not GetOrGenerateMap, which takes the generator from the settlement:
        // Multiplayer's prefix there pushes the map parent's faction, already the current one with a single player faction.
        var map = StartingGameSetup.GenerateNewMap(() =>
            MapGenerator.GenerateMap(new IntVec3(width, 1, width), settlement, DefDatabase<MapGeneratorDef>.GetNamed(generator)));
        var removed = StartingGameSetup.ClearThreatsOnNewMap(map);
        var cleared = StartingGameSetup.SterilizeNewMap(map);
        Named.maps[name] = map.uniqueID;
        Emit("map_created", new
        {
            name, id = map.uniqueID, tile = (int)map.Tile, size = new[] { map.Size.x, map.Size.z }, generator,
            terrain_hash = StartingGameSetup.TerrainHash(map), removed,
            sterile = cleared == null ? null : new { cleared, census = StartingGameSetup.Census(map) },
        });
    }

    private static PlanetTile FreeTileNextTo(PlanetTile home)
    {
        var neighbours = new List<PlanetTile>();
        Find.WorldGrid.GetTileNeighbors(home, neighbours);
        var tile = FreeTile.Pick(neighbours.Select(t => (t.tileId, NotFree(t))), home.tileId, out var refusal);
        Require(tile >= 0, refusal);
        return neighbours.First(t => t.tileId == tile);
    }

    private static string NotFree(PlanetTile tile)
    {
        var biome = Find.WorldGrid[tile].PrimaryBiome;
        if (!biome.canBuildBase || !biome.implemented) return $"no base can stand on {biome.defName}";
        if (Find.WorldGrid[tile].hilliness == Hilliness.Impassable) return "impassable mountains";
        var taken = Find.WorldObjects.ObjectsAt(tile).FirstOrDefault();
        return taken == null ? null : $"{taken.def.defName} is there";
    }

    // Colonists must be able to walk to what a case spawns. A new map has no colony yet: there it is enough to reach
    // the map's edge, where colonists arrive.
    private static bool ReachesColony(Map map, IntVec3 cell) =>
        map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer).Count > 0 || map.listerBuildings.allBuildingsColonist.Count > 0
            ? map.reachability.CanReachColony(cell)
            : map.reachability.CanReachMapEdge(cell, TraverseParms.For(TraverseMode.PassDoors));

    private static Map MapByName(string name)
    {
        if (name == null) return Find.Maps.First();
        Require(Named.maps.TryGetValue(name, out var id), $"No map named {name}; the named ones are: {LabelledOptions.Names(Named.maps.Keys)}");
        var map = Find.Maps.FirstOrDefault(m => m.uniqueID == id);
        Require(map != null, $"The map named {name} is gone");
        return map;
    }

    private static string MapName(Map map) => map == null ? null : Named.maps.FirstOrDefault(p => p.Value == map.uniqueID).Key;
}
