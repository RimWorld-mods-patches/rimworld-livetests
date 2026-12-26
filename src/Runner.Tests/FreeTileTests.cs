using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class FreeTileTests
{
    [Test]
    public void LowestFreeTileIsPickedWhateverTheOrder()
    {
        var tile = FreeTile.Pick([(30, null), (12, "impassable mountains"), (21, null)], "the home tile 20", out var refusal);
        Assert.That(tile, Is.EqualTo(21));
        Assert.That(refusal, Is.Null);
    }

    [Test]
    public void RefusalNamesEveryNeighbourAndItsReason()
    {
        var tile = FreeTile.Pick([(13, "Settlement is there"), (12, "impassable mountains")], "the home tile 20", out var refusal);
        Assert.That(tile, Is.EqualTo(-1));
        Assert.That(refusal, Is.EqualTo("No free tile next to the home tile 20: 12: impassable mountains; 13: Settlement is there"));
    }

    [Test]
    public void NoNeighboursIsRefused()
    {
        Assert.That(FreeTile.Pick([], "the home tile 20", out var refusal), Is.EqualTo(-1));
        Assert.That(refusal, Is.EqualTo("No free tile next to the home tile 20: it has no neighbours"));
    }
}
