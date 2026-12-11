using System.Diagnostics;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

// Evaluates build/LiveTests.proj with the dotnet that runs these tests, as the wrapper calls it.
public class BuildProjectTests
{
    private static string HarnessRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "build", "LiveTests.proj"))) return dir.FullName;
        throw new InvalidOperationException("No build/LiveTests.proj above " + AppContext.BaseDirectory);
    }

    // The mod folders the project hands the runner, one --mod each.
    private static string[] LocalMods(string mods)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[]
        {
            "msbuild", Path.Combine(HarnessRoot(), "build", "LiveTests.proj"), "-getItem:LocalMod",
            "-p:LiveTestsArtifacts=" + Path.GetTempPath(), $"-p:LiveTestsMods=\"{mods}\"",
        })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.That(process.ExitCode, Is.Zero, output + error);
        return JsonNode.Parse(output)!["Items"]!["LocalMod"]!.AsArray().Select(i => (string)i!["Identity"]!).ToArray();
    }

    [Test]
    public void ModFoldersAreSplitWhetherCommaOrSemicolonSeparated()
    {
        // The wrapper joins the folders with commas; a direct build may use semicolons.
        Assert.That(LocalMods("/mods/compat,/mods/My Multiplayer"), Is.EqualTo(new[] { "/mods/compat", "/mods/My Multiplayer" }));
        Assert.That(LocalMods("/mods/compat;/mods/multiplayer"), Is.EqualTo(new[] { "/mods/compat", "/mods/multiplayer" }));
        Assert.That(LocalMods(""), Is.Empty);
    }
}
