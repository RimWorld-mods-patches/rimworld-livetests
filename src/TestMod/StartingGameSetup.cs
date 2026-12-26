using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace LiveTests;

/// <summary>
/// What the runner asked of the starting game, and what it was. Saved with the game, so a game that joins or reloads
/// keeps firing no incidents, and every peer's snapshot reports the same world.
/// </summary>
public sealed class StartingGame : GameComponent
{
    public string seed;
    public bool noThreats;
    public bool sterile;
    public bool recorded;
    public int tile = -1;
    public int terrainHash;
    public List<string> colonists = new();
    public List<string> removed = new();
    // With sterile: what the pass took off the first map, by kind.
    public Dictionary<string, int> cleared = new();

    public StartingGame(Game game) { }

    public override void ExposeData()
    {
        Scribe_Values.Look(ref seed, "seed");
        Scribe_Values.Look(ref noThreats, "noThreats");
        Scribe_Values.Look(ref sterile, "sterile");
        Scribe_Values.Look(ref recorded, "recorded");
        Scribe_Values.Look(ref tile, "tile", -1);
        Scribe_Values.Look(ref terrainHash, "terrainHash");
        Scribe_Collections.Look(ref colonists, "colonists", LookMode.Value);
        Scribe_Collections.Look(ref removed, "removed", LookMode.Value);
        Scribe_Collections.Look(ref cleared, "cleared", LookMode.Value, LookMode.Value);
        colonists ??= new List<string>();
        removed ??= new List<string>();
        cleared ??= new Dictionary<string, int>();
    }

    // A difficulty that is not custom is rebuilt from its def on load, and every game loads the colony at least once:
    // the host reloads it when it starts hosting, and a joining game loads the host's.
    public override void LoadedGame()
    {
        if (noThreats) KeepThreatsOff(Find.Storyteller.difficulty);
    }

    // Read while a map is generated and when quests are made.
    internal static void KeepThreatsOff(Difficulty difficulty)
    {
        difficulty.allowCaveHives = false;
        difficulty.allowViolentQuests = false;
        difficulty.peacefulTemples = true;
    }

    /// <summary>Whether a difficulty is as <see cref="KeepThreatsOff"/> leaves it.</summary>
    internal static bool ThreatsAreOff(Difficulty difficulty) =>
        !difficulty.allowCaveHives && !difficulty.allowViolentQuests && difficulty.peacefulTemples;
}

/// <summary>
/// Builds the quicktest colony as the runner's -livetests-seed, -livetests-no-threats and -livetests-sterile ask (the
/// runner's <c>StartingGame</c>). Everything here runs in the game that starts in a colony, before it hosts or plays, so
/// none of it needs synchronizing; a game that joins loads the result.
/// </summary>
internal static class StartingGameSetup
{
    private static string seed;
    private static bool noThreats, sterile;
    private static bool quickTest, pushed;
    // Set while MakeMap generates a map in a sterile game.
    private static bool newMapSterile;

    // The gen steps a sterile map keeps: the grids the others read, the colonists' start spot, and the scenario, which
    // spawns the colonists with their pet and starting items. Every other step, a mod's too, is left out: what it would
    // place, the sterile pass would destroy, and its terrain would become soil.
    private static readonly HashSet<string> SterileGenSteps = ["ElevationFertility", "FindPlayerStartSpot", "ScenParts"];

    // The kinds a sterile map's census counts, in the order it reports them.
    internal static readonly string[] Kinds =
        ["animals", "pawns", "plants", "mineables", "items", "buildings", "triggers", "filth", "other", "deep_ore"];

    public static void Apply()
    {
        GenCommandLine.TryGetCommandLineArg("livetests-seed", out seed);
        noThreats = GenCommandLine.CommandLineArgPassed("livetests-no-threats");
        sterile = GenCommandLine.CommandLineArgPassed("livetests-sterile");
        var harmony = new Harmony("rwmt.live-tests.starting-game");
        harmony.Patch(AccessTools.Method(typeof(Root_Play), nameof(Root_Play.SetupForQuickTestPlay)),
            prefix: new HarmonyMethod(typeof(StartingGameSetup), nameof(BeforeSetup)),
            postfix: new HarmonyMethod(typeof(StartingGameSetup), nameof(AfterSetup)));
        harmony.Patch(AccessTools.Method(typeof(Game), nameof(Game.InitNewGame)),
            postfix: new HarmonyMethod(typeof(StartingGameSetup), nameof(AfterInit)),
            finalizer: new HarmonyMethod(typeof(StartingGameSetup), nameof(PopSeed)));
        harmony.Patch(AccessTools.Method(typeof(MapGenerator), nameof(MapGenerator.GenerateContentsIntoMap)),
            prefix: new HarmonyMethod(typeof(StartingGameSetup), nameof(BeforeGenerateContents)));
        harmony.Patch(AccessTools.Method(typeof(MapGenerator), nameof(MapGenerator.MapGeneratorPostInit)),
            prefix: new HarmonyMethod(typeof(StartingGameSetup), nameof(BeforeGeneratorPostInit)));
        harmony.Patch(AccessTools.Method(typeof(Storyteller), nameof(Storyteller.StorytellerTick)),
            prefix: new HarmonyMethod(typeof(StartingGameSetup), nameof(StorytellerTick)));
        // On soil every cell is fertile: the plant spawner would grow the map back, and animals wander in.
        harmony.Patch(AccessTools.Method(typeof(WildPlantSpawner), nameof(WildPlantSpawner.WildPlantSpawnerTick)),
            prefix: new HarmonyMethod(typeof(StartingGameSetup), nameof(WildSpawnerTick)));
        harmony.Patch(AccessTools.Method(typeof(WildAnimalSpawner), nameof(WildAnimalSpawner.WildAnimalSpawnerTick)),
            prefix: new HarmonyMethod(typeof(StartingGameSetup), nameof(WildSpawnerTick)));
        Actions.SnapshotFields.Add(snapshot => snapshot["world"] = Actions.GameReady ? World() : null);
    }

    // The seed string, the starting tile and the colonists come from Rand here, and the map from the seed string and the
    // tile, so one state pushed from the seed until the map is made fixes them all. Vanilla clears the state stack only
    // between long events, and the quicktest builds the game in one.
    private static void BeforeSetup()
    {
        quickTest = true;
        if (seed == null) return;
        Rand.PushState(GenText.StableStringHash(seed));
        pushed = true;
    }

    private static void AfterSetup()
    {
        var component = Current.Game.GetComponent<StartingGame>();
        component.seed = seed;
        component.noThreats = noThreats;
        component.sterile = sterile;
        // The map is not generated yet.
        if (noThreats) StartingGame.KeepThreatsOff(Find.Storyteller.difficulty);
    }

    private static void AfterInit()
    {
        if (!quickTest) return;
        var component = Current.Game.GetComponent<StartingGame>();
        var first = Find.Maps.First();
        // A sterile pass takes the threats too; the threat pass still names them, as without it.
        if (noThreats)
            foreach (var map in Find.Maps)
                component.removed.AddRange(ClearThreats(map));
        if (sterile) component.cleared = Sterilize(first);
        component.tile = first.Tile;
        component.terrainHash = TerrainHash(first);
        component.colonists = first.mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).Select(p => p.Name.ToStringFull).ToList();
        component.recorded = true;
        Actions.EmitStartingGame(World());
    }

    private static void PopSeed()
    {
        quickTest = false;
        if (!pushed) return;
        pushed = false;
        Rand.PopState();
    }

    // The starting map of a sterile start, and a map MakeMap makes in a sterile game.
    private static bool GeneratingSterile => (quickTest && sterile) || newMapSterile;

    /// <summary>
    /// Generates a map mid-game, sterile when the game is: it runs inside the synchronized command that makes the map,
    /// and the game's saved flag decides, so every peer generates the same.
    /// </summary>
    internal static Map GenerateNewMap(Func<Map> generate)
    {
        newMapSterile = Current.Game.GetComponent<StartingGame>() is { sterile: true };
        try
        {
            return generate();
        }
        finally
        {
            newMapSterile = false;
        }
    }

    // A sterile map is generated as soil with nothing on it, rather than generated in full and cleared: destroying a
    // generated mountain's rock took most of a minute. Each kept step draws from its own seed, as before.
    private static void BeforeGenerateContents(ref IEnumerable<GenStepWithParams> genStepDefs, Map map)
    {
        if (!GeneratingSterile) return;
        var steps = genStepDefs.ToList();
        var dropped = steps.Where(s => !SterileGenSteps.Contains(s.def.defName)).Select(s => s.def.defName).Distinct().ToList();
        Log.Message("[LiveTests] Sterile map: generation leaves out " + string.Join(", ", dropped));
        genStepDefs = steps.Where(s => SterileGenSteps.Contains(s.def.defName)).ToList();
        using (map.pathing.DisableIncrementalScope())
            foreach (var cell in map.AllCells)
                map.terrainGrid.SetTerrain(cell, TerrainDefOf.Soil);
    }

    // The steps left out of the generation are left out of their post-init too.
    private static void BeforeGeneratorPostInit(ref IEnumerable<GenStepWithParams> genStepDefs)
    {
        if (!GeneratingSterile) return;
        genStepDefs = genStepDefs.Where(s => SterileGenSteps.Contains(s.def.defName)).ToList();
    }

    private static bool StorytellerTick() => Current.Game?.GetComponent<StartingGame>() is not { noThreats: true };

    private static bool WildSpawnerTick() => Current.Game?.GetComponent<StartingGame>() is not { sterile: true };

    /// <summary>
    /// Makes a map generated mid-game sterile as the first was, when the game is, and counts what it took by kind. It
    /// runs inside the synchronized command that makes the map, so every peer clears the same.
    /// </summary>
    internal static Dictionary<string, int> SterilizeNewMap(Map map) =>
        Current.Game.GetComponent<StartingGame>() is { sterile: true } ? Sterilize(map) : null;

    /// <summary>
    /// Leaves the map as plain soil with the free colonists on it: every other spawned thing is destroyed (animals and
    /// other pawns, plants, rock and ore, items and chunks, buildings, ruins and the ancient dangers' triggers, filth),
    /// and roofs, fog, snow, sand, pollution, floors, bridges and water go. Returns what was destroyed, by kind.
    /// </summary>
    private static Dictionary<string, int> Sterilize(Map map)
    {
        var cleared = Kinds.ToDictionary(k => k, _ => 0);
        // Roofs first: each roof holder destroyed under a roof checks the cells around it for a collapse.
        foreach (var cell in map.AllCells)
            if (map.roofGrid.Roofed(cell)) map.roofGrid.SetRoof(cell, null);
        // Destroy refuses a def that is not destroyable, and logs an error.
        Thing.allowDestroyNonDestroyable = true;
        try
        {
            // Destroy's default mode is Vanish: no leavings, chunks or corpses, and a casket's contents go with it.
            // Destroying a thing can still spawn others; a few passes take those too.
            for (var pass = 0; pass < 5; pass++)
            {
                var things = map.listerThings.AllThings.Where(Counted).ToList();
                if (things.Count == 0) break;
                foreach (var thing in things.Where(t => !t.Destroyed))
                {
                    cleared[Kind(thing)]++;
                    thing.Destroy();
                }
            }
        }
        finally
        {
            Thing.allowDestroyNonDestroyable = false;
        }
        var terrain = map.terrainGrid;
        foreach (var cell in map.AllCells)
        {
            if (terrain.TempTerrainAt(cell) != null) terrain.RemoveTempTerrain(cell);
            if (terrain.FoundationAt(cell) != null) terrain.RemoveFoundation(cell, false);
            if (terrain.TerrainAt(cell) != TerrainDefOf.Soil || terrain.UnderTerrainAt(cell) != null) terrain.SetTerrain(cell, TerrainDefOf.Soil);
            if (map.snowGrid.GetDepth(cell) > 0f) map.snowGrid.SetDepth(cell, 0f);
            if (map.sandGrid != null && map.sandGrid.GetDepth(cell) > 0f) map.sandGrid.SetDepth(cell, 0f);
            if (ModsConfig.BiotechActive && map.pollutionGrid.IsPolluted(cell)) map.pollutionGrid.SetPolluted(cell, false, silent: true);
            if (map.deepResourceGrid.CountAt(cell) > 0)
            {
                cleared["deep_ore"]++;
                map.deepResourceGrid.SetAt(cell, null, 0);
            }
        }
        map.fogGrid.ClearAllFog();
        return cleared;
    }

    /// <summary>
    /// What a map holds besides its free colonists, by kind, and its cells with deep ore; on a sterile map every count
    /// is zero until a case spawns something.
    /// </summary>
    internal static Dictionary<string, int> Census(Map map)
    {
        var census = Kinds.ToDictionary(k => k, _ => 0);
        foreach (var thing in map.listerThings.AllThings.Where(Counted)) census[Kind(thing)]++;
        census["deep_ore"] = map.AllCells.Count(c => map.deepResourceGrid.CountAt(c) > 0);
        return census;
    }

    /// <summary>The defs a census counted, most first: up to ten, to name what a sterile map still holds.</summary>
    internal static Dictionary<string, int> CensusDefs(Map map) =>
        map.listerThings.AllThings.Where(Counted).GroupBy(t => t.def.defName)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Take(10)
            .ToDictionary(g => g.Key, g => g.Count());

    // Motes and projectiles pass in a moment, and ListerThings lists text motes and projectiles: a census taken while
    // the game runs would count one on one peer only.
    private static bool Counted(Thing thing) =>
        thing.Spawned && thing is not Pawn { IsFreeColonist: true }
        && thing.def.category != ThingCategory.Mote && thing.def.category != ThingCategory.Projectile;

    private static string Kind(Thing thing) => thing switch
    {
        Pawn pawn => pawn.RaceProps.Animal ? "animals" : "pawns",
        RectTrigger or SignalAction => "triggers",
        _ when thing.def.category == ThingCategory.Plant => "plants",
        _ when thing.def.mineable => "mineables",
        _ when thing.def.category == ThingCategory.Item => "items",
        _ when thing.def.category == ThingCategory.Building => "buildings",
        _ when thing.def.category == ThingCategory.Filth => "filth",
        _ => "other",
    };

    /// <summary>
    /// Clears a map generated mid-game as the first was, when the game has no threats, and names what it removed, by def
    /// and count. It runs inside the synchronized command that makes the map, so every peer removes the same.
    /// </summary>
    internal static Dictionary<string, int> ClearThreatsOnNewMap(Map map) =>
        Current.Game.GetComponent<StartingGame>() is { noThreats: true }
            ? ClearThreats(map).GroupBy(d => d).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count())
            : new Dictionary<string, int>();

    // Hostile and dormant pawns (raiders, mechanoids, insects, manhunters), hives, and buildings of a hostile faction,
    // such as a mechanoid cluster's.
    private static List<string> ClearThreats(Map map)
    {
        var player = Faction.OfPlayer;
        var threats = map.listerThings.AllThings
            .Where(t => t.Spawned && t.Faction != player && (t is Hive || t.Faction is { } f && f.HostileTo(player)
                || t is Pawn pawn && (pawn.HostileTo(player) || pawn.GetComp<CompCanBeDormant>() is { Awake: false })))
            .ToList();
        foreach (var thing in threats.Where(t => !t.Destroyed)) thing.Destroy();
        return threats.Select(t => t.def.defName).ToList();
    }

    // The same terrain gives the same hash with the same mod list and game version.
    internal static int TerrainHash(Map map)
    {
        var hash = 0;
        foreach (var cell in map.AllCells)
            hash = Gen.HashCombineInt(hash, GenText.StableStringHash(map.terrainGrid.TerrainAt(cell).defName));
        return hash;
    }

    private static object World()
    {
        var component = Current.Game?.GetComponent<StartingGame>();
        if (component is not { recorded: true }) return null;
        return new
        {
            seed = component.seed,
            no_threats = component.noThreats,
            tile = component.tile,
            terrain_hash = component.terrainHash,
            colonists = component.colonists,
            removed = component.removed.GroupBy(d => d).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count()),
            // The census is counted at each snapshot, so it also catches a map that fills again.
            sterile = component.sterile ? Sterile(component) : null,
        };
    }

    private static object Sterile(StartingGame component)
    {
        var map = Find.Maps.FirstOrDefault(m => (int)m.Tile == component.tile);
        var census = map == null ? null : Census(map);
        // The defs only when something is there, so a sterile map's snapshot stays short.
        var defs = census != null && census.Values.Any(c => c > 0) ? CensusDefs(map) : null;
        return new { cleared = Ordered(component.cleared), census, defs };
    }

    // In the order of Kinds, so every snapshot lists them alike.
    private static Dictionary<string, int> Ordered(Dictionary<string, int> counts)
    {
        var ordered = new Dictionary<string, int>();
        foreach (var kind in Kinds) ordered[kind] = counts.TryGetValue(kind, out var count) ? count : 0;
        return ordered;
    }
}
