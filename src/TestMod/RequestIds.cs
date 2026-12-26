using System;
using System.IO;
using System.Text.Json;
using HarmonyLib;
using Verse;

namespace LiveTests;

// The runner gives every request an ID, next to the request in its file. Each event an action writes names the ID, so a
// request can tell its own event from another's of the same name: a synchronized command writes its event in every game,
// also in those that didn't ask for it.
public static partial class Actions
{
    private static string lastRequestId;

    /// <summary>
    /// The request that the action or synchronized command running now answers. Null outside of both, and for one that was
    /// started without a request.
    /// </summary>
    internal static string RequestId { get; private set; }

    // A request's file stays until the next one, and an action started without a request must not answer it again.
    internal static void StartRequest()
    {
        var id = IdInRequestFile();
        RequestId = id == lastRequestId ? null : id;
        lastRequestId = id;
    }

    internal static void EndRequest() => RequestId = null;

    private static string IdInRequestFile()
    {
        var path = Environment.GetEnvironmentVariable("LIVETEST_REQUEST");
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return Str(doc.RootElement, "id");
    }
}

/// <summary>Sets <see cref="Actions.RequestId"/> while RIMAPI runs an action.</summary>
internal static class RequestIdPatch
{
    private const string Service = "RIMAPI.Services.DebugActionService", Run = "RunDebugAction";

    public static void Apply()
    {
        var type = AccessTools.TypeByName(Service);
        var run = type == null ? null : AccessTools.Method(type, Run);
        if (run == null)
        {
            Log.Error($"[LIVE] RIMAPI has no {Service}.{Run}, so no event names its request and every request times out. "
                + "Adapt RequestIdPatch to this RIMAPI version");
            return;
        }
        new Harmony("rwmt.live-tests.request-ids").Patch(run, prefix: new HarmonyMethod(typeof(Actions), nameof(Actions.StartRequest)),
            finalizer: new HarmonyMethod(typeof(Actions), nameof(Actions.EndRequest)));
    }
}
