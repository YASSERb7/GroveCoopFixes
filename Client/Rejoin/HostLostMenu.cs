using System;
using System.Reflection;
using System.Threading.Tasks;
using EFT;
using EFT.Quests;
using Fika.Core.Main.Components;
using HarmonyLib;
using SPT.Reflection.Utils;

namespace GroveCoopFixes
{
    // BACK TO MENU from the "lost connection to the host" box: the player leaves the raid WITHOUT ending it on the server.
    //  - Fika is told the raid is already saved (_hasSaved), so it does not send a raid result (no death, no MIA).
    //  - The raid summary screens and the quest exit checks are skipped once; the game goes straight back to the menu.
    //  - In the menu the server part still holds this player's open raid -> the REJOIN / LEAVE screen (RaidLock) decides:
    //    REJOIN while the host still runs the raid, LEAVE (free when the host crashed).
    // When Fika's code is not the one this was made for, nothing is done and the player is told to use Alt+F4 as before.
    internal static class HostLostMenu
    {
        private static float _passUntil = -1f;
        private static bool Passing => _passUntil > 0f && UnityEngine.Time.unscaledTime <= _passUntil;
        internal static bool Available { get; private set; }

        internal static void Apply(Harmony harmony)
        {
            try
            {
                var result = AccessTools.Method(typeof(TarkovApplication), "ShowSessionResult");
                var quests = AccessTools.Method(typeof(ConditionalController<Quest>), "CheckExitConditionCounters");
                if (result == null || quests == null || result.ReturnType != typeof(Task))
                {
                    Plugin.Log.LogWarning("BACK TO MENU after a lost host: game code not found - the box offers CLOSE GAME instead.");
                    return;
                }
                // Fika's "I quit this raid" message would take the player off the raid's player list -> REJOIN impossible.
                var raidLeave = AccessTools.Method(typeof(Fika.Core.Networking.Http.FikaRequestHandler), "RaidLeave");
                if (raidLeave == null)
                {
                    Plugin.Log.LogWarning("BACK TO MENU after a lost host: Fika's RaidLeave not found (Fika changed) - the box offers CLOSE GAME instead.");
                    return;
                }
                harmony.Patch(result, prefix: new HarmonyMethod(typeof(HostLostMenu), nameof(ResultPrefix)));
                harmony.Patch(quests, prefix: new HarmonyMethod(typeof(HostLostMenu), nameof(QuestPrefix)));
                harmony.Patch(raidLeave, prefix: new HarmonyMethod(typeof(HostLostMenu), nameof(RaidLeavePrefix)));
                Available = true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("BACK TO MENU after a lost host not available: " + ex.Message);
            }
        }

        // true = the player is on the way to the menu (the box can close)
        internal static bool Leave()
        {
            try
            {
                if (!CoopHandler.TryGetCoopHandler(out var handler) || handler.LocalGameInstance == null || handler.MyPlayer == null)
                {
                    Plugin.Log.LogWarning("BACK TO MENU: no Fika raid found.");
                    return false;
                }
                var game = handler.LocalGameInstance;
                var saved = AccessTools.Field(game.GetType(), "_hasSaved");
                if (saved == null || saved.FieldType != typeof(bool))
                {
                    Plugin.Log.LogWarning("BACK TO MENU: Fika changed (_hasSaved not found) - not possible, Alt+F4 still works.");
                    return false;
                }
                RaidStats.Instance?.FreezeForRejoin();   // kills/XP/time so far come back after the rejoin
                saved.SetValue(game, true);   // Fika: "already saved" -> no raid result is sent
                _passUntil = UnityEngine.Time.unscaledTime + 60f;
                Plugin.Log.LogWarning($"BACK TO MENU / FORCE REJOIN - leaving the raid on {Comfort.Common.Singleton<GameWorld>.Instance?.LocationId} without ending it on the server.");
                game.Stop(handler.MyPlayer.ProfileId, ExitStatus.Left, null, 0f);
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("BACK TO MENU failed: " + ex);
                return false;
            }
        }

        private static bool ResultPrefix(TarkovApplication __instance, ref Task __result)
        {
            if (!Passing) return true;
            _passUntil = -1f;
            Plugin.Log.LogInfo("Lost host: raid summary skipped, back to the menu (the raid stays open on the server).");
            __result = ToMenu(__instance);
            return false;
        }

        private static bool RaidLeavePrefix()
        {
            if (!Passing) return true;
            Plugin.Log.LogInfo("Lost host: Fika's 'player left the raid' message NOT sent - the player stays in the raid and can REJOIN.");
            return false;
        }

        private static bool QuestPrefix()
        {
            if (!Passing) return true;
            Plugin.Log.LogInfo("Lost host: quest exit checks skipped (the raid did not end for this player).");
            return false;
        }

        private static async Task ToMenu(TarkovApplication app)
        {
            try
            {
                var session = app.Session;
                await session.GetProfiles();
                await DataPrepareOperation.SelectProfile(session);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Lost host: profiles not read again before the menu: " + ex.Message);
            }
            try
            {
                await app.ComebackToMainMenu();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("Lost host: the menu could not be shown: " + ex);
            }
        }
    }
}
