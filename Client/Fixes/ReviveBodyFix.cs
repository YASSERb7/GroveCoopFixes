using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.AssetsManager;
using Fika.Core.Main.Players;
using HarmonyLib;
using UnityEngine;

namespace GroveCoopFixes
{
    // Fix: a revived teammate turns invisible on YOUR screen, his name plate shows far under the map, his shots are silent,
    // and he "spawns" back when you walk up to him. Only matters when Fika's revive is switched on.
    //
    // Root cause (Fika 2.4.6 revive, on every PC except the downed player's own):
    //   - teammate goes down -> Fika ReviveInteractable.Init makes his body a ragdoll: EFT CorpseRagdoll sets every bone
    //     rigidbody isKinematic = false (gravity on) and puts it on the physics list.
    //   - teammate revived  -> ReviveInteractable.RemoveRagdoll turns the animators back on and takes the bones OFF the
    //     physics list, but never makes them kinematic again. His living skeleton keeps loose physics bodies, physics pulls
    //     them down, and on a frame where his body is not animated the skeleton stays kilometres under the map.
    // Fix: right after RemoveRagdoll, each bone rigidbody gets the state EFT gives every living player when his model is
    // made (isKinematic = true, the spawner's collision mode), after clearing the speed it built up. Safety net every 2 s:
    // ONLY for teammates who were downed earlier in this raid (so other mods that use body physics are never touched).
    // Downed players and dead bodies are never touched. Nothing is sent over the network.
    internal static class ReviveBodyFix
    {
        internal static bool Enabled;
        private static FieldInfo _observed;
        private static Type _reviveType;
        private static int _errors;
        private static readonly HashSet<string> WasDowned = new HashSet<string>();
        private static object _world;

        public static bool Apply(Harmony harmony)
        {
            _reviveType = AccessTools.TypeByName("Fika.Core.Main.Components.ReviveInteractable");
            var remove = _reviveType == null ? null : AccessTools.Method(_reviveType, "RemoveRagdoll");
            _observed = _reviveType == null ? null : AccessTools.Field(_reviveType, "_observedPlayer");
            if (remove == null || _observed == null)
            {
                Plugin.Log.LogWarning("Revived body fix: Fika's revive code was not found (Fika changed) - fix off.");
                return false;
            }
            harmony.Patch(remove, postfix: new HarmonyMethod(typeof(ReviveBodyFix), nameof(RemoveRagdollPostfix)));
            Enabled = true;
            return true;
        }

        // Fika's RemoveRagdoll has just put the animators and layers back: now the bones.
        private static void RemoveRagdollPostfix(object __instance)
        {
            try
            {
                if (!(_observed.GetValue(__instance) is Player p) || p == null) return;
                if (p.ProfileId != null) WasDowned.Add(p.ProfileId);
                var n = Settle(p, out var total, out var far);
                if (n > 0) Plugin.Log.LogInfo($"Revived body fix: {p.Profile?.Nickname} revived - {n}/{total} bones made solid again (furthest {far:0.0} m away).");
            }
            catch (Exception ex)
            {
                if (++_errors <= 3) Plugin.Log.LogWarning("Revived body fix (revive) failed: " + ex.Message);
            }
        }

        // Bone rigidbodies that are still loose -> speed cleared, then the living state EFT gives them.
        private static int Settle(Player p, out int total, out float far)
        {
            total = 0;
            far = 0f;
            var pool = p.GetComponent<PlayerPoolObject>();
            var spawners = pool == null ? null : pool.RigidbodySpawners;
            if (spawners == null) return 0;
            var at = p.Position;
            var changed = 0;
            for (var i = 0; i < spawners.Length; i++)
            {
                var s = spawners[i];
                if (s == null) continue;
                var rb = s.Rigidbody;
                if (rb == null) continue;
                total++;
                if (rb.isKinematic) continue;
                var d = Vector3.Distance(rb.transform.position, at);
                if (d > far) far = d;
                rb.velocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
                rb.collisionDetectionMode = s.collisionDetectionMode;
                rb.isKinematic = true;
                changed++;
            }
            return changed;
        }

        // Safety net: every 2 s in a raid, only for teammates who were downed in this raid.
        public static IEnumerator Run()
        {
            var wait = new WaitForSecondsRealtime(2f);
            while (true)
            {
                yield return wait;
                try { Check(); }
                catch (Exception ex) { if (++_errors <= 3) Plugin.Log.LogWarning("Revived body fix (check) failed: " + ex.Message); }
            }
        }

        private static void Check()
        {
            var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            if (!ReferenceEquals(world, _world))
            {
                _world = world;
                WasDowned.Clear();
            }
            var list = world == null ? null : world.AllAlivePlayersList;
            if (list == null) return;
            for (var i = 0; i < list.Count; i++)
            {
                // only other HUMAN players (Fika revive is for humans)
                if (!(list[i] is ObservedPlayer op) || op == null || op.IsYourPlayer || op.IsObservedAI) continue;
                var id = op.ProfileId;
                if (id == null) continue;
                if (op.Downed)
                {
                    WasDowned.Add(id);   // ragdoll on purpose: leave it alone
                    continue;
                }
                if (!WasDowned.Contains(id)) continue;
                if (!op.enabled || op.HealthController == null || !op.HealthController.IsAlive) continue;
                if (_reviveType != null && op.GetComponent(_reviveType) != null) continue;   // revive not finished on this PC
                var n = Settle(op, out var total, out var far);
                if (n > 0) Plugin.Log.LogInfo($"Revived body fix: {op.Profile?.Nickname} had {n}/{total} loose bones (furthest {far:0.0} m away) - made solid again.");
            }
        }
    }
}
