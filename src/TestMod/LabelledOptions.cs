#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace LiveTests;

// Without RimWorld types, so the runner's tests compile this file too and test it outside the game.
internal static class LabelledOptions
{
    /// <summary>
    /// The index of the one option whose label is the translation of a key and, when <paramref name="text"/> is given,
    /// contains it. None or several fail with the options there are and the keys that fit each. <paramref name="where"/> says what
    /// offers them, such as "at meal".
    /// </summary>
    public static int Pick(IReadOnlyList<string> labels, string? key, string? text, string where,
        Func<string, string, bool> matches, Func<string, string[]> keysOf)
    {
        if (key == null) throw new InvalidOperationException($"Say which option {where} to \"pick\", by its label key");
        var found = Enumerable.Range(0, labels.Count).Where(i => matches(key, labels[i]) && (text == null || labels[i].Contains(text))).ToList();
        if (found.Count == 1) return found[0];
        throw new InvalidOperationException(found.Count > 1
            ? $"Several options with key {key} {where}; tell them apart with \"text\": " + string.Join(", ", found.Select(i => $"\"{labels[i]}\""))
            : $"No option with key {key}{(text == null ? "" : $" containing \"{text}\"")} {where}; the options are: "
                + (labels.Count == 0 ? "none"
                    : string.Join(", ", labels.Select(l => $"\"{l}\" ({string.Join(" or ", keysOf(l).DefaultIfEmpty("no key"))})"))));
    }

    /// <summary>The names there are, for a message about one there is not.</summary>
    public static string Names(IEnumerable<string> names) =>
        string.Join(", ", names.OrderBy(n => n, StringComparer.Ordinal).DefaultIfEmpty("none"));
}
