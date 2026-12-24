#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace LiveTests;

/// <summary>
/// The result of a scan of the loaded assemblies, scanned again only once another assembly has been loaded. Without
/// RimWorld types, so the runner's tests compile this file too and test it outside the game.
/// </summary>
internal sealed class RememberedScan
{
    private HashSet<Assembly>? scanned;
    private Array? found;

    /// <summary>
    /// What <paramref name="scan"/> finds in <paramref name="loaded"/>: read to the end the first time, and remembered
    /// while the same assemblies are loaded. A scan that throws is not remembered. Assemblies made at run time don't
    /// count as new ones: Harmony makes them with its patches, and they declare no actions.
    /// </summary>
    /// <param name="scan">A lazy <see cref="IEnumerable{T}"/>, whose element type the caller need not know.</param>
    public Array Get(IEnumerable<Assembly> loaded, IEnumerable scan)
    {
        var assemblies = loaded.Where(a => !a.IsDynamic).ToHashSet();
        if (found == null || !assemblies.SetEquals(scanned!))
        {
            found = ReadAll(scan);
            scanned = assemblies;
        }
        return found;
    }

    // An array of the scan's own element type, so it can stand in for the scan.
    private static Array ReadAll(IEnumerable scan)
    {
        var element = scan.GetType().GetInterfaces()
            .Single(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>)).GetGenericArguments()[0];
        var items = scan.Cast<object>().ToList();
        var all = Array.CreateInstance(element, items.Count);
        for (var i = 0; i < items.Count; i++) all.SetValue(items[i], i);
        return all;
    }
}
