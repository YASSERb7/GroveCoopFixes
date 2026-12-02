using System;
using System.Reflection;
using EFT.UI.DragAndDrop;
using HarmonyLib;

namespace GroveCoopFixes
{
    // Fix: an item icon (often money) stuck in the middle of the screen after moving / merging stacks.
    // A move can merge the stack into another one; the old stack's icon stays on screen for a moment. Dragging that icon:
    // ItemView.OnBeginDrag -> DraggedItemView.Create puts the drag icon on the drag layer, then Construct throws "Trying to
    // get parent of an item that doesn't have a parent" -> nobody removes that icon.
    //  1. No drag starts from an icon whose item is no longer anywhere (CurrentAddress null): such a drag would fail with
    //     that same error anyway - there is nothing to move.
    //  2. If building a drag icon still fails (any cause, any mod that starts a drag), the half-built icon is removed.
    // Players and a hosting player (not the headless).
    internal static class DragGuard
    {
        private static FieldInfo _iconSubscription;
        private static int _skipped, _cleaned;

        public static bool Apply(Harmony h)
        {
            var begin = AccessTools.Method(typeof(ItemView), nameof(ItemView.OnBeginDrag));
            var construct = AccessTools.Method(typeof(DraggedItemView), nameof(DraggedItemView.Construct));
            _iconSubscription = AccessTools.Field(typeof(DraggedItemView), "_iconSubscription");
            if (begin == null || construct == null)
            {
                Plugin.Log.LogWarning("Stuck icon guard: game drag code changed - fix off.");
                return false;
            }
            h.Patch(begin, prefix: new HarmonyMethod(typeof(DragGuard), nameof(BeginDragPrefix)),
                finalizer: new HarmonyMethod(typeof(DragGuard), nameof(BeginDragFinalizer)));
            h.Patch(construct, finalizer: new HarmonyMethod(typeof(DragGuard), nameof(ConstructFinalizer)));
            return true;
        }

        private static bool BeginDragPrefix(ItemView __instance)
        {
            try
            {
                var item = __instance.Item;
                if (item == null || item.CurrentAddress != null) return true;
                if (++_skipped <= 5) Plugin.Log.LogInfo($"Stuck icon guard: drag of {item.ShortName} skipped - that stack was already moved/merged.");
                return false;
            }
            catch
            {
                return true;
            }
        }

        // The drag icon could not be built: remove it (before, it stayed on screen until the game was restarted).
        private static Exception ConstructFinalizer(DraggedItemView __instance, Exception __exception)
        {
            if (__exception == null) return null;
            try
            {
                if (__instance != null)
                {
                    (_iconSubscription?.GetValue(__instance) as Action)?.Invoke();
                    UnityEngine.Object.Destroy(__instance.gameObject);
                    if (++_cleaned <= 5) Plugin.Log.LogWarning("Stuck icon guard: half-built drag icon removed (" + __exception.Message + ").");
                }
            }
            catch
            {
                // keep the game's own error
            }
            return __exception;
        }

        // The drag never started: the icon on the grid must not stay in its "being dragged" look.
        private static Exception BeginDragFinalizer(ItemView __instance, Exception __exception)
        {
            if (__exception == null) return null;
            try
            {
                if (__instance != null && __instance.DraggedItemView == null) __instance.IsBeingDragged.Value = false;
            }
            catch
            {
                // keep the game's own error
            }
            return __exception;
        }
    }
}
