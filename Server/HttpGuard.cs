using HarmonyLib;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using SPTarkov.Server.Core.Models.Common;

namespace GroveCoopFixes.Server;

// Raid-end uploads on slow connections (VPNs like Tailscale/ZeroTier, Wi-Fi, packet loss): the web server's default
// minimum upload speed (240 bytes/s after 5 s) cut the /client/match/local/end body on a slow moment - nothing of the raid
// was saved and the player extracted for nothing. Now, for THAT request only: abort only when less than 1 byte/s arrived
// for 2 minutes (a dead connection). If a raid end still fails, save rescue starts (the player's game sends its own copy).
// Every other request keeps the web server's normal limits.
public static class HttpGuard
{
    private const string RaidEnd = "/client/match/local/end";

    internal static Action<string, Exception> EndFailed;
    internal static Action<string> Warn;

    public static void Apply(Harmony harmony, Action<string> info, Action<string> error)
    {
        // typeof (not TypeByName): the server runs SPTarkov.Server.Core.Patched, a name lookup can find an unused copy.
        var handle = AccessTools.Method(typeof(SPTarkov.Server.Core.Servers.Http.SptHttpListener), "HandleAsync");
        if (handle == null)
        {
            error("[Grove Coop Fixes] SptHttpListener.HandleAsync not found - slow raid-end uploads are still cut after 5 s, save rescue is off.");
            return;
        }
        harmony.Patch(handle, prefix: new HarmonyMethod(typeof(HttpGuard), nameof(Prefix)), postfix: new HarmonyMethod(typeof(HttpGuard), nameof(Postfix)));
        info("[Grove Coop Fixes] Raid-end uploads: only cut after 2 minutes without data; a failed raid end starts save rescue.");
    }

    private static bool IsRaidEnd(HttpContext context) =>
        string.Equals(context?.Request?.Path.Value ?? "", RaidEnd, StringComparison.OrdinalIgnoreCase);

    public static void Prefix(HttpContext context)
    {
        try
        {
            if (!IsRaidEnd(context)) return;
            var feature = context.Features.Get<IHttpMinRequestBodyDataRateFeature>();
            if (feature != null) feature.MinDataRate = new MinDataRate(1, TimeSpan.FromSeconds(120));
        }
        catch (Exception ex)
        {
            Warn?.Invoke("[Grove Coop Fixes] upload speed limit not changed: " + ex.Message);
        }
    }

    public static void Postfix(MongoId sessionId, HttpContext context, ref Task __result)
    {
        try
        {
            if (!IsRaidEnd(context) || __result == null) return;
            __result = Watch(__result, sessionId.ToString());
        }
        catch
        {
            // leave the request as it is
        }
    }

    private static async Task Watch(Task inner, string session)
    {
        try
        {
            await inner;
        }
        catch (Exception ex)
        {
            try { EndFailed?.Invoke(session, ex); } catch { /* never hide the original error */ }
            throw;
        }
    }
}
