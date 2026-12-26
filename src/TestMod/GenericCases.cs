using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace LiveTests;

// Generic actions for suites that test a mod: spawn and name things, press their buttons, call the mod's methods, use
// designators and inspect what the named things save. Debug actions take no arguments, so the runner writes each
// action's request to the file named by LIVETEST_REQUEST before invoking it. The test mod references no other mod:
// things, comps and buttons are found by name, and a missing one fails the action with a message naming it. With the
// multiplayer module, the changes that must reach every peer run as synced methods, and the ones a player makes from
// the interface must not run inside a synchronized command.
public sealed class NamedThings : GameComponent
{
    public Dictionary<string, int> ids = new();
    /// <summary>Maps made by <c>Live: new map</c>, by name, to their unique ID.</summary>
    public Dictionary<string, int> maps = new();
    /// <summary>World objects, such as the caravans of <c>Live: caravan</c>, by name, to their ID.</summary>
    public Dictionary<string, int> worldObjects = new();
    /// <summary>What <c>Live: send caravan</c> waits for: the arrivals of named caravans, by name.</summary>
    internal Dictionary<string, Actions.CaravanArrivals> arrivals = new();
    public NamedThings(Game game) { }
    public override void ExposeData()
    {
        Scribe_Collections.Look(ref ids, "mpLiveNamedThings", LookMode.Value, LookMode.Value);
        Scribe_Collections.Look(ref maps, "mpLiveNamedMaps", LookMode.Value, LookMode.Value);
        Scribe_Collections.Look(ref worldObjects, "mpLiveNamedWorldObjects", LookMode.Value, LookMode.Value);
        Scribe_Collections.Look(ref arrivals, "mpLiveCaravanArrivals", LookMode.Value, LookMode.Deep);
        ids ??= new Dictionary<string, int>();
        maps ??= new Dictionary<string, int>();
        worldObjects ??= new Dictionary<string, int>();
        arrivals ??= new Dictionary<string, Actions.CaravanArrivals>();
    }
}

public static partial class Actions
{
    private static NamedThings Named => Current.Game.GetComponent<NamedThings>();

    private static JsonElement Request()
    {
        var path = Environment.GetEnvironmentVariable("LIVETEST_REQUEST");
        Require(!string.IsNullOrEmpty(path) && File.Exists(path), "No request file; these actions are driven by the runner");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.Clone();
    }

    private static bool Flag(JsonElement request, string name) =>
        request.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static int Int(JsonElement request, string name, int fallback)
    {
        if (!request.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number) return fallback;
        Require(value.TryGetInt32(out var number), $"{name} must be a whole number, not {value.GetRawText()}");
        return number;
    }

    private static string Str(JsonElement request, string name) =>
        request.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static Thing NamedThing(string name)
    {
        Require(name != null, "The request is missing the name of a thing, or gives it as something other than a string");
        Require(Named.ids.TryGetValue(name, out var id), $"No thing named {name}");
        return ById(id);
    }

    // Spawned things, a caravan's pawns, and things a spawned or travelling pawn carries, wears or holds.
    private static Thing ById(int id)
    {
        var maps = Find.Maps;
        var travellers = Find.World?.worldObjects.Caravans.SelectMany(c => c.PawnsListForReading).ToList() ?? new List<Pawn>();
        return maps.SelectMany(m => m.listerThings.AllThings).FirstOrDefault(t => t.thingIDNumber == id)
            ?? travellers.FirstOrDefault(p => p.thingIDNumber == id)
            ?? maps.SelectMany(m => m.mapPawns.AllPawnsSpawned).Concat(travellers).SelectMany(p =>
                    (p.apparel?.WornApparel ?? Enumerable.Empty<Thing>()).Concat(p.inventory?.innerContainer ?? Enumerable.Empty<Thing>())
                        .Concat(p.equipment?.AllEquipmentListForReading ?? Enumerable.Empty<Thing>()))
                .FirstOrDefault(t => t.thingIDNumber == id);
    }

    [DebugAction(Category, "Live: spawn", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void SpawnRequest()
    {
        var request = Request();
        var name = Str(request, "name");
        var def = DefDatabase<ThingDef>.GetNamedSilentFail(Str(request, "def") ?? "");
        Require(name != null && def != null, $"Unknown def {Str(request, "def")}; is its mod loaded?");
        Require(Str(request, "floor") is not { } floor || DefDatabase<TerrainDef>.GetNamedSilentFail(floor) != null, $"Unknown floor {Str(request, "floor")}");
        var materials = Int(request, "materials", 1);
        Require(materials >= 1, $"materials is how many times a frame's cost it holds, at least 1, not {materials}");
        MapByName(Str(request, "map"));
        SpawnNamed(name, def.defName, Flag(request, "frame"), Flag(request, "forbidden"), Flag(request, "powered"), Str(request, "floor"),
            materials, Str(request, "map"));
    }

    /// <summary>
    /// Spawns a pawn of "kind" without a faction near the colony, unconscious from anesthetic when "downed", on the map
    /// named "map" (by default the home map).
    /// </summary>
    [DebugAction(Category, "Live: spawn pawn", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void SpawnPawnRequest()
    {
        var request = Request();
        var kind = DefDatabase<PawnKindDef>.GetNamedSilentFail(Str(request, "kind") ?? "");
        Require(Str(request, "name") != null && kind != null, $"Unknown pawn kind {Str(request, "kind")}");
        MapByName(Str(request, "map"));
        SpawnNamedPawn(Str(request, "name"), kind.defName, Flag(request, "downed"), Str(request, "map"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void SpawnNamedPawn(string name, string kindName, bool downed, string mapName)
    {
        RequireSynchronized("Spawning must be synchronized");
        Require(!Named.ids.ContainsKey(name), $"{name} already exists");
        var map = MapByName(mapName);
        var cell = GenRadial.RadialCellsAround(map.Center, 40, true)
            .First(c => c.Standable(map) && !c.Fogged(map) && c.GetFirstPawn(map) == null && ReachesColony(map, c));
        var pawn = PawnGenerator.GeneratePawn(DefDatabase<PawnKindDef>.GetNamed(kindName));
        GenSpawn.Spawn(pawn, cell, map);
        if (downed) pawn.health.AddHediff(HediffDefOf.Anesthetic);
        Named.ids[name] = pawn.thingIDNumber;
        Emit("spawned", new { name, id = pawn.thingIDNumber, def = pawn.def.defName, downed = pawn.Downed });
    }

    /// <summary>
    /// Makes "name", a new player colonist, whatever colonists the game started with: with "violent" one capable of
    /// violence, and able to do every work type in "work" (such as ["Hunting"]); with "only" those are its only work, at
    /// priority 1. It is never downed, rested and fed, and has "joy" recreation when given (0 to 1). It wears what a
    /// colonist is generated with and holds no weapon, or the weapon def "weapon". It spawns on a free cell near the
    /// named thing "near", or near the centre of the map named "map" (by default the home map).
    /// </summary>
    [DebugAction(Category, "Live: colonist", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void ColonistRequest()
    {
        var request = Request();
        var work = request.TryGetProperty("work", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(w => w.ValueKind == JsonValueKind.String ? w.GetString() : w.GetRawText()).ToArray()
            : new string[0];
        foreach (var type in work)
            Require(DefDatabase<WorkTypeDef>.GetNamedSilentFail(type) != null, $"Unknown work type {type}; is its mod loaded?");
        var weapon = Str(request, "weapon");
        Require(weapon == null || DefDatabase<ThingDef>.GetNamedSilentFail(weapon) is { IsWeapon: true }, $"{weapon} is not a weapon");
        var joy = request.TryGetProperty("joy", out var value) && value.ValueKind == JsonValueKind.Number ? value.GetSingle() : -1f;
        Require(joy is -1f or >= 0f and <= 1f, $"joy is a level from 0 to 1, not {joy}");
        Require(Str(request, "near") == null || Str(request, "map") == null, "Give \"near\" or \"map\", not both: near puts the colonist on that thing's map");
        MapByName(Str(request, "map"));
        MakeColonist(Str(request, "name"), Str(request, "near"), Flag(request, "violent"), work, Flag(request, "only"), weapon, joy,
            Str(request, "map"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void MakeColonist(string name, string near, bool violent, string[] work, bool only, string weapon, float joy,
        string mapName)
    {
        RequireSynchronized("Making a colonist must be synchronized");
        Require(name != null && !Named.ids.ContainsKey(name), $"{name ?? "A colonist without a name"} already exists");
        var center = near == null ? null : NamedThing(near);
        Require(center == null || center.Spawned, $"{near} is not spawned");
        var map = center?.Map ?? MapByName(mapName);
        var types = work.Select(w => DefDatabase<WorkTypeDef>.GetNamed(w)).ToList();
        var pawn = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer,
            canGeneratePawnRelations: false, mustBeCapableOfViolence: violent, dontGiveWeapon: true,
            validatorPreGear: p => types.All(t => !p.WorkTypeIsDisabled(t))));
        // The generator gives up on its validator after many tries rather than fail.
        Require(types.All(t => !pawn.WorkTypeIsDisabled(t)) && !(violent && pawn.WorkTagIsDisabled(WorkTags.Violent)) && !pawn.Downed,
            $"Could not generate a colonist able to do {string.Join(", ", work.Concat(violent ? new[] { "violence" } : new string[0]))}");
        if (only)
        {
            pawn.workSettings.EnableAndInitialize();
            foreach (var type in DefDatabase<WorkTypeDef>.AllDefs)
                if (!pawn.WorkTypeIsDisabled(type)) pawn.workSettings.SetPriority(type, 0);
            foreach (var type in types) pawn.workSettings.SetPriority(type, 1);
        }
        pawn.equipment?.DestroyAllEquipment();
        if (weapon != null)
        {
            var weaponDef = DefDatabase<ThingDef>.GetNamed(weapon);
            pawn.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(weaponDef, GenStuff.DefaultStuffFor(weaponDef)));
        }
        pawn.needs.rest.CurLevel = 1f;
        pawn.needs.food.CurLevel = 1f;
        if (joy >= 0f && pawn.needs.joy != null) pawn.needs.joy.CurLevel = joy;
        var from = center?.Position ?? map.Center;
        var cell = GenRadial.RadialCellsAround(from, center == null ? 40 : 10, false)
            .Where(c => c.InBounds(map) && c.Standable(map) && !c.Fogged(map) && c.GetFirstPawn(map) == null
                && (center != null || ReachesColony(map, c)))
            .DefaultIfEmpty(IntVec3.Invalid)
            .First();
        Require(cell.IsValid, $"No free cell near {near ?? "the map's centre"} for {name}");
        GenSpawn.Spawn(pawn, cell, map);
        Named.ids[name] = pawn.thingIDNumber;
        Emit("spawned", new { name, id = pawn.thingIDNumber, def = pawn.def.defName, downed = pawn.Downed, colonist = pawn.Name.ToStringFull });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    /// <param name="materials">
    /// For a frame, how many times its cost it holds. A failed construction drops half of a frame's materials, rounded at
    /// random, and puts a blueprint back, whose frame then takes the cost again. A frame holding its cost alone can never
    /// be rebuilt. Rebuilding after n failures of the same thing takes about n + 1 times its cost, a little more when the
    /// rounding goes against it, so a case that waits for every frame to finish should give it several times its cost.
    /// </param>
    public static void SpawnNamed(string name, string defName, bool frame, bool forbidden, bool powered, string floor, int materials,
        string mapName)
    {
        RequireSynchronized("Spawning must be synchronized");
        Require(!Named.ids.ContainsKey(name), $"{name} already exists");
        var def = DefDatabase<ThingDef>.GetNamed(defName);
        var map = MapByName(mapName);
        // Deterministic search from the centre: this runs inside a synchronized command on every peer.
        var item = def.category == ThingCategory.Item;
        var flooring = floor == null ? null : DefDatabase<TerrainDef>.GetNamed(floor);
        var cell = GenRadial.RadialCellsAround(map.Center, 40, true)
            .First(c => item
                ? c.Standable(map) && !c.Fogged(map) && c.GetFirstItem(map) == null && c.GetEdifice(map) == null
                // With a floor to lay, the ground itself may not take the building yet.
                : (flooring != null || GenConstruct.CanPlaceBlueprintAt(def, c, Rot4.North, map, godMode: true).Accepted)
                    && GenAdj.OccupiedRect(c, Rot4.North, def.Size).ExpandedBy(1).All(o => o.InBounds(map) && o.Standable(map) && !o.Fogged(map)
                        && (flooring == null || o.GetFirstItem(map) == null && o.GetEdifice(map) == null))
                    // Colonists must be able to walk there, for cases where they work on it.
                    && ReachesColony(map, c));
        if (flooring != null)
        {
            // The floor a player would build first, such as the factory floor some production buildings need.
            foreach (var c in GenAdj.OccupiedRect(cell, Rot4.North, def.Size).ExpandedBy(1))
                map.terrainGrid.SetTerrain(c, flooring);
            var placeable = GenConstruct.CanPlaceBlueprintAt(def, cell, Rot4.North, map, godMode: true);
            Require(placeable.Accepted, $"{def.defName} cannot stand on {floor} at {cell}: {placeable.Reason}");
        }
        var stuff = def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null;
        Thing thing;
        if (frame)
        {
            // A frame with every material delivered, times materials: colonists only have to finish construction.
            var built = (Frame)ThingMaker.MakeThing(def.frameDef, stuff);
            foreach (var cost in def.CostListAdjusted(stuff))
                // In stacks no larger than the material's own limit.
                for (var left = cost.count * materials; left > 0;)
                {
                    var material = ThingMaker.MakeThing(cost.thingDef);
                    material.stackCount = Math.Min(left, cost.thingDef.stackLimit);
                    left -= material.stackCount;
                    Require(built.resourceContainer.TryAdd(material), $"{def.defName} frame refused {material.stackCount} {cost.thingDef.defName}");
                }
            thing = built;
        }
        else thing = ThingMaker.MakeThing(def, stuff);
        if (thing.def.CanHaveFaction) thing.SetFaction(Faction.OfPlayer);
        thing = GenSpawn.Spawn(thing, cell, map, Rot4.North);
        if (forbidden) thing.SetForbidden(true, warnOnFail: false);
        if (powered) PowerFromBattery(thing, map);
        Named.ids[name] = thing.thingIDNumber;
        Emit("spawned", new { name, id = thing.thingIDNumber, def = defName });
    }

    // A charged battery in connection range: the building connects to it on its own, as when built next to one. Power
    // nets are rebuilt on the next tick, so the building is powered only once the game runs.
    private static void PowerFromBattery(Thing thing, Map map)
    {
        Require(thing.TryGetComp<CompPowerTrader>() != null, $"{thing.def.defName} takes no power");
        var def = ThingDefOf.Battery;
        var cell = GenRadial.RadialCellsAround(thing.Position, 5, false)
            .First(c => GenConstruct.CanPlaceBlueprintAt(def, c, Rot4.North, map, godMode: true).Accepted
                && GenAdj.OccupiedRect(c, Rot4.North, def.Size).All(o => o.Standable(map) && !o.Fogged(map)));
        var battery = ThingMaker.MakeThing(def, def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null);
        battery.SetFaction(Faction.OfPlayer);
        battery = GenSpawn.Spawn(battery, cell, map, Rot4.North);
        battery.TryGetComp<CompPowerBattery>().SetStoredEnergyPct(1f);
    }

    /// <summary>Finishes the research projects in "research" on every peer, as the research screen's dev button does.</summary>
    [DebugAction(Category, "Live: research", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void ResearchRequest()
    {
        foreach (var name in Request().GetProperty("research").EnumerateArray().Select(r => r.GetString()))
        {
            Require(DefDatabase<ResearchProjectDef>.GetNamedSilentFail(name) != null, $"Unknown research {name}; is its mod loaded?");
            FinishResearch(name);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void FinishResearch(string name)
    {
        RequireSynchronized("Research must be synchronized");
        Find.ResearchManager.FinishProject(DefDatabase<ResearchProjectDef>.GetNamed(name), doCompletionDialog: false);
        Emit("researched", new { research = name });
    }

    /// <summary>
    /// Names an existing thing on every peer: "pick" is colonist (one wearing apparel), fighter (one capable of
    /// violence), armed (one holding a weapon; when nobody holds one, the first fighter is handed a revolver), apparel (worn by "of") or weapon (held by "of").
    /// </summary>
    [DebugAction(Category, "Live: name", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void NameRequest()
    {
        var request = Request();
        NameExisting(Str(request, "name"), Str(request, "pick"), Str(request, "of"));
    }

    // Runs inside the synchronized naming command, so every peer hands out the same weapon.
    private static Pawn Armed()
    {
        var colonists = Find.Maps.First().mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).ToList();
        var armed = colonists.FirstOrDefault(p => p.equipment?.Primary != null && !p.Downed);
        if (armed != null) return armed;
        var fighter = colonists.FirstOrDefault(p => !p.WorkTagIsDisabled(WorkTags.Violent) && !p.Downed && p.equipment != null);
        if (fighter == null) return null;
        fighter.equipment.AddEquipment((ThingWithComps)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("Gun_Revolver")));
        return fighter;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void NameExisting(string name, string pick, string of)
    {
        RequireSynchronized("Naming must be synchronized");
        Thing thing = pick switch
        {
            "colonist" => Find.Maps.First().mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber)
                .FirstOrDefault(p => p.apparel?.WornApparelCount > 0),
            "fighter" => Find.Maps.First().mapPawns.FreeColonistsSpawned.OrderBy(p => p.thingIDNumber)
                .FirstOrDefault(p => !p.WorkTagIsDisabled(WorkTags.Violent) && !p.Downed),
            "armed" => Armed(),
            "apparel" => (NamedThing(of) as Pawn)?.apparel?.WornApparel.OrderBy(a => a.thingIDNumber).FirstOrDefault(),
            "weapon" => (NamedThing(of) as Pawn)?.equipment?.Primary,
            _ => throw new InvalidOperationException("Unknown pick " + pick),
        };
        Require(thing != null, $"Found no {pick} to name {name}");
        Named.ids[name] = thing.thingIDNumber;
        Emit("named", new { name, id = thing.thingIDNumber, def = thing.def.defName });
    }

    /// <summary>
    /// Runs a button's own delegate, as a click would. In a multiplayer game Multiplayer must turn it into a command; if
    /// the sync patch is missing the click changes only this peer and the pair comparison fails.
    /// The button is a command held in a comp field ("comp" and "field"), or a gizmo whose label is the translation
    /// of "label_key". It is a named thing's ("thing"), or a named world object's ("world_object", such as a caravan;
    /// "comp" is then a WorldObjectComp), which this peer then shows on the world and selects, as a click on it does.
    /// </summary>
    [DebugAction(Category, "Live: press", allowedGameStates = AllowedGameStates.Playing)]
    public static void Press()
    {
        RequireInterface("Press from the interface, like a player");
        var request = Request();
        var (name, target) = ClickableTargetOf(request);
        Command command;
        if (Str(request, "field") is { } field)
        {
            var compType = Str(request, "comp");
            if (target is WorldObject) SelectAlone(target);
            var comp = CompOf(target, compType);
            Require(comp != null, $"{DefName(target)} has no {compType}");
            command = comp.GetType().GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(comp) as Command;
            Require(command != null, $"{compType}.{field} is not a button");
        }
        else command = (Command)FindGizmo(target, null, Str(request, "label_key"));
        Require(!command.Disabled, $"{command.Label} is disabled: {command.disabledReason}");
        switch (command)
        {
            case Command_Toggle toggle: toggle.toggleAction(); break;
            case Command_Action action: action.action(); break;
            default: throw new InvalidOperationException($"{command.GetType().Name} buttons are not supported");
        }
        Emit("pressed", new { thing = target is Thing ? name : null, world_object = target is WorldObject ? name : null, button = command.Label });
    }

    /// <summary>
    /// Calls a mod method from the interface, as its UI would: "type" and "method", on a new instance when "new" is
    /// true, otherwise static; "args" are names of things; "select" selects a named thing first; "choose_option"
    /// runs the action of the float menu option the method returns. In a multiplayer game Multiplayer must turn a
    /// synced method or delegate into a command.
    /// </summary>
    [DebugAction(Category, "Live: invoke", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void Invoke()
    {
        RequireInterface("Invoke from the interface, like a player");
        var request = Request();
        var type = GenTypes.GetTypeInAnyAssembly(Str(request, "type"));
        Require(type != null, $"No type {Str(request, "type")}; is its mod loaded?");
        // Arguments are names of things, of defs where the parameter takes a def, or "true"/"false" for a bool.
        var names = request.TryGetProperty("args", out var a) ? a.EnumerateArray().Select(x => x.GetString()).ToArray() : Array.Empty<string>();
        var method = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(m => m.Name == Str(request, "method") && m.GetParameters().Length == names.Length)
            .OrderBy(m => m.DeclaringType == type ? 0 : 1).FirstOrDefault();
        Require(method != null, $"No {type.Name}.{Str(request, "method")} taking {names.Length} arguments");
        var args = method.GetParameters().Select((p, i) => typeof(Def).IsAssignableFrom(p.ParameterType)
            ? GenDefDatabase.GetDef(p.ParameterType, names[i])
            // A flag, such as whether the thing is in the inventory.
            : p.ParameterType == typeof(bool) ? bool.Parse(names[i])
            : (object)NamedThing(names[i])).ToArray();
        if (Str(request, "select") is { } selected)
        {
            Find.Selector.ClearSelection();
            Find.Selector.Select(NamedThing(selected), playSound: false, forceDesignatorDeselect: false);
        }
        var on = Str(request, "on");
        var instance = method.IsStatic ? null
            : on == "window" ? Find.WindowStack.Windows.FirstOrDefault(w => w.GetType() == type)
                ?? throw new InvalidOperationException($"No {type.Name} window is open")
            // A comp's method is called on the named thing's comp of that type.
            : on != null && typeof(ThingComp).IsAssignableFrom(type) ? (NamedThing(on) as ThingWithComps)?.AllComps.FirstOrDefault(c => type.IsInstanceOfType(c))
                ?? throw new InvalidOperationException($"{on} has no {type.Name}")
            : on != null ? NamedThing(on)
            : request.TryGetProperty("new", out var n) && n.GetBoolean() ? Activator.CreateInstance(type, nonPublic: true)
            : throw new InvalidOperationException($"{type.Name}.{method.Name} needs an instance; pass \"new\": true or \"on\"");
        var result = method.Invoke(instance, args);
        // A method that builds float menu options: choose one, as a click in the menu would. With several, the one
        // labelled with the translation of "option_key".
        FloatMenuOption option = null;
        if (Flag(request, "choose_option"))
        {
            var options = result as IEnumerable<FloatMenuOption> ?? (result is FloatMenuOption single ? new[] { single } : []);
            var list = options.ToList();
            option = Str(request, "option_key") is { } key ? list.FirstOrDefault(o => o.Label == key.Translate().ToString())
                : list.Count == 1 ? list[0] : null;
            Require(option?.action != null && !option.Disabled,
                $"{type.Name}.{method.Name} offered no option to choose: {string.Join(", ", list.Select(o => o.Label))}");
            option.action();
        }
        // A window's confirm button calls its method, then closes the window.
        if (Flag(request, "close_window"))
        {
            Require(instance is Window, "Only a window can be closed");
            Find.WindowStack.TryRemove((Window)instance);
        }
        Emit("invoked", new { type = type.FullName, method = method.Name, option = option?.Label });
    }

    /// <summary>
    /// Uses a designator on the cell of a named thing: "type", optional "def" (a ThingDef or TerrainDef name, for a
    /// designator built with one, such as Designator_Build) and optional "fields" (name to a bool, number, def name or
    /// enum member name). A field with a setter, "Set" and its capitalised name taking the field's type (such as
    /// Designator_Build.SetStuffDef for "stuffDef"), is set through it rather than written. A Designator_Build's stuff
    /// must be a stuff the def can be made of.
    /// In a multiplayer game Multiplayer syncs designations, with the designator's state written by its sync worker.
    /// </summary>
    [DebugAction(Category, "Live: designate", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void Designate()
    {
        RequireInterface("Designate from the interface, like a player");
        var request = Request();
        var type = GenTypes.GetTypeInAnyAssembly(Str(request, "type"));
        Require(type != null && typeof(Designator).IsAssignableFrom(type), $"No designator {Str(request, "type")}");
        BuildableDef def = null;
        if (Str(request, "def") is { } defName)
        {
            // Looked up silently: GenDefDatabase.GetDef would log an error for an unknown name.
            def = (BuildableDef)DefDatabase<ThingDef>.GetNamedSilentFail(defName) ?? DefDatabase<TerrainDef>.GetNamedSilentFail(defName);
            Require(def != null, $"No ThingDef or TerrainDef {defName}");
        }
        var constructor = DesignatorArguments.Constructor(type, def != null, typeof(BuildableDef));
        var designator = (Designator)constructor.Invoke(def == null ? [] : [def]);
        if (request.TryGetProperty("fields", out var fields))
            foreach (var field in fields.EnumerateObject())
            {
                var info = DesignatorArguments.Field(type, field.Name);
                Require(info != null, $"{type.Name} has no field {field.Name}");
                var value = ConvertValue(field.Value, info.FieldType);
                // Checked before the setter: SetStuffDef draws the stuff's icon, which throws for a def that is no stuff.
                if (designator is Designator_Build stuffed && field.Name == "stuffDef" && value is ThingDef stuffValue)
                    RequireStuffFor(stuffed, stuffValue);
                if (!info.IsStatic && DesignatorArguments.Setter(type, field.Name, info.FieldType) is { } setter) setter.Invoke(designator, [value]);
                else info.SetValue(info.IsStatic ? null : designator, value);
            }
        if (designator is Designator_Build { StuffDefRaw: { } stuff } build)
            RequireStuffFor(build, stuff);
        IntVec3 cell;
        if (Str(request, "at") is { } at)
        {
            cell = NamedThing(at).Position;
            var accepted = designator.CanDesignateCell(cell);
            Require(accepted.Accepted, $"{type.Name} refuses {cell}: {accepted.Reason}");
        }
        else
        {
            // The cell a player could pick.
            var map = Find.CurrentMap;
            cell = GenRadial.RadialCellsAround(map.Center, 40, true).FirstOrDefault(c => designator.CanDesignateCell(c).Accepted);
            Require(cell.IsValid && cell != default, $"{type.Name} accepts no cell near the map centre");
        }
        designator.DesignateSingleCell(cell);
        Emit("designated", new
        {
            type = type.FullName, cell = cell.ToString(), def = (designator as Designator_Place)?.PlacingDef?.defName,
            stuff = (designator as Designator_Build)?.StuffDef?.defName,
        });
    }

    /// <summary>A stuff the build's def can be made of; nothing to check before the designator has a def.</summary>
    private static void RequireStuffFor(Designator_Build build, ThingDef stuff)
    {
        if (build.PlacingDef == null) return;
        Require(build.PlacingDef is ThingDef { MadeFromStuff: true } madeFromStuff && stuff.IsStuff && stuff.stuffProps.CanMake(madeFromStuff),
            $"{stuff.defName} is not a stuff for {build.PlacingDef.defName}");
    }

    /// <summary>
    /// Everything the named things save, each with the unique ID of its map, and under "world_objects" the named world
    /// objects, with whether they exist, their tile and a caravan's pawns. Equal output on both peers means equal state.
    /// A pawn in a caravan is on no map (-1), and its holder is the caravan. Counts, areas and designations are
    /// the home map's; with more maps, "maps" lists each one's ID, name, tile and size, and "other_maps" holds the other
    /// maps' counts, areas and designations by ID.
    /// </summary>
    [DebugAction(Category, "Live: inspect", allowedGameStates = AllowedGameStates.Invalid)]
    public static void Inspect()
    {
        var things = new Dictionary<string, object>();
        var windows = new Dictionary<string, int>();
        var request = File.Exists(Environment.GetEnvironmentVariable("LIVETEST_REQUEST") ?? "") ? Request() : default;
        var counted = request.ValueKind == JsonValueKind.Object && request.TryGetProperty("count", out var defs)
            ? defs.EnumerateArray().Select(d => d.GetString()).ToArray() : Array.Empty<string>();
        var home = Current.Game != null && Find.Maps.Count > 0 ? MapContents(Find.Maps.First(), counted) : MapContents(null, counted);
        object maps = null, otherMaps = null;
        if (Current.Game != null && Find.Maps.Count > 0)
        {
            if (request.ValueKind == JsonValueKind.Object && request.TryGetProperty("windows", out var types))
                foreach (var type in types.EnumerateArray().Select(t => t.GetString()))
                    windows[type] = Find.WindowStack.Windows.Count(w => w.GetType().FullName == type);
            if (Find.Maps.Count > 1)
            {
                maps = Find.Maps.OrderBy(m => m.uniqueID).Select(m => new
                {
                    id = m.uniqueID, name = MapName(m), tile = (int)m.Tile, size = new[] { m.Size.x, m.Size.z },
                }).ToArray();
                otherMaps = Find.Maps.Skip(1).OrderBy(m => m.uniqueID).ToDictionary(m => m.uniqueID.ToString(), m =>
                {
                    var contents = MapContents(m, counted);
                    // Named members: the serializer writes no tuple fields.
                    return (object)new { counts = contents.Counts, areas = contents.Areas, designations = contents.Designations };
                });
            }
        }
        var worldObjects = Current.Game == null || Find.World == null ? new Dictionary<string, object>()
            : Named.worldObjects.OrderBy(p => p.Key).ToDictionary(p => p.Key, p => WorldObjectReport(p.Value));
        if (Current.Game != null)
            foreach (var (name, id) in Named.ids.OrderBy(p => p.Key))
            {
                var thing = ById(id);
                // A pawn saves too much that legitimately differs between peers (UI, caches); report what matters.
                things[name] = new
                {
                    id, map = thing?.MapHeld?.uniqueID ?? -1, spawned = thing?.Spawned ?? false, holder = thing?.ParentHolder?.ToString(),
                    saved = thing == null || thing is Pawn ? null : Scribe.saver.DebugOutputFor(thing),
                    style = thing is Pawn { story: not null } pawn
                        ? $"{pawn.story.hairDef?.defName} {pawn.story.HairColor} {pawn.style?.beardDef?.defName}" : null,
                };
            }
        var tick = Current.Game == null ? -1 : Find.TickManager.TicksGame;
        var colonists = Current.Game == null || Find.Maps.Count == 0 ? null : Find.Maps.First().mapPawns.FreeColonistsSpawned
            .OrderBy(p => p.thingIDNumber)
            .Select(p => $"{p.LabelShort}: {p.CurJobDef?.defName ?? "none"}{(p.Drafted ? " drafted" : "")}{(p.WorkTypeIsDisabled(WorkTypeDefOf.Construction) ? " cannot-construct" : "")}")
            .ToArray();
        var inspected = new Dictionary<string, object>
        {
            ["tick"] = tick, ["things"] = things, ["counts"] = home.Counts, ["areas"] = home.Areas, ["designations"] = home.Designations,
            ["windows"] = windows, ["colonists"] = colonists, ["world_objects"] = worldObjects,
        };
        // With one map there are no maps or other_maps.
        if (maps != null)
        {
            inspected["maps"] = maps;
            inspected["other_maps"] = otherMaps;
        }
        Emit("inspected", inspected);
    }

    // How many things of each counted def a map holds, and its areas' and designations' sizes.
    private static (Dictionary<string, int> Counts, Dictionary<string, int> Areas, Dictionary<string, int> Designations) MapContents(
        Map map, string[] counted)
    {
        var counts = new Dictionary<string, int>();
        var areas = new Dictionary<string, int>();
        var designations = new Dictionary<string, int>();
        if (map == null) return (counts, areas, designations);
        foreach (var def in counted)
            counts[def] = map.listerThings.AllThings.Count(t => t.def.defName == def);
        foreach (var area in map.areaManager.AllAreas)
            areas[AreaKey(area)] = area.TrueCount;
        foreach (var group in map.designationManager.AllDesignations.GroupBy(d => d.def.defName))
            designations[group.Key] = group.Count();
        return (counts, areas, designations);
    }
}
