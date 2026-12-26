using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using LudeonTK;
using RimWorld;
using Verse;

namespace LiveTests;

public sealed class LiveTestMod : Mod
{
    public LiveTestMod(ModContentPack content) : base(content)
    {
        Actions.Register();
        LongEventDisplayPatch.Apply();
        ActionScanPatch.Apply();
        RequestIdPatch.Apply();
        StartingGameSetup.Apply();
        Log.Message("[LIVE] registered");
    }
}

// The actions every suite needs. A module (such as multiplayer) and the case pack of the repo under test add their own
// actions to this partial class and hook into it from RegisterModules and RegisterCasePack.
public static partial class Actions
{
    public const string Category = "Live tests";

    /// <summary>Each adds its fields to every snapshot.</summary>
    internal static readonly List<Action<Dictionary<string, object>>> SnapshotFields = new();

    // A module that synchronizes the game checks that a change runs inside a synchronized command, or that it starts
    // from the interface, as a player's click would. A single game has nothing to check.
    internal static Action<string> RequireSynchronized = _ => { };
    internal static Action<string> RequireInterface = _ => { };

    internal static Action<TimeSpeed> SetSpeed = speed => Find.TickManager.CurTimeSpeed = speed;

    internal static void Register()
    {
        RegisterModules();
        RegisterCasePack();
    }

    static partial void RegisterModules();

    static partial void RegisterCasePack();

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>
    /// Writes an event to this game's log. It names the request it answers (see <see cref="RequestId"/>), as a request
    /// only takes the event that names it. An action that reports later, such as once a window was drawn, keeps the
    /// RequestId it ran with and gives it as <paramref name="request"/>.
    /// </summary>
    private static void Emit(string phase, object data, string request = null)
    {
        request ??= RequestId;
        var peer = Environment.GetEnvironmentVariable("LIVETEST_ROLE");
        Log.Message("[LIVE] " + (request == null
            ? JsonSerializer.Serialize(new { phase, peer, data })
            : JsonSerializer.Serialize(new { phase, peer, request, data })));
    }

    internal static void EmitStartingGame(object world) => Emit("starting_game", world);

    [DebugAction(Category, "Live: snapshot", allowedGameStates = AllowedGameStates.Invalid)]
    public static void Snapshot()
    {
        var snapshot = new Dictionary<string, object>
        {
            ["entry_scene"] = GenScene.InEntryScene,
            ["game_tick"] = Current.ProgramState != ProgramState.Playing ? -1 : Find.TickManager.TicksGame,
            ["current_map"] = Current.Game == null ? -1 : Find.CurrentMap?.uniqueID ?? -1,
            // A long event runs or waits: the game is still loading, as it is until a -quicktest start and the events
            // mods queue behind it (Multiplayer's startup among them) are done.
            ["loading"] = LongEventHandler.AnyEventNowOrWaiting,
            ["view"] = ViewKind(),
            ["dlc"] = ActiveDlc(),
            ["selected"] = Selected(),
            ["windows"] = OpenWindows(),
            ["letters"] = Letters(),
        };
        foreach (var add in SnapshotFields) add(snapshot);
        Emit("snapshot", snapshot);
    }

    // Names match the runner's Dlc enum.
    private static string[] ActiveDlc() => new[]
    {
        ("Royalty", ModsConfig.RoyaltyActive), ("Ideology", ModsConfig.IdeologyActive), ("Biotech", ModsConfig.BiotechActive),
        ("Anomaly", ModsConfig.AnomalyActive), ("Odyssey", ModsConfig.OdysseyActive),
    }.Where(d => d.Item2).Select(d => d.Item1).ToArray();

    [DebugAction(Category, "Live: resume", allowedGameStates = AllowedGameStates.Playing)]
    public static void Resume()
    {
        SetSpeed(TimeSpeed.Normal);
        Emit("speed_requested", new { speed = nameof(TimeSpeed.Normal) });
    }

    /// <summary>Runs the game at {"speed": "Fast" | "Superfast" | "Ultrafast"}, or "Normal".</summary>
    [DebugAction(Category, "Live: resume at", allowedGameStates = AllowedGameStates.Playing)]
    public static void ResumeAt()
    {
        var name = Str(Request(), "speed");
        Require(System.Enum.TryParse(name, out TimeSpeed speed) && speed != TimeSpeed.Paused,
            $"\"speed\" is Normal, Fast, Superfast or Ultrafast, not {name}");
        SetSpeed(speed);
        Emit("speed_requested", new { speed = speed.ToString() });
    }

    [DebugAction(Category, "Live: pause", allowedGameStates = AllowedGameStates.Playing)]
    public static void Pause()
    {
        SetSpeed(TimeSpeed.Paused);
        Emit("speed_requested", new { speed = nameof(TimeSpeed.Paused) });
    }
}
