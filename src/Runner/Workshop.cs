using System.Runtime.InteropServices;
using System.Text;

namespace LiveTests.Runner;

/// <summary>Downloads Steam Workshop items for mods a suite needs that are not installed.</summary>
internal interface IWorkshop
{
    Task<WorkshopResult> DownloadAsync(IReadOnlyList<(ulong Id, string Name)> items, CancellationToken ct);
}

/// <param name="Folders">Where each downloaded item is.</param>
/// <param name="Failed">Why each other item was not downloaded.</param>
internal sealed record WorkshopResult(IReadOnlyDictionary<ulong, string> Folders, IReadOnlyDictionary<ulong, string> Failed);

/// <summary>
/// Downloads through the Steam client the tester is signed in to, with the game's own Steam API library, so no login
/// passes through the runner. The items are downloaded, not subscribed: the tester's subscriptions do not change, and
/// Steam keeps the items in the library's Workshop folder, where the resolver finds installed mods.
/// </summary>
internal sealed class SteamWorkshop(GameInstall game, string stateDir) : IWorkshop
{
    // Item state flags, as in Steam's EItemState.
    private const uint Installed = 4, NeedsUpdate = 8, Downloading = 16, DownloadPending = 32;
    private static readonly TimeSpan Stall = TimeSpan.FromMinutes(2);

    public async Task<WorkshopResult> DownloadAsync(IReadOnlyList<(ulong Id, string Name)> items, CancellationToken ct)
    {
        var folders = new Dictionary<ulong, string>();
        var failed = new Dictionary<ulong, string>();
        WorkshopResult FailAll(string reason) =>
            new(folders, items.Where(i => !folders.ContainsKey(i.Id)).ToDictionary(i => i.Id, _ => reason));

        var library = FindLibrary(game.Root);
        if (library == null) return FailAll("this RimWorld has no Steam API library");
        SteamApi api;
        try
        {
            api = new SteamApi(NativeLibrary.Load(library));
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return FailAll($"could not use {library}: {e.Message}");
        }

        // The Steam API takes the app ID from steam_appid.txt in the current directory when it starts.
        Directory.CreateDirectory(stateDir);
        await File.WriteAllTextAsync(Path.Combine(stateDir, "steam_appid.txt"), GameInstall.SteamAppId, ct);
        var cwd = Environment.CurrentDirectory;
        string? error;
        Environment.CurrentDirectory = stateDir;
        try
        {
            error = api.Init();
        }
        finally
        {
            Environment.CurrentDirectory = cwd;
        }
        if (error != null) return FailAll($"Steam is not available; start Steam and sign in. Steam said: {error}");

        try
        {
            var ugc = api.Ugc();
            if (ugc == IntPtr.Zero) return FailAll("Steam gave no Workshop interface");
            var pending = new Dictionary<ulong, string>();
            foreach (var (id, name) in items)
                if (api.DownloadItem(ugc, id))
                    pending[id] = name;
                else
                    failed[id] = "Steam refused to download it";
            if (pending.Count > 0)
                Console.WriteLine($"Downloading from the Steam Workshop: {string.Join(", ", pending.Values)}");

            var progressAt = DateTime.UtcNow;
            var reportedAt = DateTime.UtcNow;
            ulong lastBytes = 0;
            while (pending.Count > 0)
            {
                api.RunCallbacks();
                ulong bytes = 0;
                foreach (var (id, name) in pending.ToList())
                {
                    var state = api.ItemState(ugc, id);
                    if ((state & Installed) != 0 && (state & (NeedsUpdate | Downloading | DownloadPending)) == 0)
                    {
                        pending.Remove(id);
                        progressAt = DateTime.UtcNow;
                        if (api.InstallFolder(ugc, id) is { } folder)
                        {
                            folders[id] = folder;
                            Console.WriteLine($"Downloaded {name} ({id})");
                        }
                        else
                            failed[id] = "Steam reports it installed but names no folder";
                        continue;
                    }
                    bytes += api.DownloadedBytes(ugc, id);
                }
                if (bytes != lastBytes) (lastBytes, progressAt) = (bytes, DateTime.UtcNow);
                if (pending.Count > 0 && DateTime.UtcNow - reportedAt >= TimeSpan.FromSeconds(10))
                {
                    reportedAt = DateTime.UtcNow;
                    Console.WriteLine($"Steam Workshop: {bytes / 1048576.0:0.0} MB so far, {pending.Count} item{(pending.Count == 1 ? "" : "s")} to go...");
                }
                if (pending.Count > 0 && DateTime.UtcNow - progressAt > Stall)
                {
                    foreach (var id in pending.Keys) failed[id] = $"the download made no progress for {Stall.TotalMinutes:0} minutes";
                    break;
                }
                await Task.Delay(500, ct);
            }
        }
        finally
        {
            api.Shutdown();
        }
        return new WorkshopResult(folders, failed);
    }

    /// <summary>The game's own Steam API library, outside its Mods and Data folders, nearest the game folder first.</summary>
    internal static string? FindLibrary(string root)
    {
        var name = OperatingSystem.IsWindows() ? "steam_api64.dll" : OperatingSystem.IsMacOS() ? "libsteam_api.dylib" : "libsteam_api.so";
        if (!Directory.Exists(root)) return null;
        string[] skipped = [Path.Combine(root, "Mods") + Path.DirectorySeparatorChar, Path.Combine(root, "Data") + Path.DirectorySeparatorChar];
        return Directory.EnumerateFiles(root, name, new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4 })
            .Where(f => !skipped.Any(s => f.StartsWith(s, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(f => f.Count(c => c == Path.DirectorySeparatorChar))
            .FirstOrDefault();
    }

    /// <summary>The flat C functions of the Steam API that a Workshop download needs.</summary>
    private sealed class SteamApi(IntPtr library)
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int InitFlatFn(byte[] error);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void VoidFn();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr AccessorFn();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool DownloadItemFn(IntPtr ugc, ulong id, [MarshalAs(UnmanagedType.I1)] bool highPriority);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ItemStateFn(IntPtr ugc, ulong id);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool DownloadInfoFn(IntPtr ugc, ulong id, out ulong downloaded, out ulong total);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        private delegate bool InstallInfoFn(IntPtr ugc, ulong id, out ulong size, byte[] folder, uint folderSize, out uint timestamp);

        private readonly InitFlatFn init = Function<InitFlatFn>(library, "SteamAPI_InitFlat");
        private readonly VoidFn runCallbacks = Function<VoidFn>(library, "SteamAPI_RunCallbacks");
        private readonly VoidFn shutdown = Function<VoidFn>(library, "SteamAPI_Shutdown");
        private readonly DownloadItemFn downloadItem = Function<DownloadItemFn>(library, "SteamAPI_ISteamUGC_DownloadItem");
        private readonly ItemStateFn itemState = Function<ItemStateFn>(library, "SteamAPI_ISteamUGC_GetItemState");
        private readonly DownloadInfoFn downloadInfo = Function<DownloadInfoFn>(library, "SteamAPI_ISteamUGC_GetItemDownloadInfo");
        private readonly InstallInfoFn installInfo = Function<InstallInfoFn>(library, "SteamAPI_ISteamUGC_GetItemInstallInfo");

        // The accessor's name carries the interface version, which differs between Steam API builds.
        private readonly AccessorFn ugc = Enumerable.Range(10, 30).Reverse()
            .Select(v => NativeLibrary.TryGetExport(library, $"SteamAPI_SteamUGC_v{v:000}", out var p) ? p : IntPtr.Zero)
            .Where(p => p != IntPtr.Zero)
            .Select(Marshal.GetDelegateForFunctionPointer<AccessorFn>)
            .FirstOrDefault() ?? throw new EntryPointNotFoundException("no SteamAPI_SteamUGC_v* accessor");

        private static T Function<T>(IntPtr library, string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

        /// <summary>Null when Steam started, otherwise why not.</summary>
        public string? Init()
        {
            var error = new byte[1024];
            var result = init(error);
            return result == 0 ? null : Text(error).Trim() is { Length: > 0 } text ? text : $"error {result}";
        }

        public IntPtr Ugc() => ugc();
        public void RunCallbacks() => runCallbacks();
        public void Shutdown() => shutdown();
        public bool DownloadItem(IntPtr ugc, ulong id) => downloadItem(ugc, id, highPriority: true);
        public uint ItemState(IntPtr ugc, ulong id) => itemState(ugc, id);

        public ulong DownloadedBytes(IntPtr ugc, ulong id) => downloadInfo(ugc, id, out var downloaded, out _) ? downloaded : 0;

        public string? InstallFolder(IntPtr ugc, ulong id)
        {
            var folder = new byte[4096];
            return installInfo(ugc, id, out _, folder, (uint)folder.Length, out _) && Text(folder) is { Length: > 0 } path ? path : null;
        }

        private static string Text(byte[] buffer)
        {
            var end = Array.IndexOf(buffer, (byte)0);
            return Encoding.UTF8.GetString(buffer, 0, end < 0 ? buffer.Length : end);
        }
    }
}
