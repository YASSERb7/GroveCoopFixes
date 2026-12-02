using System;
using Comfort.Common;
using Diz.Jobs;
using EFT;
using HarmonyLib;
using UnityEngine;

namespace GroveCoopFixes
{
    // Fix: co-op raid loading takes minutes.
    // In a Fika raid the loot is fetched from the host and pooled AFTER the game's own loading step, while the loading
    // screen is already running. The game's job scheduler (Diz.Jobs.JobScheduler) only gives loading work time while a
    // frame is under its time budget, and the game turns its "force" loading mode off at the end of its own loading step -
    // so the co-op part crawled along on tiny slices (worst with a small budget, e.g. mods that tie it to a high refresh
    // rate). From the moment the raid world exists until the raid starts: the game's own force mode stays on and the budget
    // is at least 16.7 ms. Both are put back as they were when the raid starts (or the loading ends).
    // Players and a hosting player (not the headless).
    internal static class CoopLoading
    {
        private static readonly long MinFrameTicks = TimeSpan.FromMilliseconds(16.7).Ticks;
        private static bool _enabled;
        private static bool _raidStarted;
        private static object _world;
        private static JobScheduler _jobs;
        private static long _savedTicks = -1;
        private static bool _forced;
        private static float _loadStart;
        private static int _loadFrame0;
        private static float _nextFind;

        public static bool Apply(Harmony harmony)
        {
            var started = AccessTools.Method(typeof(GameWorld), "OnGameStarted");
            if (started == null)
            {
                Plugin.Log.LogWarning("Co-op loading: GameWorld.OnGameStarted not found (game changed) - fix off.");
                return false;
            }
            harmony.Patch(started, postfix: new HarmonyMethod(typeof(CoopLoading), nameof(RaidStartedPostfix)));
            _enabled = true;
            return true;
        }

        private static void RaidStartedPostfix() => _raidStarted = true;

        public static void Tick()
        {
            if (!_enabled) return;
            try
            {
                Step();
            }
            catch (Exception ex)
            {
                _enabled = false;
                try { End(null); } catch { }
                Plugin.Log.LogWarning("Co-op loading fix turned itself off: " + ex.Message);
            }
        }

        private static void Step()
        {
            var now = Time.realtimeSinceStartup;
            var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            if (world is HideoutGameWorld) world = null;
            if (!ReferenceEquals(world, _world))
            {
                End(_world != null && world == null ? "left before the raid started" : null);
                _world = world;
                _raidStarted = false;
                if (world != null)
                {
                    _loadStart = now;
                    _loadFrame0 = Time.frameCount;
                }
            }
            if (world == null) return;
            if (_raidStarted)
            {
                if (_forced || _savedTicks >= 0) End("raid started");
                return;
            }

            if (_jobs == null)
            {
                if (now < _nextFind) return;
                _nextFind = now + 1f;
                _jobs = Singleton<JobScheduler>.Instantiated ? Singleton<JobScheduler>.Instance : UnityEngine.Object.FindObjectOfType<JobScheduler>();
                if (_jobs == null) return;
            }
            if (_savedTicks < 0)
            {
                _savedTicks = _jobs.FrameTicks;
                if (_jobs.FrameTicks < MinFrameTicks) _jobs.FrameTicks = MinFrameTicks;
                Plugin.Log.LogInfo($"Raid loading: loading work gets every frame until the raid starts (budget {_savedTicks / 10000.0:0.0} -> {_jobs.FrameTicks / 10000.0:0.0} ms).");
            }
            if (!_jobs.IsForceModeEnabled)
            {
                _jobs.SetForceMode(true);
                _forced = true;
            }
        }

        private static void End(string why)
        {
            if (_jobs != null)
            {
                if (_forced && _jobs.IsForceModeEnabled) _jobs.SetForceMode(false);
                // only put the budget back if nobody changed it meanwhile
                if (_savedTicks >= 0 && _jobs.FrameTicks == Math.Max(_savedTicks, MinFrameTicks)) _jobs.FrameTicks = _savedTicks;
            }
            if (why != null && (_forced || _savedTicks >= 0))
            {
                var secs = Time.realtimeSinceStartup - _loadStart;
                var fps = secs > 0f ? (Time.frameCount - _loadFrame0) / secs : 0f;
                Plugin.Log.LogInfo($"Raid loading: {why} after {secs:0} s on the loading screen ({fps:0} fps there) - loading help off.");
            }
            _forced = false;
            _savedTicks = -1;
            _jobs = null;
        }
    }
}
