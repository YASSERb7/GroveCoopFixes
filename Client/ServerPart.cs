using System;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using SPT.Common.Http;
using UnityEngine;

namespace GroveCoopFixes
{
    // Is the server part (SPT_Runtime/user/mods/GroveCoopFixes) installed on the SPT server this game talks to?
    // The REJOIN / LEAVE screen, save rescue and CANCEL RAID need it. Without it they stay off (nothing breaks): the game
    // behaves like plain Fika for those three.
    // First SPT's own list of server mods is read (a quiet request), so a group without the server part gets one clear
    // warning line and no failed requests in the log.
    internal static class ServerPart
    {
        internal const string Route = "/grove-coop-fixes/";
        private static readonly string[] ServerGuids = { "com.grovecoopfixes.common", "com.grovecoopfixes.server" };   // 1.1.0+, 1.0.0

        private static volatile int _state;          // 0 = not known yet, 1 = installed, 2 = not installed (final for this session)
        private static volatile bool _checking;
        private static float _nextCheck;

        internal static bool Available => _state == 1;
        internal static bool Missing => _state == 2;
        internal static volatile bool LeavePenalty = true;
        internal static volatile bool CancelRaid = true;

        // Main thread only. Asks once; after a network problem (not a clear "not installed") it asks again after 30 s.
        internal static void Check()
        {
            if (_state != 0 || _checking) return;
            if (Time.unscaledTime < _nextCheck) return;
            _nextCheck = Time.unscaledTime + 30f;
            _checking = true;
            Task.Run(async () =>
            {
                try
                {
                    var listed = await IsListedAsync();
                    if (listed == false)
                    {
                        _state = 2;
                        Plugin.Log.LogWarning("The server part of Grove Coop Fixes is not installed on the server - the REJOIN screen, save rescue and CANCEL RAID stay off " +
                                              "(install it in the server's SPT_Runtime/user/mods folder). All other fixes work.");
                        return;
                    }
                    var answer = JObject.Parse(await WithTimeout(RequestHandler.PostJsonAsync(Route + "hello", "{}"), 8000));
                    if (answer.Value<string>("mod") != "grove-coop-fixes") throw new InvalidOperationException("unexpected answer");
                    LeavePenalty = answer.Value<bool?>("leavePenalty") ?? true;
                    CancelRaid = answer.Value<bool?>("cancelRaid") ?? true;
                    _state = 1;
                    Plugin.Log.LogInfo($"Server part found (version {answer.Value<string>("version")}): REJOIN screen, save rescue and CANCEL RAID can work. " +
                                       $"Leaving an unfinished raid costs gear: {(LeavePenalty ? "yes" : "no")}. Cancel raid: {(CancelRaid ? "on" : "off")}.");
                }
                catch (Exception ex)
                {
                    var message = ex.GetBaseException().Message ?? "";
                    if (message.IndexOf("NotFound", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _state = 2;
                        Plugin.Log.LogWarning("The server part of Grove Coop Fixes is not installed on the server - the REJOIN screen, save rescue and CANCEL RAID stay off. All other fixes work.");
                    }
                    else
                    {
                        Plugin.Log.LogWarning("Could not ask the server about the Grove Coop Fixes server part (" + message + ") - asking again later.");
                    }
                }
                finally
                {
                    _checking = false;
                }
            });
        }

        // SPT's own list of the server's mods: true = ours is there, false = it is not, null = the list could not be read.
        private static async Task<bool?> IsListedAsync()
        {
            try
            {
                var list = JObject.Parse(await WithTimeout(RequestHandler.PostJsonAsync("/launcher/v2/mods", "{}"), 8000));
                if (!(list["Response"] is JObject mods)) return null;
                foreach (var mod in mods.Properties())
                {
                    var id = mod.Value?.Value<string>("ModGuid");
                    foreach (var g in ServerGuids) if (string.Equals(id, g, StringComparison.OrdinalIgnoreCase)) return true;
                }
                return false;
            }
            catch
            {
                return null;   // older/newer SPT or a network problem: ask our own route instead
            }
        }

        private static async Task<string> WithTimeout(Task<string> request, int ms)
        {
            if (await Task.WhenAny(request, Task.Delay(ms)) != request) throw new TimeoutException($"no answer in {ms / 1000} s");
            return await request;
        }
    }
}
