using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace LiveTests;

// Incidents, such as a caravan meeting or a raid, fired by a case rather than by the storyteller. A game started without
// threats only stops the storyteller, so these still happen in it.
public static partial class Actions
{
    /// <summary>
    /// Fires "incident", an IncidentDef's name, on every peer, as the dev menu's "Do incident" does: on the named world
    /// object "world_object" (a caravan, or an object whose map is open, for that map), or on the map named "map", by
    /// default the home map. The game's own conditions, such as the days since the last one, don't hold it back, but it
    /// must be one for such a target. With "check": true the game is first asked whether it may happen now, as the
    /// storyteller asks, and it only happens then; a caravan on its home tile, for one, may not have a meeting. "points"
    /// gives a threat's size, by default what the storyteller would give. It reports "allowed", the game's answer (null
    /// without "check"), and "fired", whether it happened: an incident can also give up itself, such as a demand on a
    /// caravan with nothing to give. It runs as the player who asks, whose colony owns the caravan or map.
    /// For example {"incident": "CaravanMeeting", "world_object": "caravan"}.
    /// </summary>
    [DebugAction(Category, "Live: incident", allowedGameStates = AllowedGameStates.Playing)]
    public static void IncidentRequest()
    {
        RequireInterface("Fire an incident from the interface; the command it sends runs on every peer");
        var request = Request();
        var worldObject = Str(request, "world_object");
        Require(worldObject == null || Str(request, "map") == null, "Give \"world_object\" or \"map\", not both");
        var points = -1f;
        if (request.TryGetProperty("points", out var value) && value.ValueKind != JsonValueKind.Null)
        {
            Require(value.ValueKind == JsonValueKind.Number && value.GetSingle() >= 0f, $"points is a number from 0, not {value.GetRawText()}");
            points = value.GetSingle();
        }
        // Refused here, where the runner sees the failure, rather than inside the command.
        var target = worldObject == null ? MapByName(Str(request, "map")) : IncidentTarget(worldObject);
        var def = IncidentFor(Str(request, "incident"), target);
        // The map is an argument of its own, so that Multiplayer runs the command in that map's time, as an incident there.
        if (target is Map map) FireMapIncident(map, def.defName, points, Flag(request, "check"));
        else FireWorldIncident(worldObject, def.defName, points, Flag(request, "check"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void FireMapIncident(Map map, string incident, float points, bool check) => Fire(map, incident, points, check);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void FireWorldIncident(string worldObject, string incident, float points, bool check) =>
        Fire(IncidentTarget(worldObject), incident, points, check);

    private static void Fire(IIncidentTarget target, string incident, float points, bool check)
    {
        RequireSynchronized("Firing an incident must be synchronized");
        var def = IncidentFor(incident, target);
        var parms = StorytellerUtility.DefaultParmsNow(def.category, target);
        if (points >= 0f) parms.points = points;
        bool? allowed = null;
        if (check)
        {
            // The worker keeps its answer for the rest of the tick, whatever the target. In a paused game that would be the
            // answer for another caravan, and one that a peer that joined since does not have.
            AccessTools.Field(typeof(IncidentWorker), "lastCheckCanRunTick").SetValue(def.Worker, -1);
            allowed = def.Worker.CanFireNow(parms);
        }
        else parms.forced = true;
        var fired = allowed != false && def.Worker.TryExecute(parms);
        Emit("incident", new
        {
            incident = def.defName, target = IncidentTargetName(target), allowed, fired, points = parms.points,
            faction = parms.faction?.GetUniqueLoadID(),
        });
    }

    // A caravan, or the map of a world object that has one, such as an ambush's.
    private static IIncidentTarget IncidentTarget(string name)
    {
        var found = NamedWorldObject(name);
        var target = found as IIncidentTarget ?? (found as MapParent)?.Map;
        Require(target != null, $"{name} is a {found.def.defName} without a map; incidents happen to caravans and maps");
        return target;
    }

    private static string IncidentTargetName(IIncidentTarget target) => target switch
    {
        WorldObject worldObject => WorldObjectName(worldObject),
        Map map => MapName(map) ?? "map " + map.uniqueID,
        _ => target.ToString(),
    };

    private static IncidentDef IncidentFor(string name, IIncidentTarget target)
    {
        var def = DefDatabase<IncidentDef>.GetNamedSilentFail(name ?? "");
        if (def == null || !def.TargetAllowed(target))
        {
            var possible = DefDatabase<IncidentDef>.AllDefs.Where(d => d.TargetAllowed(target)).Select(d => d.defName);
            Require(false, (def == null ? $"No incident {name}" : $"{name} is no incident for {IncidentTargetName(target)}")
                + $"; those for {IncidentTargetName(target)} are: {LabelledOptions.Names(possible)}");
        }
        // The game then does nothing and still says that it happened.
        Require(!def.requireColonistsPresent || target is not Map { mapPawns.FreeColonistsSpawnedCount: 0 },
            $"{name} needs colonists on {IncidentTargetName(target)}, which has none");
        return def;
    }
}
