#nullable enable
using System.Collections.Generic;
using System.Linq;

namespace LiveTests;

// Without RimWorld types, so the runner's tests compile this file too and test it outside the game.
internal static class FreeTile
{
    /// <summary>
    /// The lowest tile ID among the neighbours with no reason against them, the same on every peer whatever order the
    /// world grid lists them in; or -1, with a refusal naming each neighbour and its reason.
    /// </summary>
    public static int Pick(IEnumerable<(int Tile, string? Reason)> neighbours, int home, out string? refusal)
    {
        var sorted = neighbours.OrderBy(n => n.Tile).ToList();
        foreach (var (tile, reason) in sorted)
            if (reason == null)
            {
                refusal = null;
                return tile;
            }
        refusal = $"No free tile next to the home tile {home}: "
            + (sorted.Count == 0 ? "it has no neighbours" : string.Join("; ", sorted.Select(n => $"{n.Tile}: {n.Reason}")));
        return -1;
    }
}
