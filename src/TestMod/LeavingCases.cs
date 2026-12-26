using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Text.Json;
using System.Threading;
using HarmonyLib;
using LudeonTK;
using Verse;
using Verse.Profile;

namespace LiveTests;

// For testing the harness only: asks a game for its state at each moment of leaving and loading, some of which last less
// than a frame. RimWorld clears and loads a game on a second thread while the main thread, which answers the runner, goes
// on. The probe stops that thread at the moments in question until the main thread has asked, so no run depends on luck.
public static partial class Actions
{
    /// <summary>The read-only actions the probe asks, by name; a module adds its own.</summary>
    internal static readonly Dictionary<string, Action> ReadOnlyActions = new()
    {
        ["snapshot"] = Snapshot,
        ["inspect"] = Inspect,
        ["state"] = () => ReportState(LeavingProbe.StateRequest),
    };

    /// <summary>
    /// From now on asks this game for its snapshot, inspect and state (and, with the multiplayer module, colonies and
    /// game report) once at each moment of leaving and loading a game, until "asked while leaving" reports. The request is
    /// the one the state action is asked with, such as {"jobs": ["cook"]}.
    /// </summary>
    [DebugAction(Category, "Live: ask while leaving", allowedGameStates = AllowedGameStates.Invalid)]
    public static void AskWhileLeaving()
    {
        LeavingProbe.Arm(Request());
        Emit("asking_while_leaving", new { });
    }

    /// <summary>
    /// Stops asking and reports, under "moments", each moment in order with the errors it gave, by action, the snapshot
    /// it got, and whether an error made on purpose in a snapshot field still came through there.
    /// </summary>
    [DebugAction(Category, "Live: asked while leaving", allowedGameStates = AllowedGameStates.Invalid)]
    public static void AskedWhileLeaving() => Emit("asked_while_leaving", new { moments = LeavingProbe.Disarm() });

    /// <summary>Makes a field of the next snapshot fail, as a mistake in a module or a case pack would.</summary>
    [DebugAction(Category, "Live: break snapshot", allowedGameStates = AllowedGameStates.Invalid)]
    public static void BreakSnapshot()
    {
        LeavingProbe.BreakNextSnapshot();
        Emit("snapshot_broken", new { });
    }
}

internal static class LeavingProbe
{
    internal const string OnPurpose = "A snapshot field failed on purpose";

    private const int HoldSeconds = 10;

    private sealed class Moment
    {
        public string Name;
        public Dictionary<string, string> Errors = new();
        public Dictionary<string, object> Snapshot;
        public bool RealErrorReported;
    }

    private static readonly List<Moment> Moments = new();
    private static readonly AutoResetEvent Asked = new(false);
    private static volatile string held;
    private static volatile bool armed;
    private static bool patched, breakNext;
    private static Dictionary<string, object> lastSnapshot;

    internal static JsonElement StateRequest { get; private set; }

    public static void Arm(JsonElement stateRequest)
    {
        Patch();
        StateRequest = stateRequest;
        Moments.Clear();
        armed = true;
        // Now, not a frame later, when the runner may be writing the next request's file.
        Ask();
    }

    public static object Disarm()
    {
        armed = false;
        return Moments.Select(m => new { name = m.Name, errors = m.Errors, snapshot = m.Snapshot, real_error_reported = m.RealErrorReported }).ToArray();
    }

    public static void BreakNextSnapshot()
    {
        Patch();
        breakNext = true;
    }

    // Only a game that is asked to is patched, so every other run plays unpatched.
    private static void Patch()
    {
        if (patched) return;
        patched = true;
        // The last field, so it sees the whole snapshot.
        Actions.SnapshotFields.Add(snapshot =>
        {
            lastSnapshot = snapshot;
            if (!breakNext) return;
            breakNext = false;
            throw new InvalidOperationException(OnPurpose);
        });
        var harmony = new Harmony("rwmt.live-tests.leaving-probe");
        harmony.Patch(AccessTools.Method(typeof(LongEventHandler), nameof(LongEventHandler.LongEventsUpdate)),
            postfix: new HarmonyMethod(typeof(LeavingProbe), nameof(Ask)));
        harmony.Patch(AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld)),
            postfix: new HarmonyMethod(typeof(LeavingProbe), nameof(AllCleared)) { priority = Priority.Last },
            transpiler: new HarmonyMethod(typeof(LeavingProbe), nameof(HoldAroundMapsClear)));
        harmony.Patch(AccessTools.Method(typeof(Game), nameof(Game.FinalizeInit)),
            postfix: new HarmonyMethod(typeof(LeavingProbe), nameof(Initialized)) { priority = Priority.Last });
    }

    // Right before maps.Clear(), when the maps are still listed but have lost their contents, and right after it, when the
    // game's current map index still points into the empty list.
    private static IEnumerable<CodeInstruction> HoldAroundMapsClear(IEnumerable<CodeInstruction> instructions)
    {
        var clear = AccessTools.Method(typeof(List<Map>), nameof(List<Map>.Clear));
        var found = 0;
        foreach (var instruction in instructions)
        {
            if (!instruction.Calls(clear))
            {
                yield return instruction;
                continue;
            }
            found++;
            yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LeavingProbe), nameof(MapsEmptied))).MoveLabelsFrom(instruction);
            yield return instruction;
            yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LeavingProbe), nameof(MapsCleared)));
        }
        if (found != 1)
            throw new InvalidOperationException($"MemoryUtility.ClearAllMapsAndWorld clears the maps {found} times, not once; adapt LeavingProbe");
    }

    private static void MapsEmptied() => Hold("maps emptied");

    private static void MapsCleared() => Hold("maps cleared");

    private static void AllCleared() => Hold("all cleared");

    private static void Initialized() => Hold("initialized");

    // Keeps the thread that changes the game where it is until the main thread has asked. Multiplayer also clears and
    // loads games on the main thread, where nothing can ask in between.
    private static void Hold(string moment)
    {
        if (!armed || UnityData.IsInMainThread) return;
        Asked.Reset();
        held = $"{moment} ({Current.ProgramState})";
        if (Asked.WaitOne(TimeSpan.FromSeconds(HoldSeconds))) return;
        held = null;
        Log.Error($"[LIVE] The main thread did not ask within {HoldSeconds} s at: {moment}");
    }

    // Every frame, on the main thread, right after RimWorld has moved its long events on.
    private static void Ask()
    {
        if (!armed) return;
        var holding = held;
        var name = holding ?? NameOfNow();
        if (Moments.All(m => m.Name != name)) Moments.Add(AskAll(name));
        if (holding == null) return;
        held = null;
        Asked.Set();
    }

    private static string NameOfNow()
    {
        var game = Current.Game;
        var name = game == null ? "no game" : !LongEvents.ChangeTheGame ? "game" : game.World == null ? "new game" : "game being replaced";
        return $"{name} ({Current.ProgramState})";
    }

    private static Moment AskAll(string name)
    {
        var moment = new Moment { Name = name };
        lastSnapshot = null;
        foreach (var action in Actions.ReadOnlyActions)
            if (ErrorOf(action.Value) is { } error) moment.Errors[action.Key] = error;
        moment.Snapshot = lastSnapshot;
        breakNext = true;
        moment.RealErrorReported = ErrorOf(Actions.Snapshot)?.Contains(OnPurpose) == true;
        breakNext = false;
        return moment;
    }

    // The probe's own catch: it reports each error to the case, which fails on it.
    private static string ErrorOf(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception e)
        {
            return $"{e.GetType().Name}: {e.Message} {e.StackTrace?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("at "))}";
        }
    }
}
