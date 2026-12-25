using System.Diagnostics;
using System.Text.Json.Nodes;

namespace LiveTests.Runner;

internal enum EntryKind { Process, Link, Park, FileBackup }

/// <param name="Path">Process: executable. Link: the link. Park: where the folder was moved to. FileBackup: the copy.</param>
/// <param name="Target">
/// Process: the game's profile, or null in an entry of an older runner. Link: what it points at. Park: the folder's
/// original location. FileBackup: the file copied.
/// </param>
internal sealed record JournalEntry(EntryKind Kind, string Path, string? Target = null, int Pid = 0, long StartTicks = 0);

/// <summary>
/// Every change outside the work directory (game processes, links in Mods/, parked mod folders) is recorded
/// here before it is made and removed after it is undone, so a crashed or killed run is undone by the next one.
/// </summary>
internal sealed class Journal(string file, TextWriter log)
{
    private readonly List<JournalEntry> entries = Load(file);

    public IReadOnlyList<JournalEntry> Entries => entries;

    public void Add(JournalEntry entry)
    {
        entries.Add(entry);
        Save();
    }

    public void Remove(JournalEntry entry)
    {
        entries.Remove(entry);
        Save();
    }

    /// <summary>Undo everything recorded: stop processes, then remove links, then restore parked folders.</summary>
    public void Replay()
    {
        foreach (var kind in new[] { EntryKind.Process, EntryKind.Link, EntryKind.Park, EntryKind.FileBackup })
            foreach (var entry in entries.Where(e => e.Kind == kind).Reverse().ToList())
            {
                try
                {
                    Undo(entry);
                }
                catch (Exception e)
                {
                    // Leave a failed entry for the next replay rather than forget it.
                    log.WriteLine($"Cleanup could not undo {entry.Kind} {entry.Path}: {e.Message}");
                    continue;
                }
                Remove(entry);
            }
    }

    private void Undo(JournalEntry entry)
    {
        switch (entry.Kind)
        {
            case EntryKind.Process:
                // Thrown, so that the entry stays for the next replay and the open game keeps its cache.
                if (!Processes.KillIfSame(entry.Pid, entry.StartTicks))
                    throw new IOException($"process {entry.Pid} is still running");
                // The run that started this game left it open or was killed, so it did not delete the cache itself.
                if (entry.Target != null) TextureCache.Delete(entry.Target, log);
                break;
            case EntryKind.Link:
                if (!FsLinks.RemoveLinkIfTarget(entry.Path, entry.Target!))
                    log.WriteLine($"Left {entry.Path} alone: it is no longer the link this tool created.");
                break;
            case EntryKind.Park:
                if (!Directory.Exists(entry.Path) && !FsLinks.IsLink(entry.Path))
                    log.WriteLine($"Parked folder {entry.Path} is gone; nothing to restore to {entry.Target}.");
                else if (Directory.Exists(entry.Target) || FsLinks.IsLink(entry.Target!))
                    log.WriteLine($"Did not restore {entry.Path}: {entry.Target} exists again. Move it back yourself.");
                else
                {
                    Directory.Move(entry.Path, entry.Target!);
                    log.WriteLine($"Restored {entry.Target}");
                }
                break;
            case EntryKind.FileBackup:
                if (File.Exists(entry.Path))
                {
                    File.Copy(entry.Path, entry.Target!, overwrite: true);
                    File.Delete(entry.Path);
                }
                break;
        }
    }

    /// <summary>
    /// Copies a file of the player's that the games overwrite, and puts it back when the run is undone. A file that does
    /// not exist yet needs nothing.
    /// </summary>
    public void BackUp(string file, string backupDir, string name)
    {
        if (!File.Exists(file)) return;
        Directory.CreateDirectory(backupDir);
        var copy = System.IO.Path.Combine(backupDir, name);
        File.Copy(file, copy, overwrite: true);
        Add(new JournalEntry(EntryKind.FileBackup, copy, file));
    }

    private void Save()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        var array = new JsonArray();
        foreach (var e in entries)
            array.Add((JsonNode)new JsonObject
            {
                ["kind"] = e.Kind.ToString(), ["path"] = e.Path, ["target"] = e.Target,
                ["pid"] = e.Pid, ["startTicks"] = e.StartTicks
            });
        var temp = file + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(array.ToJsonString());
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, file, overwrite: true);
    }

    private static List<JournalEntry> Load(string file)
    {
        if (!File.Exists(file)) return [];
        return JsonNode.Parse(File.ReadAllText(file))!.AsArray().Select(n => new JournalEntry(
            Enum.Parse<EntryKind>((string)n!["kind"]!), (string)n["path"]!, (string?)n["target"],
            (int)n["pid"]!, (long)n["startTicks"]!)).ToList();
    }
}

internal static class Processes
{
    public static long StartTicks(Process p) => p.StartTime.ToUniversalTime().Ticks;

    /// <summary>
    /// Kills the process only if the PID still belongs to the one that was recorded. Returns whether that process is gone.
    /// </summary>
    public static bool KillIfSame(int pid, long startTicks)
    {
        Process p;
        try { p = Process.GetProcessById(pid); }
        catch (ArgumentException) { return true; }
        using (p)
        {
            if (p.HasExited || Math.Abs(StartTicks(p) - startTicks) > TimeSpan.TicksPerSecond) return true;
            p.Kill(entireProcessTree: true);
            return p.WaitForExit(10_000);
        }
    }
}
