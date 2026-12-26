using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using Verse;

namespace LiveTests;

// A mod's settings on one peer. Settings are each player's own: nothing here is synchronized, so a change reaches only
// the peer that makes it, as when a player changes them.
public static partial class Actions
{
    // The settings window a request opened, until it is drawn once and closed.
    private static Dialog_ModSettings settingWindow;
    private static Dictionary<string, object> settingEvent;
    private static string settingRequestId;
    private static int settingDraws;
    private static bool settingWindowHooked;

    /// <summary>
    /// Sets or reads a mod's setting on this peer. "mod" is the package ID of a mod with a <c>ModSettings</c>, and
    /// "field" a dotted path on it, static fields included; or "xml_mod" is the mod ID of settings XML Extensions keeps,
    /// and "key" one of its keys. With "value" (a bool, number, def name, enum member or string; a string for XML
    /// Extensions) the setting changes and the mod writes its settings file; without, it is only read. With "window"
    /// (a "mod" only), the change is made, then the mod's settings window opens, draws one OnGUI event, as for mods that
    /// apply settings while their window draws, and closes, which writes the settings. For example
    /// {"mod": "author.mymod", "field": "showLabels", "value": false, "window": true}.
    /// </summary>
    [DebugAction(Category, "Live: setting", allowedGameStates = AllowedGameStates.Invalid)]
    public static void Setting()
    {
        RequireInterface("Change settings from the interface, like a player");
        var request = Request();
        var window = Flag(request, "window");
        var change = request.TryGetProperty("value", out var value);
        if (Str(request, "xml_mod") is { } xmlMod)
        {
            Require(!window, "\"window\" opens a mod's own settings window; give \"mod\", not \"xml_mod\"");
            Emit("setting", XmlSetting(xmlMod, Str(request, "key"), change ? value : (JsonElement?)null));
            return;
        }
        var mod = ModHandle(Str(request, "mod"));
        var settings = AccessTools.Field(typeof(Mod), "modSettings").GetValue(mod);
        Require(settings != null, $"{mod.Content.PackageIdPlayerFacing} ({mod.GetType().Name}) has no ModSettings");
        var path = Str(request, "field");
        Require(path != null, "Say which \"field\" of the settings to set or read");
        object before = GetPath(settings, path.Split('.'), 0), after = before;
        if (change) SetPath(settings, path.Split('.'), 0, value, out after);
        var data = new Dictionary<string, object>
        {
            ["mod"] = mod.Content.PackageIdPlayerFacing, ["settings"] = settings.GetType().FullName, ["field"] = path,
            ["before"] = Show(before), ["after"] = Show(after), ["changed"] = change, ["window"] = window,
        };
        if (!window)
        {
            if (change) mod.WriteSettings();
            Emit("setting", data);
            return;
        }
        Require(Current.ProgramState == ProgramState.Playing, "The settings window opens in a game being played");
        Require(settingWindow == null && pendingChange == null && GuiRequests.Count == 0, "A gui request is still pending");
        HookGui();
        if (!settingWindowHooked)
        {
            GuiHarmony.Patch(AccessTools.Method(typeof(Dialog_ModSettings), nameof(Dialog_ModSettings.DoWindowContents)),
                postfix: new HarmonyMethod(typeof(Actions), nameof(SettingWindowDrawn)));
            settingWindowHooked = true;
        }
        guiEvents = 0;
        lastGuiError = null;
        settingDraws = 0;
        settingEvent = data;
        settingRequestId = RequestId;
        settingWindow = new Dialog_ModSettings(mod);
        Find.WindowStack.Add(settingWindow);
    }

    // The mod handle of a package ID: the one with settings, if the mod has several.
    private static Mod ModHandle(string packageId)
    {
        Require(packageId != null, "Say which \"mod\", by package ID, or which \"xml_mod\"");
        var handles = LoadedModManager.ModHandles.Where(m => m.Content != null
            && string.Equals(m.Content.PackageIdPlayerFacing, packageId, StringComparison.OrdinalIgnoreCase)).ToList();
        Require(handles.Count > 0, $"No loaded mod {packageId} has a Mod class");
        return handles.FirstOrDefault(m => AccessTools.Field(typeof(Mod), "modSettings").GetValue(m) != null) ?? handles[0];
    }

    private static object GetPath(object owner, string[] path, int index)
    {
        var field = AccessTools.Field(owner.GetType(), path[index]);
        Require(field != null, $"{owner.GetType().Name} has no field {path[index]}");
        var value = field.GetValue(field.IsStatic ? null : owner);
        if (index == path.Length - 1) return value;
        Require(value != null, $"{owner.GetType().Name}.{path[index]} is null");
        return GetPath(value, path, index + 1);
    }

    // XML Extensions keeps every mod's settings in its own ModSettings, as "modId;key", and writes them through its Mod.
    private static object XmlSetting(string xmlMod, string key, JsonElement? value)
    {
        Require(key != null, "Say which \"key\" of the XML Extensions settings to set or read");
        var manager = GenTypes.GetTypeInAnyAssembly("XmlExtensions.SettingsManager");
        Require(manager != null, "XML Extensions is not loaded");
        var get = AccessTools.Method(manager, "GetSetting", [typeof(string), typeof(string)]);
        var before = (string)get.Invoke(null, [xmlMod, key]);
        if (value is { } v)
        {
            AccessTools.Method(manager, "SetSetting", [typeof(string), typeof(string), typeof(string)])
                .Invoke(null, [xmlMod, key, v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()]);
            LoadedModManager.ModHandles.First(m => m.GetType().FullName == "XmlExtensions.XmlMod").WriteSettings();
        }
        return new { xml_mod = xmlMod, key, before, after = (string)get.Invoke(null, [xmlMod, key]), changed = value != null, window = false };
    }

    // The window's first draw closes it, as its close button would; the event follows once it is gone.
    private static void SettingWindowDrawn(Dialog_ModSettings __instance)
    {
        if (!ReferenceEquals(__instance, settingWindow)) return;
        if (++settingDraws == 1) __instance.Close(doCloseSound: false);
    }

    // After the window stack drew: report a requested settings window that closed, or give up on one never drawn.
    private static void DrainSettingWindow()
    {
        if (settingWindow == null) return;
        if (Find.WindowStack.IsOpen(settingWindow))
        {
            if (guiEvents < GuiFrames || settingDraws > 0) return;
            settingWindow.Close(doCloseSound: false);
            settingWindow = null;
            throw new InvalidOperationException($"The settings window was not drawn within {GuiFrames} OnGUI events");
        }
        // Drawn once and closed, so the mod applied and wrote its settings once.
        settingEvent["draws"] = settingDraws;
        settingEvent["open"] = false;
        Emit("setting", settingEvent, settingRequestId);
        settingWindow = null;
        settingEvent = null;
    }
}
