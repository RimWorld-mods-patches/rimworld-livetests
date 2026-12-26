using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using UnityEngine;
using Verse;

namespace LiveTests;

// Input that only exists while something is drawn. Compat often syncs a field by watching it around a gizmo's or a
// window's OnGUI: its prefix starts watching, the UI changes the field, its postfix sends the change. A request here
// runs in a real OnGUI event and changes the field in a postfix that runs before every other postfix, where a slider
// or list click would have changed it, so compat's own prefix and postfix do the rest.
public static partial class Actions
{
    private static readonly Harmony GuiHarmony = new("rwmt.live-tests.gui");
    private static readonly HashSet<MethodBase> GuiPatched = new();
    private static readonly Queue<(JsonElement Request, string Id)> GuiRequests = new();
    private static bool guiHooked;
    private static int guiEvents;
    private static GuiChange pendingChange;

    // How many OnGUI events a window has to draw once after a request.
    private const int GuiFrames = 120;

    private sealed class GuiChange
    {
        public object Drawn, Owner;
        public string Path, Target, RequestId;
        public JsonElement Value;
        public int FramesLeft = GuiFrames;
        // A method the drawn thing calls while it draws, such as the health tab's overview: any call of it counts.
        public bool AnyInstance;
        // Inside a tab: press the button labelled with the translation of this key, or call this method.
        public string ButtonKey;
        public MethodInfo Invoke;
        public object[] InvokeArgs;
        public bool Drawing, Pressed;
        public string PressedLabel;
        public readonly List<string> Buttons = new();
    }

    // Why the last gui request failed, for the runner to report.
    private static string lastGuiError;

    /// <summary>
    /// Changes a field while a gizmo, window or inspect tab draws: "target" is "gizmo" (a named "thing", and the
    /// "gizmo" type or the "label_key" of its button), "window" (the "window" type, open on this peer) or "tab" (the
    /// "tab" type, opened for a named "thing" as a player opens it; "draw" names a method the tab calls while it draws,
    /// as "Type:Method", when compat or Multiplayer watches that rather than the tab's FillTab). A gizmo or tab can be a
    /// named world object's instead, such as a caravan's: "world_object" in place of "thing". This peer then shows it on
    /// the world. "on" is the field's owner: "thing", "world_object", "comp:Type" (a comp of the thing or world object),
    /// "window" or "tab"; by default the window, thing or world object. A world object's request may also give a "thing",
    /// such as a caravan's pawn, for "on": "thing". "field" a dotted path; "value" a bool, number, def name or string.
    /// Inside a tab, instead of a field: "button" presses the button labelled with the translation of that key, and
    /// "invoke" calls a method ("Type:Method", on the tab when it is the tab's, otherwise static) with "args", names of
    /// things (the only arguments it takes). With "draw", any call of that method counts, even one for another thing. For example {"target": "tab", "thing": "cook", "tab": "RimWorld.ITab_Pawn_Health",
    /// "draw": "RimWorld.HealthCardUtility:DrawOverviewTab", "on": "thing", "field": "playerSettings.medCare", "value": "NoMeds"}.
    /// </summary>
    [DebugAction(Category, "Live: gui", allowedGameStates = AllowedGameStates.Playing)]
    public static void Gui()
    {
        RequireInterface("Change from the interface, like a player");
        Require(pendingChange == null && GuiRequests.Count == 0, "A gui request is still pending");
        var request = Request();
        // What can be checked before the tab draws fails the action itself, with its reason.
        if (Str(request, "target") == "tab") TabOf(request);
        else if (Str(request, "target") != "window") ClickableTargetOf(request);
        if (Str(request, "button") is { } key)
            Require(key.CanTranslate(), $"No translation has the button key {key}");
        Require(settingWindow == null, "A settings window request is still pending");
        HookGui();
        guiEvents = 0;
        lastGuiError = null;
        GuiRequests.Enqueue((request, RequestId));
    }

    private static void HookGui()
    {
        if (guiHooked) return;
        GuiHarmony.Patch(AccessTools.Method(typeof(UIRoot_Play), nameof(UIRoot_Play.UIRootOnGUI)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(DrainGui)));
        foreach (var button in AccessTools.GetDeclaredMethods(typeof(Widgets)).Where(m => m.Name == nameof(Widgets.ButtonText)
                     && m.ReturnType == typeof(bool) && m.GetParameters() is [{ ParameterType.Name: nameof(Rect) }, { ParameterType: var label }, ..]
                     && label == typeof(string)))
            GuiHarmony.Patch(button, prefix: new HarmonyMethod(typeof(Actions), nameof(PressButton)));
        guiHooked = true;
    }

    /// <summary>
    /// Whether OnGUI ran since the last gui request or settings window, and why the request failed, if it did. On RimWorld 1.7's engine a
    /// covered or hidden game window gets no OnGUI, so a request waits until the window is shown.
    /// </summary>
    [DebugAction(Category, "Live: gui status", allowedGameStates = AllowedGameStates.Invalid)]
    public static void GuiStatus() =>
        Emit("gui_status", new { queued = GuiRequests.Count, pending = pendingChange?.Target, events = guiEvents, error = lastGuiError });

    // The named thing or world object and the tab type a tab request opens.
    private static (string Name, ISelectable Target, Type Tab) TabOf(JsonElement request)
    {
        var (name, target) = ClickableTargetOf(request);
        var type = GenTypes.GetTypeInAnyAssembly(Str(request, "tab") ?? "");
        Require(type != null && typeof(InspectTabBase).IsAssignableFrom(type), $"No inspect tab type {Str(request, "tab")}");
        var tabs = target.GetInspectTabs()?.ToList() ?? new List<InspectTabBase>();
        Require(tabs.Any(type.IsInstanceOfType), $"{name} has no {type.Name}; its tabs are: {string.Join(", ", tabs.Select(t => t.GetType().Name))}");
        return (name, target, type);
    }

    private static void DrainGui()
    {
        guiEvents++;
        try
        {
            DrainSettingWindow();
            if (GuiRequests.Count > 0)
            {
                var (request, id) = GuiRequests.Dequeue();
                StartGui(request, id);
            }
            if (pendingChange != null && --pendingChange.FramesLeft <= 0)
            {
                var target = pendingChange.Target;
                pendingChange = null;
                throw new InvalidOperationException($"{target} was not drawn within {GuiFrames} OnGUI events");
            }
        }
        catch (Exception e)
        {
            FailGui(e);
        }
    }

    private static void FailGui(Exception e)
    {
        pendingChange = null;
        lastGuiError = e.Message;
        Log.Error("[LIVE] gui request failed: " + e.Message);
    }

    private static void StartGui(JsonElement request, string requestId)
    {
        Require(Event.current != null, "Not in an OnGUI event");
        var change = new GuiChange
        {
            Path = Str(request, "field"), Value = request.TryGetProperty("value", out var value) ? value : default,
            ButtonKey = Str(request, "button"), RequestId = requestId,
        };
        var tab = Str(request, "target") == "tab";
        Require(change.Path != null || tab && (change.ButtonKey != null || Str(request, "invoke") != null),
            tab ? "Say which \"field\" to change, \"button\" to press or method to \"invoke\"" : "No field to change");
        MethodBase drawMethod;
        if (tab)
        {
            var (name, target, type) = TabOf(request);
            // Selected and opened, as a player's clicks on the thing or world object and on the tab do.
            SelectAlone(target);
            var opened = OpenTab(target, type);
            Require(opened != null, $"The inspect pane did not open {type.Name} for {name}");
            change.Drawn = opened;
            change.Target = $"{type.Name} of {name}";
            if (Str(request, "draw") is { } draw)
            {
                drawMethod = AccessTools.Method(draw);
                Require(drawMethod != null, $"No method {draw}; name it as Type:Method");
                change.AnyInstance = true;
            }
            else drawMethod = AccessTools.Method(opened.GetType(), "FillTab");
            if (Str(request, "invoke") is { } invoke)
            {
                change.Invoke = AccessTools.Method(invoke);
                Require(change.Invoke != null, $"No method {invoke}; name it as Type:Method");
                Require(change.Invoke.IsStatic || change.Invoke.DeclaringType!.IsInstanceOfType(opened),
                    $"{invoke} is neither static nor a method of {opened.GetType().Name}");
                var names = request.TryGetProperty("args", out var a) ? a.EnumerateArray().Select(x => x.GetString()).ToArray() : Array.Empty<string>();
                Require(change.Invoke.GetParameters().Length == names.Length, $"{invoke} takes {change.Invoke.GetParameters().Length} arguments, not {names.Length}");
                change.InvokeArgs = names.Select(n => (object)NamedThing(n)).ToArray();
            }
        }
        else if (Str(request, "target") == "window")
        {
            var type = GenTypes.GetTypeInAnyAssembly(Str(request, "window"));
            var window = Find.WindowStack.Windows.FirstOrDefault(w => w.GetType() == type);
            Require(window != null, $"No {Str(request, "window")} window is open");
            change.Drawn = window;
            change.Target = type.Name;
            drawMethod = AccessTools.Method(type, nameof(Window.DoWindowContents));
        }
        else
        {
            var (name, target) = ClickableTargetOf(request);
            var gizmo = FindGizmo(target, Str(request, "gizmo"), Str(request, "label_key"));
            change.Drawn = gizmo;
            change.Target = $"{gizmo.GetType().Name} of {name}";
            drawMethod = AccessTools.Method(gizmo.GetType(), nameof(Gizmo.GizmoOnGUI),
                [typeof(Vector2), typeof(float), typeof(GizmoRenderParms)]);
        }
        change.Owner = Str(request, "on") switch
        {
            "tab" => change.Drawn,
            "window" or "thing" or null when change.Drawn is Window => change.Drawn,
            "window" or "thing" => NamedThing(Str(request, "thing")),
            "world_object" => NamedWorldObject(Str(request, "world_object") ?? throw new InvalidOperationException("Name the \"world_object\" to change")),
            null => TargetOf(request).Target,
            var on when on.StartsWith("comp:") => CompOf(TargetOf(request).Target, on.Substring(5))
                ?? throw new InvalidOperationException($"{TargetOf(request).Name} has no {on.Substring(5)}"),
            var on => throw new InvalidOperationException("Unknown owner " + on),
        };
        PatchDraw(drawMethod);
        pendingChange = change;
        // A window is drawn by the window stack; a gizmo only by the inspect pane, which may be closed, so draw it here.
        if (change.Drawn is Gizmo drawn)
        {
            drawn.GizmoOnGUI(new Vector2(UI.screenWidth / 2f, UI.screenHeight / 2f), 400f, new GizmoRenderParms());
            Require(pendingChange == null, $"{change.Target} drew without reaching its postfix");
        }
    }

    private static void PatchDraw(MethodBase method)
    {
        // Harmony patches a method only where it is declared, and a plain button draws with the one it inherits from Command.
        method = method.GetDeclaredMember();
        if (GuiPatched.Add(method))
            GuiHarmony.Patch(method, prefix: new HarmonyMethod(typeof(Actions), nameof(GuiPrefix)),
                postfix: new HarmonyMethod(typeof(Actions), nameof(GuiPostfix)) { priority = Priority.First });
        // Ours must run first: compat's postfix ends the watch, and a change after it would not be sent.
        var postfixes = Harmony.GetPatchInfo(method).Postfixes;
        var ours = postfixes.First(p => p.owner == GuiHarmony.Id);
        var earlier = postfixes.Where(p => p != ours && (p.priority > ours.priority || p.priority == ours.priority && p.index < ours.index)).ToList();
        Require(earlier.Count == 0, $"{method.DeclaringType.Name}.{method.Name} has postfixes that run before the change: "
            + string.Join(", ", earlier.Select(p => p.owner)));
    }

    private static bool IsDrawing(GuiChange change, object instance) =>
        change != null && (change.AnyInstance || ReferenceEquals(instance, change.Drawn));

    // Buttons pressed inside the draw are pressed while it runs.
    private static void GuiPrefix(object __instance)
    {
        if (IsDrawing(pendingChange, __instance)) pendingChange.Drawing = true;
    }

    private static void GuiPostfix(object __instance)
    {
        var change = pendingChange;
        if (!IsDrawing(change, __instance)) return;
        change.Drawing = false;
        pendingChange = null;
        try
        {
            if (change.ButtonKey != null)
            {
                var label = change.ButtonKey.Translate().ToString();
                Require(change.Pressed, $"{change.Target} drew no button labelled \"{label}\"; its buttons are: "
                    + string.Join(", ", change.Buttons.Distinct().Select(b => $"\"{b}\"")));
                Emit("gui_set", new { target = change.Target, button = change.PressedLabel }, change.RequestId);
            }
            else if (change.Invoke != null)
            {
                change.Invoke.Invoke(change.Invoke.IsStatic ? null : change.Drawn, change.InvokeArgs);
                Emit("gui_set", new { target = change.Target, invoked = $"{change.Invoke.DeclaringType?.Name}.{change.Invoke.Name}" }, change.RequestId);
            }
            else
            {
                var before = SetPath(change.Owner, change.Path.Split('.'), 0, change.Value, out var after);
                Emit("gui_set", new { target = change.Target, field = change.Path, before = Show(before), after = Show(after) }, change.RequestId);
            }
        }
        catch (Exception e)
        {
            // Inside the drawn thing's OnGUI: report it rather than break its drawing.
            FailGui(e is TargetInvocationException { InnerException: { } inner } ? inner : e);
        }
    }

    // Widgets.ButtonText while the tab draws: the requested button reports a click, once.
    private static bool PressButton(string label, ref bool __result)
    {
        var change = pendingChange;
        if (change?.ButtonKey == null || !change.Drawing) return true;
        change.Buttons.Add(label);
        if (change.Pressed || !LabelMatches(change.ButtonKey, label)) return true;
        change.Pressed = true;
        change.PressedLabel = label;
        __result = true;
        return false;
    }

    // Sets owner.a.b.c, writing structs back up the path. Returns the old value.
    private static object SetPath(object owner, string[] path, int index, JsonElement value, out object after)
    {
        var field = AccessTools.Field(owner.GetType(), path[index]);
        Require(field != null, $"{owner.GetType().Name} has no field {path[index]}");
        if (index == path.Length - 1)
        {
            var before = field.GetValue(owner);
            after = ConvertValue(value, field.FieldType);
            field.SetValue(owner, after);
            return before;
        }
        var child = field.GetValue(owner);
        Require(child != null, $"{owner.GetType().Name}.{path[index]} is null");
        var old = SetPath(child, path, index + 1, value, out after);
        // A struct was changed as a boxed copy.
        if (field.FieldType.IsValueType) field.SetValue(owner, child);
        return old;
    }

    private static object ConvertValue(JsonElement value, Type type) => value.ValueKind switch
    {
        // [r, g, b, a]
        JsonValueKind.Array when type == typeof(Color) =>
            new Color(value[0].GetSingle(), value[1].GetSingle(), value[2].GetSingle(), value[3].GetSingle()),
        JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
        JsonValueKind.Number when type == typeof(float) => value.GetSingle(),
        JsonValueKind.Number when type == typeof(double) => value.GetDouble(),
        JsonValueKind.Number => value.GetInt32(),
        _ when typeof(Def).IsAssignableFrom(type) => GenDefDatabase.GetDef(type, value.GetString()),
        // An enum, or a nullable one, by member name, such as "Excellent" for a QualityCategory?.
        JsonValueKind.String when EnumValues.EnumType(type) is { } enumType => EnumValues.Member(enumType, value.GetString()),
        _ => value.GetString(),
    };

    private static string Show(object value) => value is Def def ? def.defName : value?.ToString();

    /// <summary>A gizmo of the thing or world object, by type name, or a button by the translation of its label key.</summary>
    private static Gizmo FindGizmo(ISelectable target, string type, string labelKey)
    {
        // Selected, as when a player clicks it: some mods act on the selection rather than on the thing.
        SelectAlone(target);
        var gizmos = target.GetGizmos().ToList();
        if (type != null)
        {
            var byType = gizmos.FirstOrDefault(g => g.GetType().FullName == type);
            Require(byType != null, $"{DefName(target)} has no {type}; it has: {string.Join(", ", gizmos.Select(g => g.GetType().Name))}");
            return byType;
        }
        var label = labelKey.Translate().ToString();
        // A label with an argument, such as a percentage, matches on its text before the argument.
        var argument = label.IndexOf("{0}", StringComparison.Ordinal);
        var command = gizmos.OfType<Command>().FirstOrDefault(c => argument < 0 ? c.Label == label : c.Label.StartsWith(label.Substring(0, argument)));
        Require(command != null, $"{DefName(target)} has no button labelled \"{label}\"; it has: "
            + string.Join(", ", gizmos.OfType<Command>().Select(c => c.Label)));
        return command;
    }
}
