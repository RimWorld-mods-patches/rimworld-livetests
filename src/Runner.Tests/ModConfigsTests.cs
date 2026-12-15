using LiveTests.Runner;
using NUnit.Framework;

namespace LiveTests.Runner.Tests;

public class ModConfigsTests
{
    [Test]
    public void ClientConfigOptionNamesAModAndAnExistingFile()
    {
        var file = Path.GetTempFileName();
        try
        {
            var o = Options.Parse(["--client-config", $"author.mod={file}", "--client-config", $"other.mod:OtherMod={file}"]);
            Assert.That(o.ClientConfigs, Is.EqualTo(new[] { ("author.mod", file), ("other.mod:OtherMod", file) }));
            Assert.Throws<SetupException>(() => Options.Parse(["--client-config", "author.mod"]));
            Assert.Throws<SetupException>(() => Options.Parse(["--client-config", $"={file}"]));
            Assert.Throws<SetupException>(() => Options.Parse(["--client-config", "author.mod=/no/such/settings.xml"]));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Test]
    public void APeerWritesSettingsIntoItsConfigFolderUnderTheLoadedFolderName()
    {
        var run = Path.Combine(Path.GetTempPath(), "livetest-" + Guid.NewGuid().ToString("N"));
        try
        {
            var peer = new Peer("client", run, new Journal(Path.Combine(run, "journal.json"), TextWriter.Null), [])
            {
                ModFolders = new Dictionary<string, (string Loaded, string Source)> { ["author.mod"] = ("zz-livetest-mod-author.mod", run) },
            };
            Directory.CreateDirectory(Path.Combine(peer.Profile, "Config"));
            var written = peer.WriteModConfigs(new Dictionary<string, string> { ["Author.Mod:MyMod"] = "<SettingsBlock/>" });
            Assert.That(written, Is.EqualTo(new[] { "Mod_zz-livetest-mod-author.mod_MyMod.xml" }));
            Assert.That(File.ReadAllText(Path.Combine(peer.Profile, "Config", written[0])), Is.EqualTo("<SettingsBlock/>"));
            Assert.Throws<SetupException>(() => peer.WriteModConfigs(new Dictionary<string, string> { ["other.mod:M"] = "" }));
        }
        finally
        {
            if (Directory.Exists(run)) Directory.Delete(run, recursive: true);
        }
    }

    [Test]
    public void FileNamesAreSanitizedAsRimWorldDoes() =>
        Assert.That(ModConfigs.FileName("zz-livetest-mod-a.b", "My{Mod}"), Is.EqualTo("Mod_zz-livetest-mod-a.b_My_Mod_.xml"));

    [Test]
    public void HandlesAreTheModClassesInTheModsAssemblies()
    {
        var mod = CopyOfThisAssembly();
        try
        {
            // Not the abstract one, and not a class deriving from another Mod class.
            Assert.That(ModConfigs.Handles(mod), Is.EqualTo(new[] { "SampleHandle", "SecondHandle" }));
            // Only what 1.7 loads: an old version's folder is not searched.
            Directory.Move(Path.Combine(mod, "1.7"), Path.Combine(mod, "1.6"));
            Directory.CreateDirectory(Path.Combine(mod, "1.7", "Assemblies"));
            File.Copy(typeof(NUnit.Framework.TestAttribute).Assembly.Location, Path.Combine(mod, "1.7", "Assemblies", "Other.dll"));
            Assert.That(ModConfigs.Handles(mod), Is.Empty);
            File.WriteAllText(Path.Combine(mod, "LoadFolders.xml"), "<loadFolders><v1.7><li>/</li><li>1.6</li></v1.7></loadFolders>");
            Assert.That(ModConfigs.Handles(mod), Is.EqualTo(new[] { "SampleHandle", "SecondHandle" }));
        }
        finally
        {
            Directory.Delete(mod, true);
        }
    }

    [Test]
    public void SettingsAreNamedForTheLoadedFolderAndTheModClass()
    {
        var mod = CopyOfThisAssembly();
        try
        {
            var folders = new Dictionary<string, (string Loaded, string Source)> { ["author.mod"] = ("zz-livetest-mod-author.mod", mod) };
            Assert.That(ModConfigs.Files(new Dictionary<string, string> { ["Author.Mod:SampleHandle"] = "<SettingsBlock/>" }, folders),
                Is.EqualTo(new Dictionary<string, string> { ["Mod_zz-livetest-mod-author.mod_SampleHandle.xml"] = "<SettingsBlock/>" }));
            // Two Mod classes: the key must name one.
            var e = Assert.Throws<SetupException>(() => ModConfigs.Files(new Dictionary<string, string> { ["author.mod"] = "" }, folders));
            Assert.That(e!.Message, Does.Contain("SampleHandle, SecondHandle"));
            Assert.Throws<SetupException>(() => ModConfigs.Files(new Dictionary<string, string> { ["not.loaded"] = "" }, folders));
        }
        finally
        {
            Directory.Delete(mod, true);
        }
    }

    private static string CopyOfThisAssembly()
    {
        var dir = Directory.CreateTempSubdirectory("livetests-mod").FullName;
        Directory.CreateDirectory(Path.Combine(dir, "1.7", "Assemblies"));
        File.Copy(typeof(ModConfigsTests).Assembly.Location, Path.Combine(dir, "1.7", "Assemblies", "Sample.dll"));
        File.WriteAllBytes(Path.Combine(dir, "1.7", "Assemblies", "native.dll"), [0x7f, 0x45, 0x4c, 0x46]);
        return dir;
    }
}

public class SampleHandle : Verse.Mod;

public class SecondHandle : Verse.Mod;

public abstract class AbstractHandle : Verse.Mod;

public class DerivedHandle : SampleHandle;
