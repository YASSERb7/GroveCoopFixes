// Fix: memory grows with every raid (0.5-1.4 GB per raid) and the menu freezes for seconds after a few raids; only a game
// restart freed it. Found with a leak scan: after a raid and 3 full memory cleanups the old GameWorld and every player and
// bot of it were still alive, held by:
//  1. GlobalEventDispatcher (ONE object for the whole game session): EFT ClientGameWorld.RegisterPlayer adds the world's
//     OnFlare for every player and bot of an offline (= SPT/Fika) raid and never removes it, so every old raid world - with
//     its players, bots and loot - stays referenced until the game closes. Game bug, +1 raid each raid.
//  2. pooled gear/weapon models (helmets, masks, glasses, weapons waiting in the game's pools) keep the player who last wore
//     them, and a player keeps its raid: each pooled model can keep a different old raid.
// After every raid (20 s, 2 min and 6 min after the raid world is gone, never while a raid world exists, one step per
// frame) this removes ONLY links to destroyed raid objects (a destroyed player/world can never be used again) or, for
// parked helmets, to the inventories of the finished raid's players - the game sets them again when it reuses the model.
// Players and a hosting player (not the headless).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using EFT.Visual;
using UnityEngine;

namespace GroveCoopFixes
{
    internal static class MenuMemory
    {
        private const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        internal static bool Enabled;
        // inventories of the running raid's players (weak: never keeps them alive), used once after the raid
        private static readonly List<WeakReference> RaidOwners = new List<WeakReference>();
        private static readonly HashSet<int> RaidOwnerIds = new HashSet<int>();
        private static readonly float[] PassAfter = { 20f, 120f, 360f };   // seconds after the raid world is gone

        private sealed class RefEq : IEqualityComparer<object>
        {
            public static readonly RefEq I = new RefEq();
            public new bool Equals(object a, object b) => ReferenceEquals(a, b);
            public int GetHashCode(object o) => RuntimeHelpers.GetHashCode(o);
        }

        private static readonly FieldInfo CiBody = typeof(CustomItem).GetField("_playerBody", Inst);
        private static readonly FieldInfo SkBody = typeof(CustomItemSkin).GetField("_playerBody", Inst | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo SkSubs = typeof(CustomItemSkin).GetField("_unsubscribe", Inst | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo WpPlayer = typeof(WeaponPrefab).GetField("_player", Inst);
        private static readonly FieldInfo HdOwner = typeof(HelmetDress).GetField("_itemOwner", Inst);
        private static readonly FieldInfo HdHelmet = typeof(HelmetDress).GetField("_helmet", Inst);
        private static readonly FieldInfo HdSlots = typeof(HelmetDress).GetField("_helmetSlots", Inst);
        private static readonly FieldInfo HdShield = typeof(HelmetDress).GetField("_currentFaceShield", Inst);
        private static readonly FieldInfo HdUnsub = typeof(HelmetDress).GetField("_unsubscribe", Inst);

        public static bool Apply()
        {
            // nothing to patch: a coroutine looks after the raids (Plugin.Start)
            if (CiBody == null && SkBody == null && WpPlayer == null && HdOwner == null)
                Plugin.Log.LogWarning("Memory fix: the game's model fields were not found - only the event list is cleaned.");
            Enabled = true;
            return true;
        }

        public static IEnumerator Run()
        {
            var wait = new WaitForSecondsRealtime(5f);
            var raid = false;
            var goneAt = -1f;
            var pass = 0;
            var errors = 0;
            while (true)
            {
                yield return wait;
                var clean = false;
                try
                {
                    var w = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
                    if (w != null && !(w is HideoutGameWorld))
                    {
                        raid = true;
                        goneAt = -1f;
                        pass = 0;
                        Remember(w);
                    }
                    else if (raid)
                    {
                        // 3 passes: models are parked at different moments (raid end, after-raid screens, main menu)
                        if (goneAt < 0f) goneAt = Time.realtimeSinceStartup;
                        else if (Time.realtimeSinceStartup - goneAt >= PassAfter[pass]) clean = true;
                    }
                }
                catch (Exception ex)
                {
                    raid = false;
                    RaidOwners.Clear();
                    RaidOwnerIds.Clear();
                    if (errors++ < 5) Plugin.Log.LogWarning("Memory fix: " + ex.Message);
                }
                if (!clean) continue;
                yield return Clean(pass);
                if (++pass >= PassAfter.Length)
                {
                    raid = false;
                    pass = 0;
                    RaidOwners.Clear();
                    RaidOwnerIds.Clear();
                }
            }
        }

        private static void Remember(GameWorld w)
        {
            var all = w.AllPlayersEverExisted;
            if (all == null) return;
            foreach (var p in all)
            {
                if (p == null) continue;
                object ic;
                try { ic = p.InventoryController; } catch { continue; }
                if (ic != null && RaidOwnerIds.Add(RuntimeHelpers.GetHashCode(ic))) RaidOwners.Add(new WeakReference(ic));
            }
        }

        private static bool Dead(object o) => o is UnityEngine.Object u && u == null;   // destroyed Unity object, C# shell only

        private static bool RaidRunning()
        {
            try { return Singleton<GameWorld>.Instantiated && !(Singleton<GameWorld>.Instance is HideoutGameWorld); } catch { return true; }
        }

        // one step per frame; stops at once if a new raid world appears meanwhile
        private static IEnumerator Clean(int pass)
        {
            var owners = new HashSet<object>(RefEq.I);
            foreach (var r in RaidOwners) { var t = r.Target; if (t != null) owners.Add(t); }
            var watch = Stopwatch.StartNew();
            long worst = 0;
            int events = 0, models = 0;
            var steps = new Func<int>[]
            {
                CleanEvents,
                CleanCustomItems,
                CleanCustomSkins,
                CleanWeapons,
                () => CleanHelmets(owners),
            };
            for (var i = 0; i < steps.Length; i++)
            {
                if (RaidRunning()) yield break;
                var t0 = watch.ElapsedMilliseconds;
                try
                {
                    var n = steps[i]();
                    if (i == 0) events = n; else models += n;
                }
                catch (Exception ex) { Plugin.Log.LogWarning($"Memory fix: step {i + 1} not done - {ex.GetBaseException().Message}"); }
                worst = Math.Max(worst, watch.ElapsedMilliseconds - t0);
                yield return null;
            }
            if (pass == 0 || events + models > 0)
                Plugin.Log.LogInfo($"Memory fix: finished raid released (pass {pass + 1} of {PassAfter.Length}) - {events} old event link(s), {models} pooled model link(s) cleared (longest step {worst} ms).");
        }

        // 1. the game's global event list: handlers of destroyed objects (above all every old GameWorld's OnFlare)
        private static int CleanEvents()
        {
            if (!Singleton<GlobalEventDispatcher>.Instantiated) return 0;
            var d = Singleton<GlobalEventDispatcher>.Instance;
            if (d == null) return 0;
            var n = 0;
            foreach (var f in typeof(GlobalEventDispatcher).GetFields(Inst))
            {
                if (!typeof(Delegate).IsAssignableFrom(f.FieldType)) continue;
                if (!(f.GetValue(d) is Delegate del)) continue;
                var list = del.GetInvocationList();
                var keep = list.Where(x => !DeadTarget(x.Target)).ToArray();
                if (keep.Length == list.Length) continue;
                n += list.Length - keep.Length;
                f.SetValue(d, keep.Length == 0 ? null : Delegate.Combine(keep));
            }
            return n;
        }

        private static bool DeadTarget(object t)
        {
            if (t == null) return false;                       // static handler
            if (Dead(t)) return true;
            if (t is UnityEngine.Object) return false;         // alive Unity object
            var ty = t.GetType();
            if (!ty.IsDefined(typeof(CompilerGeneratedAttribute), false)) return false;
            foreach (var f in ty.GetFields(Inst))              // a lambda: dead when it captured a destroyed object
            {
                try { if (Dead(f.GetValue(t))) return true; } catch { }
            }
            return false;
        }

        // 2. models waiting in the game's pools that still point at a destroyed player / body or a finished raid's inventory
        private static int CleanCustomItems()
        {
            if (CiBody == null) return 0;
            var n = 0;
            foreach (var c in Resources.FindObjectsOfTypeAll<CustomItem>())
            {
                if (c == null || !Dead(CiBody.GetValue(c))) continue;
                try { c.Unsubscribe(); } catch { }             // its handlers on the old body's equipment slots
                CiBody.SetValue(c, null);                      // Init(playerBody) sets it again when the model is used
                n++;
            }
            return n;
        }

        private static int CleanCustomSkins()
        {
            if (SkBody == null) return 0;
            var n = 0;
            foreach (var c in Resources.FindObjectsOfTypeAll<CustomItemSkin>())
            {
                if (c == null || !Dead(SkBody.GetValue(c))) continue;
                try { (SkSubs?.GetValue(c) as IDisposable)?.Dispose(); SkSubs?.SetValue(c, null); } catch { }
                SkBody.SetValue(c, null);                      // Init(skeleton, playerBody) sets both again
                n++;
            }
            return n;
        }

        private static int CleanWeapons()
        {
            if (WpPlayer == null) return 0;
            var n = 0;
            foreach (var c in Resources.FindObjectsOfTypeAll<WeaponPrefab>())
            {
                if (c == null || !Dead(WpPlayer.GetValue(c))) continue;
                WpPlayer.SetValue(c, null);                    // Init(player, parent) sets it again
                n++;
            }
            return n;
        }

        private static int CleanHelmets(HashSet<object> owners)
        {
            if (HdOwner == null || owners.Count == 0) return 0;
            var n = 0;
            foreach (var c in Resources.FindObjectsOfTypeAll<HelmetDress>())
            {
                if (c == null) continue;
                try { if (c.gameObject.activeInHierarchy) continue; } catch { continue; }   // only parked (pooled) helmets
                var o = HdOwner.GetValue(c);
                if (o == null)
                {
                    // owner already gone: the helmet item itself may still belong to the finished raid
                    try { o = (HdHelmet?.GetValue(c) as Item)?.CurrentAddress?.GetOwnerOrNull(); } catch { o = null; }
                }
                if (o == null || !owners.Contains(o)) continue;
                try { c.Deinit(); } catch { }                  // face shield + view registration of the old raid
                HdOwner.SetValue(c, null);                     // Init(item, ...) sets owner, helmet and slots again
                HdHelmet?.SetValue(c, null);
                HdSlots?.SetValue(c, null);
                // the face shield's unsubscribe action keeps the old raid's equipment. Only once Deinit has let go of the
                // face shield: SetFaceShield calls _unsubscribe() only while one is set.
                if (HdShield != null && HdUnsub != null && HdShield.GetValue(c) == null) HdUnsub.SetValue(c, null);
                n++;
            }
            return n;
        }
    }
}
