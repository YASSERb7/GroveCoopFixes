using System;
using System.IO;
using System.Threading.Tasks;
using EFT;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using SPT.Common.Http;
using UnityEngine;

namespace GroveCoopFixes
{
    // Save rescue (needs the server part).
    // A few seconds of packet loss / a slow connection at the end of a raid can cut the raid-end upload on the server:
    // nothing of the raid was saved (XP, quests, found loot - the player extracted for nothing).
    //  1. Every raid end the game sends (/client/match/local/end) is first copied to BepInEx\cache\grovecoopfixes.raid-end.json
    //     - the exact text the game sends. When the server accepts it, the copy is deleted.
    //  2. If the server could not read it, it waits (server setting SaveRescueMinutes) and tells the game in the main menu.
    //     The game sends its copy again at once, then every 20 s (also after a game restart) until the server answers. The
    //     server applies it exactly like the original raid end, once only, and sends a System message.
    //  3. No copy on this PC -> the server releases the raid at once without penalty.
    // Players and a hosting player (not the headless).
    internal sealed class SaveRescue : MonoBehaviour
    {
        internal static SaveRescue Instance;
        private static readonly string CopyFile = Path.Combine(BepInEx.Paths.CachePath, "grovecoopfixes.raid-end.json");

        private volatile bool _running;
        private string _title = "", _text = "";
        private Color _accent;
        private float _bannerUntil;

        internal static bool Apply(Harmony harmony, GameObject host)
        {
            var setup = AccessTools.Method(typeof(BackendRequestParams), "SetupDataBlock");
            var end = AccessTools.Method(typeof(EftClientBackendSession), "LocalRaidEnded");
            if (setup == null || end == null || AccessTools.Field(typeof(BackendRequestParams), "_paramsJsonText") == null)
            {
                Plugin.Log.LogWarning("Save rescue: the game's raid-end request code was not found (game changed) - fix off.");
                return false;
            }
            Instance = host.AddComponent<SaveRescue>();
            harmony.Patch(setup, postfix: new HarmonyMethod(typeof(SaveRescue), nameof(SetupDataBlockPostfix)));
            harmony.Patch(end, postfix: new HarmonyMethod(typeof(SaveRescue), nameof(LocalRaidEndedPostfix)));
            return true;
        }

        // The exact text the game is about to send as its raid end.
        private static void SetupDataBlockPostfix(BackendRequestParams __instance)
        {
            try
            {
                if (!string.Equals(__instance.BackendMethod, "/client/match/local/end", StringComparison.OrdinalIgnoreCase)) return;
                if (!ServerPart.Available) return;   // nobody on the server would take a copy
                var json = __instance._paramsJsonText;
                if (string.IsNullOrEmpty(json)) return;
                var profileId = SPT.Reflection.Utils.ClientAppUtils.GetMainApp()?.Session?.Profile?.Id ?? "";
                var body = new JObject { ["profileId"] = profileId, ["savedUtc"] = DateTime.UtcNow.ToString("O"), ["json"] = json }.ToString(Newtonsoft.Json.Formatting.None);
                Directory.CreateDirectory(Path.GetDirectoryName(CopyFile));
                var tmp = CopyFile + ".tmp";
                File.WriteAllText(tmp, body);
                if (File.Exists(CopyFile)) File.Delete(CopyFile);
                File.Move(tmp, CopyFile);
                Plugin.Log.LogInfo($"Save rescue: copy of the raid end kept ({json.Length / 1024} KB) until the server confirms it.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Save rescue: raid end not copied: " + ex.Message);
            }
        }

        private static void LocalRaidEndedPostfix(ref Task __result)
        {
            if (__result != null) __result = Watch(__result);
        }

        private static async Task Watch(Task inner)
        {
            try
            {
                await inner;
            }
            catch
            {
                Plugin.Log.LogWarning("Save rescue: the server did not take the raid end - the copy is kept and sent again from the main menu.");
                throw;
            }
            try
            {
                if (File.Exists(CopyFile))
                {
                    File.Delete(CopyFile);
                    Plugin.Log.LogInfo("Save rescue: raid end saved by the server - copy removed.");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Save rescue: copy not removed: " + ex.Message);
            }
        }

        // Messages the server kept for this player (e.g. a raid that could not be saved while he was away).
        private float _nextNotices;
        private readonly System.Collections.Concurrent.ConcurrentQueue<JObject> _notices = new System.Collections.Concurrent.ConcurrentQueue<JObject>();

        internal void CheckNotices()
        {
            if (Time.unscaledTime < _nextNotices) return;
            _nextNotices = Time.unscaledTime + 30f;
            Task.Run(async () =>
            {
                try
                {
                    var answer = JObject.Parse(await RequestHandler.PostJsonAsync(ServerPart.Route + "notices", "{}"));
                    if (answer["notices"] is JArray list)
                        foreach (var n in list) if (n is JObject o) _notices.Enqueue(o);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("Server notices not read: " + ex.Message);
                }
            });
        }

        private void Update()
        {
            if (_running || (_bannerUntil != 0f && (_bannerUntil < 0f || Time.unscaledTime < _bannerUntil))) return;
            if (!_notices.TryDequeue(out var n)) return;
            var kind = n.Value<string>("kind");
            var color = kind == "ok" ? new Color(0.40f, 0.80f, 0.45f, 1f) : kind == "warn" ? new Color(0.90f, 0.55f, 0.20f, 1f) : new Color(0.93f, 0.72f, 0.30f, 1f);
            Banner(n.Value<string>("title") ?? "SERVER MESSAGE", n.Value<string>("text") ?? "", color, 90f);
            Plugin.Log.LogInfo("Server notice shown: " + n.Value<string>("title"));
        }

        // RaidLock: the server is waiting for this player's raid end. (Not called "Start": Unity reserves that name.)
        internal void Begin(JObject status)
        {
            if (_running) return;
            _running = true;
            var map = status.Value<string>("map") ?? "";
            var myId = SPT.Reflection.Utils.ClientAppUtils.GetMainApp()?.Session?.Profile?.Id ?? "";
            Banner("SAVING YOUR LAST RAID", "The server could not read the end of your raid on " + MapName(map) + ". Your game kept it and is sending it again - one moment...", new Color(0.93f, 0.72f, 0.30f, 1f), float.MaxValue);
            Task.Run(() => RunAsync(map, myId)).ContinueWith(t =>
            {
                if (t.IsFaulted) Plugin.Log.LogError("Save rescue failed: " + t.Exception?.GetBaseException());
                _running = false;
            });
        }

        private async Task RunAsync(string map, string myId)
        {
            for (var attempt = 1; attempt <= 60; attempt++)
            {
                string json = null;
                try
                {
                    if (File.Exists(CopyFile))
                    {
                        var copy = JObject.Parse(File.ReadAllText(CopyFile));
                        if (string.Equals(copy.Value<string>("profileId"), myId, StringComparison.Ordinal)) json = copy.Value<string>("json");
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("Save rescue: copy unreadable: " + ex.Message);
                }

                try
                {
                    if (json == null)
                    {
                        Plugin.Log.LogWarning("Save rescue: no copy of that raid end on this PC - the server releases the raid without penalty.");
                        await RequestHandler.PostJsonAsync(ServerPart.Route + "resavenone", "{}");
                        await RaidLock.Instance.ReloadMenuAsync("Your last raid could not be saved. You keep the gear you had before it - see the System message.");
                        Banner("RAID COULD NOT BE SAVED", "Your game had no copy of your last raid on " + MapName(map) + ". Nothing was taken from you: you keep the gear you had before that raid. See the System message.", new Color(0.90f, 0.55f, 0.20f, 1f), 25f);
                        return;
                    }

                    var answer = JObject.Parse(await RequestHandler.PostJsonAsync(ServerPart.Route + "resave", new JObject { ["Json"] = json }.ToString(Newtonsoft.Json.Formatting.None)));
                    if (answer.Value<bool?>("ok") == true)
                    {
                        TryDelete();
                        var reason = answer.Value<string>("reason") ?? "";
                        Plugin.Log.LogInfo("Save rescue: the raid on " + map + " is saved.");
                        await RaidLock.Instance.ReloadMenuAsync("Your last raid is saved: XP, quests and found loot are on your profile.");
                        Banner("RAID SAVED", "Your raid on " + MapName(map) + " is saved." + (reason.Length > 0 ? "\nAt the end of the raid " + reason + "." : "") +
                                             "\nYour game kept the result and sent it again: XP, quests, found-in-raid loot and gear are all on your profile.", new Color(0.40f, 0.80f, 0.45f, 1f), 30f);
                        return;
                    }
                    var why = answer.Value<string>("reason") ?? "";
                    if (why == "nothing" || why == "done" || why == "expired" || why == "wrong profile" || why == "unreadable")
                    {
                        Plugin.Log.LogInfo("Save rescue: server answer '" + why + "' - copy removed.");
                        TryDelete();
                        await RaidLock.Instance.ReloadMenuAsync(why == "expired" ? "Your last raid could not be saved in time. You keep the gear you had before it." : "Your profile is up to date.");
                        HideBanner();
                        return;
                    }
                    Plugin.Log.LogWarning($"Save rescue: server answer '{why}' (try {attempt}) - trying again in 20 s.");
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"Save rescue: server not reached (try {attempt}): {ex.Message} - trying again in 20 s.");
                }
                await Task.Delay(20000);
            }
            HideBanner();
        }

        private static void TryDelete()
        {
            try { if (File.Exists(CopyFile)) File.Delete(CopyFile); }
            catch { /* removed next time */ }
        }

        private static string MapName(string map)
        {
            switch ((map ?? "").ToLowerInvariant())
            {
                case "laboratory": return "Labs";
                case "bigmap": return "Customs";
                case "rezervbase": return "Reserve";
                case "tarkovstreets": return "Streets of Tarkov";
                case "sandbox":
                case "sandbox_high": return "Ground Zero";
                case "factory4_day":
                case "factory4_night": return "Factory";
                case "": return "your last map";
                default: return char.ToUpperInvariant(map[0]) + map.Substring(1);
            }
        }

        // ---------------- big message ----------------

        private void Banner(string title, string text, Color accent, float seconds)
        {
            _title = title;
            _text = text;
            _accent = accent;
            _bannerUntil = seconds == float.MaxValue ? float.MaxValue : -seconds;   // negative = start counting on the main thread
        }

        private void HideBanner() => _bannerUntil = 0f;

        private static Texture2D _px;
        private static GUIStyle _h, _t;
        private static float _k = -1f;

        private void OnGUI()
        {
            if (_bannerUntil < 0f) _bannerUntil = Time.unscaledTime - _bannerUntil;
            if (_bannerUntil == 0f || Time.unscaledTime > _bannerUntil || string.IsNullOrEmpty(_title)) return;
            var k = Mathf.Clamp(Screen.height / 1080f, 0.7f, 2f);
            if (Mathf.Abs(_k - k) > 0.01f || _h == null)
            {
                _k = k;
                _h = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(34 * k), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
                _t = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(18 * k), alignment = TextAnchor.UpperCenter, wordWrap = true };
                _t.normal.textColor = new Color(0.90f, 0.90f, 0.88f, 1f);
            }
            _h.normal.textColor = _accent;
            if (_px == null)
            {
                _px = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
                _px.SetPixel(0, 0, Color.white);
                _px.Apply();
            }
            GUI.depth = -1500;
            var w = Mathf.Min(820f * k, Screen.width * 0.9f);
            var th = _t.CalcHeight(new GUIContent(_text), w - 60f * k);
            var h = 96f * k + th + 26f * k + (_running ? 0f : 34f * k);
            var box = new Rect((Screen.width - w) / 2f, Screen.height * 0.16f, w, h);
            Draw(new Rect(box.x - 2, box.y - 2, w + 4, h + 4), new Color(_accent.r, _accent.g, _accent.b, 0.7f));
            Draw(box, new Color(0.075f, 0.082f, 0.09f, 0.97f));
            Draw(new Rect(box.x, box.y, w, 6f * k), _accent);
            GUI.Label(new Rect(box.x, box.y + 20f * k, w, 50f * k), _title, _h);
            GUI.Label(new Rect(box.x + 30f * k, box.y + 82f * k, w - 60f * k, th), _text, _t);
            if (!_running && GUI.Button(new Rect(box.x + w - 140f * k, box.y + h - 46f * k, 110f * k, 34f * k), "OK")) _bannerUntil = 0f;
        }

        private static void Draw(Rect r, Color c)
        {
            var old = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, _px);
            GUI.color = old;
        }
    }
}
