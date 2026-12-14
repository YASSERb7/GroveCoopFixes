using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BepInEx;
using Comfort.Common;
using Diz.Binding;
using EFT;
using EFT.Counters;
using EFT.UI.SessionEnd;
using Fika.Core.Main.Utils;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

namespace GroveCoopFixes
{
    // Keeps the raid's statistics across a rejoin: kills and the kill list, XP counters, time in raid, distance, looted
    // money/stacks. Fika's reconnect starts a fresh statistics session (the game clears SessionCounters, Victims and the
    // start time), so the after-raid summary only showed what happened after the rejoin. Quest progress is NOT touched
    // (it never was lost).
    //  - While a client plays: a small snapshot every 5 s (memory + file, the file covers a game crash).
    //  - FORCE REJOIN / BACK TO MENU: one last snapshot just before leaving, then frozen (the leave itself must not count).
    //  - Fika reconnect of the same character into the same raid: the snapshot is put back once, right after the game
    //    cleared it. A fresh raid start, LEAVE, or a finished raid throws the snapshot away.
    internal sealed class RaidStats : MonoBehaviour
    {
        internal static RaidStats Instance;

        private const float SaveEvery = 5f;
        private static readonly TimeSpan MaxAge = TimeSpan.FromHours(3);

        private sealed class Counter
        {
            public string[] K;
            public long V;
        }

        private sealed class Snapshot
        {
            public int Version = 1;
            public string ProfileId;
            public string Map;
            public string GroupId;
            public DateTime SavedUtc;
            public DateTime SessionStartLocal;
            public DateTime StatsStartUtc;
            public int LastSessionDate;
            public long Distance;
            public List<Counter> Counters = new List<Counter>();
            public List<Counter> StackStart = new List<Counter>();
            public List<VictimStats> Victims = new List<VictimStats>();
            public List<string> Looted = new List<string>();
            public List<string> Found = new List<string>();
        }

        private string _file;
        private Snapshot _memory;
        private BaseStatisticsManager _mgr;
        private bool _tracking;
        private bool _frozen;
        private bool _sessionSeen;
        private float _nextSave;
        private float _raidSeenAt = -1f;
        private DateTime? _pendingStart;
        private DateTime _restoredAtLocal;
        private float _pendingUntil;
        private volatile bool _writing;
        private GameWorld _restoredWorld;
        private bool _reconnectRaid;

        // After-raid screens of a rejoined raid. Fika plays a rejoined raid on the host's copy of the
        // character (CoopGame.GetReconnectProfile), so the raid's XP, kills and counters end up in that copy (it is
        // also the one saved to the server). The game's summary screens read the MENU profile instead, which still
        // holds the stats from before the rejoin -> EXP 0, kill list only up to the rejoin. Here the summary screens
        // are given the raid copy. Display only: no profile is written, the health treatment screen and saving are
        // untouched. Kept until the next raid starts, or 30 minutes.
        private static Profile _raidCopy;
        private static Profile _menuCopy;
        private static float _raidCopyAt;
        private const float RaidCopyKeep = 1800f;


        internal static bool Apply(Harmony harmony, GameObject host)
        {
            var begin = AccessTools.Method(typeof(BaseStatisticsManager), nameof(BaseStatisticsManager.BeginStatisticsSession));
            var end = AccessTools.Method(typeof(BaseStatisticsManager), nameof(BaseStatisticsManager.EndStatisticsSession), new[] { typeof(ExitStatus), typeof(float) });
            if (begin == null || end == null)
            {
                Plugin.Log.LogWarning("Raid stats keeper: game code not found - stats after a rejoin start from zero as before.");
                return false;
            }
            var dir = Path.Combine(Path.GetDirectoryName(BepInEx.Paths.BepInExRootPath), "user", "GroveCoopFixes");
            Directory.CreateDirectory(dir);
            Instance = host.AddComponent<RaidStats>();
            Instance._file = Path.Combine(dir, "raid-stats.json");
            harmony.Patch(begin, postfix: new HarmonyMethod(typeof(RaidStats), nameof(BeginPostfix)));
            harmony.Patch(end, prefix: new HarmonyMethod(typeof(RaidStats), nameof(EndPrefix)), postfix: new HarmonyMethod(typeof(RaidStats), nameof(EndPostfix)));
            PatchSummaryScreens(harmony);
            Plugin.Log.LogInfo("Raid stats keeper active (kills, XP, time and distance stay after a rejoin).");
            return true;
        }

        // ---------------- game hooks ----------------

        private static void BeginPostfix(BaseStatisticsManager __instance)
        {
            try
            {
                var player = __instance?.Player;
                if (player == null || !player.IsYourPlayer) return;
                Instance?.OnSessionBegan(__instance, late: false);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("Raid stats keeper (session start) failed: " + ex);
            }
        }

        private static void EndPrefix(BaseStatisticsManager __instance, ExitStatus __0)
        {
            try
            {
                var self = Instance;
                if (self == null || __instance == null || !ReferenceEquals(__instance, self._mgr)) return;
                self._tracking = false;
                if (self._frozen)
                {
                    Plugin.Log.LogInfo("Raid stats keeper: raid left for a rejoin - snapshot kept.");
                    return;
                }
                Plugin.Log.LogInfo($"Raid stats keeper: raid ended ({__0}) - snapshot removed.");
                self.Forget();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("Raid stats keeper (session end) failed: " + ex);
            }
        }

        private static void EndPostfix(BaseStatisticsManager __instance)
        {
            try
            {
                var self = Instance;
                if (self == null || __instance == null || !ReferenceEquals(__instance, self._mgr) || !self._reconnectRaid) return;
                var raid = __instance.Profile;
                if (raid == null) return;
                var menu = FikaGlobals.GetProfile(raid.Side == EPlayerSide.Savage);
                if (menu == null || ReferenceEquals(menu, raid) || menu.Id != raid.Id) return;
                _raidCopy = raid;
                _menuCopy = menu;
                _raidCopyAt = Time.realtimeSinceStartup;
                Plugin.Log.LogInfo($"Raid stats keeper: rejoined raid ended - summary screens show the raid's own stats (XP {raid.EftStats.TotalSessionExperience}, {raid.EftStats.Victims.Count} kills in list; menu copy had XP {menu.EftStats.TotalSessionExperience}, {menu.EftStats.Victims.Count}).");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Raid stats keeper (summary copy) failed: " + ex.Message);
            }
        }

        // ---------------- after-raid summary screens ----------------

        private static void PatchSummaryScreens(Harmony harmony)
        {
            int done = 0;
            try
            {
                foreach (var t in new[] { typeof(SessionResultExitStatus.ExitStatusScreenController), typeof(SessionResultStatistics.SessionStatisticsScreenController), typeof(SessionResultExperienceCount.SessionExperienceScreenController) })
                    foreach (var c in AccessTools.GetDeclaredConstructors(t))
                    {
                        var ps = c.GetParameters();
                        if (ps.Length == 0 || ps[0].ParameterType != typeof(Profile)) continue;
                        harmony.Patch(c, prefix: new HarmonyMethod(typeof(RaidStats), nameof(ProfileScreenPrefix)));
                        done++;
                    }
                foreach (var c in AccessTools.GetDeclaredConstructors(typeof(SessionResultKillList.KillListScreenController)))
                {
                    var ps = c.GetParameters();
                    if (ps.Length == 0 || ps[0].ParameterType != typeof(UpdatableBindableList<VictimStats>)) continue;
                    harmony.Patch(c, prefix: new HarmonyMethod(typeof(RaidStats), nameof(KillListPrefix)));
                    done++;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Raid stats keeper: summary screens not patched: " + ex.Message);
            }
            Plugin.Log.LogInfo($"Raid stats keeper: {done} of 4 after-raid summary screens follow a rejoined raid.");
        }

        private static Profile FreshRaidCopy()
        {
            if (_raidCopy == null) return null;
            if (Time.realtimeSinceStartup - _raidCopyAt > RaidCopyKeep)
            {
                _raidCopy = null;
                _menuCopy = null;
                return null;
            }
            return _raidCopy;
        }

        private static void ProfileScreenPrefix(ref Profile __0)
        {
            try
            {
                var raid = FreshRaidCopy();
                if (raid == null || __0 == null || ReferenceEquals(__0, raid) || __0.Id != raid.Id) return;
                __0 = raid;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Raid stats keeper: summary screen left as is: " + ex.Message);
            }
        }

        private static void KillListPrefix(ref UpdatableBindableList<VictimStats> __0)
        {
            try
            {
                var raid = FreshRaidCopy();
                var menu = _menuCopy;
                if (raid == null || menu == null || __0 == null) return;
                if (!ReferenceEquals(__0, menu.EftStats.Victims)) return; // not this character's list
                __0 = raid.EftStats.Victims;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Raid stats keeper: kill list left as is: " + ex.Message);
            }
        }

        // ---------------- called by the rejoin code ----------------

        // Last snapshot before FORCE REJOIN / BACK TO MENU leaves the raid; nothing after this moment is saved.
        internal void FreezeForRejoin()
        {
            try
            {
                if (_tracking && _mgr != null)
                {
                    var snap = Take();
                    if (snap != null)
                    {
                        _memory = snap;
                        WriteFile(snap, wait: true);
                        Plugin.Log.LogInfo($"Raid stats keeper: saved before leaving ({Describe(snap)}).");
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("Raid stats keeper: save before leaving failed: " + ex);
            }
            _frozen = true;
            _tracking = false;
        }

        // The unfinished raid was left for good (or released): its stats will never be needed.
        internal void Forget()
        {
            _memory = null;
            _frozen = false;
            try
            {
                if (_file != null && File.Exists(_file)) File.Delete(_file);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Raid stats keeper: old snapshot not deleted: " + ex.Message);
            }
        }

        // ---------------- session ----------------

        private void OnSessionBegan(BaseStatisticsManager mgr, bool late)
        {
            _mgr = mgr;
            _sessionSeen = true;
            _frozen = false;
            _pendingStart = null;
            _raidCopy = null; // a new raid: the last raid's summary copy is done
            _menuCopy = null;
            _reconnectRaid = FikaBackendUtils.IsReconnect && !FikaBackendUtils.IsServer;
            if (FikaBackendUtils.IsServer)
            {
                // The raid host cannot rejoin its own raid: nothing to keep.
                _tracking = false;
                return;
            }

            if (FikaBackendUtils.IsReconnect)
            {
                var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
                if (world != null && ReferenceEquals(world, _restoredWorld))
                {
                    // Already restored into this raid copy: never add the same stats twice.
                    _tracking = true;
                    _nextSave = Time.unscaledTime + SaveEvery;
                    return;
                }
                var snap = _memory ?? ReadFile();
                var why = Mismatch(snap, mgr);
                if (why == null) _restoredWorld = world;
                if (why == null)
                {
                    Restore(snap, mgr);
                    Plugin.Log.LogWarning($"Raid stats keeper: stats from before the rejoin restored{(late ? " (late)" : "")} ({Describe(snap)}).");
                }
                else
                {
                    Plugin.Log.LogInfo("Raid stats keeper: rejoin without saved stats (" + why + ").");
                }
            }
            else
            {
                Forget();
            }
            _tracking = true;
            _nextSave = Time.unscaledTime + SaveEvery;
        }

        private string Mismatch(Snapshot snap, BaseStatisticsManager mgr)
        {
            if (snap == null) return "no snapshot";
            if (snap.Version != 1) return "old format";
            if (snap.ProfileId != mgr.Profile?.Id) return "other character";
            var map = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.LocationId : null;
            if (!string.IsNullOrEmpty(map) && !string.Equals(snap.Map, map, StringComparison.OrdinalIgnoreCase)) return $"other map ({snap.Map} vs {map})";
            if (!string.IsNullOrEmpty(FikaBackendUtils.GroupId) && snap.GroupId != FikaBackendUtils.GroupId) return "other raid host";
            if (DateTime.UtcNow - snap.SavedUtc > MaxAge) return "too old";
            return null;
        }

        private void Restore(Snapshot snap, BaseStatisticsManager mgr)
        {
            var stats = mgr.Profile.EftStats;
            foreach (var c in snap.Counters)
            {
                if (c?.K == null || c.K.Length == 0) continue;
                var id = Key(c.K);
                if (c.K.Any(k => k == "LongestShot" || k == "LongestKillStreak")) stats.SessionCounters.MaxLong(c.V, id);
                else stats.SessionCounters.AddLong(c.V, id);
            }
            // The game adds the live pedometer at raid end; the distance walked before the rejoin goes in now.
            if (snap.Distance > 0) stats.SessionCounters.AddLong(snap.Distance, PredefinedCounters.Pedometer);

            var known = new HashSet<string>(stats.Victims.Select(v => v.ProfileId + "|" + v.Time.Ticks));
            foreach (var v in snap.Victims)
                if (v != null && known.Add(v.ProfileId + "|" + v.Time.Ticks)) stats.Victims.Add(v);

            if (snap.LastSessionDate > 0) stats.LastSessionDate = snap.LastSessionDate;
            if (snap.StatsStartUtc != default) mgr._startTime = snap.StatsStartUtc;
            foreach (var id in snap.Looted) mgr._lootedItemsIds.Add(id);
            foreach (var id in snap.Found) mgr._foundItemsIds.Add(id);

            // Money/stack counts are measured against the start of the raid, not the rejoin. Only keys the game uses now.
            var start = mgr._stackableObjectsStartCount;
            if (start != null && snap.StackStart.Count > 0)
            {
                var saved = snap.StackStart.Where(s => s?.K != null).GroupBy(s => Join(s.K)).ToDictionary(g => g.Key, g => g.First().V);
                foreach (var key in start.Keys.ToList())
                    if (saved.TryGetValue(Join(key.Set), out var v)) start[key] = v;
            }

            // Time in raid on the summary: the game sets its start when the rejoined raid starts; put the original back.
            if (snap.SessionStartLocal != default)
            {
                _pendingStart = snap.SessionStartLocal;
                _restoredAtLocal = DateTime.Now;
                _pendingUntil = Time.unscaledTime + 300f;
                TrySetGameStart();
            }
        }

        // ---------------- loop ----------------

        private void Update()
        {
            try
            {
                if (_pendingStart.HasValue)
                {
                    if (Time.unscaledTime > _pendingUntil || !Singleton<GameWorld>.Instantiated) _pendingStart = null;
                    else TrySetGameStart();
                }

                if (!Singleton<GameWorld>.Instantiated)
                {
                    _raidSeenAt = -1f;
                    _sessionSeen = false;
                    return;
                }
                if (Singleton<GameWorld>.Instance.MainPlayer == null) return;
                if (_raidSeenAt < 0f) _raidSeenAt = Time.unscaledTime;

                // Safety net: if a rejoined raid never started a statistics session we saw, restore into it anyway.
                if (!_sessionSeen && FikaBackendUtils.IsReconnect && !FikaBackendUtils.IsServer && Time.unscaledTime - _raidSeenAt > 15f)
                {
                    var mgr = Singleton<GameWorld>.Instance.MainPlayer.StatisticsManager as BaseStatisticsManager;
                    if (mgr != null) OnSessionBegan(mgr, late: true);
                    else _sessionSeen = true;
                }

                if (!_tracking || _frozen || _writing || _mgr == null || Time.unscaledTime < _nextSave) return;
                _nextSave = Time.unscaledTime + SaveEvery;
                var player = _mgr.Player;
                if (player == null || player.HealthController == null || !player.HealthController.IsAlive) return;
                var snap = Take();
                if (snap == null) return;
                _memory = snap;
                WriteFile(snap, wait: false);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Raid stats keeper step failed: " + ex.Message);
                _nextSave = Time.unscaledTime + 30f;
            }
        }

        private void TrySetGameStart()
        {
            if (!_pendingStart.HasValue || !Singleton<AbstractGame>.Instantiated) return;
            var game = Singleton<AbstractGame>.Instance;
            var field = AccessTools.Field(game.GetType(), "SessionStartTime");
            if (field == null || field.FieldType != typeof(DateTime))
            {
                _pendingStart = null;
                return;
            }
            var now = (DateTime)field.GetValue(game);
            // The rejoined raid sets its own start (before or after our restore, depending on load order): keep putting
            // the original back for a few minutes after the restore, whenever the game wrote a new value.
            if (now == default || now == _pendingStart.Value) return;
            field.SetValue(game, _pendingStart.Value);
            Plugin.Log.LogInfo($"Raid stats keeper: time in raid counted from {_pendingStart.Value:HH:mm:ss} (rejoined at {now:HH:mm:ss}).");
        }

        // ---------------- snapshot ----------------

        private Snapshot Take()
        {
            var mgr = _mgr;
            var player = mgr?.Player;
            var stats = mgr?.Profile?.EftStats;
            if (player == null || stats?.SessionCounters == null) return null;
            var snap = new Snapshot
            {
                ProfileId = mgr.Profile.Id,
                Map = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.LocationId : null,
                GroupId = FikaBackendUtils.GroupId,
                SavedUtc = DateTime.UtcNow,
                StatsStartUtc = mgr._startTime,
                LastSessionDate = stats.LastSessionDate,
                Distance = player.Pedometer != null ? (long)player.Pedometer.GetDistance() : 0L
            };
            foreach (var kv in stats.SessionCounters.Counters)
                snap.Counters.Add(new Counter { K = kv.Key.Set.ToArray(), V = kv.Value });
            if (mgr._stackableObjectsStartCount != null)
                foreach (var kv in mgr._stackableObjectsStartCount)
                    snap.StackStart.Add(new Counter { K = kv.Key.Set.ToArray(), V = kv.Value });
            foreach (var v in stats.Victims) snap.Victims.Add(v);
            snap.Looted.AddRange(mgr._lootedItemsIds);
            snap.Found.AddRange(mgr._foundItemsIds);

            if (Singleton<AbstractGame>.Instantiated)
            {
                var game = Singleton<AbstractGame>.Instance;
                var field = AccessTools.Field(game.GetType(), "SessionStartTime");
                if (field != null && field.FieldType == typeof(DateTime)) snap.SessionStartLocal = (DateTime)field.GetValue(game);
            }
            // A rejoin that is still waiting to put the original start back: keep the original, not the rejoin time.
            if (_pendingStart.HasValue) snap.SessionStartLocal = _pendingStart.Value;
            return snap;
        }

        private void WriteFile(Snapshot snap, bool wait)
        {
            if (_file == null) return;
            string json;
            try
            {
                json = JsonConvert.SerializeObject(snap);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Raid stats keeper: snapshot not written: " + ex.Message);
                return;
            }
            var file = _file;
            Action write = () =>
            {
                try
                {
                    var tmp = file + ".tmp";
                    File.WriteAllText(tmp, json);
                    if (File.Exists(file)) File.Delete(file);
                    File.Move(tmp, file);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("Raid stats keeper: snapshot file not written: " + ex.Message);
                }
                finally
                {
                    _writing = false;
                }
            };
            _writing = true;
            if (wait) write();
            else Task.Run(write);
        }

        private Snapshot ReadFile()
        {
            try
            {
                if (_file == null || !File.Exists(_file)) return null;
                return JsonConvert.DeserializeObject<Snapshot>(File.ReadAllText(_file));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Raid stats keeper: snapshot file unreadable: " + ex.Message);
                return null;
            }
        }

        // ---------------- helpers ----------------

        private static CountersCollection.Identifier Key(string[] parts)
        {
            var id = new CountersCollection.Identifier(CounterValueType.Undefined, (IEnumerable<string>)parts);
            return PredefinedCounters.GetCounter(id.GetHashCode()) ?? id;
        }

        private static string Join(IEnumerable<string> parts) => string.Join("|", parts.OrderBy(p => p, StringComparer.Ordinal));

        private static string Describe(Snapshot s)
        {
            long kills = 0;
            foreach (var c in s.Counters)
                if (c?.K != null && c.K.Length == 1 && c.K[0] == "Kills") kills = c.V;
            var minutes = s.SessionStartLocal != default ? (DateTime.Now - s.SessionStartLocal).TotalMinutes : 0;
            return $"{s.Victims.Count} kills in list, Kills counter {kills}, {s.Counters.Count} counters, {s.Distance} m walked, raid time {minutes:0.0} min";
        }
    }
}
