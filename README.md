# RimWorld live tests

A harness that tests RimWorld mods in the real game. The runner starts one or more muted RimWorld 1.7 games with
throwaway profiles, drives them through the debug actions of a test mod, run through
[RIMAPI](https://github.com/IlyaChichkov/RIMAPI), and writes a report a tester can attach to an issue. A case passes
only on fresh log events and on the state the games report, never because an action was accepted. Any ERROR or
FATAL line in a game's log fails the run, unless it matches a known issue.

A repository that uses the harness keeps only its own cases (its *case pack*) and a small wrapper that pins the
harness, the way a Gradle project keeps `gradlew` and `gradle-wrapper.properties`. The harness is fetched once per
pinned commit and built together with the case pack into one runner. Testers download that runner as a single
self-contained file per OS, with the mods under test inside.

## Layout

| Path | What it is |
|---|---|
| `src/Runner` | The runner: finds the game, stages mods, starts the games, runs a suite, writes the report |
| `src/TestMod` | The test mod's generic actions: snapshot, time control, spawn, name, new map, caravan, name world object, incident, dialog, view, select, right click, press, invoke, designate, inspect, state, GUI changes (gizmos, windows, inspect tabs), mod settings, save and load |
| `modules/multiplayer` | Two games running [Multiplayer](https://github.com/rwmt/Multiplayer): hosting, joining, several colonies, the Dialogs button, the arbiter, config sync, session state, save/reload, rejoin and warm join through join points |
| `build/LiveTests.proj` | Builds a repo's runner and test mod, and its downloads (`Bundle`) |
| `wrapper/livetests-wrapper.targets` | The wrapper a repo checks in |
| `pins.json` | The mods every run loads: Harmony and RIMAPI |

A module adds what a family of suites needs, to both the runner and the test mod. A suite without modules runs one
game (`SuiteDefinition.SingleGame`), which is enough for a single-player mod.

## Using it from a repository

Copy `wrapper/livetests-wrapper.targets` into a folder of your repo, and add next to it:

- `livetests.proj`, the pin:

  ```xml
  <Project>
    <PropertyGroup>
      <LiveTestsHarnessRepository>https://github.com/RimWorld-mods-patches/rimworld-livetests.git</LiveTestsHarnessRepository>
      <LiveTestsHarnessVersion>0.1.0</LiveTestsHarnessVersion>
      <LiveTestsHarnessCommit><!-- full commit hash --></LiveTestsHarnessCommit>
      <LiveTestsModules>multiplayer</LiveTestsModules>         <!-- or empty -->
      <LiveTestsExecutable>my-mod-livetests</LiveTestsExecutable>
      <LiveTestsDownloadName>MyMod-livetests</LiveTestsDownloadName>
      <LiveTestsArtifacts>$(MSBuildThisFileDirectory)../artifacts/livetests</LiveTestsArtifacts>
    </PropertyGroup>
    <Import Project="livetests-wrapper.targets" />
  </Project>
  ```

- `livetests.json`, the dependency manifest: the repo's name, where testers report, and its mods. `"source": "self"`
  is a mod this repo builds; the bundle embeds it. Any other mod is pinned, either to a download and its SHA-256
  (`url`, `sha256`) or, floating like Gradle's `1.+`, to the asset of a GitHub release whose name matches a pattern
  (`release`, `asset`). A floating pin is resolved when the bundle is built and checked against the SHA-256 GitHub
  reports for the asset; the report records which asset a run used. `"embed": true` puts a pinned mod into the bundle,
  otherwise the runner downloads it on first run. A repo may re-pin a mod of `pins.json`.

  ```json
  {
    "name": "My Mod",
    "issues": "owner/my-mod",
    "mods": [
      { "packageId": "me.mymod", "name": "My Mod", "source": "self" },
      { "packageId": "other.library", "name": "Library", "version": "1.2", "embed": true,
        "url": "https://github.com/other/library/releases/download/v1.2/Library.zip", "sha256": "…" },
      { "packageId": "other.framework", "name": "Framework", "embed": true,
        "release": "other/framework@latest-build", "asset": "Framework-*.zip" }
    ]
  }
  ```

- `Runner/*.cs`: the suites, registered in `Suites.RegisterCasePack`; the first is the default.

  ```csharp
  namespace LiveTests.Runner;

  internal static partial class Suites
  {
      static partial void RegisterCasePack(List<SuiteDefinition> suites) => suites.Add(MySuite.Definition);
  }
  ```

- `TestMod/*.cs` (optional): more actions on the test mod's `Actions` class. Register them in
  `static partial void RegisterCasePack()` and add snapshot fields through `SnapshotFields`.
- `TestMod/TestMod.props` (optional): MSBuild settings the test mod's project imports, such as a reference to your
  mod's assembly, so actions can implement its interfaces or call it directly. Keep the reference out of the test mod's
  output; your mod brings the assembly to the game:

  ```xml
  <Project>
    <ItemGroup>
      <Reference Include="MyMod" HintPath="$(MSBuildThisFileDirectory)../../Assemblies/MyMod.dll" Private="false" />
    </ItemGroup>
  </Project>
  ```
- `known-issues.json` and `THIRD-PARTY-NOTICES.txt` (optional): log errors to report as known instead of failing the
  run, and notices for the mods your bundle embeds.

A known issue holds for the whole run, in every case and suite. An error that one case causes on purpose, such as a
refusal it checks, is better declared in that case. Call `ExpectError` inside the case's work, with a regex matched as
a known issue's pattern is, against the line and the exception's first frame:

```csharp
await Step("MAP02", async () =>
{
    ExpectError("No map named nowhere");
    // ... make the request the game refuses, then return the evidence
});
```

That error doesn't fail the run when any game logs it while the case runs: from the case's start until it ends,
after its wait for the errors it expects. The report lists it as `Expected by case MAP02, seen 1x: …`. The same error
still fails the run when another case logs it, or when it comes before, between or after the cases. A case that passes
but hasn't logged an error it expects within 5 seconds fails, so a declaration can't outlive its error.

A mod a suite needs that the manifest does not pin is taken from the tester's Mods or Workshop folder, or from
`--mod`. The report lists what was loaded, with versions.

When such a mod is missing and its source is a Steam Workshop page (`https://steamcommunity.com/sharedfiles/filedetails/?id=…`),
the runner asks the Steam client to download it, through the game's own Steam API library and the account the tester
is signed in to. The runner handles no login, and the item is downloaded, not subscribed: the tester's subscriptions do
not change, and Steam keeps the item in the Workshop folder as it keeps a subscribed one. Steam must be running; while
the download runs it shows the tester as playing RimWorld. A mod Steam cannot download stays in the missing-mods error,
with the reason.

### The test mod's actions

A suite drives a game through the test mod's debug actions, `Live: <name>`, with `Peer.InvokeAsync`, or
`Peer.RequestAsync` for an action that reads a request. Each action's doc comment in `src/TestMod` and
`modules/*/TestMod` says what it takes. Changes every peer must see (spawn, name, research) run as synchronized
commands; changes a player makes (press, invoke, designate, gui) run from the interface of one peer, so a missing
sync patch changes only that peer's game.

Each request has an ID, such as `client-12`, and the test mod writes it in `request` on every event the request causes. A
synchronized command carries the ID to every game, which all write its event. `RequestAsync` returns only the event with
its own ID, so both players can ask for the same action at once and each gets its own answer. A request whose event never
comes fails with `No spawned event from client for request client-12 ('Live: colonist') in 15 s`, and with the requests
that did get such an event. `Peer.EventAsync`, for an action without a request, takes the next event of its name, whoever
caused it.

A case pack's own actions and synchronized methods need nothing for this, as long as they report before they return. One
that reports later, such as once a window was drawn, keeps `RequestId` from when it ran and gives it to `Emit`:

```csharp
pickRequest = RequestId;                                     // in the action
Emit("road_picked", new { road = roadToPick }, pickRequest); // when the menu was drawn
```

`AskWhileCommandWaitsAsync` tests this in the harness itself. It holds back one game with `hold commands` until the other
player's command and its own both wait there, so the other's event always comes first.

RIMAPI lists and runs the actions (`/api/v1/dev/debug-actions`). Before it runs one it makes the debug menu's own
check: an action declares the game states it needs (`allowedGameStates`), and one that needs a map
(`PlayingOnMap`) is refused while the world shows. A refused or failing action fails the case with RIMAPI's message,
such as `HTTP 400 validation_error: Request validation failed: debug action is not allowed in the current game state`.
RIMAPI finds the actions by scanning every loaded assembly on the game's main thread; the test mod remembers what it
found (`ActionScanPatch`), as a scan for every request slows a Multiplayer game down for both players.

`new map` generates a second player map, for mods that read the map a player looks at inside the game tick: with two
maps the peers can look at different ones. It runs as a synchronized command and settles the first free tile next to
the home tile, the free tile with the lowest ID: one where a base can stand, not impassable mountains, with no world
object on it. With no free tile the action fails naming each neighbour and why it is taken. `generator` names the
`MapGeneratorDef` (by default `Base_Player`) and `size` its width (by default the home map's). The map is named like a
thing, and `spawn`, `spawn pawn` and `colonist` put a thing on it with `map`; without one they use the home map. A
starting game with `NoThreats` clears the new map's threats as it did the first, and a `Sterile` one clears the new
map to plain soil. The event reports the map's unique ID, tile, size and terrain hash, and with `Sterile` what it
cleared and the new map's census. Once there are two maps, `inspect` reports each map's ID, name, tile and size under
`maps`, each named thing's map ID, and the other maps' counts, areas and designations under `other_maps` by ID; the
top-level ones stay the home map's:

```csharp
var made = await host.RequestAsync("new map", "map_created", new JsonObject { ["name"] = "B" }, ct, 180);
await host.RequestAsync("spawn", "spawned", new JsonObject { ["name"] = "wall b", ["def"] = "Wall", ["map"] = "B" }, ct);
// inspect: things["wall b"].map == made["id"] on both peers
```

`view` switches what one game looks at, as a player's click on a map's tab or on the world button does, and is never
synchronized: `map` names a map made by `new map`, `map_id` gives any map's unique ID, neither means the home map, and
`world: true` shows the world. A mod that reads the viewed map (`Find.CurrentMap`) inside the game tick then reads a
different map on each peer. So do the harness's own actions that read it, such as `designate` without `at`: a case that
switched the view switches back, or names the map, before them, and RIMAPI refuses the actions that need a map
while the world shows. `press`, `gui` and `state` run in either view, but a thing's button or tab still needs a
map in view. The snapshot reports each game's `view` (`map` or `world`) and `current_map`. With the
multiplayer module Multiplayer reports each view change to the server as a `PlayerCount` command, which reaches both
peers; the snapshot's `received_command_types` counts the commands a game received by type, so a case can tell that
command from one an action sent:

```csharp
await client.RequestAsync("view", "view_requested", new JsonObject { ["map"] = "B" }, ct);
await WaitPair(p => (int?)p[1]["current_map"] == mapB && (string?)p[1]["view"] == "map");  // the host's view is unchanged
await host.RequestAsync("view", "view_requested", new JsonObject { ["world"] = true }, ct);
```

`select` replaces one game's selection with named things, as a player's clicks would, and is never synchronized:
each player has their own selection, and so does each peer. A mod that acts on the selection then acts on that
peer's. The snapshot reports each game's `selected` things, and with the multiplayer module its `received_commands`,
so a case can tell that an action sent no command. The action fails if the game selects anything other than the
named things, in order. Selecting a thing on a map the peer is not looking at switches that peer to that map, as in
vanilla, and Multiplayer then sends its `PlayerCount` view report, as for `view`:

```csharp
await Select(client, "cook");   // the host's selection is left as it was
await Select(client);           // clears the client's selection
```

`designate` uses a designator from one game's interface, as a player's click with it would, on the cell of the named
thing `at` (or the first cell near the map centre it accepts). `type` names the designator. A designator built for a
def, such as `Designator_Build` from the architect menu, takes `def`, a ThingDef or TerrainDef name; a type with no
constructor taking a BuildableDef refuses one, and one that needs it refuses to go without. `fields` sets the
designator's fields by name, through a setter `Set<Field>` when it has one, such as `SetStuffDef` for `stuffDef`; a
`Designator_Build`'s stuff must be a stuff the def can be made of. The event reports the type, the cell, and the
def and stuff placed. A steel wall over a wood one, as a player replaces a wall:

```csharp
// spawn makes a thing of its default stuff: wood for a wall.
await host.RequestAsync("spawn", "spawned", new JsonObject { ["name"] = "wall", ["def"] = "Wall" }, ct);
await client.RequestAsync("designate", "designated", new JsonObject
{
    ["type"] = "RimWorld.Designator_Build", ["def"] = "Wall", ["fields"] = new JsonObject { ["stuffDef"] = "Steel" }, ["at"] = "wall",
}, ct);
// inspect: a Blueprint_Build of Wall, stuff Steel, on the wall's cell, on both peers
```

`gui` changes what only a drawn interface can: a field while a gizmo, a window or an inspect tab draws, in a real
OnGUI event, where compat and Multiplayer watch it; inside a tab it can also press a button by its label key or
call a method. A tab is opened for a named thing on one game, as a player opens it. Multiplayer often watches a
method the tab calls rather than the tab itself, such as the health tab's overview for medical care; `draw` names
it. Any call of that method counts, even one drawn for another thing or in another window, so a case must not rely
on it being the named thing's. Both game windows must be visible, or the case is BLOCKED:

```csharp
await GuiTab(client, "cook", "RimWorld.ITab_Pawn_Health",
    new JsonObject { ["on"] = "thing", ["field"] = "playerSettings.medCare", ["value"] = "NoMeds" },
    draw: "RimWorld.HealthCardUtility:DrawOverviewTab");
```

`caravan` forms a caravan of named pawns at once, as a synchronized command: they leave their map, and the caravan stands
on its tile, without supplies. The pawns must be on one map and belong to the player who asks, whose faction owns the
caravan. `name world object` names an object the case or a mod made: the one of `def` added last on the peer that asks,
only on the tile of the named world object `at` when given. Both name world objects like things, and the names survive a
join point. `press` and `gui` take a `world_object` in place of a `thing`, and its world-object comps as they take a
thing's. The peer then shows the world and selects the object, as a player's click does, and stays there: switch back
with `view` before an action that needs a map.

`inspect` reports every named world object under `world_objects`, and `state` those a case asks for: whether it
`exists`, its def, tile and faction, a caravan's pawns by name, and what it saves. The name holds the object's ID, so an
object a mod made on one peer only shows as `world_objects.site.exists: host false, client true`. Named pawns are still
found in a caravan: `inspect` reports them on map -1, held by the caravan. A mod's button on a caravan that makes a site:

```csharp
await client.RequestAsync("caravan", "caravan_formed",
    new JsonObject { ["name"] = "caravan", ["pawns"] = new JsonArray("walker", "cook") }, ct);
await client.RequestAsync("press", "pressed",
    new JsonObject { ["world_object"] = "caravan", ["label_key"] = "MyMod_MakeSite" }, ct);
await WaitPair();  // name the site once the command has run
await client.RequestAsync("name world object", "world_object_named",
    new JsonObject { ["name"] = "site", ["def"] = "MyMod_Site", ["at"] = "caravan" }, ct);
await WaitState(new JsonObject { ["world_objects"] = new JsonArray("caravan", "site") });  // equal on both peers
```

`right click` builds the right-click menu of a game's selected pawns at a named thing, with vanilla's options and
those mods add, and chooses one by the label key of its translation, so a case reads the same in every language. It
can also open the menu and close it unchosen, which reports each option's key. Unlike a real click, the menu always
opens, even where a click would run an auto-take option at once, and it is never drawn, so drawing patches and an
open menu's periodic rebuild of its options are not exercised. A label's first letter matches in either case. A key
no option has fails with the options and keys there are:

```csharp
await Select(client, "cook");
await OpenRightClickMenu(client, "meal");          // options and keys, nothing chosen
await RightClick(client, "meal", "ConsumeThing");  // the cook eats the meal, on both peers
```

`incident` fires an incident, by its def's name, on a named caravan (`world_object`) or a `map`, by default the home
map, as the dev menu does. It is a synchronized command of the player who asks, so fire it from the game whose colony owns
the caravan or map. A named world object with an open map, such as an ambush, stands for that map. Without `check` the
game's own conditions don't hold it back. With `check: true` the game is first asked whether the incident may happen now,
and it only happens then. The event reports `allowed`, the game's answer, and `fired`, whether it happened. `points` gives
a threat's size. `SolarFlare`, `Eclipse` and `Aurora` happen to a map only with Multiplayer; without it they belong to the
whole world, which the action doesn't target. Two things to know about `check`:

- a caravan that still stands on its home tile, as `caravan` leaves it, may not have a meeting, a demand or an ambush,
  because that tile has a map already. Without `check` a meeting opens there, but its battle would use the home map;
- a few incidents have an earliest day, such as day 60 for `ToxicFallout`, which a suite's new colony has not reached.

`dialog` reports one game's open dialogs, the topmost first: the type, title and text, and each option with its text, its
translation keys, whether it is disabled, and why. With `pick` it chooses an option of the topmost one by its key, as a
click does, so a case reads the same in every language. Several keys can have the same text, such as "Attack": `keys`
then lists them all, and `pick` takes the one the game uses, `CaravanMeeting_Attack`. The action knows dialogs with a
text and options (`Dialog_NodeTree`), such as a meeting or an opened letter, and message boxes (`Dialog_MessageBox`). It
doesn't wait for the second in which a new dialog takes no clicks. An unknown incident, target or option fails the
action with the ones there are:

```csharp
var fired = await FireIncident(client, "CaravanMeeting", worldObject: "caravan");  // check: true asks first
if ((bool?)fired["fired"] != true) throw new CaseFailure("No meeting: " + fired.ToJsonString());
JsonArray? onHost = null;
await Until(async () => (onHost = await OpenDialogs(host)).Count == 1
    && JsonNode.DeepEquals(onHost, await OpenDialogs(client)), 15, "The two games' dialogs differ");
// onHost[0]["options"]: […, {"text":"Move on","keys":["CaravanMeeting_MoveOn"],"disabled":false,"reason":null}]
await PickInDialog(client, "CaravanMeeting_MoveOn");  // closes the dialog on both peers
```

The snapshot lists each game's open `windows` by type, the topmost last. These include the panes the game opens itself,
such as `RimWorld.Planet.WorldInspectPane` once a meeting has jumped to the caravan, so look for the type you mean rather
than for an empty list. It also lists the game's `letters`, the oldest first, each with its `def`, `label` and `target`:
a named thing or world object by its name, any other as `<def>#<ID>`, and a place as `(32, 0, 83) on map 0` or
`tile 1234`:

```csharp
await FireIncident(host, "ResourcePodCrash");
await WaitPair(p => p.All(s => s["letters"]!.AsArray().Any(l => (string?)l!["def"] == "PositiveEvent")));
```

With the multiplayer module the snapshot's `dialogs_button` lists each group on that player's colonist bar, a map or a
caravan, with what Multiplayer's Dialogs button under it offers: open sessions such as a caravan split. A group without
options has no button, and a spectator has no groups. `dialogs_button` is null while the game is not playing, and with a
Multiplayer that doesn't have the method the harness reads this from. `dialogs button` chooses one by its key, which
brings back a window the player closed. A split, closed and opened again:

```csharp
const string split = "Multiplayer.Client.Persistent.CaravanSplittingProxy";
bool Open(JsonObject snapshot) => snapshot["windows"]!.AsArray().Any(w => (string?)w == split);

await client.RequestAsync("press", "pressed",
    new JsonObject { ["world_object"] = "caravan", ["label_key"] = "CommandSplitCaravan" }, ct);
await WaitPair(p => p.All(Open));  // Multiplayer opens it for both players
await client.RequestAsync("view", "view_requested", new JsonObject(), ct);  // invoke needs a map in view
await client.RequestAsync("invoke", "invoked", new JsonObject
{
    ["type"] = split, ["on"] = "window", ["method"] = "Close", ["args"] = new JsonArray("false"),
}, ct);
await WaitPair(p => !Open(p[1]));
// p[1]["dialogs_button"]: [{"group":"map 0","map":0,"options":[]}, {"group":"caravan","map":-1,"options":
//   [{"text":"Caravan splitting session","keys":["MpCaravanSplittingSession"],"disabled":false}]}]
await OpenFromDialogsButton(client, "MpCaravanSplittingSession", worldObject: "caravan");
```

`setting` sets or reads a mod's setting on one game, never synchronized: settings are each player's own. It sets a
field of the mod's `ModSettings` by a dotted path, static fields included, and writes the mod's settings file as its
settings window does when it closes; `XmlSetting` does the same for a key XML Extensions keeps. With `window: true`
the mod's settings window then opens, draws one OnGUI event, as for mods that apply settings while their window
draws, and closes; the case is BLOCKED if the game draws nothing. Each game starts with its own Config folder; a
suite gives the client settings the host does not have through `PeerSpec.Configs` (`MultiplayerSuite.Define`'s
`clientConfigs`), and a tester through `--client-config`. With the multiplayer module, `Connect(ConfigSync.Accept)`
makes the host sync its settings and the client take them when they differ, restarting it as Multiplayer's
"Fix and restart" does; `ConfigSync.Decline` connects anyway, and `Connect()` syncs none:

```csharp
// The client starts with fun_police off: clientConfigs = { ["avilmask.commonsense"] = "<SettingsBlock>…</SettingsBlock>" }
await Connect(ConfigSync.Accept);                                      // the client restarts with the host's settings
await ReadSetting(client, "avilmask.commonsense", "fun_police");       // "after": "True", as on the host
await SetSetting(client, "avilmask.commonsense", "safe_wander", true); // the host's stays false
await SetSetting(host, "avilmask.commonsense", "clean_gizmo", true, window: true); // "draws": 1, "open": false
```

The multiplayer module hosts so that the suite owns the clock: the game pauses when a player joins and on a desync, as
Multiplayer does, but letters never pause it, so a threat letter, such as a map's ancient danger trigger, cannot stop a
case's time. A suite that wants a pause sends one. When a map's time stops anyway, the snapshot's `last_map_pause` says
what paused it last, with the stack. `RunPairUntil` then fails at once rather than at its timeout. Multiplayer's timer
goes on while a map is paused, so a map whose ticks stand still for 20 s while the host's timer runs has stopped. The
failure names the map, its speed and pausing sessions, the host's long event and last map pause, and the client's timer
and how far behind the host's it is. `RunPairUntil` fails on a client's desync first; the client's desync shows here only
in a wait that polls the host alone and feeds `ClockWatch` its snapshots. When the timer stops too, the session itself
is not updating, and the wait runs to its timeout. A map made during the wait starts paused, so it counts only once it
has ticked:

```
FAIL: Map 0's clock stopped for 20 s while the game ran: map 0 at tick 18, speed Paused, paused true, pausing sessions
none, while the host's timer ran on to 1304. Host: long event none, world paused true, last map pause tick 18:
AsyncTimeComp.set_DesiredTimeSpeed <- AsyncWorldTimeComp.SetTimeEverywhere <- AsyncWorldTimeComp.ExecuteCmd <-
TickPatch.RunCmds. Client: not desynced, timer 1316, not behind the host's
```

With the multiplayer module, `WarmJoinAsync` brings the client back mid-game as a player joining a running colony. The
client's game leaves and quits. The host makes a fresh join point at the current tick, as Multiplayer does when a player
joins, and a new client game joins through it. The host keeps its process, so its mods' static caches keep what they
hold while the client's start empty: this is where a mod that keeps an unsaved cache makes the two peers choose
differently. `rejoin`, by contrast, keeps the client's game, which reloads the last join point and replays the commands
since. Making the join point saves and reloads the host's game, as a real join does. The game is paused before the
client leaves and stays paused after it joins. Each snapshot's `process_stamp` tells the two games' runs apart, and the
warm join fails unless the host's stays the same and the client's changes. A case may warm-join several times in a run:

```csharp
await host.InvokeAsync("resume", ct);  // the butcher starts the bill on both peers, so the mod's caches warm
await Until(async () => (string?)(await host.RequestAsync("state", "state",
    new JsonObject { ["jobs"] = new JsonArray("butcher") }, ct))["jobs"]?["butcher"]?["def"] == "DoBill",
    60, "The butcher never started the bill");
await WarmJoinAsync();                  // only the client's cache starts empty, at the current tick
```

A game can hold several colonies, Multiplayer's multifaction, each with its own map, pawns and player. The host's
options are `multifaction` and `async_time`, which `Connect` passes on. Without them a game is hosted for one colony,
and with async time: each map then has its own speed, and without it every map runs at one speed. The client joins a
game for several colonies as a spectator, and these actions of the multiplayer module go on from there:

- `found colony` founds a colony with a `name` through Multiplayer's own colony tab and page of starting pawns, on the
  nearest free tile with the first colony's biome and no mountains. `work` lists work types, each of which one of the
  pawns must be able to do. The map is generated in full, even in a `Sterile` game.
- `close opening text` closes the scenario's text, which the founder is shown.
- `name colony map` gives the home map of the asking player's colony a `name`, which `view`, `spawn` and the other
  actions with a `map` then take.
- `take colony` takes over the colony with a `name`, as the tab's Join button does. A client that joins again is a
  spectator until it does this.
- `colonies` reports, under `own`, the options the game was hosted with and this player's colony, and under `shared` the
  colonies with their players, the maps with their colony and ticks, and the colonists. `shared` must be equal on both
  peers once the game is paused. A case pack adds its own values to either part through `ColonyFields`, as
  `SnapshotFields` does for the snapshot, and its suite asks for them with `ColoniesRequest`.
- `no threats` turns threats off for every colony on one peer. `NoThreats` of a starting game does it for the active
  colony only, so a suite without threats sends this to every game, the arbiter's too, before a colony is founded, or
  the games generate different maps, and again after every load. `found colony` is refused when the client's game
  lacks it.
- `map speed` runs one `map` at a `speed`: `Paused`, `Normal`, `Fast`, `Superfast` or `Ultrafast`. Without a `map` it is
  the first colony's. It is refused in a game without async time, where Multiplayer ignores a map's own speed.

`FoundColonyAsync` founds a colony, waits until both games have it, closes the text and names the map.
`TakeColonyAsync`, `ColoniesAsync`, `NoThreatsAsync` and `MapSpeedAsync` send the other actions, and
`WaitColoniesAsync` waits until the paused games report the same colonies:

```csharp
await Connect(multifaction: true);                       // asyncTime: false gives every map one speed
await host.InvokeAsync("pause", ct);
await NoThreatsAsync();
await FoundColonyAsync("Colony B", "B", "Hauling");      // the client's; one of its pawns can haul
await MapSpeedAsync(host, null, "Normal");               // colony A's map
await MapSpeedAsync(client, "B", "Superfast");           // colony B's runs faster
await host.InvokeAsync("pause", ct);                     // both maps
await WaitColoniesAsync();                               // shared.maps: the ticks differ by map, not by peer

await WarmJoinAsync();                                   // the client comes back as a spectator
await NoThreatsAsync();
await TakeColonyAsync(client, "Colony B");
```

After a failed case, `ResyncClientAsync` brings the client back the same way, from whatever state the case left it in:
desynced, apart from the host without a desync, or still in sync. It only needs the host's game paused. The next case
then starts from a fresh join point, with a new client game and the host's game reloaded, so neither keeps what the
failed case left in unsaved state. Prefer it to `rejoin`, whose replay of every command since the last join point can
desync again.

A suite defined with `arbiter: true` also runs Multiplayer's arbiter, a third game without a window. The host asks for it
as a player's host does (`{"arbiter": true}` in the `host` request, which `Connect` sends), and the snapshot's
`arbiter_command` holds the arguments Multiplayer would start it with. The runner starts it from those, with a profile,
RIMAPI port, role (`arbiter`) and log of its own, waits until it plays, and then lets the client join. RimWorld 1.7 ignores
the `-batchmode -nographics` Multiplayer passes and would open a window, so the runner adds `-headless`. The arbiter is
stopped with the other games, and its log is checked for errors and added to the report like theirs:

```csharp
public static readonly SuiteDefinition Definition = Define("my-suite", "With the arbiter", [],
    (h, c, t) => new MySuite(h, c, t), arbiter: true);

await Connect();                        // the arbiter plays before the client joins
await RunPairUntil(p => p.All(v => (int?)v["game_tick"] >= start + 2500));   // one in-game hour
await WaitSameGame();                   // host, client and arbiter: the same tick, maps and pawns
```

The arbiter is not a player: the snapshot's `players` and the pairs `WaitPair` and `WaitState` return stay the two. The
waits check it too: it must play, be caught up and agree on the fixture, and `WaitState`, `WaitColoniesAsync` and
`WaitSameGame` compare its report with the host's. A suite reaches it as `Arbiter`, such as
`Arbiter!.SnapshotAsync(ct)`. An arbiter that does not answer fails the wait at its time limit with `The arbiter stopped
responding`, and one whose game ended fails it at once.

The test mod lets labelled long events run without waiting for their loading window, but not in the arbiter: it has no
window to draw, so such an event, a map's generation for example, freezes it in a player's game too. The wait then fails
with `The arbiter is in the long event "GeneratingMap", its timer at 320 and the host's at 500`. A join point is such an
event as well (`MpCreatingJoinPoint`), so with an arbiter `save reload`, `WarmJoinAsync` and `ResyncClientAsync` fail
until Multiplayer no longer freezes there.

`WaitSameGame` works without an arbiter too. It compares each game's `game report`: the tick, and each map's ID, tile,
size, ticks and pawns, with their name, kind, faction, position and health. The game must be paused, since the reports
are taken one after another. `long event`, for testing the harness only, queues a labelled long event on one game.

The server runs the session at the pace of its slowest game, the arbiter included. The snapshot's `frame_ms` is the
average frame time a game reports to it, so a slow run shows which game holds the others back.

With the multiplayer module a desync fails the case at once, at the first desync, rather than later on a compare it
causes: `WaitPair`, and everything that waits through it, fails as soon as a game reports one. Without an arbiter only the
client finds a desync; with one, the server sends the arbiter's random states to both, and the host can find one too. The
client compares the host's random states with its own, every 30 timer ticks and while paused too, and the server
then pauses the game and sends it the host's traces. The snapshot's `desync` reports what the client found: Multiplayer's
message, the `timer` where the games parted, `last_valid_tick` and `diff_at`, the first trace whose hash differs. A suite
that overrides `DesyncTraces` to true records traces in both games, with their stacks (Multiplayer's slow tracing mode,
set on every join, since it is each game's own setting). A desync then fails at the first trace where the games part:
one game drew a number the other did not, or from another random state. That is not always Multiplayer's `diff_at`: in
slow tracing its hash includes the stack, which differs where the JIT inlined differently, so `diff_at` can point too
early. The detail names, in each game's trace there, the first frame outside Multiplayer's tracing and the random number
generator, and the case's evidence holds both games' traces, as
`desync traces` reports them. The traces slow the games down, so they are off by default. `RunPairUntil` runs the game
until a condition holds on both peers' snapshots and pauses, for long cases that only need to stop at the first desync.
`desync on host`, for testing the harness only, draws one random number on the host alone inside a command:

```csharp
protected override bool DesyncTraces => true;

await RunPairUntil(p => p.All(v => (int?)v["game_tick"] >= start + 2500));
// FAIL: Desync at timer 4230 (last valid tick 4200), found by the client: Wrong random state for the world; first
// diverging frame (trace 12) on the client: RimWorld.Storyteller.Void StorytellerTick(), on the host: MyMod.Comp.Void Tick()
```

`snapshot` reports each game's session, view, windows and letters, `inspect` the named things and the map's counts, and
`state` the groups a case asks for: area cells around a named thing, work priorities, bills in order (load ID, suspended, repeat settings),
designations, current jobs (def, load ID, targets, and the queued targets and counts that hold a bill job's
ingredients), named world objects, and map, game or world components by full type name, saved through `Scribe`. With the
multiplayer module, `WaitState` compares the groups on both peers and fails with the entries that differ, such as `bills.stove[0].suspended:
host false, client true`. The groups are only comparable while the game is paused: the two reports are taken one after
the other, so a running game is at a different tick on each peer. If the world or a map still runs on either peer 10
seconds in, `WaitState` fails naming the peer. After a case suspends the bill of a stove from the client:

```csharp
await host.InvokeAsync("pause", ct);
await WaitState(new JsonObject
{
    ["bills"] = new JsonArray("stove"),
    ["jobs"] = new JsonArray("cook"),
    ["areas"] = new JsonArray(new JsonObject { ["around"] = "stove", ["radius"] = 3 }),
    ["components"] = new JsonArray("MyMod.MyMapComponent"),
}, state => (bool?)state["bills"]!["stove"]![0]!["suspended"] == true);
```

A component type no loaded mod defines, or one the game holds no instance of, fails the action with the type name.

A case pack adds groups of its own to `state` in `Actions.StateGroups`, from `RegisterCasePack`: each gets the request's
value under its name and returns what to report, and `WaitState` and `SaveLoadAsync` compare it like the built-in
groups. A group name that is neither built in nor registered fails the action with the name:

```csharp
static partial void RegisterCasePack() =>
    StateGroups["my_ledger"] = _ => Find.World.GetComponent<MyLedger>().Totals();
```

`save load` saves one game and loads the save, as a player does from the menu. `SaveLoadAsync` pauses the game, reports
the state groups it is given just before the save and again once the game has loaded, before it runs a tick, and fails
with the entries that differ: anything a mod forgets to save, or saves differently than it loads, shows up there. It
returns both reports; the game is left paused. A game in a Multiplayer session refuses it: the multiplayer module
reloads through a join point instead (`save reload`).

```csharp
await SaveLoadAsync(game, new JsonObject { ["components"] = new JsonArray("MyMod.MyMapComponent"), ["my_ledger"] = true });
```

### A predictable starting game

Vanilla's quicktest, which starts the colony, picks a new world, map and colonists on every run, and its storyteller
sends raids. A case that passes on one map can fail on the next, because no colonist can shoot or mechanoids wake up in
a ruin. So a suite starts from `SuiteDefinition.StartingGame` instead, by default `StartingGame.For(<suite name>)`: the
suite's name as the seed, no threats, and a sterile map. It applies to the game that starts in a colony; a game that
joins gets that colony. A suite picks another start with `StartingGame` (`startingGame` in `MultiplayerSuite.Define`):

```csharp
startingGame: StartingGame.For("my-suite") with { Sterile = false }  // the generated map, as the seed makes it
startingGame: new StartingGame(Seed: "other-map", NoThreats: true)   // another fixed map, not sterile
startingGame: StartingGame.Vanilla                                   // vanilla's quicktest, threats included
```

- `Seed` builds the world, the starting tile, the colonists and the map from the seed. Every run with the same mod list
  and game version starts on the same map. Mods that generate things change the map, but the same list always gives
  the same map, and a game update may change it. When a case fails because of its map, another seed is a fix.
- `NoThreats` fires no incidents from the storyteller: no raids, and no traders, wanderers or quests either. A case can
  still fire one itself. The choice is saved with the game, so it holds in every game and after every load. Every map,
  the first and any generated later, is made without cave hives or violent temples. Hostile and dormant pawns, hives
  and hostile buildings are cleared from the first before the first case. A suite that tests a mod's raids or quests
  turns it off. Without it, a sterile map still gets the storyteller's visitors, wanderers and raids.
- `Sterile` leaves the first map as plain soil with only the starting colonists on it, before the first case. Every
  other spawned thing goes: animals (the colony's pets too), other pawns, plants, rock, ore and chunks, items (the
  start's food, medicine and steel too), buildings and ruins, ancient dangers and their map triggers, filth. So do
  roofs, fog, snow, sand, pollution, deep ore, floors, bridges and water: every cell is `Soil`. The colonists keep
  what they wear, hold and carry. While the game is sterile no plants grow back and no animals wander in, on any
  map, and a map made with `new map` is cleared the same way. A case spawns what it needs, such as steel near the
  colonists or a stack of medicine; a case that needs a generated map turns `Sterile` off. A sterile start that left
  something on the map fails the run before the first case.

The snapshot's `world` reports the seed, the starting tile, a hash of the first map's terrain, the starting colonists'
names, with `NoThreats` what was removed, and with `Sterile` what the pass cleared and a census of the first map, by
kind (animals, pawns, plants, mineables, items, buildings, triggers, filth, other, and deep_ore, which counts cells),
with up to ten defs under `defs` when anything is counted. Motes and projectiles are not counted. The census is
counted at each snapshot, so it shows what cases spawned since. On a sterile map the terrain hash is the same for
every seed: the seed then picks only the world, the tile and the colonists.

When a case needs a colonist who can do something, it makes one with `colonist` instead of picking one from the colony.
`violent` asks for one capable of violence, and `work` lists the work types it must be able to do. `only` makes those
its only work, `weapon` names a weapon def for it to hold, and `joy` sets its recreation. The colonist is rested, fed
and never downed. An unknown work type fails the action:

```csharp
await host.RequestAsync("colonist", "spawned", new JsonObject
{
    ["name"] = "shooter", ["near"] = "range", ["violent"] = true, ["weapon"] = "Gun_Revolver",
}, ct);
await host.RequestAsync("colonist", "spawned", new JsonObject
{
    ["name"] = "cook", ["work"] = new JsonArray("Cooking"), ["only"] = true,
}, ct);
```

### Building

```sh
# the downloads testers run, with your packaged mod inside
dotnet msbuild <folder>/livetests.proj -t:Bundle -p:LiveTestsMods=<packaged mod folder> \
  -p:LiveTestsStamp=<version> -p:LiveTestsOutput=<folder>

# a framework-dependent runner and the test mod, to run against what you just built
dotnet msbuild <folder>/livetests.proj -t:Build
dotnet <artifacts>/runner/<executable>.dll --mod <your mod> --test-mod <artifacts>/testmod
```

The first build fetches the pinned harness into `~/.cache/rimworld-livetests/harness/<commit>`
(`%LOCALAPPDATA%\rimworld-livetests\harness` on Windows), which needs `git`. A floating pin's lookup is limited to 60
an hour without `GITHUB_TOKEN` or `GH_TOKEN`.

Local copies replace pins at every stage:

- the harness: `LiveTestsHarnessSource` (a property or an environment variable) builds against a harness checkout;
- a mod, when building: `-p:LiveTestsMods=<folder>` replaces the manifest's entry for that mod, so the test mod
  compiles against it and the bundle embeds it, such as a Multiplayer you patched locally. Several folders are
  separated by `;`, which the command line needs quoted: `'-p:LiveTestsMods="<folder>;<folder>"'`;
- a mod, when running: `--mod <folder>`.

To update, change `LiveTestsHarnessCommit` and `LiveTestsHarnessVersion`, and copy the wrapper again if it changed.

## The runner

```
<executable> [--suite <name>[,<name>...]|all] [--game <path>] [--dlc all|none|Royalty,...] [--mod <dir>]...
             [--client-config <mod>=<file>]... [--keep-open] [--port <n>]
<executable> cleanup
```

`--suite` takes several suites, separated by commas or with `--suite` repeated, or `all`. They run one after another,
each with its own mods and games: the runner stages a suite's mods, starts its games, runs its cases, then stops the
games and puts the Mods folder back before the next suite. A suite that fails, that cannot be set up, such as for a mod
the tester does not have, or that stops with an unexpected error (ERROR) does not stop the next. Each suite writes its
report into a folder of its own in the run's results, and the run's own report.md, report.json and report.zip hold them
all. The run takes the worst result: INTERRUPTED, then FAIL or ERROR, then a suite not set up (exit code 2), then
BLOCKED, else PASS. With one suite the results look as they always did. `--keep-open` works with one suite only.

It prints each step as it goes: the mods it finds or downloads, each game's loading every 30 seconds until it is
ready, and each case with its number, result and time. At a console a case's result ends its own line; when the
output is redirected, every line is complete as it is written, so a script or agent reading it line by line sees a case
start.

`--port <n>` also serves a live dashboard of the run at `http://127.0.0.1:<n>/` (`http://localhost:<n>/` on Windows),
on this machine only: the phase, each game, each suite with its cases and the running one's time, everything the run
printed, and the result. With several suites, each can be folded; until you scroll or click the list, it opens the
active suite and keeps the running case in view. The runner prints the link and opens no browser tab, nor the issue
link at the end; an agent that drives a run shows the page if it wants to. `/api/status` returns the same state as
JSON. The server stops with the runner, and an open page keeps the last state it got; it reloads when a new run serves
the same port, so a page left open follows run after run. To keep it at one address without passing `--port` each
time, set the `LIVETESTS_PORT` environment variable on your machine; `--port` still wins.

`--client-config <mod>=<file>` starts the client game of a suite with a settings file for a mod, by package ID, such
as one copied from your own game's Config folder; it replaces settings the suite gives that mod. The runner names the
file as RimWorld does, after the mod's `Verse.Mod` class; a mod with several takes `<package ID>:<class>`.

It finds RimWorld through Steam, or `--game` with the game folder or, on macOS, the app. Since 1.7.5041 the macOS app
holds the game's `Mods` folder; the runner creates it when it is missing, as the game does, and leaves it there. Every
other change outside its work folder is journaled before it is made, and undone at the end of the run, on Ctrl+C or a
closed window, on the next start, or by `cleanup`:

- the game processes;
- `zz-livetest-*` links in the Mods folder;
- local mods with the same package ID as one it loads, which it moves aside for the run.

Results, profiles and downloads go to a per-user folder (`~/Library/Application Support/rimworld-livetests`,
`%LOCALAPPDATA%\rimworld-livetests`, `~/.local/share/rimworld-livetests`), shared by every runner built on this
harness, whose lock keeps two runs from changing the same Mods folder at once.

A run keeps its reports, logs and each game's profile, with its settings and saves. Only the profiles' `TextureCache`,
the textures RimWorld converted for that run, is deleted once a suite's games have stopped, whatever the result; a game
that restarts during a suite still has it. With `--keep-open` it stays while the games are open: `cleanup` or the next
run stops those games and then deletes it, as after a runner that was killed while its games were open. A cache that
cannot be deleted stays, with a warning, and does not change the result.

Exit codes: 0 pass, 1 failure, 2 setup problem, 3 interrupted, 4 blocked (a case could not run on this machine, such
as a GUI case with its game window covered).

## Developing

```sh
dotnet test src/Runner.Tests
```

`StartWithoutMultiplayerTests` checks a built test mod with the multiplayer module: one-game suites start it without
Multiplayer, so nothing that RimWorld reads at startup, such as the type of a static field, may be Multiplayer's. The
test is skipped until `src/TestMod` is built with that module; CI builds it and always runs the test.

## License

[Apache License 2.0](LICENSE). Redistributions keep the [NOTICE](NOTICE): the wrapper a repo copies carries the
license header, and every runner built with the harness carries the license and the notice in its bundle. The mods
under test keep their own licenses; RIMAPI is GPL-3.0, so it is never embedded and the runner downloads the pinned
release on first run.
