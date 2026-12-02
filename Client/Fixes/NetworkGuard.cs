using System;
using System.Collections.Generic;
using System.Reflection;
using Fika.Core.Modding;
using Fika.Core.Modding.Events;
using Fika.Core.Networking;
using Fika.Core.Networking.LiteNetLib;
using HarmonyLib;

namespace GroveCoopFixes
{
    // Fix: network messages lost.
    // LiteNetLib (Fika's network layer) hands over all messages that arrived in a frame as one chain. When reading one of
    // them throws (e.g. "ParseException: Undefined packet in NetDataReader" = a message type this game never registered,
    // often from a mod that is not on every PC), PollEvents stops and THE REST OF THE CHAIN IS NEVER READ: other players'
    // looting, bodies, hand changes, the host's answers to your own actions. The transport already confirmed them, so they
    // never come again. Here only the unreadable message is skipped. Fika's network managers recycle messages
    // automatically (AutoRecycle), so nothing is kept back.
    // Runs on every PC (players, a hosting player, the headless).
    internal static class NetworkGuard
    {
        private static readonly Dictionary<string, int> Seen = new Dictionary<string, int>();

        public static bool Apply(Harmony harmony)
        {
            var args = new[] { typeof(NetPeer), typeof(NetPacketReader), typeof(byte), typeof(DeliveryMethod) };
            var targets = new List<MethodBase>();
            foreach (var type in new[] { typeof(FikaClient), typeof(FikaServer) })
            {
                var receive = AccessTools.Method(type, "OnNetworkReceive", args);
                if (receive == null)
                {
                    Plugin.Log.LogWarning($"Network guard: {type.Name}.OnNetworkReceive not found (Fika changed) - fix off.");
                    return false;
                }
                targets.Add(receive);
            }
            var finalizer = new HarmonyMethod(typeof(NetworkGuard), nameof(ReceiveFinalizer));
            foreach (var target in targets) harmony.Patch(target, finalizer: finalizer);
            FikaEventDispatcher.SubscribeEvent<FikaNetworkManagerCreatedEvent>(_ => Seen.Clear());
            return true;
        }

        // Runs when OnNetworkReceive ends; returning null swallows its exception so the next message is read.
        private static Exception ReceiveFinalizer(Exception __exception)
        {
            if (__exception == null) return null;
            var key = __exception.Message ?? __exception.GetType().Name;
            Seen.TryGetValue(key, out var n);
            Seen[key] = ++n;
            if (n == 1 || n % 50 == 0)
                Plugin.Log.LogWarning($"Network message could not be read ({__exception.GetType().Name}: {__exception.Message}) - skipped it, the other messages are kept ({n}x this raid).");
            return null;
        }
    }
}
