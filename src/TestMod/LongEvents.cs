using System.Collections;
using System.Linq;
using HarmonyLib;
using Verse;

namespace LiveTests;

/// <summary>
/// What RimWorld's long events do to the game. Leaving, loading and joining run on a second thread, which empties the
/// maps and the world while the game still counts as playing, and then load a scene.
/// </summary>
internal static class LongEvents
{
    /// <summary>
    /// Whether another thread may be changing the game, or a scene load that replaces it runs or waits: leaving disposes
    /// the maps before its event starts. RimWorld starts and ends these events on the main thread, so there the answer
    /// holds until the frame's work is done.
    /// </summary>
    public static bool ChangeTheGame
    {
        get
        {
            var current = Field(typeof(LongEventHandler), "currentEvent").GetValue(null);
            var queue = (IEnumerable)Field(typeof(LongEventHandler), "eventQueue").GetValue(null);
            return current != null && (bool)Field(current.GetType(), "doAsynchronously").GetValue(current)
                || queue.Cast<object>().Append(current).Any(LoadsScene);
        }
    }

    private static bool LoadsScene(object longEvent) =>
        longEvent != null && !string.IsNullOrEmpty((string)Field(longEvent.GetType(), "levelToLoad").GetValue(longEvent));

    // A RimWorld without the field must fail the action, not make it answer from a game that is being emptied.
    private static System.Reflection.FieldInfo Field(System.Type type, string name) =>
        AccessTools.Field(type, name) ?? throw new System.MissingFieldException(type.FullName, name);
}
