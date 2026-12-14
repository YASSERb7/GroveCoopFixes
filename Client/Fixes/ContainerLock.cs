using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Comfort.Common;
using Diz.LanguageExtensions;
using EFT.InventoryLogic;
using EFT.InventoryLogic.Operations;
using Fika.Core.Modding;
using Fika.Core.Modding.Events;
using Fika.Core.Networking;
using Fika.Core.Networking.LiteNetLib;
using Fika.Core.Networking.LiteNetLib.Utils;
using HarmonyLib;
using UnityEngine;

namespace GroveCoopFixes
{
    // Container lock (1.3.0). Stops two players from doing a long action (loading / unloading a magazine) on the same
    // thing in a shared place (floor bag, body, container, loose item) at the same moment, and stops a bag from being
    // picked up while someone is working inside it.
    //
    // Why: the game only learns about another player's action AFTER it was replicated. Both players start their own
    // 0.8 s animation, the host refuses the second one, the second game has already applied it locally -> stuck hands,
    // a "ghost" backpack on the floor, markers that stay for 30 s (R-0653 / Reserve report 2026-12-06).
    //
    // How: before such an action starts, the player's game asks the host for the container ("Request"). The host
    // gives it to the first one ("Granted") and refuses the second one ("Denied") - the second action never starts, so
    // nothing is applied anywhere and nothing can stick. The host tells everyone else which containers are in use
    // ("Info"), so a pickup / move of a bag that is being worked on is refused on the spot, before it is applied.
    //
    // Safe by design: it never changes how the host orders or applies actions (the 1.0.0 host order caused desyncs);
    // every locked action still runs through the game's normal path. Everything FAILS OPEN: no answer within
    // AnswerWait seconds, no Hello answer from the host, an error anywhere -> the action simply runs as it did before.
    // Locks expire by themselves (Ttl) so a lost message can never lock a container for good.
    public struct ContainerLockPacket : INetSerializable
    {
        public byte Kind;      // see ContainerLock.K*
        public int NetId;      // holder / sender
        public int Seq;        // request number (answers carry it back)
        public string RootId;  // id of the shared root item (bag, body, container, loose item)

        public void Serialize(NetDataWriter writer)
        {
            writer.Put(Kind);
            writer.Put(NetId);
            writer.Put(Seq);
            writer.Put(RootId ?? string.Empty);
        }

        public void Deserialize(NetDataReader reader)
        {
            Kind = reader.GetByte();
            NetId = reader.GetInt();
            Seq = reader.GetInt();
            RootId = reader.GetString();
        }
    }

    internal static class ContainerLock
    {
        internal const byte KHello = 0, KRequest = 1, KGranted = 2, KDenied = 3, KRelease = 4, KInfo = 5, KInfoEnd = 6, KHelloAck = 7;
        private const float OwnTtl = 45f;       // my own mark of 'I work here' also dies by itself (a task that never ends must not block a bag for good)
        private const float Ttl = 30f;          // a lock that was never released dies after this
        private const float AnswerWait = 1.0f;  // no answer from the host in this time -> run the action unlocked
        private const float HelloWait = 4f;     // no HelloAck in this time -> host has no lock support -> feature off

        private sealed class Hold { public int NetId; public int Count; public float Until; }
        private sealed class Mine { public float Until; public int Count; public readonly List<Item> Items = new List<Item>(); }
        private sealed class Waiting { public string RootId; public string Key; public float Deadline; public Action Granted; public Action Denied; public Action TimedOut; }

        // ---- host side
        private static IFikaNetworkManager _server;
        private static readonly Dictionary<string, Hold> Holds = new Dictionary<string, Hold>();
        private static readonly HashSet<int> Supporters = new HashSet<int>(); // peers (by NetPeer id) that said Hello

        // ---- player side
        private static IFikaNetworkManager _client;
        private static bool _hostSupports;
        private static float _helloSentAt;
        private static int _helloTries;
        private static int _seq;
        private static readonly Dictionary<string, Hold> Foreign = new Dictionary<string, Hold>();
        private static readonly Dictionary<string, Mine> Own = new Dictionary<string, Mine>();
        private static readonly Dictionary<int, Waiting> Pending = new Dictionary<int, Waiting>();
        private static readonly ConcurrentQueue<Action> MainThread = new ConcurrentQueue<Action>();
        private static bool _reentry;
        private static float _lastToast;

        // numbers for the test driver / log summary
        internal static int Granted, Denied, Blocked, Unlocked;
        private const bool Trace = true; // one line per guarded magazine action: cheap, and it makes problems visible

        internal static bool Enabled => Settings.LockShared != null && Settings.LockShared.Value;

        public static bool Apply(Harmony harmony)
        {
            var inv = typeof(EFT.Player).GetNestedType("PlayerInventoryController", AccessTools.all);
            var baseInv = AccessTools.TypeByName("Fika.Core.Main.BaseClasses.BaseInventoryController");
            var tryRun = AccessTools.Method(inv, "TryRunNetworkTransaction", new[] { typeof(OperationResult), typeof(Callback) });
            var throwItem = AccessTools.Method(inv, "ThrowItem", new[] { typeof(Item), typeof(bool), typeof(Callback) });
            var unload = AccessTools.Method(baseInv, "UnloadMagazine", new[] { typeof(Magazine), typeof(bool) });
            var load = AccessTools.Method(baseInv, "LoadMagazine", new[] { typeof(Ammo), typeof(Magazine), typeof(int), typeof(bool) });
            if (tryRun == null || unload == null || load == null)
            {
                Plugin.Log.LogWarning("Container lock: inventory methods not found (game or Fika changed) - off.");
                return false;
            }
            harmony.Patch(tryRun, prefix: new HarmonyMethod(typeof(ContainerLock), nameof(PrefixTryRun)));
            harmony.Patch(unload, prefix: new HarmonyMethod(typeof(ContainerLock), nameof(PrefixUnload)));
            harmony.Patch(load, prefix: new HarmonyMethod(typeof(ContainerLock), nameof(PrefixLoad)));
            if (throwItem != null) harmony.Patch(throwItem, prefix: new HarmonyMethod(typeof(ContainerLock), nameof(PrefixThrow)));
            else Plugin.Log.LogWarning("Container lock: ThrowItem not found - dropping a bag that is being worked on is not guarded.");
            FikaEventDispatcher.SubscribeEvent<FikaNetworkManagerCreatedEvent>(OnNetworkCreated);
            FikaEventDispatcher.SubscribeEvent<FikaGameEndedEvent>(_ => Reset());
            Plugin.Log.LogInfo("Container lock active: two players can no longer load/unload the same thing in a shared bag, body or container, and a bag cannot be picked up while someone works inside it.");
            return true;
        }

        private static void Reset()
        {
            Holds.Clear();
            Foreign.Clear();
            Own.Clear();
            Pending.Clear();
            Granted = Denied = Blocked = Unlocked = 0;
        }

        // ---------------------------------------------------------------- network setup

        private static void OnNetworkCreated(FikaNetworkManagerCreatedEvent e)
        {
            try
            {
                Reset();
                var manager = e.Manager;
                if (manager is FikaServer)
                {
                    _server = manager;
                    Supporters.Clear();
                    manager.RegisterPacket<ContainerLockPacket, NetPeer>(OnServerPacket);
                }
                else if (manager is FikaClient)
                {
                    _client = manager;
                    _hostSupports = false;
                    _helloSentAt = 0f;
                    _helloTries = 0;
                    manager.RegisterPacket<ContainerLockPacket>(OnClientPacket);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Container lock could not register its messages - off: " + ex.Message);
            }
        }

        private static void SendToHost(byte kind, int seq, string rootId)
        {
            var client = _client;
            if (client == null) return;
            var p = new ContainerLockPacket { Kind = kind, NetId = client.NetId, Seq = seq, RootId = rootId };
            client.SendData(ref p, DeliveryMethod.ReliableOrdered);
        }

        // ---------------------------------------------------------------- host side

        private static void OnServerPacket(ContainerLockPacket p, NetPeer peer)
        {
            try
            {
                var server = _server;
                if (server == null || peer == null) return;
                var now = Time.realtimeSinceStartup;
                switch (p.Kind)
                {
                    case KHello:
                        Supporters.Add(peer.Id);
                        Reply(server, peer, KHelloAck, 0, 0, null);
                        break;
                    case KRequest:
                    {
                        Supporters.Add(peer.Id);
                        Prune(now);
                        // the key lists the shared root AND every item above the thing being worked on (bag, rig, mag...),
                        // so two players are matched even if their copies of the bag disagree about which item is the root
                        var ids = Ids(p.RootId);
                        Hold other = null;
                        foreach (var id in ids)
                            if (Holds.TryGetValue(id, out var h0) && h0.NetId != p.NetId) { other = h0; break; }
                        if (other == null)
                        {
                            foreach (var id in ids)
                            {
                                if (!Holds.TryGetValue(id, out var hold)) Holds[id] = hold = new Hold { NetId = p.NetId };
                                hold.Count++;
                                hold.Until = now + Ttl;
                            }
                            Reply(server, peer, KGranted, p.NetId, p.Seq, p.RootId);
                            Broadcast(server, peer, KInfo, p.NetId, p.RootId);
                        }
                        else
                        {
                            Plugin.Log.LogInfo($"Container lock: player {p.NetId} was refused {Short(ids[0])} - player {other.NetId} is working in it.");
                            Reply(server, peer, KDenied, p.NetId, p.Seq, p.RootId);
                        }
                        break;
                    }
                    case KRelease:
                    {
                        var ended = false;
                        foreach (var id in Ids(p.RootId))
                            if (Holds.TryGetValue(id, out var h) && h.NetId == p.NetId && --h.Count <= 0) { Holds.Remove(id); ended = true; }
                        if (ended) Broadcast(server, peer, KInfoEnd, p.NetId, p.RootId);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Container lock (host) could not handle a message: " + ex.Message);
            }
        }

        private static void Prune(float now)
        {
            List<string> dead = null;
            foreach (var kv in Holds)
                if (kv.Value.Until < now) (dead ?? (dead = new List<string>())).Add(kv.Key);
            if (dead == null) return;
            foreach (var k in dead) Holds.Remove(k);
        }

        private static void Reply(IFikaNetworkManager server, NetPeer peer, byte kind, int netId, int seq, string rootId)
        {
            var p = new ContainerLockPacket { Kind = kind, NetId = netId, Seq = seq, RootId = rootId };
            server.SendDataToPeer(ref p, DeliveryMethod.ReliableOrdered, peer);
        }

        // only peers that said Hello get these - a game without this feature never receives an unknown message
        private static void Broadcast(IFikaNetworkManager server, NetPeer except, byte kind, int holder, string rootId)
        {
            foreach (var id in Supporters.ToList())
            {
                if (id == except.Id) continue;
                var peer = server.GetPeerById(id);
                if (peer == null) { Supporters.Remove(id); continue; }
                var p = new ContainerLockPacket { Kind = kind, NetId = holder, Seq = 0, RootId = rootId };
                server.SendDataToPeer(ref p, DeliveryMethod.ReliableOrdered, peer);
            }
        }

        // ---------------------------------------------------------------- player side: messages

        private static void OnClientPacket(ContainerLockPacket p)
        {
            try
            {
                var now = Time.realtimeSinceStartup;
                switch (p.Kind)
                {
                    case KHelloAck:
                        _hostSupports = true;
                        Plugin.Log.LogInfo("Container lock: the host answered - the lock is on for this raid.");
                        break;
                    case KInfo:
                        foreach (var id in Ids(p.RootId)) Foreign[id] = new Hold { NetId = p.NetId, Count = 1, Until = now + Ttl };
                        break;
                    case KInfoEnd:
                        foreach (var id in Ids(p.RootId))
                            if (Foreign.TryGetValue(id, out var f) && f.NetId == p.NetId) Foreign.Remove(id);
                        break;
                    case KGranted:
                        if (Pending.TryGetValue(p.Seq, out var g)) { Pending.Remove(p.Seq); Granted++; Plugin.Log.LogInfo($"Container lock: the host gave me {Short(g.RootId)} - starting."); g.Granted(); }
                        break;
                    case KDenied:
                        if (Pending.TryGetValue(p.Seq, out var d)) { Pending.Remove(p.Seq); Denied++; Plugin.Log.LogInfo($"Container lock: the host refused {Short(d.RootId)} - another player is working there. Nothing was started."); d.Denied(); }
                        break;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Container lock could not handle a message: " + ex.Message);
            }
        }

        // called every frame from the plugin
        public static void Tick()
        {
            while (MainThread.TryDequeue(out var a))
            {
                try { a(); } catch (Exception ex) { Plugin.Log.LogWarning("Container lock: " + ex.Message); }
            }
            var now = Time.realtimeSinceStartup;
            // the connection may not be up yet when the manager is created: say Hello every 2 s (6 times) until the host answers
            if (_client != null && !_hostSupports && _helloTries < 6 && now - _helloSentAt > 2f)
            {
                _helloSentAt = now;
                _helloTries++;
                try { SendToHost(KHello, 0, null); } catch { }
                if (_helloTries == 6) Plugin.Log.LogInfo("Container lock: the host did not answer Hello - it has no lock support, the feature stays off in this raid.");
            }
            if (Pending.Count == 0) return;
            List<int> late = null;
            foreach (var kv in Pending)
                if (kv.Value.Deadline < now) (late ?? (late = new List<int>())).Add(kv.Key);
            if (late == null) return;
            foreach (var seq in late)
            {
                var w = Pending[seq];
                Pending.Remove(seq);
                Unlocked++;
                Plugin.Log.LogWarning("Container lock: the host did not answer in time - the action runs without a lock (as before).");
                w.TimedOut();
                try { SendToHost(KRelease, 0, w.Key); } catch { } // a late 'Granted' must not leave a lock behind
            }
        }

        // ---------------------------------------------------------------- player side: the hook

        // ---- the four entry points. All of them fail open: any problem -> the original method runs untouched.

        // Moves / swaps / transfers (pickup of a bag, dragging loot): only CHECKED, never delayed.
        private static bool PrefixTryRun(ItemController __instance, OperationResult operationResult, Callback callback, ref Task<IResult> __result)
        {
            try
            {
                if (!Active(__instance) || operationResult.Failed) return true;
                var op = operationResult.Value as EFT.InventoryLogic.Operations.AbstractOperation;
                if (op == null) return true;
                var refusal = Check(__instance, BusyActions.SnapshotItems(op), moving: op is MoveOperation || op is SwapOperation || op is TransferOperation);
                if (refusal == null) return true;
                __result = Refuse(callback, refusal);
                return false;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Container lock check failed open: " + ex.Message);
                return true;
            }
        }

        // Dropping a bag that is being worked on.
        private static bool PrefixThrow(ItemController __instance, Item item, Callback callback)
        {
            try
            {
                if (!Active(__instance) || item == null) return true;
                var refusal = Check(__instance, new HashSet<Item> { item }, moving: true);
                if (refusal == null) return true;
                Blocked++;
                Toast(refusal);
                try { callback?.Invoke(new FailedResult(refusal)); } catch { }
                return false;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Container lock check failed open: " + ex.Message);
                return true;
            }
        }

        // Long actions: ask the host first.
        private static bool PrefixUnload(ItemController __instance, Magazine magazine, bool equipmentBlocked, ref Task<IResult> __result)
        {
            if (_reentry) { _reentry = false; return true; }
            var controller = __instance;
            if (Trace) Plugin.Log.LogInfo($"Container lock: unload seen (active={Active(controller)}, hostSupport={_hostSupports}, type={controller.GetType().Name}).");
            return Gate(controller, new HashSet<Item> { magazine }, ref __result, () => ((InventoryController)controller).UnloadMagazine(magazine, equipmentBlocked));
        }

        private static bool PrefixLoad(ItemController __instance, Ammo sourceAmmo, Magazine magazine, int loadCount, bool ignoreRestrictions, ref Task<IResult> __result)
        {
            if (_reentry) { _reentry = false; return true; }
            var controller = __instance;
            return Gate(controller, new HashSet<Item> { sourceAmmo, magazine }, ref __result, () => ((InventoryController)controller).LoadMagazine(sourceAmmo, magazine, loadCount, ignoreRestrictions));
        }

        private static bool Active(ItemController controller)
        {
            if (!Enabled || _client == null || !_hostSupports) return false;
            var name = controller.GetType().Name;
            return name == "ClientInventoryController" || name == "HostInventoryController"; // a human player's own controller
        }

        // null = allowed; otherwise the text to show
        private static string Check(ItemController controller, HashSet<Item> items, bool moving)
        {
            if (items.Count == 0) return null;
            var shared = SharedRoots(controller, items);
            if (shared.Count == 0) return null; // only my own inventory: nobody else can touch it
            var now = Time.realtimeSinceStartup;
            if (Foreign.Count > 0)
            // someone else is working in this place: match by the roots, every parent above the items AND everything inside them
            // (picking up a bag that holds the magazine another player is unloading)
            foreach (var id in TouchedIds(shared, items))
            {
                if (Foreign.TryGetValue(id, out var f) && f.Until > now && f.NetId != _client.NetId)
                {
                    Blocked++;
                    Plugin.Log.LogInfo($"Container lock: refused an action on {Short(id)} - player {f.NetId} is working there.");
                    return "Another player is using this right now. Try again in a moment.";
                }
            }
            foreach (var root in shared)
            {
                // I am working in this place: do not move / drop the thing that holds my work
                Mine mine = null;
                if (moving) Own.TryGetValue(root, out mine);
                if (mine == null) continue;
                if (mine.Until < now) { Own.Remove(root); continue; } // stale: the task never reported back
                foreach (var locked in mine.Items)
                {
                    if (locked != null && locked.GetAllParentItemsAndSelf().Any(i => items.Contains(i)))
                    {
                        Blocked++;
                        Plugin.Log.LogInfo($"Container lock: refused moving/dropping {Short(root)} - you are still unloading/loading in it.");
                        return "Finish unloading / loading first - the bag is in use.";
                    }
                }
            }
            return null;
        }

        private static bool Gate(ItemController controller, HashSet<Item> items, ref Task<IResult> result, Func<Task<IResult>> rerun)
        {
            try
            {
                items.RemoveWhere(i => i == null);
                if (!Active(controller) || items.Count == 0) return true;
                var shared = SharedRoots(controller, items);
                if (shared.Count == 0) return true; // my own bag / rig: nobody else can touch it
                var refusal = Check(controller, items, moving: false);
                if (refusal != null) { result = Refuse(null, refusal); return false; }

                var rootId = shared[0];
                var lockedItems = items.Where(i => rootId == RootId(i)).ToList();
                var key = KeyFor(rootId, items);
                var tcs = new TaskCompletionSource<IResult>();
                result = tcs.Task;
                if (Own.ContainsKey(rootId)) // I already work in this place: no new question needed
                {
                    Run(rerun, tcs, rootId, key, lockedItems, noLock: false, alreadyHeld: true);
                    return false;
                }
                var seq = ++_seq;
                Pending[seq] = new Waiting
                {
                    RootId = rootId,
                    Key = key,
                    Deadline = Time.realtimeSinceStartup + AnswerWait,
                    Granted = () => Run(rerun, tcs, rootId, key, lockedItems, noLock: false, alreadyHeld: false),
                    Denied = () =>
                    {
                        var text = "Another player is already doing this. Wait a moment.";
                        Toast(text);
                        tcs.TrySetResult(new FailedResult(text));
                    },
                    TimedOut = () => Run(rerun, tcs, rootId, key, lockedItems, noLock: true, alreadyHeld: false),
                };
                Plugin.Log.LogInfo($"Container lock: asking the host for {Short(rootId)} before a magazine action.");
                SendToHost(KRequest, seq, key);
                return false;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Container lock failed open (the action runs as before): " + ex.Message);
                return true;
            }
        }

        // run the real action, release the lock when it is over
        private static void Run(Func<Task<IResult>> rerun, TaskCompletionSource<IResult> tcs, string rootId, string key, List<Item> lockedItems, bool noLock, bool alreadyHeld)
        {
            if (!noLock)
            {
                if (!Own.TryGetValue(rootId, out var mine)) Own[rootId] = mine = new Mine();
                mine.Count++;
                mine.Until = Time.realtimeSinceStartup + OwnTtl;
                mine.Items.AddRange(lockedItems);
                if (alreadyHeld) SendToHost(KRequest, ++_seq, key); // keeps the host's count in step (its answer is ignored)
            }
            Task<IResult> inner;
            try
            {
                _reentry = true;
                inner = rerun();
                _reentry = false; // the patched method consumes it synchronously; never leave it set
            }
            catch (Exception ex)
            {
                _reentry = false;
                if (!noLock) Free(rootId, key, lockedItems);
                tcs.TrySetException(ex);
                return;
            }
            inner.ContinueWith(t =>
            {
                MainThread.Enqueue(() => { if (!noLock) Free(rootId, key, lockedItems); });
                if (t.IsFaulted) tcs.TrySetException(t.Exception.InnerExceptions);
                else if (t.IsCanceled) tcs.TrySetCanceled();
                else tcs.TrySetResult(t.Result);
            });
        }

        private static void Free(string rootId, string key, List<Item> lockedItems)
        {
            if (Own.TryGetValue(rootId, out var mine))
            {
                foreach (var i in lockedItems) mine.Items.Remove(i);
                if (--mine.Count <= 0) Own.Remove(rootId);
            }
            SendToHost(KRelease, 0, key);
        }

        private static Task<IResult> Refuse(Callback callback, string text)
        {
            Blocked += 0;
            var failed = new FailedResult(text);
            Toast(text);
            try { callback?.Invoke(failed); } catch { }
            var tcs = new TaskCompletionSource<IResult>();
            tcs.SetResult(failed);
            return tcs.Task;
        }

        private static void Toast(string text)
        {
            var now = Time.realtimeSinceStartup;
            if (now - _lastToast < 1.5f) return;
            _lastToast = now;
            Notices.Show("Grove Coop Fixes: " + text, true);
        }

        // ---------------------------------------------------------------- helpers

        private static string[] Ids(string key) => string.IsNullOrEmpty(key) ? new string[0] : key.Split(',');

        // root first, then the ids of the items above the ones being worked on
        private static string KeyFor(string rootId, HashSet<Item> items)
        {
            var ids = new List<string> { rootId };
            foreach (var item in items)
            {
                if (item == null) continue;
                foreach (var up in item.GetAllParentItemsAndSelf())
                {
                    var id = up.Id.ToString();
                    if (!ids.Contains(id)) ids.Add(id);
                }
            }
            return string.Join(",", ids);
        }

        private static HashSet<string> TouchedIds(List<string> shared, HashSet<Item> items)
        {
            var set = new HashSet<string>(shared);
            foreach (var item in items)
            {
                if (item == null) continue;
                foreach (var up in item.GetAllParentItemsAndSelf()) set.Add(up.Id.ToString());
                try { foreach (var inner in item.GetAllItems()) set.Add(inner.Id.ToString()); } catch { }
            }
            return set;
        }

        private static string RootId(Item item) => item?.GetRootItem()?.Id.ToString();

        // ids of the roots of the items that do not belong to my own inventory (bags on the floor, bodies, containers, loose loot)
        private static List<string> SharedRoots(ItemController controller, HashSet<Item> items)
        {
            var result = new List<string>();
            var inv = (controller as InventoryController)?.Inventory;
            foreach (var item in items)
            {
                var root = item?.GetRootItem();
                if (root == null) continue;
                if (inv != null && (ReferenceEquals(root, inv.Equipment) || ReferenceEquals(root, inv.Stash)
                    || ReferenceEquals(root, inv.QuestRaidItems) || ReferenceEquals(root, inv.QuestStashItems)
                    || ReferenceEquals(root, inv.SortingTable))) continue;
                var id = root.Id.ToString();
                if (!result.Contains(id)) result.Add(id);
            }
            return result;
        }

        private static string Short(string id) => string.IsNullOrEmpty(id) ? "?" : (id.Length > 8 ? id.Substring(id.Length - 8) : id);

        internal static string Summary() =>
            $"lock granted {Granted}, denied {Denied}, blocked {Blocked}, ran unlocked {Unlocked}, host support {_hostSupports}, working in {Own.Count} place(s), others in {Foreign.Count}";
    }
}
