using System;
using System.Reflection;
using System.Threading.Tasks;
using BepInEx.Bootstrap;
using HarmonyLib;

namespace GroveCoopFixes
{
    // Optional: Raid Recovery (by vektys) saves raids hosted on a player's PC and can put them back. When it is installed,
    // it is used as the engine for REJOIN of such raids. The REJOIN / LEAVE decision and screen stay with RaidLock (one
    // screen, one rule for LEAVE), so Raid Recovery's own menu check, window and "discard" are not used; when it cannot
    // resume (or fails) the REJOIN / LEAVE screen comes back. Without Raid Recovery nothing here runs.
    internal static class RaidRecoveryBridge
    {
        internal static bool Installed => _controller != null;

        private static Type _controller;
        private static MethodInfo _getPending;
        private static PropertyInfo _instance;

        internal static void Apply(Harmony harmony)
        {
            if (!Chainloader.PluginInfos.TryGetValue("com.vektys.raidrecovery", out var info) || info?.Instance == null)
            {
                Plugin.Log.LogInfo("Raid Recovery is not installed: a raid hosted on a player's PC can't be resumed after that PC's game closed (rejoining someone else's raid works).");
                return;
            }

            var asm = info.Instance.GetType().Assembly;
            var controller = asm.GetType("RaidRecovery.Client.Recovery.RecoveryController");
            _getPending = asm.GetType("RaidRecovery.Client.Net.RecoveryApi") is Type api ? AccessTools.Method(api, "GetPendingAsync") : null;
            _instance = controller == null ? null : AccessTools.Property(controller, "Instance");
            var onMenu = controller == null ? null : AccessTools.Method(controller, "OnMenuShown");
            var offer = controller == null ? null : AccessTools.Method(controller, "Offer");
            var discard = controller == null ? null : AccessTools.Method(controller, "Discard");
            if (controller == null || _getPending == null || _instance == null || onMenu == null || offer == null || discard == null)
            {
                Plugin.Log.LogWarning("Raid Recovery is installed but not the version this mod knows: it is not used for REJOIN (it keeps working on its own).");
                return;
            }

            _controller = controller;
            harmony.Patch(onMenu, prefix: new HarmonyMethod(typeof(RaidRecoveryBridge), nameof(OnMenuShownPrefix)));
            harmony.Patch(offer, prefix: new HarmonyMethod(typeof(RaidRecoveryBridge), nameof(OfferPrefix)));
            harmony.Patch(discard, prefix: new HarmonyMethod(typeof(RaidRecoveryBridge), nameof(DiscardPrefix)));
            var fail = AccessTools.Method(controller, "Fail");
            if (fail != null) harmony.Patch(fail, postfix: new HarmonyMethod(typeof(RaidRecoveryBridge), nameof(FailPostfix)));
            Plugin.Log.LogInfo("Raid Recovery found: used to resume raids hosted on a player's PC (one REJOIN / LEAVE screen for both).");
        }

        // Its own check would offer a resume or its own LEAVE; the REJOIN / LEAVE screen decides instead.
        private static void OnMenuShownPrefix(object __instance)
        {
            if (!ServerPart.Available) return;   // without our server part, Raid Recovery works on its own as usual
            Traverse.Create(__instance).Field("_checkDue").SetValue(false);
        }

        // Called by Raid Recovery when it cannot resume (refused / launch failed): back to the REJOIN / LEAVE screen.
        private static bool OfferPrefix(object __instance)
        {
            if (!ServerPart.Available) return true;
            var step = Traverse.Create(__instance).Field("_step");
            step.SetValue(Enum.ToObject(step.GetValueType(), 0));
            RaidLock.Instance?.RecoveryRefused();
            return false;
        }

        private static bool DiscardPrefix()
        {
            if (!ServerPart.Available) return true;
            Plugin.Log.LogInfo("Raid Recovery tried to discard an unfinished raid by itself - left to the REJOIN / LEAVE screen.");
            RaidLock.Instance?.RecoveryRefused();
            return false;
        }

        private static void FailPostfix()
        {
            RaidLock.Instance?.RecoveryFailed();
        }

        // Raid Recovery's pending raid when it can be resumed, else null.
        internal static async Task<object> GetPendingAsync()
        {
            if (_controller == null) return null;
            try
            {
                var task = (Task)_getPending.Invoke(null, null);
                await task.ConfigureAwait(true);
                var pending = task.GetType().GetProperty("Result")?.GetValue(task);
                if (pending == null) return null;
                var t = Traverse.Create(pending);
                var ok = t.Property("Pending").GetValue<bool>() && t.Property("Restorable").GetValue<bool>();
                Plugin.Log.LogInfo($"Raid Recovery snapshot: pending {t.Property("Pending").GetValue<bool>()}, restorable {t.Property("Restorable").GetValue<bool>()}, map {t.Property("Map").GetValue<string>()}.");
                return ok ? pending : null;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Raid Recovery snapshot check failed: " + (ex.InnerException?.Message ?? ex.Message));
                return null;
            }
        }

        internal static bool Resume(object pending)
        {
            try
            {
                var controller = _instance.GetValue(null);
                if (controller == null) return false;
                var c = Traverse.Create(controller);
                c.Field("_offer").SetValue(pending);
                c.Method("Resume").GetValue();
                Plugin.Log.LogInfo("Raid Recovery is resuming the raid.");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("Raid Recovery resume failed: " + ex);
                return false;
            }
        }
    }
}
