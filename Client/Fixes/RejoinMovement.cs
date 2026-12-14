using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using Comfort.Common;
using EFT;
using Fika.Core.Main.Components;
using Fika.Core.Main.Players;
using Fika.Core.Main.Utils;
using Fika.Core.Networking;
using Fika.Core.Networking.Packets.Communication;
using Fika.Core.Networking.Snapshotting;
using HarmonyLib;
using UnityEngine;

namespace GroveCoopFixes
{
    // Fix: R-0653 movement freeze after rejoin (ported from HeadlessRejoinWindow 1.28.0 for player-hosts + headless).
    // Fika's OnClearSnapshotterPacketReceived calls observedPlayer.HealthBar.RemoveAllActiveEffects() BEFORE
    // Snapshotter.Clear(). If HealthBar is null (always on headless, or when name plates are off on a player PC),
    // it throws NullReferenceException and Snapshotter is never cleared, so packets with the restarted game's new
    // clock get rejected forever.
    // Safety rules:
    //  - Automatically skips patching if HeadlessRejoinWindow is already installed (prevents double-patching).
    //  - Patches both FikaServer and FikaClient handlers to handle null HealthBar cleanly.
    //  - Runs the 3.0 s stale-snapshot safety net on the host only after the raid has actually started (+20 s grace).
    internal static class RejoinMovement
    {
        private const double StaleSeconds = 3.0;
        private const int MaxLinesPerPlayer = 5;

        internal static bool Enabled;
        internal static bool HandledByHrw;

        private static readonly MethodInfo RemoveEffects = AccessTools.Method(typeof(FikaHealthBar), "RemoveAllActiveEffects");
        private static readonly Dictionary<int, double> ResetAt = new Dictionary<int, double>();
        private static readonly Dictionary<int, int> Lines = new Dictionary<int, int>();

        private static GameWorld _world;
        private static bool _raidStarted;
        private static float _startedAt;

        public static bool Apply(Harmony harmony)
        {
            if (Chainloader.PluginInfos.Keys.Any(k => k.EndsWith(".headlessrejoinwindow", StringComparison.OrdinalIgnoreCase)))
            {
                HandledByHrw = true;
                Enabled = false;
                Plugin.Log.LogInfo("Rejoin movement fix: HeadlessRejoinWindow is already active on this install - skipping duplicate patch.");
                return true;
            }

            var serverClear = AccessTools.Method(typeof(FikaServer), "OnClearSnapshotterPacketReceived");
            var clientClear = AccessTools.Method(typeof(FikaClient), "OnClearSnapshotterPacketReceived");
            var gameStarted = AccessTools.Method(typeof(GameWorld), nameof(GameWorld.OnGameStarted));

            if (serverClear == null && clientClear == null)
            {
                Plugin.Log.LogWarning("Rejoin movement fix: OnClearSnapshotterPacketReceived not found (Fika changed) - fix off.");
                return false;
            }

            if (serverClear != null) harmony.Patch(serverClear, prefix: new HarmonyMethod(typeof(RejoinMovement), nameof(ClearPrefix)));
            if (clientClear != null) harmony.Patch(clientClear, prefix: new HarmonyMethod(typeof(RejoinMovement), nameof(ClearPrefix)));
            if (gameStarted != null) harmony.Patch(gameStarted, postfix: new HarmonyMethod(typeof(RejoinMovement), nameof(OnGameStartedPostfix)));
            else _raidStarted = true;

            Enabled = true;
            return true;
        }

        private static void OnGameStartedPostfix()
        {
            _raidStarted = true;
            _startedAt = Time.realtimeSinceStartup;
        }

        private static bool ClearPrefix(object __instance, ClearSnapshotterPacket __0)
        {
            try
            {
                var coop = (__instance as IFikaNetworkManager)?.CoopHandler;
                if (coop?.Players == null) return true;
                if (!coop.Players.TryGetValue(__0.NetId, out var player) || !(player is ObservedPlayer observed)) return true;

                if (observed.HealthBar != null) RemoveEffects?.Invoke(observed.HealthBar, null);
                observed.Snapshotter?.Clear();
                ResetAt[__0.NetId] = NetworkTimeSync.NetworkTime;
                LogLine(__0.NetId, $"Rejoin movement reset: cleared snapshotter for {Nick(observed)} (netId={__0.NetId}).");
                return false;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Rejoin movement reset failed (Fika handler runs): " + ex.Message);
                return true;
            }
        }

        public static IEnumerator Run()
        {
            var wait = new WaitForSecondsRealtime(1f);
            var errors = 0;
            while (true)
            {
                yield return wait;
                try { Tick(); }
                catch (Exception ex)
                {
                    if (++errors <= 3) Plugin.Log.LogWarning("Rejoin movement watch failed: " + ex.Message);
                }
            }
        }

        private static void Tick()
        {
            if (!FikaBackendUtils.IsServer || !Singleton<IFikaNetworkManager>.Instantiated) return;

            var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            if (!ReferenceEquals(world, _world))
            {
                _world = world;
                ResetAt.Clear();
                Lines.Clear();
                if (world == null || world is HideoutGameWorld) _raidStarted = false;
            }
            if (world == null || world is HideoutGameWorld || !_raidStarted) return;
            if (Time.realtimeSinceStartup - _startedAt < 20f) return;

            var coop = Singleton<IFikaNetworkManager>.Instance?.CoopHandler;
            if (coop?.HumanPlayers == null) return;

            var now = NetworkTimeSync.NetworkTime;
            foreach (var p in coop.HumanPlayers)
            {
                if (!(p is ObservedPlayer o) || o.Snapshotter == null) continue;
                if (o.HealthController == null || !o.HealthController.IsAlive) continue;

                var s = o.Snapshotter;
                if (s.IsEmpty) continue;

                var newestLocal = s.GetSnapshot(s.NewestIndex).LocalTime;
                if (ResetAt.TryGetValue(o.NetId, out var at) && newestLocal > at)
                {
                    ResetAt.Remove(o.NetId);
                    LogLine(o.NetId, $"Rejoin movement back: receiving movement for {Nick(o)} after {newestLocal - at:0} s.");
                }

                var age = now - newestLocal;
                if (age < StaleSeconds) continue;

                s.Clear();
                ResetAt[o.NetId] = now;
                LogLine(o.NetId, $"Rejoin movement safety net: emptied stale snapshotter for {Nick(o)} (no packet accepted for {age:0} s).");
            }
        }

        private static void LogLine(int netId, string text)
        {
            Lines.TryGetValue(netId, out var n);
            if (n >= MaxLinesPerPlayer) return;
            Lines[netId] = n + 1;
            Plugin.Log.LogInfo(n + 1 == MaxLinesPerPlayer ? text + " (last movefix log this raid)" : text);
        }

        private static string Nick(ObservedPlayer o) => o.Profile?.Nickname ?? o.ProfileId;
    }
}
