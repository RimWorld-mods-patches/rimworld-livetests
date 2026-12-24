using System.Reflection;
using System.Reflection.Emit;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class RememberedScanTests
{
    private static readonly Assembly Game = typeof(string).Assembly, Mod = typeof(RememberedScanTests).Assembly;

    // As RIMAPI's: an iterator over a type private to its owner.
    private sealed record Found(string Name);

    private int scans;

    [SetUp]
    public void Reset() => scans = 0;

    private IEnumerable<Found> Scan()
    {
        scans++;
        yield return new Found("snapshot");
        yield return new Found("pause");
    }

    [Test]
    public void TheSameAssembliesAreScannedOnce()
    {
        var remembered = new RememberedScan();
        var first = remembered.Get([Game, Mod], Scan());
        var second = remembered.Get([Mod, Game], Scan());
        Assert.That(scans, Is.EqualTo(1));
        Assert.That(second, Is.SameAs(first));
    }

    [Test]
    public void TheResultStandsInForTheScan()
    {
        var result = new RememberedScan().Get([Game], Scan());
        Assert.That(result, Is.InstanceOf<IEnumerable<Found>>());
        Assert.That(result, Is.EqualTo(new[] { new Found("snapshot"), new Found("pause") }));
    }

    [Test]
    public void ANewAssemblyIsScanned()
    {
        var remembered = new RememberedScan();
        remembered.Get([Game], Scan());
        remembered.Get([Game, Mod], Scan());
        Assert.That(scans, Is.EqualTo(2));
    }

    [Test]
    public void AnAssemblyMadeAtRunTimeIsNoReasonToScan()
    {
        var remembered = new RememberedScan();
        remembered.Get([Game], Scan());
        var patch = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("HarmonyPatch"), AssemblyBuilderAccess.Run);
        remembered.Get([Game, patch], Scan());
        Assert.That(scans, Is.EqualTo(1));
    }

    [Test]
    public void AScanThatFailsIsNotRemembered()
    {
        IEnumerable<Found> Failing()
        {
            yield return new Found("snapshot");
            throw new InvalidOperationException("scan failed");
        }

        var remembered = new RememberedScan();
        Assert.That(() => remembered.Get([Game], Failing()), Throws.InvalidOperationException);
        Assert.That(remembered.Get([Game], Scan()), Has.Length.EqualTo(2));
    }
}
