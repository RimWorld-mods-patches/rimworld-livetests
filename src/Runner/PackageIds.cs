namespace LiveTests.Runner;

/// <summary>
/// RimWorld treats package IDs case-insensitively, and the harness compares them lowercased: every ID the runner reads,
/// from an About.xml, the manifest, a suite or the command line, goes through <see cref="Normalize"/>.
/// </summary>
internal static class PackageIds
{
    public static string Normalize(string packageId) => packageId.ToLowerInvariant();
}
