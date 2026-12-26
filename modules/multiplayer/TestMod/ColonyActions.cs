using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LudeonTK;
using Multiplayer.Client;
using Multiplayer.Client.Factions;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;
using RimWorld;
using RimWorld.Planet;
using Verse;
using MP = Multiplayer.Client.Multiplayer;

namespace LiveTests;

// Several player colonies in one game (Multiplayer's multifaction), founded and taken over as a player does. The game
// must be hosted for them: see Host's "multifaction".
public static partial class Actions
{
    // How many times the starting pawns may be drawn before they suit the request.
    private const int StartingPawnDraws = 20;

    /// <summary>
    /// Each adds its values to every colonies report: it gets the request, which has none of its keys when the suite
    /// asks for nothing, then the "own" and the "shared" part.
    /// </summary>
    internal static readonly List<System.Action<System.Text.Json.JsonElement, Dictionary<string, object>, Dictionary<string, object>>>
        ColonyFields = new();

    /// <summary>
    /// Founds a colony with the name "name" from this peer, a spectator, with Multiplayer's own colony tab and page of
    /// starting pawns. It settles on the nearest free tile with the first colony's biome and no mountains. The pawns
    /// are drawn again, as a player would, until none has an addiction: Multiplayer does not fully load a sent pawn
    /// with one, and both games log errors. Optional "work" lists work types, each of which one of the pawns must be
    /// able to do. Each peer then generates the map in a long event of its own, in full even in a sterile game, and
    /// this peer takes the colony. In a game started without threats it is refused until "no threats" has run on this
    /// peer. For example {"name": "Colony B", "work": ["Hauling"]}.
    /// </summary>
    [DebugAction(Category, "Live: found colony", allowedGameStates = AllowedGameStates.Playing)]
    public static void FoundColony()
    {
        RequireInterface("Found a colony from the interface, like a player");
        RequireMultifaction();
        Require(MP.RealPlayerFaction == MP.WorldComp.spectatorFaction, "This player has a colony already");
        RequireThreatsOff();
        var request = Request();
        var works = WorkTypes(request);
        var tile = ColonyTile();
        Find.WorldInterface.SelectedTile = tile;
        AccessTools.Field(typeof(FactionSidebar), "factionNameTextField").SetValue(null, Str(request, "name"));
        Require((bool)AccessTools.Method(typeof(FactionSidebar), "FactionCreationCanBeStarted").Invoke(null, null),
            "Multiplayer refuses to found the colony: " + string.Join("; ", ShownMessages()));
        for (var draw = 1;; draw++)
        {
            AccessTools.Method(typeof(FactionSidebar), "OpenConfigurationPages").Invoke(null, null);
            var page = Find.WindowStack.WindowOfType<Page_ConfigureStartingPawns>();
            Require(page != null, "The page of starting pawns did not open; with Ideology another page comes first");
            var pawns = Find.GameInitData.startingAndOptionalPawns.Take(Find.GameInitData.startingPawnCount).ToList();
            if (works.All(w => pawns.Any(p => !p.WorkTypeIsDisabled(w)))
                && !pawns.Any(p => p.health.hediffSet.hediffs.Any(h => h is Hediff_Addiction))
                && !StartingPawnUtility.RequiredWorkTypesDisabledForEveryone().Any())
            {
                AccessTools.Method(typeof(Page), "DoNext").Invoke(page, null);
                Emit("colony_requested", new
                {
                    tile = tile.tileId, draws = draw, pawns = pawns.Select(p => p.LabelShort).ToArray(),
                });
                return;
            }

            page.Close(doCloseSound: false);
            var needed = string.Join(", ", works.Select(w => w.defName).DefaultIfEmpty("the required work"));
            Require(draw < StartingPawnDraws, $"No starting pawns without an addiction who can do {needed} after {draw} draws");
        }
    }

    // The two games would otherwise generate different maps, which a suite only sees later on: see NoThreats. This peer
    // can only check its own game.
    private static void RequireThreatsOff()
    {
        if (Current.Game.GetComponent<StartingGame>() is not { noThreats: true }) return;
        foreach (var data in MP.WorldComp.factionData.Values)
            Require(StartingGame.ThreatsAreOff(data.storyteller.difficulty), "The game was started without threats, but a colony "
                + "or the spectators still have them: call NoThreatsAsync before founding a colony, and again after every load");
    }

    private static List<WorkTypeDef> WorkTypes(System.Text.Json.JsonElement request)
    {
        var works = new List<WorkTypeDef>();
        if (!request.TryGetProperty("work", out var names) || names.ValueKind != System.Text.Json.JsonValueKind.Array) return works;
        foreach (var name in names.EnumerateArray())
        {
            var work = DefDatabase<WorkTypeDef>.GetNamedSilentFail(name.GetString() ?? "");
            Require(work != null, $"Unknown work type {name}");
            works.Add(work);
        }
        return works;
    }

    private static PlanetTile ColonyTile()
    {
        var home = Find.Maps.First().Tile;
        var grid = Find.WorldGrid;
        var biome = grid[home].PrimaryBiome;
        var found = Enumerable.Range(0, grid.TilesCount).Select(i => new PlanetTile(i, home.Layer))
            .Where(t => grid[t].PrimaryBiome == biome && grid[t].hilliness is Hilliness.Flat or Hilliness.SmallHills)
            .OrderBy(t => grid.ApproxDistanceInTiles(home, t)).ThenBy(t => t.tileId)
            .Where(t => TileFinder.IsValidTileForNewSettlement(t))
            .Take(1).ToList();
        Require(found.Count == 1, $"No free tile of {biome.defName} without mountains");
        return found[0];
    }

    // The messages at the top left of the screen, where Multiplayer says why it refuses a colony.
    private static IEnumerable<string> ShownMessages() =>
        ((List<Message>)AccessTools.Field(typeof(Messages), "liveMessages").GetValue(null)).Select(m => m.text);

    /// <summary>
    /// Takes over the colony with the name "name" on this peer, as the Join button of Multiplayer's colony tab. A client
    /// that joined again is a spectator until it does. The server answers with a command, so wait until the colonies
    /// action reports the colony as this peer's own.
    /// </summary>
    [DebugAction(Category, "Live: take colony", allowedGameStates = AllowedGameStates.Playing)]
    public static void TakeColony()
    {
        RequireInterface("Take a colony from the interface, like a player");
        RequireMultifaction();
        var name = Str(Request(), "name");
        var colony = PlayerColonies().FirstOrDefault(f => f.Name == name);
        Require(colony != null, $"No player colony named {name}");
        var home = Find.Maps.FirstOrDefault(m => m.ParentFaction == colony);
        if (home != null)
        {
            Current.Game.CurrentMap = home;
            Find.World.renderer.wantedMode = WorldRenderMode.None;
        }

        MP.Client.Send(new ClientSetFactionPacket(MP.session.playerId, colony.loadID));
        Emit("colony_taken", new { id = colony.loadID });
    }

    /// <summary>Closes the scenario's opening text, which a new colony's founder is shown.</summary>
    [DebugAction(Category, "Live: close opening text", allowedGameStates = AllowedGameStates.Playing)]
    public static void CloseOpeningText()
    {
        var closed = Find.WindowStack.TryRemove(typeof(Dialog_NodeTree), doCloseSound: false);
        Emit("opening_text_closed", new { closed });
    }

    /// <summary>
    /// Sets the no-threats settings of a starting game for every colony and the spectators, on this peer. The harness
    /// itself sets them for the active colony only, again after every load (RIMW-235). Multiplayer copies a new
    /// colony's storyteller from the faction each peer is in, the host's colony on one and the spectators on the other,
    /// so in a game without threats the peers would otherwise generate different maps (RIMW-233).
    /// </summary>
    [DebugAction(Category, "Live: no threats", allowedGameStates = AllowedGameStates.Playing)]
    public static void NoThreats()
    {
        Require(MP.WorldComp != null, "No Multiplayer game is running");
        foreach (var data in MP.WorldComp.factionData.Values)
            StartingGame.KeepThreatsOff(data.storyteller.difficulty);
        Emit("no_threats", new { colonies = MP.WorldComp.factionData.Count });
    }

    /// <summary>
    /// Gives the home map of the asking peer's colony the name "name" on every peer, for the actions that take a "map".
    /// </summary>
    [DebugAction(Category, "Live: name colony map", allowedGameStates = AllowedGameStates.Playing)]
    public static void NameColonyMapRequest()
    {
        RequireMultifaction();
        var name = Str(Request(), "name");
        Require(name != null, "The request is missing the map's name");
        Require(Find.Maps.Any(m => m.ParentFaction == MP.RealPlayerFaction), "This player's colony has no map");
        NameColonyMap(name);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void NameColonyMap(string name)
    {
        RequireSynchronized("Naming a map must be synchronized");
        var map = Find.Maps.First(m => m.ParentFaction == Faction.OfPlayer);
        Named.maps[name] = map.uniqueID;
        Emit("map_named", new { name, id = map.uniqueID });
    }

    /// <summary>
    /// What this peer's game holds of every colony. "own" is this player's side: the options the game was hosted with,
    /// the ID of its colony, and whether it is a spectator instead. "shared" must be equal on both peers once the game
    /// is paused: the colonies with the players in each, the maps with the colony they belong to and their ticks, and
    /// the colonists on them. The case pack can add values to both parts through ColonyFields.
    /// Without a game to read, such as while the client joins again, both are null.
    /// </summary>
    [DebugAction(Category, "Live: colonies", allowedGameStates = AllowedGameStates.Invalid)]
    public static void Colonies()
    {
        if (!GameReady)
        {
            Emit("colonies", new { own = (object)null, shared = (object)null });
            return;
        }
        Require(MP.Client != null && MP.game != null, "No Multiplayer game is running");
        var own = new Dictionary<string, object>
        {
            ["multifaction"] = MP.GameComp.multifaction,
            ["async_time"] = MP.GameComp.asyncTime,
            ["colony"] = MP.RealPlayerFaction.loadID,
            ["spectator"] = MP.RealPlayerFaction == MP.WorldComp.spectatorFaction,
        };
        var shared = new Dictionary<string, object>
        {
            ["colonies"] = PlayerColonies().Select(f => new { id = f.loadID, name = f.Name, players = PlayersOf(f) }).ToArray(),
            ["maps"] = Find.Maps.OrderBy(m => m.uniqueID).Select(m => new
            {
                id = m.uniqueID, colony = m.ParentFaction?.loadID, ticks = m.AsyncTime().mapTicks,
            }).ToArray(),
            ["colonists"] = Find.Maps.SelectMany(m => m.mapPawns.AllPawnsSpawned)
                .Where(p => p.Faction?.IsPlayer == true && p.RaceProps.Humanlike)
                .OrderBy(p => p.thingIDNumber)
                .Select(p => new
                {
                    id = p.thingIDNumber, colony = p.Faction.loadID, map = p.Map.uniqueID, cell = p.Position.ToString(),
                }).ToArray(),
        };
        var request = OptionalRequest();
        foreach (var add in ColonyFields) add(request, own, shared);
        Emit("colonies", new { own, shared });
    }

    // Every player colony, without the spectators, in the order they were made.
    private static List<Faction> PlayerColonies() =>
        Find.FactionManager.AllFactions.Where(f => f.IsPlayer && f != MP.WorldComp.spectatorFaction).OrderBy(f => f.loadID).ToList();

    // Sorted usernames of the playing players in a colony; a loop, not a lambda over PlayerInfo (see RegisterModules).
    private static string[] PlayersOf(Faction colony)
    {
        var names = new List<string>();
        foreach (var player in MP.session.players)
            if (player.status == PlayerStatus.Playing && player.factionId == colony.loadID) names.Add(player.username);
        return names.OrderBy(n => n).ToArray();
    }

    /// <summary>
    /// Runs one map at "speed": Normal, Fast, Superfast or Ultrafast, or Paused to stop it alone. The map is the one
    /// named "map", or the first colony's home map without it. It sends the command a player's click on that map's speed
    /// sends, so the game must be hosted with async time: without it one speed holds everywhere, and Multiplayer
    /// ignores the command. "Live: pause" stops every map and "Live: resume" runs every map again, at one speed. For
    /// example {"map": "B", "speed": "Fast"}.
    /// </summary>
    [DebugAction(Category, "Live: map speed", allowedGameStates = AllowedGameStates.Playing)]
    public static void MapSpeed()
    {
        RequireInterface("Set a map's speed from the interface, like a player");
        Require(MP.Client?.State == ConnectionStateEnum.ClientPlaying, "No playing connection");
        Require(MP.GameComp.asyncTime, "The game was hosted without async time, so its maps have one speed");
        var request = Request();
        var name = Str(request, "speed");
        Require(System.Enum.TryParse(name, out TimeSpeed speed) && System.Enum.IsDefined(typeof(TimeSpeed), speed),
            $"\"speed\" is Paused, Normal, Fast, Superfast or Ultrafast, not {name}");
        var map = MapByName(Str(request, "map"));
        MP.Client.SendCommand(CommandType.MapTimeSpeed, map.uniqueID, (byte)speed);
        Emit("map_speed_requested", new { map = map.uniqueID, speed = speed.ToString() });
    }

    private static void RequireMultifaction() =>
        Require(MP.Client != null && MP.GameComp.multifaction, "The game was not hosted for several colonies");
}
