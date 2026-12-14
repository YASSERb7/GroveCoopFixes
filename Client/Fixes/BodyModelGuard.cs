using System;
using EFT;
using EFT.AssetsManager;
using HarmonyLib;
using UnityEngine;

namespace GroveCoopFixes
{
    // Fix: a gun taken from a dead body still showed on the body (on its back / sling) until it was put back and
    // taken again. The item was gone; only the picture stayed.
    //
    // Why (game code, PlayerBody.SlotView): every change of a body slot starts an async model load
    // (CreateItemAsync). A newer load cancels the older one, but when the older one finishes it sets the shared
    // _cancellationTokenSource to null - that was the NEWER load's token. When the gun is then taken, the slot asks to
    // cancel the load and remove the model, finds no token, removes nothing, and the newer load finishes afterwards and
    // hangs the gun model on the now empty slot. Putting the gun back starts a fresh load that replaces it - the
    // player's work-around.
    //
    // Fix: a slot that wants no item at the moment a loaded model arrives (its _item is cleared whenever the slot
    // becomes empty, the item is in the hands, or the view was disposed) never gets that model: it goes back to the
    // pool, as a cancelled load does. Re-parenting the slot's existing model (backpack change) is untouched.
    // Visual only: no item, inventory or network code is touched.
    internal static class BodyModelGuard
    {
        private static int _blocked;
        private static float _nextLog;

        internal static bool Apply(Harmony harmony)
        {
            try
            {
                var m = AccessTools.Method(typeof(PlayerBody.SlotView), nameof(PlayerBody.SlotView.CreateAndParent), new[] { typeof(PlayerBody), typeof(GameObject) });
                if (m == null)
                {
                    Plugin.Log.LogWarning("Body model guard: game code not found - not active.");
                    return false;
                }
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(BodyModelGuard), nameof(Prefix)));
                Plugin.Log.LogInfo("Body model guard active (no leftover gun models on bodies).");
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Body model guard not available: " + ex.Message);
                return false;
            }
        }

        private static bool Prefix(PlayerBody.SlotView __instance, GameObject model)
        {
            try
            {
                if (__instance == null || model == null) return true;
                if (ReferenceEquals(model, __instance._model)) return true; // re-parent of the model it already has
                if (__instance._item != null) return true;                  // the slot still wants an item: normal
                AssetPoolObject.ReturnToPool(model);
                _blocked++;
                if (Time.realtimeSinceStartup >= _nextLog)
                {
                    _nextLog = Time.realtimeSinceStartup + 30f;
                    Plugin.Log.LogInfo($"Body model guard: late model for an empty {__instance.EquipmentSlot} slot not shown ({_blocked} so far).");
                }
                return false;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Body model guard step failed: " + ex.Message);
                return true;
            }
        }
    }
}
