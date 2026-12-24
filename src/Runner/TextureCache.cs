namespace LiveTests.Runner;

/// <summary>
/// The textures a game converted, which RimWorld 1.7 keeps in its profile. Every run starts with new profiles, so no
/// later run reads them, and they are most of what a run leaves on the disk.
/// </summary>
internal static class TextureCache
{
    public const string FolderName = "TextureCache";

    /// <summary>
    /// Deletes the cache in a game's profile, <c>[suite folder]/profiles/[role]</c>, once the game has stopped. Never
    /// follows a link, and never throws: a cache that stays is a warning, not a failed run.
    /// </summary>
    public static void Delete(string profile, TextWriter log)
    {
        var cache = Path.Combine(profile, FolderName);
        try
        {
            // A link on the way to the cache would lead the deletion out of the run's folder. Above the suite's folder
            // a link is the user's choice, such as a work folder on another disk.
            var folder = FsLinks.Normalize(profile);
            for (var level = 0; level < 3 && folder != null; level++, folder = Path.GetDirectoryName(folder))
                if (FsLinks.IsLink(folder))
                {
                    log.WriteLine($"Warning: left {cache} alone: {folder} is a link.");
                    return;
                }
            if (FsLinks.IsLink(cache)) FsLinks.RemoveLink(cache);
            // Removes links inside the folder without following them.
            else if (Directory.Exists(cache)) Directory.Delete(cache, recursive: true);
        }
        catch (Exception e)
        {
            log.WriteLine($"Warning: could not delete {cache}: {e.Message}");
        }
    }
}
