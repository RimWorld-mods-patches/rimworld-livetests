using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using Verse;

namespace LiveTests;

// State a case asks for by name, beyond what Inspect reports for every case: cells of areas, work priorities, bills,
// designations, current jobs, and a mod's map, game or world components. A mod that changes one of these from an
// unsynced button changes it on one peer only, and the pair comparison names the entry that differs.
public static partial class Actions
{
    /// <summary>
    /// Reports the groups the request names, each optional:
    /// "areas", a list of {"around": named thing, "radius": cells}: the cells of every area in that square, by area;
    /// "work", named pawns: their stored work priority per work type;
    /// "bills", named things: their bills in order, with load ID, recipe, suspended, paused and repeat settings;
    /// "designations", named things: the designations on them and on their cell;
    /// "jobs", named pawns: their current job's def, load ID and targets, and the things it queues with their counts,
    /// such as a bill job's ingredients;
    /// "world_objects", named world objects: whether they exist, their def, tile, faction, a caravan's pawns, and what they
    /// save;
    /// "components", full type names: the map, game and world components of that type, saved through
    /// Scribe. A name no loaded type has, or a type with no component, fails the action with the name;
    /// "defs", a list of {"def": def type, such as "RecipeDef", "name": def name, "fields": dotted paths}: the fields'
    /// values, keyed "RecipeDef/Make_StoneBlocksGranite", for mods that write defs from their settings.
    /// A case pack's own groups, registered in <see cref="StateGroups"/>, are asked for by their name the same way.
    /// A name that is neither fails the action with the name. Without a game to read, such as while the game leaves or
    /// loads one, "tick" is -1 and every group null.
    /// For example {"bills": ["stove"], "jobs": ["cook"], "components": ["RimWorld.MapComponent_X"]}.
    /// </summary>
    [DebugAction(Category, "Live: state", allowedGameStates = AllowedGameStates.Invalid)]
    public static void State() => ReportState(Request());

    // A load reports its state from the loading thread through StateOf, which therefore does not ask whether the game is
    // ready.
    private static void ReportState(JsonElement request) => Emit("state", GameReady ? StateOf(request) : NoState(request));

    // Without a game every group asked for is null.
    private static Dictionary<string, object> NoState(JsonElement request)
    {
        RequireKnownGroups(request);
        var state = new Dictionary<string, object> { ["tick"] = -1 };
        if (request.ValueKind == JsonValueKind.Object)
            foreach (var group in request.EnumerateObject()) state[group.Name] = null;
        return state;
    }

    private static void RequireKnownGroups(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object) return;
        foreach (var group in request.EnumerateObject().Select(p => p.Name))
            Require(BuiltInGroups.Contains(group) || StateGroups.ContainsKey(group),
                $"No state group {group}. Groups: {string.Join(", ", BuiltInGroups.Concat(StateGroups.Keys))}");
    }

    private static readonly string[] BuiltInGroups = { "areas", "work", "bills", "designations", "jobs", "world_objects", "components", "defs" };

    /// <summary>
    /// A case pack's state groups, by the name a request gives them: each takes the request's value under that name
    /// and returns what to report, which the pair and save-load comparisons then compare entry by entry. Register them
    /// in RegisterCasePack, for example
    /// <c>StateGroups["my_ledger"] = _ => Find.World.GetComponent&lt;MyLedger&gt;().Totals();</c>
    /// </summary>
    internal static readonly Dictionary<string, Func<JsonElement, object>> StateGroups = new();

    /// <summary>The groups a state request names, with the game's tick.</summary>
    internal static Dictionary<string, object> StateOf(JsonElement request)
    {
        var state = new Dictionary<string, object> { ["tick"] = Find.TickManager.TicksGame };
        if (request.ValueKind != JsonValueKind.Object) return state;
        RequireKnownGroups(request);
        if (request.TryGetProperty("areas", out var areas))
            state["areas"] = areas.EnumerateArray().Select(a =>
            {
                var around = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("around", out var name)
                    && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
                Require(around != null, $"Each areas entry needs \"around\", a named thing: {a}");
                return (around, radius: a.TryGetProperty("radius", out var r) ? r.GetInt32() : 2);
            }).GroupBy(a => a.around).ToDictionary(g => g.Key, g => (object)AreaCells(g.Key, g.Max(a => a.radius)));
        if (request.TryGetProperty("work", out var work))
            state["work"] = Names(work).ToDictionary(n => n, n => (object)WorkPriorities(n));
        if (request.TryGetProperty("bills", out var bills))
            state["bills"] = Names(bills).ToDictionary(n => n, n => (object)BillsOf(n));
        if (request.TryGetProperty("designations", out var designations))
            state["designations"] = Names(designations).ToDictionary(n => n, n => (object)DesignationsOf(n));
        if (request.TryGetProperty("jobs", out var jobs))
            state["jobs"] = Names(jobs).ToDictionary(n => n, n => CurrentJob(n));
        if (request.TryGetProperty("world_objects", out var worldObjects))
            state["world_objects"] = Names(worldObjects).ToDictionary(n => n, WorldObjectState);
        if (request.TryGetProperty("components", out var components))
            state["components"] = Names(components).ToDictionary(n => n, n => (object)Components(n));
        if (request.TryGetProperty("defs", out var defs))
            state["defs"] = defs.EnumerateArray().Select(DefFields).ToDictionary(d => d.Key, d => (object)d.Fields);
        foreach (var group in StateGroups)
            if (request.TryGetProperty(group.Key, out var value))
                state[group.Key] = group.Value(value);
        return state;
    }

    private static (string Key, Dictionary<string, string> Fields) DefFields(JsonElement entry)
    {
        var typeName = Str(entry, "def");
        var type = GenTypes.GetTypeInAnyAssembly(typeName ?? "");
        Require(type != null && typeof(Def).IsAssignableFrom(type), $"No def type {typeName}");
        var def = GenDefDatabase.GetDefSilentFail(type, Str(entry, "name") ?? "", false);
        Require(def != null, $"No {type.Name} {Str(entry, "name")}");
        Require(entry.TryGetProperty("fields", out var fields), $"Say which \"fields\" of {def.defName} to report");
        return ($"{type.Name}/{def.defName}", Names(fields).ToDictionary(f => f, f => Show(GetPath(def, f.Split('.'), 0))));
    }

    private static IEnumerable<string> Names(JsonElement list) => list.EnumerateArray().Select(n => n.GetString()).Distinct();

    private static Pawn NamedPawn(string name) =>
        NamedThing(name) as Pawn ?? throw new InvalidOperationException($"{name} is not a pawn");

    // Keyed by type: mods' area labels are translations. Allowed areas share a type, so they keep their label.
    private static string AreaKey(Area area) => area is Area_Allowed ? "Area_Allowed/" + area.Label : area.GetType().Name;

    // Each area's cells in the square, keyed by cell, so a difference names the cell.
    private static Dictionary<string, Dictionary<string, bool>> AreaCells(string around, int radius)
    {
        var thing = NamedThing(around);
        Require(thing?.MapHeld != null, $"{around} is on no map");
        var map = thing.MapHeld;
        var rect = CellRect.CenteredOn(thing.PositionHeld, radius).ClipInsideMap(map);
        var found = new Dictionary<string, Dictionary<string, bool>>();
        foreach (var area in map.areaManager.AllAreas)
            AddUnique(found, AreaKey(area), rect.Cells.Where(c => area[c])
                .OrderBy(c => c.z).ThenBy(c => c.x).ToDictionary(c => c.ToString(), _ => true));
        return found;
    }

    // A second entry under a taken key, such as a mod's two areas of one type, gets "#2", "#3"... in list order.
    private static void AddUnique<T>(Dictionary<string, T> found, string key, T value)
    {
        var unique = key;
        for (var n = 2; found.ContainsKey(unique); n++) unique = $"{key}#{n}";
        found[unique] = value;
    }

    private static readonly AccessTools.FieldRef<Pawn_WorkSettings, DefMap<WorkTypeDef, int>> Priorities =
        AccessTools.FieldRefAccess<Pawn_WorkSettings, DefMap<WorkTypeDef, int>>("priorities");

    // Every work type, in the work tab's order; 0 is not assigned. The stored priority: GetPriority reports 3 for any
    // active work while manual priorities are off, which would hide a change.
    private static Dictionary<string, int> WorkPriorities(string name)
    {
        var pawn = NamedPawn(name);
        Require(pawn.workSettings is { EverWork: true }, $"{name} does no work");
        var priorities = Priorities(pawn.workSettings);
        return DefDatabase<WorkTypeDef>.AllDefsListForReading.OrderByDescending(w => w.naturalPriority)
            .ToDictionary(w => w.defName, w => priorities[w]);
    }

    private static object[] BillsOf(string name)
    {
        var thing = NamedThing(name);
        Require(thing is IBillGiver, $"{name} takes no bills");
        return ((IBillGiver)thing).BillStack.Bills.Select(bill => (object)new
        {
            load_id = bill.GetUniqueLoadID(), recipe = bill.recipe.defName, bill.suspended,
            paused = (bill as Bill_Production)?.paused, repeat_mode = (bill as Bill_Production)?.repeatMode?.defName,
            repeat_count = (bill as Bill_Production)?.repeatCount, target_count = (bill as Bill_Production)?.targetCount,
        }).ToArray();
    }

    private static string[] DesignationsOf(string name)
    {
        var thing = NamedThing(name);
        Require(thing is { Spawned: true }, $"{name} is not spawned");
        var manager = thing.Map.designationManager;
        return manager.AllDesignationsOn(thing).Concat(manager.AllDesignationsAt(thing.Position))
            .Select(d => d.def.defName).Distinct().OrderBy(d => d).ToArray();
    }

    private static object CurrentJob(string name)
    {
        var job = NamedPawn(name).CurJob;
        return job == null ? null : new
        {
            def = job.def.defName, load_id = job.loadID,
            targets = new[] { job.targetA, job.targetB, job.targetC }.Select(Target).ToArray(),
            queue_a = job.targetQueueA?.Select(Target).ToArray(),
            queue_b = job.targetQueueB?.Select(Target).ToArray(),
            counts = job.countQueue?.ToArray(),
        };
    }

    // A thing by its name, a cell by its coordinates.
    private static string Target(LocalTargetInfo target) =>
        !target.IsValid ? null : target.HasThing ? ThingName(target.Thing) : target.Cell.ToString();

    // A named thing by its name, any other thing by def and ID.
    private static string ThingName(Thing thing) =>
        Named.ids.FirstOrDefault(p => p.Value == thing.thingIDNumber).Key ?? $"{thing.def.defName}#{thing.thingIDNumber}";

    private static Dictionary<string, string> Components(string typeName)
    {
        var type = GenTypes.GetTypeInAnyAssembly(typeName);
        Require(type != null, $"No component type {typeName}; is its mod loaded?");
        var found = new Dictionary<string, string>();
        foreach (var map in Find.Maps)
            foreach (var component in map.components.Where(type.IsInstanceOfType))
                AddUnique(found, "map " + map.uniqueID, Scribe.saver.DebugOutputFor(component));
        foreach (var component in Current.Game.components.Where(type.IsInstanceOfType))
            AddUnique(found, "game", Scribe.saver.DebugOutputFor(component));
        foreach (var component in Find.World.components.Where(type.IsInstanceOfType))
            AddUnique(found, "world", Scribe.saver.DebugOutputFor(component));
        Require(found.Count > 0, $"No map, game or world component of type {typeName}");
        return found;
    }
}
