using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using Fika.Core.Main.GameMode;
using Fika.Core.Main.Utils;
using HarmonyLib;
using JsonType;

namespace GroveCoopFixes
{
    // Fix: Rejoin Ghost-ID Cleanup on the raid host (WorldLootPacket / HostGameController.GetHostLootItems).
    // When a player rejoins mid-raid, HostGameController.GetHostLootItems rebuilds loot from GameWorld.LootList + containers.
    // If any loose item ID in LootList also exists in a living player's worn gear, or two containers share the same ID,
    // the rejoining client receives duplicate IDs.
    // Safety rules:
    //  - Only runs inside HostGameController.GetHostLootItems on the raid host (never at raid init before players spawn).
    //  - Checks IDs ONLY against ALIVE players' worn inventories (dead players' ObservedCorpse loot stays untouched).
    //  - Skips InventoryEquipment items so corpses/rigs are never stripped by accident.
    //  - Deduplicates duplicate container IDs and loose item IDs without mutating host memory objects in-place.
    internal static class LootIdFix
    {
        [ThreadStatic]
        private static int _inHostLootDepth;
        private static int _loggedCount;

        public static bool Apply(Harmony harmony)
        {
            var getHostLoot = AccessTools.Method(typeof(HostGameController), nameof(HostGameController.GetHostLootItems));
            var serialize = AccessTools.Method(typeof(ItemBinarySerializer), nameof(ItemBinarySerializer.SerializeLootData),
                new[] { typeof(IEnumerable<JsonLootItem>), typeof(ISearchController) });

            if (getHostLoot == null || serialize == null)
            {
                Plugin.Log.LogWarning("Rejoin ghost-ID cleanup: HostGameController.GetHostLootItems or SerializeLootData not found (game/Fika changed) - fix off.");
                return false;
            }

            harmony.Patch(getHostLoot,
                prefix: new HarmonyMethod(typeof(LootIdFix), nameof(HostLootPrefix)),
                finalizer: new HarmonyMethod(typeof(LootIdFix), nameof(HostLootFinalizer)));
            harmony.Patch(serialize, prefix: new HarmonyMethod(typeof(LootIdFix), nameof(SerializeLootPrefix)));
            return true;
        }

        private static void HostLootPrefix() => _inHostLootDepth++;

        private static Exception HostLootFinalizer(Exception __exception)
        {
            if (_inHostLootDepth > 0) _inHostLootDepth--;
            return __exception;
        }

        private static void SerializeLootPrefix(ref IEnumerable<JsonLootItem> lootData)
        {
            if (_inHostLootDepth <= 0 || lootData == null) return;
            if (!FikaBackendUtils.IsServer || !Singleton<GameWorld>.Instantiated) return;

            var world = Singleton<GameWorld>.Instance;
            if (world == null || world is HideoutGameWorld) return;

            try
            {
                var aliveOwnedIds = CollectAliveOwnedIds(world);
                var filtered = new List<JsonLootItem>();
                var seenContainerIds = new HashSet<string>(StringComparer.Ordinal);
                var seenLooseItemIds = new HashSet<string>(StringComparer.Ordinal);

                int dupContainers = 0, dupLoose = 0, ghostRoot = 0, ghostNested = 0;

                foreach (var entry in lootData)
                {
                    if (entry == null) continue;

                    if (!string.IsNullOrEmpty(entry.Id) && !seenContainerIds.Add(entry.Id))
                    {
                        dupContainers++;
                        continue;
                    }

                    if (!entry.IsContainer && entry.Item != null && !(entry.Item is InventoryEquipment))
                    {
                        var rootId = entry.Item.Id;
                        if (!string.IsNullOrEmpty(rootId) && !seenLooseItemIds.Add(rootId))
                        {
                            dupLoose++;
                            continue;
                        }
                        if (!string.IsNullOrEmpty(rootId) && aliveOwnedIds.Contains(rootId))
                        {
                            ghostRoot++;
                            continue;
                        }
                        if (HasOwnedChild(entry.Item, aliveOwnedIds))
                        {
                            ghostNested++;
                            continue;
                        }
                    }

                    filtered.Add(entry);
                }

                lootData = filtered;
                var removed = dupContainers + dupLoose + ghostRoot + ghostNested;
                if (removed > 0 || ++_loggedCount <= 3)
                {
                    Plugin.Log.LogInfo(
                        $"Rejoin ghost-ID cleanup: sent {filtered.Count} loot entries (removed {ghostRoot} ghost item(s), {ghostNested} nested ghost(s), " +
                        $"{dupContainers} duplicate container(s), {dupLoose} duplicate item(s); checked against {aliveOwnedIds.Count} alive player items).");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Rejoin ghost-ID cleanup skipped (Fika loot packet unchanged): " + ex.Message);
            }
        }

        private static HashSet<string> CollectAliveOwnedIds(GameWorld world)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var alive = world.AllAlivePlayersList;
            if (alive == null) return ids;

            for (var i = 0; i < alive.Count; i++)
            {
                var player = alive[i];
                if (player == null || player.HealthController == null || !player.HealthController.IsAlive) continue;
                var inv = player.Inventory;
                if (inv == null) continue;

                AddTreeIds(inv.Equipment, ids);
                var items = inv.GetPlayerItems(EPlayerItems.InRaidItems);
                if (items == null) continue;
                foreach (var item in items)
                {
                    if (item == null) continue;
                    if (!string.IsNullOrEmpty(item.Id)) ids.Add(item.Id);
                    AddTreeIds(item, ids);
                }
            }
            return ids;
        }

        private static void AddTreeIds(Item root, HashSet<string> ids)
        {
            if (root == null) return;
            foreach (var item in root.GetAllItems())
            {
                if (item != null && !string.IsNullOrEmpty(item.Id)) ids.Add(item.Id);
            }
        }

        private static bool HasOwnedChild(Item root, HashSet<string> aliveOwnedIds)
        {
            if (root == null || aliveOwnedIds.Count == 0) return false;
            foreach (var item in root.GetAllItems())
            {
                if (item == null || ReferenceEquals(item, root)) continue;
                if (!string.IsNullOrEmpty(item.Id) && aliveOwnedIds.Contains(item.Id)) return true;
            }
            return false;
        }
    }
}
