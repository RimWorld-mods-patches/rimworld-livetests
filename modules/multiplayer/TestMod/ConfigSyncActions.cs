using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Multiplayer.Client;
using Multiplayer.Client.Util;
using Multiplayer.Common;
using Verse;

namespace LiveTests;

// Multiplayer's config sync: a host that syncs configs sends its mod settings, and a client whose settings differ sees
// the mismatch window. A join request says how the client answers it: decline connects anyway, keeping the client's
// own settings; accept saves the host's settings as "Fix and restart" does, and the runner restarts the client.
public static partial class Actions
{
    private static readonly Harmony ConfigHarmony = new("rwmt.live-tests.configs");
    private static bool configsHooked;
    // How the next join answers a config mismatch: "accept", "decline", or null to leave the window to a player.
    private static string configAnswer;
    // The join request that gave the answer: its event comes once the host's settings are compared.
    private static string configRequestId;

    // The harness's own mods, whose settings are each peer's (RIMAPI's holds its port): never synced or compared.
    private static readonly string[] HarnessMods = ["redeyedev.rimapi", "livetests.testmod"];

    private static void IgnoreHarnessConfigs() =>
        SyncConfigs.ignoredConfigsModIds = SyncConfigs.ignoredConfigsModIds.Union(HarnessMods).ToArray();

    private static void AnswerConfigs(string answer)
    {
        Require(answer is null or "accept" or "decline", $"\"configs\" is accept or decline, not {answer}");
        configAnswer = answer;
        configRequestId = RequestId;
        if (answer == null || configsHooked) return;
        ConfigHarmony.Patch(AccessTools.Method(typeof(JoinData), nameof(JoinData.CompareToLocal)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(ComparedToHost)));
        ConfigHarmony.Patch(AccessTools.Method(typeof(JoinDataWindow), nameof(JoinDataWindow.PostOpen)),
            postfix: new HarmonyMethod(typeof(Actions), nameof(MismatchShown)));
        configsHooked = true;
    }

    // The mods whose settings differ from the host's: theirs, ours, or both.
    private static string[] DifferingConfigs(RemoteData remote)
    {
        if (!remote.hasConfigs) return [];
        var local = SyncConfigs.GetSyncableConfigContents(remote.RemoteModIds.ToList());
        // A loop, not a lambda over ModConfig: see RegisterModules.
        var names = new List<string>();
        foreach (var config in remote.remoteModConfigs.Except(local).Concat(local.Except(remote.remoteModConfigs)))
            names.Add($"{config.ModId}/{config.FileName}");
        return names.Distinct().OrderBy(n => n).ToArray();
    }

    private static void ComparedToHost(RemoteData remote, bool __result)
    {
        if (configAnswer == null || !__result) return;
        // Nothing to answer: the join goes on.
        Emit("join_configs", new { match = true, synced = remote.hasConfigs, differing = DifferingConfigs(remote), answer = configAnswer },
            configRequestId);
        configAnswer = null;
    }

    private static void MismatchShown(JoinDataWindow __instance)
    {
        var answer = configAnswer;
        var requestId = configRequestId;
        if (answer == null) return;
        configAnswer = null;
        // Answered on the next update, once the window is open, as a player's click would.
        OnMainThread.Enqueue(() =>
        {
            try
            {
                var remote = Traverse.Create(__instance).Field<RemoteData>("remote").Value;
                var differing = DifferingConfigs(remote);
                Require(__instance.connectAnywayDisabled == null, "The host's game differs in more than settings: " + __instance.connectAnywayDisabled);
                if (answer == "decline")
                {
                    Log.Message("[LIVE] connecting anyway, keeping this game's settings");
                    __instance.connectAnywayCallback();
                    __instance.Close(false);
                    Emit("join_configs", new { match = false, synced = remote.hasConfigs, differing, answer }, requestId);
                    return;
                }
                Require(remote.hasConfigs, "The host does not sync configs; host with sync_configs");
                // What "Fix and restart" saves and hands its restarted game, without the mod list, which matches.
                SyncConfigs.SaveConfigs(remote.remoteModConfigs);
                KeepHarnessConfigs();
                SyncConfigs.MarkApplicableForChildProcess();
                AutoJoinHandler.SetForChildProcess(Traverse.Create(__instance).Field<IConnector>("connector").Value);
                var restart = new Dictionary<string, string>();
                foreach (var name in new[] { "MultiplayerRestartConfigs", "MultiplayerRestartConnect" })
                {
                    restart[name] = Environment.GetEnvironmentVariable(name);
                    Environment.SetEnvironmentVariable(name, "");
                }
                Require(restart.Values.All(v => !string.IsNullOrEmpty(v)), "Multiplayer set no restart variables: "
                    + string.Join(", ", restart.Keys));
                Multiplayer.Client.Multiplayer.StopMultiplayerAndClearAllWindows();
                Emit("join_configs", new { match = false, synced = true, differing, answer, restart }, requestId);
            }
            catch (Exception e)
            {
                Log.Error("[LIVE] config mismatch not answered: " + e.Message);
            }
        });
    }

    // A restarted game reads every synced mod's settings from Multiplayer's folder, the harness's too while their Mod
    // classes are built before ours ignores them. Copy this game's own there, so RIMAPI keeps its port.
    private static void KeepHarnessConfigs()
    {
        var fileName = AccessTools.Method(typeof(LoadedModManager), "GetSettingsFilename");
        foreach (var mod in LoadedModManager.ModHandles.Where(m => m.Content != null
                     && HarnessMods.Contains(m.Content.PackageIdPlayerFacing.ToLowerInvariant())))
        {
            var own = (string)fileName.Invoke(null, [mod.Content.FolderName, mod.GetType().Name]);
            if (File.Exists(own))
                File.Copy(own, SyncConfigs.GetConfigPath(mod.Content.PackageIdPlayerFacing.ToLowerInvariant(), mod.GetType().Name), true);
        }
    }
}
