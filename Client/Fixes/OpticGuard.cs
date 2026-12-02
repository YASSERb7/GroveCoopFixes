using System;
using System.Reflection;
using EFT.CameraControl;
using HarmonyLib;

namespace GroveCoopFixes
{
    // Fix: "Local game matching failed. Current operation is not supported while updating value!" = the raid never starts,
    // the loading screen hangs until the player leaves.
    // OpticSight.OpticSightState is a STATIC bindable. Its UpdateState sets _isUpdatingValue = true, calls every handler and
    // only then sets it back - without try/finally. In the menu after a raid a scope was shown (weapon preview), the
    // handler hit the last raid's destroyed scope camera (NullReferenceException) -> the flag stayed true for the rest of
    // the game -> at the next raid start the scope code binds to it again -> matching failed.
    //  1. That handler can no longer throw out of UpdateState (error logged, the bindable finishes normally).
    //  2. At every raid start (OpticCameraManager.Init) a stuck flag is cleared - covers any other handler that threw.
    // Players and a hosting player (not the headless).
    internal static class OpticGuard
    {
        private static FieldInfo _updating;
        private static int _swallowed;

        public static bool Apply(Harmony h)
        {
            var handler = AccessTools.Method(typeof(OpticCameraManager), nameof(OpticCameraManager.OpticSightStatusHandler));
            var init = AccessTools.Method(typeof(OpticCameraManager), nameof(OpticCameraManager.Init));
            _updating = OpticSight.OpticSightState != null ? AccessTools.Field(OpticSight.OpticSightState.GetType(), "_isUpdatingValue") : null;
            if (handler == null || init == null || _updating == null || _updating.FieldType != typeof(bool))
            {
                Plugin.Log.LogWarning("Scope guard: game scope code changed - fix off.");
                return false;
            }
            h.Patch(handler, finalizer: new HarmonyMethod(typeof(OpticGuard), nameof(HandlerFinalizer)));
            h.Patch(init, prefix: new HarmonyMethod(typeof(OpticGuard), nameof(InitPrefix)));
            return true;
        }

        private static Exception HandlerFinalizer(Exception __exception)
        {
            if (__exception != null && ++_swallowed <= 5)
                Plugin.Log.LogWarning("Scope guard: scope camera error caught (" + __exception.GetType().Name + ": " + __exception.Message + ") - raids keep loading.");
            return null;
        }

        private static void InitPrefix()
        {
            try
            {
                var state = OpticSight.OpticSightState;
                if (state != null && (bool)_updating.GetValue(state))
                {
                    _updating.SetValue(state, false);
                    Plugin.Log.LogWarning("Scope guard: the scope state was stuck after an earlier error - cleared, the raid can load.");
                }
            }
            catch
            {
                // leave the game's own handling
            }
        }
    }
}
