using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace LiveTests;

// What the game asks and tells a player: the dialogs with options to choose, the open windows and the letters. Each peer
// has its own, so a case can tell which player was asked.
public static partial class Actions
{
    private sealed class DialogOption
    {
        public string Text, DisabledReason;
        public bool Disabled;
        public Action Click;
    }

    /// <summary>
    /// Reports this peer's open dialogs, the topmost first: "type", "title", "text", and under "options" each option's
    /// "text", "keys" (the label keys of its translation, several when they have the same text), whether it is
    /// "disabled" and the "reason". Dialogs are those with a text and options, such as a caravan meeting or an opened
    /// letter (Dialog_NodeTree and its subclasses), and message boxes, such as a confirmation (Dialog_MessageBox). With
    /// "pick", chooses the option of the topmost dialog, the one a player can click, whose text is the translation of
    /// that key ("text", when given, must also be in it), as a click does. A disabled option is refused. It doesn't wait
    /// for the second in which a new dialog takes no clicks. For example {"pick": "CaravanMeeting_MoveOn"}.
    /// </summary>
    [DebugAction(Category, "Live: dialog", allowedGameStates = AllowedGameStates.Playing)]
    public static void Dialog()
    {
        RequireInterface("Answer a dialog from the interface, like a player");
        var request = Request();
        var dialogs = Find.WindowStack.Windows.Where(w => w is Dialog_NodeTree or Dialog_MessageBox).Reverse().ToList();
        if (Str(request, "pick") == null)
        {
            Emit("dialogs", new { dialogs = dialogs.Select(DialogReport).ToArray() });
            return;
        }
        Require(dialogs.Count > 0, $"No dialog is open on this peer; its windows are: {LabelledOptions.Names(OpenWindows())}");
        var dialog = dialogs[0];
        var options = DialogOptions(dialog);
        var option = options[PickOption(request, options.Select(o => o.Text).ToArray(), $"in the {dialog.GetType().Name}")];
        Require(!option.Disabled, $"\"{option.Text}\" is disabled: {option.DisabledReason ?? "no reason given"}");
        option.Click();
        Emit("dialog_picked", new { type = dialog.GetType().FullName, title = DialogTitle(dialog), picked = option.Text });
    }

    private static object DialogReport(Window dialog) => new
    {
        type = dialog.GetType().FullName,
        title = DialogTitle(dialog),
        text = Plain(dialog is Dialog_MessageBox box ? box.text : CurrentNode(dialog).text),
        options = DialogOptions(dialog).Select(o => new
        {
            text = o.Text, keys = OptionKeys(o.Text), disabled = o.Disabled, reason = o.DisabledReason,
        }).ToArray(),
    };

    private static string DialogTitle(Window dialog) =>
        dialog is Dialog_MessageBox box ? box.title : (string)AccessTools.Field(typeof(Dialog_NodeTree), "title").GetValue(dialog);

    private static DiaNode CurrentNode(Window dialog) =>
        (DiaNode)AccessTools.Field(typeof(Dialog_NodeTree), "curNode").GetValue(dialog);

    private static List<DialogOption> DialogOptions(Window dialog)
    {
        if (dialog is not Dialog_MessageBox box) return CurrentNode(dialog).options.Select(NodeOption).ToList();
        // The box's buttons, which it draws itself: each runs its action, then closes the box.
        var buttons = new List<DialogOption>();
        void Add(string label, Action action, bool close)
        {
            if (label != null) buttons.Add(new DialogOption { Text = label, Click = () => { action?.Invoke(); if (close) box.Close(); } });
        }
        Add(box.buttonAText, box.buttonAAction, close: true);
        Add(box.buttonBText, box.buttonBAction, close: true);
        Add(box.buttonCText, box.buttonCAction, box.buttonCClose);
        return buttons;
    }

    // An option's click is DiaOption.Activate, which Multiplayer patches to send the choice; a link opens its info card.
    private static DialogOption NodeOption(DiaOption option) => new()
    {
        Text = (string)AccessTools.Field(typeof(DiaOption), "text").GetValue(option),
        Disabled = option.disabled, DisabledReason = option.disabledReason,
        Click = option.hyperlink.def != null ? option.hyperlink.ActivateHyperlink
            : AccessTools.MethodDelegate<Action>(AccessTools.Method(typeof(DiaOption), "Activate"), option),
    };

    // The types of this peer's open windows, the topmost last. An ImmediateWindow is a part of the interface that is drawn
    // as a window, such as a tooltip, not one a player opened.
    private static string[] OpenWindows() =>
        Find.WindowStack?.Windows.Where(w => w is not ImmediateWindow).Select(w => w.GetType().FullName).ToArray();

    // This peer's letters, the oldest first, each with what a click on it jumps to. Null outside a game.
    private static object[] Letters() => Current.ProgramState != ProgramState.Playing ? null
        : Find.LetterStack.LettersListForReading.Select(l => (object)new
        {
            def = l.def.defName, label = Plain(l.Label), target = l.lookTargets == null ? null : JumpTarget(l.lookTargets.PrimaryTarget),
        }).ToArray();

    // A named thing or world object by its name, any other by def and ID, and a place by its cell and map or its tile.
    private static string JumpTarget(GlobalTargetInfo target) => !target.IsValid ? null
        : target.HasThing ? ThingName(target.Thing)
        : target.HasWorldObject ? WorldObjectName(target.WorldObject)
        : target.IsMapTarget ? $"{target.Cell} on map {target.Map?.uniqueID ?? -1}"
        : $"tile {target.Tile.tileId}";

    // The text a player reads, without its color tags.
    private static string Plain(TaggedString text) => text.Resolve().StripTags();
}
