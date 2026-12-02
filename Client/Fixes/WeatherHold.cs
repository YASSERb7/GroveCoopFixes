using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using Comfort.Common;
using Fika.Core.Main.GameMode;
using Fika.Core.Networking;
using HarmonyLib;
using UnityEngine;

namespace GroveCoopFixes
{
    // Fix: stuck at "generating weather" forever.
    // Fika race on slow-loading maps: a player's weather request that reaches the raid host before the host has its
    // weather is silently dropped by Fika (WeatherRequest.HandleRequest only answers when the weather exists), so that
    // player waits forever. Here such a request is held and answered as soon as the host has its weather (at most 10 min,
    // then Fika's own handling runs as before).
    // Headless only: Fika's host builds the weather only when the map has a WeatherController; a headless on some (custom)
    // maps has none, so it never gets weather. After 20 s without weather the headless asks the server for the raid
    // weather itself (the same answer Fika would have used).
    // Runs on the raid host (a player's PC or the headless); on other PCs the patched method is never called.
    internal static class WeatherHold
    {
        [ThreadStatic] private static bool _replaying;
        private static bool _fetching;

        public static bool Apply(Harmony harmony)
        {
            var request = FindType(typeof(FikaServer).Assembly, "WeatherRequest", "HandleRequest");
            var handle = request == null ? null : AccessTools.DeclaredMethod(request, "HandleRequest");
            if (handle == null)
            {
                Plugin.Log.LogWarning("Weather hold: Fika's WeatherRequest.HandleRequest not found (Fika changed) - fix off.");
                return false;
            }
            harmony.Patch(handle, prefix: new HarmonyMethod(typeof(WeatherHold), nameof(WeatherRequestPrefix)));
            return true;
        }

        // Finds a (possibly nested) type by its short name that declares the given method.
        private static Type FindType(Assembly asm, string name, string method)
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }
            return types.FirstOrDefault(t => t.Name == name && AccessTools.DeclaredMethod(t, method) != null);
        }

        private static bool WeatherReady()
        {
            var game = Singleton<IFikaGame>.Instantiated ? Singleton<IFikaGame>.Instance : null;
            var controller = game?.GameController;
            return controller != null && controller.WeatherClasses != null && controller.WeatherClasses.Length > 0;
        }

        private static bool WeatherRequestPrefix(object __instance, object[] __args, MethodBase __originalMethod)
        {
            if (_replaying) return true;
            try
            {
                if (WeatherReady() || Plugin.Instance == null) return true;
                Plugin.Log.LogInfo("A player asked for the weather before it was ready on the raid host - holding the request until it is.");
                Plugin.Instance.StartCoroutine(AnswerWhenReady(__instance, (object[])__args.Clone(), __originalMethod));
                return false;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Weather hold failed, Fika's normal handling is used: " + ex.Message);
                return true;
            }
        }

        private static IEnumerator AnswerWhenReady(object request, object[] args, MethodBase original)
        {
            var waited = 0f;
            while (!WeatherReady() && waited < 600f)
            {
                yield return new WaitForSecondsRealtime(0.5f);
                waited += 0.5f;
                // headless only: after 20 s without weather, fetch it from the server (map without a WeatherController)
                if (Plugin.IsHeadless && !_fetching && !WeatherReady() && waited >= 20f && waited < 20.6f)
                    Plugin.Instance.StartCoroutine(FetchWeatherForHost());
            }
            _replaying = true;
            try
            {
                original.Invoke(request, args);
                Plugin.Log.LogInfo($"Weather sent to the waiting player after {waited:0.0} s.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Could not send the held weather: " + (ex.InnerException?.Message ?? ex.Message));
            }
            finally
            {
                _replaying = false;
            }
        }

        private static IEnumerator FetchWeatherForHost()
        {
            _fetching = true;
            object controller = null, session = null;
            System.Threading.Tasks.Task task = null;
            try
            {
                var game = Singleton<IFikaGame>.Instantiated ? Singleton<IFikaGame>.Instance : null;
                controller = game?.GameController;
                session = controller == null ? null : Traverse.Create(controller).Field("_backendSession").GetValue();
                task = session == null ? null : Traverse.Create(session).Method("WeatherRequest").GetValue() as System.Threading.Tasks.Task;
                Plugin.Log.LogInfo("No weather was made on the headless for this map - asking the server for the raid weather.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Could not request the weather: " + ex.Message);
                _fetching = false;
                yield break;
            }

            var t = 0f;
            while (task != null && !task.IsCompleted && t < 60f)
            {
                yield return new WaitForSecondsRealtime(0.25f);
                t += 0.25f;
            }
            try
            {
                if (task == null || !task.IsCompleted || task.IsFaulted) throw new Exception(task?.Exception?.GetBaseException().Message ?? "no answer from the server");
                var response = task.GetType().GetProperty("Result")?.GetValue(task);
                var weathers = Traverse.Create(response).Field("Weathers").GetValue();
                var c = Traverse.Create(controller);
                c.Property("Season").SetValue(Traverse.Create(session).Property("Season").GetValue());
                c.Property("SeasonsSettings").SetValue(Traverse.Create(session).Property("SeasonsSettings").GetValue());
                c.Property("WeatherClasses").SetValue(weathers);
                Plugin.Log.LogInfo("Raid weather received from the server and stored on the headless.");
                var wcType = AccessTools.TypeByName("EFT.Weather.WeatherController");
                var wc = wcType == null ? null : AccessTools.Field(wcType, "Instance")?.GetValue(null);
                if (wc != null && weathers != null)
                {
                    try
                    {
                        Traverse.Create(wc).Method("SetWeatherNodes", new[] { weathers.GetType() }).GetValue(weathers);
                    }
                    catch (Exception ex2)
                    {
                        Plugin.Log.LogWarning("Weather controller update skipped: " + ex2.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Could not store the weather: " + ex.Message);
            }
            finally
            {
                _fetching = false;
            }
        }
    }
}
