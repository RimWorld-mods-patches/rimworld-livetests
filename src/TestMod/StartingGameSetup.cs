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
    public bool recorded;
    public int tile = -1;
    public int terrainHash;
    public List<string> colonists = new();
    public List<string> removed = new();

    public StartingGame(Game game) { }

    public override void ExposeData()
    {
        Scribe_Values.Look(ref seed, "seed");
        Scribe_Values.Look(ref noThreats, "noThreats");
        Scribe_Values.Look(ref recorded, "recorded");
        Scribe_Values.Look(ref tile, "tile", -1);
        Scribe_Values.Look(ref terrainHash, "terrainHash");
        Scribe_Collections.Look(ref colonists, "colonists", LookMode.Value);
        Scribe_Collections.Look(ref removed, "removed", LookMode.Value);
        colonists ??= new List<string>();
        removed ??= new List<string>();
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
}

/// <summary>
/// Builds the quicktest colony as the runner's -livetests-seed and -livetests-no-threats ask (the runner's
/// <c>StartingGame</c>). Everything here runs in the game that starts in a colony, before it hosts or plays, so none of it
/// needs synchronizing; a game that joins loads the result.
/// </summary>
internal static class StartingGameSetup
{
    private static string seed;
    private static bool noThreats;
    private static bool quickTest, pushed;

    public static void Apply()
    {
        GenCommandLine.TryGetCommandLineArg("livetests-seed", out seed);
        noThreats = GenCommandLine.CommandLineArgPassed("livetests-no-threats");
        var harmony = new Harmony("rwmt.live-tests.starting-game");
        harmony.Patch(AccessTools.Method(typeof(Root_Play), nameof(Root_Play.SetupForQuickTestPlay)),
            prefix: new HarmonyMethod(typeof(StartingGameSetup), nameof(BeforeSetup)),
            postfix: new HarmonyMethod(typeof(StartingGameSetup), nameof(AfterSetup)));
        harmony.Patch(AccessTools.Method(typeof(Game), nameof(Game.InitNewGame)),
            postfix: new HarmonyMethod(typeof(StartingGameSetup), nameof(AfterInit)),
            finalizer: new HarmonyMethod(typeof(StartingGameSetup), nameof(PopSeed)));
        harmony.Patch(AccessTools.Method(typeof(Storyteller), nameof(Storyteller.StorytellerTick)),
            prefix: new HarmonyMethod(typeof(StartingGameSetup), nameof(StorytellerTick)));
        Actions.SnapshotFields.Add(snapshot => snapshot["world"] = World());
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
        // The map is not generated yet.
        if (noThreats) StartingGame.KeepThreatsOff(Find.Storyteller.difficulty);
    }

    private static void AfterInit()
    {
        if (!quickTest) return;
        var component = Current.Game.GetComponent<StartingGame>();
        if (noThreats)
            foreach (var map in Find.Maps)
                component.removed.AddRange(ClearThreats(map));
        var first = Find.Maps.First();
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

    private static bool StorytellerTick() => Current.Game?.GetComponent<StartingGame>() is not { noThreats: true };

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
        };
    }
}
