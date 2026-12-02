using System;
using System.IO;
using System.Threading.Tasks;
using Fika.Core.Modding;
using Fika.Core.Modding.Events;
using Fika.Core.Networking;
using Fika.Core.Networking.LiteNetLib;
using HarmonyLib;
using SPT.Common.Http;

namespace GroveCoopFixes
{
    // Headless only.
    //  1. Crash keeps the raid open: a crashed/killed game usually reaches the headless as RemoteConnectionClose (Windows
    //     answers "port closed"), which Fika treats like a deliberate leave: when it was the last player, the raid ends at
    //     once and nobody can rejoin. If that last player is still alive in the raid (not extracted - Fika removes
    //     extracted players from HumanPlayers - and not dead), it is reported as a Timeout instead, so Fika's own rejoin
    //     wait (5 minutes in Fika 2.4.6) is used. Extract and death still end the raid right away.
    //  2. Headless crash report (part of the REJOIN screen): a marker file exists while a raid runs on this headless. Finding
    //     it at the next start means the headless closed in the middle of a raid; the server part is told, so the players of
    //     that raid can leave it without losing anything (their host crashed, not them).
    internal static class HeadlessCrash
    {
        private static readonly string RaidMarker = Path.Combine(BepInEx.Paths.BepInExRootPath, "grovecoopfixes-raid-running.txt");
        private static readonly string CrashMarker = Path.Combine(BepInEx.Paths.BepInExRootPath, "grovecoopfixes-raid-cut.txt");
        private static bool _markerOn;

        public static bool ApplyCrashWait(Harmony harmony)
        {
            var onDisconnected = AccessTools.Method(typeof(FikaServer), "OnPeerDisconnected", new[] { typeof(NetPeer), typeof(DisconnectInfo) });
            if (onDisconnected == null)
            {
                Plugin.Log.LogWarning("Crash wait: FikaServer.OnPeerDisconnected not found (Fika changed) - fix off.");
                return false;
            }
            harmony.Patch(onDisconnected, prefix: new HarmonyMethod(typeof(HeadlessCrash), nameof(OnPeerDisconnectedPrefix)));
            return true;
        }

        private static void OnPeerDisconnectedPrefix(FikaServer __instance, ref DisconnectInfo __1)
        {
            try
            {
                if (__1.Reason != DisconnectReason.RemoteConnectionClose) return;
                var netServer = Traverse.Create(__instance).Field("_netServer");
                if (netServer.Property("ConnectedPeersCount").GetValue<int>() != 0) return;
                var humans = __instance.CoopHandler?.HumanPlayers;
                if (humans == null) return;
                var alive = 0;
                foreach (var player in humans)
                {
                    if (player == null || player.IsYourPlayer) continue;
                    if (player.HealthController != null && player.HealthController.IsAlive) alive++;
                }
                if (alive > 0)
                {
                    __1.Reason = DisconnectReason.Timeout;
                    Plugin.Log.LogInfo("Last player left while still alive in the raid (crash?) - the raid stays open for Fika's rejoin wait.");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Crash check failed, Fika's normal behaviour is used: " + ex.Message);
            }
        }

        public static bool ApplyMarker()
        {
            if (File.Exists(RaidMarker))
            {
                File.Copy(RaidMarker, CrashMarker, true);
                File.Delete(RaidMarker);
            }
            if (File.Exists(CrashMarker))
            {
                var started = File.ReadAllText(CrashMarker).Trim();
                Plugin.Log.LogWarning($"The previous raid (started {started}) was cut when this headless closed - telling the server so its players lose nothing.");
                Task.Run(() => ReportCut(started));
            }
            FikaEventDispatcher.SubscribeEvent<AbstractGameCreatedEvent>(_ =>
            {
                try { File.WriteAllText(RaidMarker, DateTime.UtcNow.ToString("O")); }
                catch (Exception ex) { Plugin.Log.LogWarning("Raid marker not written: " + ex.Message); }
            });
            FikaEventDispatcher.SubscribeEvent<FikaGameEndedEvent>(_ => DeleteMarker());
            _markerOn = true;
            return true;
        }

        // The raid ended in a normal way (also a cancelled raid): not a crash.
        internal static void DeleteMarker()
        {
            if (!_markerOn) return;
            try { if (File.Exists(RaidMarker)) File.Delete(RaidMarker); }
            catch (Exception ex) { Plugin.Log.LogWarning("Raid marker not removed: " + ex.Message); }
        }

        private static async Task ReportCut(string started)
        {
            for (var attempt = 1; attempt <= 10; attempt++)
            {
                await Task.Delay(attempt == 1 ? 5000 : 15000);
                try
                {
                    var answer = await RequestHandler.PostJsonAsync(ServerPart.Route + "hostcrash", "{\"StartedAt\":\"" + started + "\"}");
                    Plugin.Log.LogInfo("Server told about the cut raid: " + answer);
                    File.Delete(CrashMarker);
                    return;
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Could not tell the server about the cut raid (try {attempt}/10): {ex.Message}");
                }
            }
        }
    }
}
