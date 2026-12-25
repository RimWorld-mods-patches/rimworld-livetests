using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class LabelledOptionsTests
{
    private static readonly Dictionary<string, string> Translations = new()
    {
        ["Attack"] = "Attack", ["MoveOn"] = "Move on", ["Equip"] = "Equip ", ["CommandAttack"] = "Attack",
    };

    private static int Pick(string[] labels, string? key, string? text = null) => LabelledOptions.Pick(labels, key, text, "in the dialog",
        (k, label) => Translations.TryGetValue(k, out var start) && label.StartsWith(start),
        label => Translations.Where(t => label.StartsWith(t.Value)).Select(t => t.Key).ToArray());

    [Test]
    public void TheOptionOfTheKeyIsPicked() => Assert.That(Pick(["Attack", "Move on"], "MoveOn"), Is.EqualTo(1));

    [Test]
    public void TextTellsApartOptionsOfOneKey()
    {
        Assert.That(Pick(["Equip knife", "Equip club"], "Equip", "club"), Is.EqualTo(1));
        Assert.That(() => Pick(["Equip knife", "Equip club"], "Equip"), Throws.InvalidOperationException.With.Message.EqualTo(
            "Several options with key Equip in the dialog; tell them apart with \"text\": \"Equip knife\", \"Equip club\""));
    }

    [Test]
    public void AnUnknownKeyIsRefusedWithTheOptionsThereAre()
    {
        Assert.That(() => Pick(["Attack", "Wait"], "Trade"), Throws.InvalidOperationException.With.Message.EqualTo(
            "No option with key Trade in the dialog; the options are: \"Attack\" (Attack or CommandAttack), \"Wait\" (no key)"));
        Assert.That(() => Pick(["Attack"], "Attack", "now"), Throws.InvalidOperationException.With.Message.EqualTo(
            "No option with key Attack containing \"now\" in the dialog; the options are: \"Attack\" (Attack or CommandAttack)"));
        Assert.That(() => Pick([], "Attack"), Throws.InvalidOperationException.With.Message.EndsWith("the options are: none"));
    }

    [Test]
    public void AMissingKeyIsRefused() =>
        Assert.That(() => Pick(["Attack"], null), Throws.InvalidOperationException.With.Message.Contains("\"pick\""));

    [Test]
    public void NamesAreSortedOrNone()
    {
        Assert.That(LabelledOptions.Names(["b", "a"]), Is.EqualTo("a, b"));
        Assert.That(LabelledOptions.Names([]), Is.EqualTo("none"));
    }
}
