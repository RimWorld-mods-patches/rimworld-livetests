using System;
using System.Linq;
using System.Text.Json;
using LudeonTK;
using Verse;

namespace LiveTests;

// Which mod a stack trace points at, so a failure of a many-mod suite names the mod to look at next.
public static partial class Actions
{
    // Package IDs that are on every stack and never the culprit: Harmony, and the harness's own mods.
    // Namespaces of the game, the runtime and Harmony: skipped before any lookup, since mods ship their own copies of
    // Harmony and which pack lists the copy RimWorld loaded depends on the load order.
    private static readonly string[] CoreNamespaces = ["Verse.", "RimWorld.", "LudeonTK.", "HarmonyLib.", "MonoMod.", "System.", "UnityEngine.", "Unity.", "Mono."];

    private static readonly string[] NotCulprits = ["brrainz.harmony", "redeyedev.rimapi", "romangr.rimapi.debugactions", "livetests.testmod"];

    /// <summary>
    /// Names the mod whose assembly holds the first of "frames" that is not the game's, the runtime's, Harmony's or
    /// the harness's. A frame is a line of a logged stack ("at Ns.Type.Method (…)", "(wrapper dynamic-method)
    /// Ns.Type.Ns.Type.Method_Patch1 (…)") or of a Multiplayer desync trace ("Ns.Type.Void Method()"). For example
    /// {"frames": ["at Verse.Thing.Tick ()", "at MyMod.Comp.CompTick ()"]}.
    /// </summary>
    [DebugAction(Category, "Live: attribute", allowedGameStates = AllowedGameStates.Playing)]
    public static void Attribute()
    {
        var frames = Request().GetProperty("frames").EnumerateArray().Select(f => f.GetString() ?? "").ToList();
        foreach (var frame in frames)
        {
            var type = FrameType(frame);
            if (type == null || CoreNamespaces.Any(n => (type.FullName ?? "").StartsWith(n, StringComparison.Ordinal)))
            {
                continue;
            }

            var mod = LoadedModManager.RunningModsListForReading
                .FirstOrDefault(m => m.assemblies.loadedAssemblies.Contains(type.Assembly));
            if (mod == null || NotCulprits.Contains(mod.PackageId.ToLowerInvariant()))
            {
                continue;
            }

            Emit("attributed", new { mod = mod.Name, package_id = mod.PackageIdPlayerFacing, frame, type = type.FullName });
            return;
        }

        Emit("attributed", new { mod = (string)null, package_id = (string)null, frame = (string)null, type = (string)null });
    }

    // The loaded type a frame names (see StackFrames.TypeName).
    private static Type FrameType(string frame)
    {
        var name = StackFrames.TypeName(frame, n => GenTypes.GetTypeInAnyAssembly(n) != null);
        return name == null ? null : GenTypes.GetTypeInAnyAssembly(name);
    }
}
