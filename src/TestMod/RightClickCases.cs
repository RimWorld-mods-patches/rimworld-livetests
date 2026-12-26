using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using LudeonTK;
using RimWorld;
using Verse;

namespace LiveTests;

// The right-click menu a player opens with pawns selected. Its options are built by vanilla's float menu providers and
// by mods that add their own; choosing one runs its action on this peer, which Multiplayer must turn into a command
// (most give the pawn an ordered job). Options are found by the label key of their translation, so a case reads the
// same in every language.
public static partial class Actions
{
    /// <summary>
    /// Builds the right-click menu of this peer's selected pawns at a named thing ("at"), as a right click on it does,
    /// and reports the options' labels. With "pick", chooses the option whose label is the translation of that key
    /// ("text", when given, must also be in the label, to tell apart options of the same key); with "open_only",
    /// opens the menu and closes it without choosing, and also reports each option's label key. A key no option has
    /// fails the action with the keys of the options there are. Unlike a real right click, the menu always opens: when
    /// the click has an auto-take option (FloatMenuMakerMap.GetAutoTakeOption), a real click runs it without a menu,
    /// which "open_only" does not do. The menu is added and removed in the same call, so it is never drawn and its
    /// options are not rebuilt as an open menu's are; "pick" rebuilds them once, as vanilla does before choosing.
    /// For example {"at": "meal", "pick": "ConsumeThing"}.
    /// </summary>
    [DebugAction(Category, "Live: right click", allowedGameStates = AllowedGameStates.PlayingOnMap)]
    public static void RightClick()
    {
        RequireInterface("Right-click from the interface, like a player");
        var request = Request();
        var at = Str(request, "at");
        Require(at != null, "Say which named thing to right-click with \"at\"");
        var target = NamedThing(at);
        Require(target is { Spawned: true }, $"{at} is not spawned");
        Require(target.Map == Find.CurrentMap, $"{at} is not on the map this peer is looking at");
        var pawns = Find.Selector.SelectedPawns;
        Require(pawns.Count > 0, "No pawn is selected on this peer; select one first");
        var clickPos = target.TrueCenter();
        var options = FloatMenuMakerMap.GetOptions(pawns, clickPos, out var context);
        var labels = options.Select(o => o.Label).ToArray();
        var menu = new FloatMenuMap(options, context is { IsMultiselect: false } ? context.FirstSelectedPawn.LabelCap : null, clickPos)
        {
            givesColonistOrders = true,
        };
        Find.WindowStack.Add(menu);
        try
        {
            if (Flag(request, "open_only"))
            {
                Emit("right_clicked", new { at, options = labels, keys = options.Select(o => OptionKey(o.Label)).ToArray(), picked = (string)null });
                return;
            }
            Require(Str(request, "pick") != null, "Say which option to \"pick\", or open the menu with \"open_only\"");
            var option = PickOption(request, options, $"at {at}");
            option.Chosen(colonistOrdering: true, menu);
            Emit("right_clicked", new { at, options = labels, keys = (string[])null, picked = option.Label });
        }
        finally
        {
            Find.WindowStack.TryRemove(menu, doCloseSound: false);
        }
    }

    // The option a request picks: "pick" is its label's key, "text" tells apart options of the same key.
    private static FloatMenuOption PickOption(JsonElement request, IReadOnlyCollection<FloatMenuOption> options, string where)
    {
        var key = Str(request, "pick");
        var text = Str(request, "text");
        var matching = options.Where(o => LabelMatches(key, o.Label) && (text == null || o.Label.Contains(text))).ToList();
        Require(matching.Count > 0, $"No option with key {key}{(text == null ? "" : $" containing \"{text}\"")} {where}; the options are: "
            + string.Join(", ", options.Select(o => $"\"{o.Label}\" ({OptionKey(o.Label) ?? "no key"})").DefaultIfEmpty("none")));
        Require(matching.Count == 1, $"Several options with key {key} {where}; tell them apart with \"text\": "
            + string.Join(", ", matching.Select(o => $"\"{o.Label}\"")));
        Require(!matching[0].Disabled, $"\"{matching[0].Label}\" is disabled");
        return matching[0];
    }

    private static readonly Dictionary<string, Regex> LabelPatterns = new();

    // The key's text with each argument, such as {0} or {PAWN_labelShort}, matching anything. A label may go on after
    // it, such as a disabled option's reason. The first letter matches in either case, as vanilla capitalizes some
    // labels after translating them.
    private static bool LabelMatches(string key, string label)
    {
        if (!LabelPatterns.TryGetValue(key, out var pattern))
        {
            // A key no translation has matches no label, so the action lists the keys there are.
            if (!LanguageDatabase.activeLanguage.keyedReplacements.TryGetValue(key, out var replacement)) return false;
            var template = replacement.value;
            var parts = Regex.Split(template, @"\{[^}]*\}").Select(Regex.Escape).ToArray();
            if (template.Length > 0 && char.IsLetter(template[0]))
                parts[0] = $"(?i:{parts[0][0]})" + parts[0].Substring(1);
            pattern = LabelPatterns[key] = new Regex("^" + string.Join(".*?", parts), RegexOptions.Singleline);
        }
        return pattern.IsMatch(label);
    }

    // The key of the translation a label was made from: of those it matches, the one with the most text of its own.
    private static string OptionKey(string label) => LanguageDatabase.activeLanguage.keyedReplacements
        .Where(p => !p.Value.isPlaceholder && p.Value.value is { Length: > 0 } value
            && (value.StartsWith("{") || StartsWithAnyCase(label, value.Split('{')[0])))
        .Select(p => (p.Key, Text: Regex.Replace(p.Value.value, @"\{[^}]*\}", "").Length))
        .Where(p => p.Text > 0 && LabelMatches(p.Key, label))
        .OrderByDescending(p => p.Text).Select(p => p.Key).FirstOrDefault();

    // Whether a label starts with a text, its first letter in either case.
    private static bool StartsWithAnyCase(string label, string text) => text.Length == 0
        || label.Length >= text.Length && char.ToUpperInvariant(label[0]) == char.ToUpperInvariant(text[0])
        && string.CompareOrdinal(label, 1, text, 1, text.Length - 1) == 0;
}
