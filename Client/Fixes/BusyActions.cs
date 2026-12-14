using System;
using System.Collections.Generic;
using System.Linq;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using EFT.InventoryLogic.Operations;
using Fika.Core.Modding;
using Fika.Core.Modding.Events;
using HarmonyLib;
using UnityEngine;

namespace GroveCoopFixes
{
    // Fix: hands stuck / can't loot / freeze on pick-up.
    // Every inventory action puts a Begin event ("busy" marker) into ItemController.ActiveEvents of each item owner it
    // touches and removes it at its End. If the End never comes (action interrupted, a lost network message), the marker
    // stays forever and the game refuses every later action on that gear: "PlayerIsBusyError ... is currently being
    // modified" (own gear) or "ReachingBusyItemError" (a body/box another player touched = bodies that can't be looted).
    // A marker that is far older than the action can take is cleared: hands 10 s, a thrown grenade 2 s, moving items 30 s,
    // firing/malfunction 60 s, loading magazines / examining / healing 150 s.
    // Runs on every PC; every item owner (players, bodies, containers, loose loot).
    internal static class BusyActions
    {
        private struct Entry
        {
            public ItemController Owner;
            public float Since;
        }

        internal static bool Enabled;
        private static readonly Dictionary<ItemEventArgs, Entry> Live = new Dictionary<ItemEventArgs, Entry>();
        private static readonly List<ItemEventArgs> Scratch = new List<ItemEventArgs>();
        private static readonly HashSet<ItemEventArgs> Reported = new HashSet<ItemEventArgs>();
        private const float ReportAfter = 8f;
        private static float _nextCheck;
        private static int _cleared;

        public static bool Apply(Harmony harmony)
        {
            var add = AccessTools.Method(typeof(ItemController), nameof(ItemController.AddActiveEvent));
            var remove = AccessTools.Method(typeof(ItemController), nameof(ItemController.RemoveActiveEvent));
            if (add == null || remove == null)
            {
                Plugin.Log.LogWarning("Stuck actions: ItemController.Add/RemoveActiveEvent not found (game changed) - fix off.");
                return false;
            }
            harmony.Patch(add, postfix: new HarmonyMethod(typeof(BusyActions), nameof(Added)));
            harmony.Patch(remove, postfix: new HarmonyMethod(typeof(BusyActions), nameof(Removed)));
            // markers of the last raid mean nothing in the next one (and would keep its objects in memory)
            FikaEventDispatcher.SubscribeEvent<FikaNetworkManagerCreatedEvent>(_ => Reset());
            FikaEventDispatcher.SubscribeEvent<FikaGameEndedEvent>(_ => Reset());
            Enabled = true;
            return true;
        }

        private static void Reset()
        {
            if (_cleared > 0) Plugin.Log.LogInfo($"Stuck actions cleared in this raid: {_cleared}.");
            lock (Live) Live.Clear();
            Reported.Clear();
            _cleared = 0;
        }

        private static void Added(ItemController __instance, ItemEventArgs __0)
        {
            if (__0 == null) return;
            lock (Live) Live[__0] = new Entry { Owner = __instance, Since = Time.realtimeSinceStartup };
        }

        private static void Removed(ItemEventArgs __0)
        {
            if (__0 == null) return;
            lock (Live) Live.Remove(__0);
        }

        private static bool IsHands(ItemEventArgs e) =>
            e is SetInHandsEventArgs || e is RemoveFromHandsEventArgs || e is InOutHandsProcessEventArgs;

        // Things that really take long: loading/unloading a magazine, examining, healing (draining a med item).
        internal static bool IsLong(ItemEventArgs e) =>
            e is LoadMagazineEventArgs || e is UnloadMagazineEventArgs || e is ExamineItemEventArgs || e is DrainItemEventArgs;

        internal static bool HasFreshOrLongAction(ItemController controller, float withinSeconds)
        {
            var events = controller?.ActiveEvents;
            if (events == null || events.Count == 0) return false;
            var now = Time.realtimeSinceStartup;
            lock (Live)
            {
                for (var i = 0; i < events.Count; i++)
                {
                    var e = events[i];
                    if (e == null) continue;
                    if (IsLong(e) || e is FireOperationEventArgs || e is RepairMalfunctionEventArgs) return true;
                    if (Live.TryGetValue(e, out var entry) && now - entry.Since < withinSeconds) return true;
                }
            }
            return false;
        }

        internal static bool HasLongOrCombatAction(ItemController controller)
        {
            var events = controller?.ActiveEvents;
            if (events == null || events.Count == 0) return false;
            for (var i = 0; i < events.Count; i++)
            {
                var e = events[i];
                if (e != null && (IsLong(e) || e is FireOperationEventArgs || e is RepairMalfunctionEventArgs))
                    return true;
            }
            return false;
        }

        internal static HashSet<Item> SnapshotItems(EFT.InventoryLogic.Operations.AbstractOperation op)
        {
            var opItems = new HashSet<Item>();
            if (op == null) return opItems;
            try
            {
                if (op.Items != null)
                    foreach (var item in op.Items)
                        if (item != null) opItems.Add(item);
            }
            catch
            {
                // best effort before operation disposal
            }
            return opItems;
        }

        internal static int ClearForRejected(ItemController controller, EFT.InventoryLogic.Operations.AbstractOperation rejectedOp, HashSet<Item> preCapturedItems = null)
        {
            if (controller?.ActiveEvents == null || rejectedOp == null) return 0;
            var opItems = preCapturedItems ?? SnapshotItems(rejectedOp);
            var allowRejectedMag = rejectedOp is LoadMagOperation || rejectedOp is UnloadMagOperation;
            return ClearMatching(controller, e =>
                (allowRejectedMag && IsMatchingMagEvent(e, opItems)) ||
                (!IsLong(e) && (IsHands(e) || (e.Item != null && opItems.Contains(e.Item)))),
                0f, "host rejected operation");
        }

        private static bool IsMatchingMagEvent(ItemEventArgs e, HashSet<Item> opItems)
        {
            if (opItems == null || opItems.Count == 0) return false;
            if (e is LoadMagazineEventArgs lme)
                return (lme.Item != null && opItems.Contains(lme.Item)) || (lme.TargetItem != null && opItems.Contains(lme.TargetItem));
            if (e is UnloadMagazineEventArgs ume)
                return (ume.Item != null && opItems.Contains(ume.Item))
                    || (ume.TargetItem != null && opItems.Contains(ume.TargetItem))
                    || (ume.FromItem != null && opItems.Contains(ume.FromItem));
            return false;
        }

        internal static int ClearStuckNonLong(ItemController controller, float minAgeSeconds) =>
            ClearMatching(controller, e => !IsLong(e) && !(e is FireOperationEventArgs) && !(e is RepairMalfunctionEventArgs), minAgeSeconds, "auto unstuck");

        internal static int ClearDanglingHands(ItemController controller) =>
            ClearMatching(controller, IsHands, 0f, "host refused hands change");

        private static int ClearMatching(ItemController controller, Func<ItemEventArgs, bool> match, float minAgeSeconds, string why)
        {
            if (controller?.ActiveEvents == null) return 0;
            var now = Time.realtimeSinceStartup;
            var before = _cleared;
            var candidates = new List<ItemEventArgs>();
            var events = controller.ActiveEvents;
            lock (Live)
            {
                for (var i = 0; i < events.Count; i++)
                {
                    var e = events[i];
                    if (e == null || !match(e)) continue;
                    if (!Live.TryGetValue(e, out var entry))
                    {
                        entry = new Entry { Owner = controller, Since = now };
                        Live[e] = entry;
                    }
                    if (now - entry.Since >= minAgeSeconds) candidates.Add(e);
                }
            }
            foreach (var e in candidates) Clear(e, now, why);
            return _cleared - before;
        }

        private static float LimitFor(ItemEventArgs e)
        {
            if (IsThrownGrenade(e)) return 2f;
            if (IsHands(e)) return 10f;
            if (IsLong(e)) return 150f;
            if (e is FireOperationEventArgs || e is RepairMalfunctionEventArgs) return 60f;
            return 30f; // moving items
        }

        // After a grenade throw the hand swap may never report "done" on the host; the grenade has already left the
        // player's inventory by then = the marker is dead. A throw that was cancelled keeps the normal 10 s.
        private static bool IsThrownGrenade(ItemEventArgs e)
        {
            if (!(e is RemoveFromHandsEventArgs) || !(e.Item is ThrowWeap)) return false;
            try
            {
                if (e.Item.CurrentAddress == null) return true;
                Entry entry;
                lock (Live)
                {
                    if (!Live.TryGetValue(e, out entry)) return false;
                }
                return entry.Owner != null && e.Item.GetRootItem() != entry.Owner.RootItem;
            }
            catch
            {
                return false;
            }
        }

        public static void Tick()
        {
            if (!Enabled) return;
            var now = Time.realtimeSinceStartup;
            if (now < _nextCheck) return;
            _nextCheck = now + 1f;
            if (Live.Count == 0 || !Singleton<GameWorld>.Instantiated) return;
            Scratch.Clear();
            var longOpen = new List<KeyValuePair<ItemEventArgs, Entry>>();
            lock (Live)
            {
                foreach (var kv in Live)
                {
                    var age = now - kv.Value.Since;
                    if (age >= LimitFor(kv.Key)) Scratch.Add(kv.Key);
                    else if (age >= ReportAfter && !Reported.Contains(kv.Key)) longOpen.Add(kv);
                }
            }
            foreach (var e in Scratch.ToList()) Clear(e, now, "never finished");
            // what keeps a player's gear busy (useful in a bug report)
            foreach (var kv in longOpen)
            {
                Reported.Add(kv.Key);
                if (Reported.Count > 500) Reported.Clear();
                var player = FindPlayer(p => p.InventoryController == kv.Value.Owner);
                if (player == null || player.IsAI) continue;
                Plugin.Log.LogInfo($"Busy marker still open after {now - kv.Value.Since:0} s: {kv.Key.GetType().Name} on {Describe(kv.Key.Item)} - owner {player.Profile?.Nickname} (cleared at {LimitFor(kv.Key):0} s).");
            }
        }

        private static void Clear(ItemEventArgs e, float now, string why)
        {
            Entry entry;
            lock (Live)
            {
                if (!Live.TryGetValue(e, out entry)) return;
                Live.Remove(e);
            }
            var owner = entry.Owner;
            if (owner?.ActiveEvents == null || !owner.ActiveEvents.Contains(e)) return;
            try
            {
                owner.RemoveActiveEvent(e);
                _cleared++;
                Plugin.Log.LogWarning($"Stuck action cleared ({why}): {e.GetType().Name} on {Describe(e.Item)} - owner {Describe(owner)}, started by {WhoIs(e.OwnerId)}, busy for {now - entry.Since:0.0} s.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"Could not clear {e.GetType().Name}: {ex.Message}");
            }
        }

        // Raid host, a player rejoins: drop every marker of his own gear and every one he started on bodies/boxes, so the
        // rejoined game and the host's copy start from the same clean state. Works also when the fix above is off.
        public static int ClearFor(ItemController controller)
        {
            if (controller?.ActiveEvents == null) return 0;
            var now = Time.realtimeSinceStartup;
            var before = _cleared;
            var mine = new List<ItemEventArgs>(controller.ActiveEvents);
            lock (Live)
            {
                foreach (var e in mine)
                {
                    if (!Live.ContainsKey(e)) Live[e] = new Entry { Owner = controller, Since = now };
                }
                foreach (var kv in Live)
                {
                    if (kv.Key.OwnerId == controller.ID && !mine.Contains(kv.Key)) mine.Add(kv.Key);
                }
            }
            foreach (var e in mine) Clear(e, now, "player rejoined");
            return _cleared - before;
        }

        internal static string Describe(Item item) => item == null ? "?" : item.ToString();

        private static string Describe(ItemController owner)
        {
            try
            {
                var player = FindPlayer(p => p.InventoryController == owner);
                if (player != null) return (player.HealthController != null && player.HealthController.IsAlive ? "" : "body of ") + player.Profile?.Nickname;
                return owner.RootItem?.ToString() ?? owner.ID;
            }
            catch
            {
                return owner?.ID ?? "?";
            }
        }

        private static string WhoIs(string controllerId)
        {
            try
            {
                return FindPlayer(p => p.InventoryController?.ID == controllerId)?.Profile?.Nickname ?? controllerId;
            }
            catch
            {
                return controllerId;
            }
        }

        private static Player FindPlayer(Func<Player, bool> match)
        {
            var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
            return world?.AllPlayersEverExisted?.FirstOrDefault(p => p != null && match(p));
        }
    }
}
