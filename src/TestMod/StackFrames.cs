#nullable enable
using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace LiveTests;

// Without RimWorld types, so the runner's tests compile this file too and test it outside the game.
internal static class StackFrames
{
    // A generic type's arguments, innermost first: "List`1[Verse.Thing]" or "Dictionary`2[System.Int32,Verse.Thing]".
    private static readonly Regex GenericArguments = new(@"\[[^\[\]]*\]");

    /// <summary>
    /// The full name of the type a frame names: the longest dotted prefix of its method path that "isType" accepts, by
    /// full name only, so a bare namespace segment never matches a type of that short name. A frame is a line of a
    /// logged stack ("at Ns.Type.Method (…)", "(wrapper dynamic-method) Ns.Type.Ns.Type.Method_Patch1 (…)"), of
    /// Unity's own stack ("Ns.Type:Method (…)") or of a Multiplayer desync trace ("Ns.Type.Void Method()"). A nested
    /// type is "Outer+Inner" or "Outer/Inner", and a generic type's arguments are dropped. Null when no prefix is a type.
    /// </summary>
    public static string? TypeName(string frame, Func<string, bool> isType)
    {
        var text = frame.Trim();
        if (text.StartsWith("at ", StringComparison.Ordinal))
        {
            text = text.Substring(3).Trim();
        }

        // Mono's wrappers: "(wrapper dynamic-method) …", "(wrapper managed-to-native) …" and the like.
        if (text.StartsWith("(wrapper ", StringComparison.Ordinal))
        {
            var close = text.IndexOf(')');
            text = close < 0 ? "" : text.Substring(close + 1).Trim();
        }

        string previous;
        do
        {
            previous = text;
            text = GenericArguments.Replace(text, "");
        }
        while (text != previous);

        // The method path ends at its parameters, at the space before a desync trace's method name, or at the colon
        // before the method in Unity's stack.
        var end = text.IndexOfAny([' ', '(', ':']);
        var path = (end < 0 ? text : text.Substring(0, end)).Replace('/', '+');
        var parts = path.Split('.');
        for (var count = parts.Length; count >= Math.Min(2, parts.Length); count--)
        {
            var name = string.Join(".", parts.Take(count));
            if (name.Length > 0 && isType(name))
            {
                return name;
            }
        }

        return null;
    }
}
