using System;
using DG.Tweening;
using HarmonyLib;

namespace GroveCoopFixes
{
    // Fix: loading screen frozen at 90% "finishing raid initialization" while the raid already runs behind it.
    // DOTween (the game's UI animation library) wrote a new animation past the end of its full active list
    // (IndexOutOfRangeException in TweenManager.AddActiveTween, e.g. from Fika's loot loading bar). That write had already
    // moved _maxActiveLookupId past the end, so every later DOTween update threw too and no UI animation (the loading
    // screen fade-out included) ever finished again.
    // Guard: before DOTween touches the list, make sure it is big enough; if not, grow it (and the capacity numbers DOTween
    // keeps, so its own later resizes never shrink it back). When the list has room - every normal case - nothing changes.
    // Players and a hosting player (not the headless).
    internal static class TweenGuard
    {
        private static int _grown;

        public static bool Apply(Harmony harmony)
        {
            var tm = AccessTools.TypeByName("DG.Tweening.Core.TweenManager");
            var add = tm == null ? null : AccessTools.Method(tm, "AddActiveTween");
            var reorganize = tm == null ? null : AccessTools.Method(tm, "ReorganizeActiveTweens");
            var setCaps = tm == null ? null : AccessTools.Method(tm, "SetCapacities");
            var fields = tm != null && AccessTools.Field(tm, "_activeTweens") != null && AccessTools.Field(tm, "totActiveTweens") != null &&
                         AccessTools.Field(tm, "_maxActiveLookupId") != null && AccessTools.Field(tm, "maxTweeners") != null &&
                         AccessTools.Field(tm, "maxSequences") != null && AccessTools.Field(tm, "maxActive") != null;
            if (add == null || reorganize == null || setCaps == null || !fields)
            {
                Plugin.Log.LogWarning("Loading screen guard: DOTween changed (game update?) - fix off.");
                return false;
            }
            var room = new HarmonyMethod(typeof(TweenGuard), nameof(RoomPrefix));
            harmony.Patch(add, prefix: room);
            harmony.Patch(reorganize, prefix: room);
            harmony.Patch(setCaps, prefix: new HarmonyMethod(typeof(TweenGuard), nameof(SetCapacitiesPrefix)));
            return true;
        }

        private static void RoomPrefix(ref Tween[] ____activeTweens, int ___totActiveTweens, int ____maxActiveLookupId,
            int ___maxTweeners, ref int ___maxSequences, ref int ___maxActive)
        {
            try
            {
                var need = Math.Max(___totActiveTweens + 1, ____maxActiveLookupId + 2);
                var have = ____activeTweens == null ? 0 : ____activeTweens.Length;
                if (have >= need) return;
                var size = Math.Max(need + 250, ___maxTweeners + ___maxSequences);
                Array.Resize(ref ____activeTweens, size);
                ___maxSequences = size - ___maxTweeners; // DOTween's own resizes use maxTweeners + maxSequences
                ___maxActive = size;
                if (_grown++ < 5)
                    Plugin.Log.LogWarning($"Loading screen guard: DOTween animation list was full ({have}, {___totActiveTweens} running) - grown to {size} instead of breaking the UI.");
            }
            catch
            {
                // never break DOTween
            }
        }

        // DOTween.SetTweensCapacity / Init may set a capacity lower than what is running now; never cut running ones off.
        private static void SetCapacitiesPrefix(ref int tweenersCapacity, ref int sequencesCapacity, int ___totActiveTweens, int ____maxActiveLookupId)
        {
            try
            {
                var need = Math.Max(___totActiveTweens + 1, ____maxActiveLookupId + 2);
                if (Math.Max(tweenersCapacity, sequencesCapacity) + sequencesCapacity < need)
                    sequencesCapacity = need - Math.Max(tweenersCapacity, sequencesCapacity);
            }
            catch
            {
                // never break DOTween
            }
        }
    }
}
