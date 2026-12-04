using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.Communications;
using EFT.UI;
using EFT.UI.Screens;
using Fika.Core.Main.Components;
using Fika.Core.Main.Utils;
using Fika.Core.Networking;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SPT.Common.Http;
using UnityEngine;

namespace GroveCoopFixes
{
    // Small notifications (the game's own ones, bottom right, like "quest completed"), shown 7 seconds; never in the way.
    //  - A personal fix switched in the settings: ONE notice 2 s after the last click, with the final state, what may come
    //    back when it is off, and "restart your game to apply this".
    //  - Every game start, in the main menu: "not tested on this SPT/Fika version" (if so) and "N fixes are OFF on your PC"
    //    (if any). Nothing when everything is normal.
    //  - Raid start: every PC tells the server part its version and the fixes it has off; 45 s into the raid each player
    //    asks about the others in the raid (and the raid host). A teammate with a fix off, another version or no Grove Coop
    //    Fixes gets one short line. Nothing when everyone matches. One small request each, nothing during the fight.
    // Two boxes in the raid, both only OFFER a button (they never act by themselves; ignoring them changes nothing):
    //  - REJOIN after a crash and the character was killed meanwhile: says so + GO TO RAID SUMMARY (the same as Fika's
    //    leave key, which also works).
    //  - Nothing received from the raid host for 15 s: WAIT / BACK TO MENU (the raid is NOT ended: HostLostMenu); after
    //    Fika's own timeout: BACK TO MENU only. The box closes by itself when the host is back. In the menu the REJOIN /
    //    LEAVE screen (RaidLock) shows whether the host's raid is running. CLOSE GAME only if Fika's code changed.
    //  - Hosting player: every teammate silent for 15 s -> one small notice (they can REJOIN when the connection is back).
    internal sealed class Notices : MonoBehaviour
    {
        private static Notices _instance;
        private readonly ConcurrentQueue<Action> _main = new ConcurrentQueue<Action>();
        private bool _reported, _inRaid, _killedChecked;
        private float _raidStart, _next, _peersAt = -1f;

        // ---------------- 7-second notices ----------------
        private const float ShowSeconds = 7f;
        private static readonly HashSet<string> Ours = new HashSet<string>();
        private static bool _timed;   // false = the game's view code was not found: "Long" notices instead

        // the game's own "raid started" moment (START pressed / rejoined), set by a hook on GameWorld.OnGameStarted
        private static volatile bool _gameStarted;

        private static void GameStartedPostfix()
        {
            _gameStarted = true;
        }

        internal static void Create(GameObject host, Harmony harmony)
        {
            _instance = host.AddComponent<Notices>();
            if (!Plugin.IsHeadless)
            {
                HostLostMenu.Apply(harmony);
                ForceRejoin.Apply(harmony);
            }
            try
            {
                var started = AccessTools.Method(typeof(GameWorld), "OnGameStarted");
                if (started != null) harmony.Patch(started, postfix: new HarmonyMethod(typeof(Notices), nameof(GameStartedPostfix)));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogInfo("Notices: raid start hook not available (" + ex.Message + ").");
            }
            try
            {
                var init = AccessTools.Method(typeof(BaseNotificationView), "Init", new[] { typeof(Notification) });
                if (init != null && AccessTools.Method(typeof(BaseNotificationView), "HideNotification", new[] { typeof(bool) }) != null)
                {
                    harmony.Patch(init, postfix: new HarmonyMethod(typeof(Notices), nameof(ViewInitPostfix)));
                    _timed = true;
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogInfo("Notices: 7-second display not available, the game's long display is used (" + ex.Message + ").");
            }
        }

        // One of our notices got its view: hide it after 7 seconds (the player can still click it away earlier).
        private static void ViewInitPostfix(BaseNotificationView __instance, Notification notification)
        {
            try
            {
                if (_instance == null || notification == null || notification.Duration != ENotificationDurationType.Infinite) return;
                string text;
                try { text = notification.Description; } catch { return; }
                lock (Ours) { if (text == null || !Ours.Remove(text)) return; }
                _instance.StartCoroutine(HideLater(__instance, notification));
            }
            catch
            {
                // a notice is only information
            }
        }

        private static IEnumerator HideLater(BaseNotificationView view, Notification notification)
        {
            yield return new WaitForSecondsRealtime(ShowSeconds);
            try
            {
                if (view != null && !view.IsHiding && view.HasSameNotification(notification)) view.HideNotification(false);
            }
            catch
            {
                // already gone
            }
        }

        internal static void Show(string text, bool warning)
        {
            Plugin.Log.LogInfo("Notification: " + text.Replace('\n', '|'));
            try
            {
                var icon = warning ? ENotificationIconType.Alert : ENotificationIconType.Default;
                if (_timed)
                {
                    lock (Ours) Ours.Add(text);
                    NotificationManager.DisplayMessageNotification(text, ENotificationDurationType.Infinite, icon, null);
                }
                else NotificationManager.DisplayMessageNotification(text, ENotificationDurationType.Long, icon, null);
            }
            catch (Exception ex)
            {
                lock (Ours) Ours.Remove(text);
                Plugin.Log.LogInfo("Notification not shown (" + ex.Message + "): " + text);
            }
        }

        // ---------------- settings switches: one notice after the last click ----------------
        private static readonly Dictionary<string, bool> SwitchStart = new Dictionary<string, bool>();
        private static float _lastSwitch = -1f;

        internal static void Switched(string name, bool on)
        {
            if (Plugin.IsHeadless) return;
            lock (SwitchStart)
            {
                if (!SwitchStart.ContainsKey(name)) SwitchStart[name] = !on;   // the state before the first click of this burst
                _lastSwitch = Time.unscaledTime;
            }
        }

        private void FlushSwitches()
        {
            List<KeyValuePair<string, bool>> changed;
            lock (SwitchStart)
            {
                if (_lastSwitch < 0f || Time.unscaledTime - _lastSwitch < 2f) return;
                changed = SwitchStart.Select(kv => new KeyValuePair<string, bool>(kv.Key, Current(kv.Key))).Where(kv => kv.Value != SwitchStart[kv.Key]).ToList();
                SwitchStart.Clear();
                _lastSwitch = -1f;
            }
            if (changed.Count == 0)
            {
                Show("Grove Coop Fixes: no change - the switch is back to how it was.", false);
                return;
            }
            foreach (var kv in changed)
            {
                if (kv.Value)
                {
                    Show($"Grove Coop Fixes: '{kv.Key}' turned ON. Restart your game to apply this.", false);
                    continue;
                }
                Settings.Risk.TryGetValue(kv.Key, out var risk);
                Show($"Grove Coop Fixes: '{kv.Key}' turned OFF. Without it {risk ?? "its bug may come back"}. Only you are affected. Restart your game to apply this.", true);
            }
        }

        private static bool Current(string name)
        {
            try
            {
                foreach (var f in typeof(Settings).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic))
                    if (f.GetValue(null) is BepInEx.Configuration.ConfigEntry<bool> e && e.Definition.Key == name) return e.Value;
            }
            catch
            {
                // fall through
            }
            return true;
        }

        // ---------------- game start ----------------

        private void Start()
        {
            if (!Plugin.IsHeadless) StartCoroutine(AtMainMenu());
        }

        private IEnumerator AtMainMenu()
        {
            while (Screen() != EEftScreenType.MainMenu) yield return new WaitForSecondsRealtime(1f);
            yield return new WaitForSecondsRealtime(3f);
            if (Plugin.UntestedText != null) Show(Plugin.UntestedText, true);
            var off = Plugin.SwitchedOff;
            if (off.Count > 0)
                Show($"Grove Coop Fixes: {off.Count} fix{(off.Count == 1 ? " is" : "es are")} OFF on your PC: {string.Join(", ", off)}. " +
                     $"Turn {(off.Count == 1 ? "it" : "them")} back on in {Plugin.SettingsKey} > Grove Coop Fixes (advanced settings), then restart the game.", true);
        }

        // ---------------- every frame / every 2 s ----------------

        private void Update()
        {
            while (_main.TryDequeue(out var action))
            {
                try { action(); } catch (Exception ex) { Plugin.Log.LogWarning("notice failed: " + ex.Message); }
            }
            Plugin.Guarded("switch notice", FlushSwitches);
            var now = Time.unscaledTime;
            if (now < _next) return;
            _next = now + 1f;
            Plugin.Guarded("notices", () => Tick(now));
        }

        private void Tick(float now)
        {
            if (!_reported && ServerPart.Available)
            {
                _reported = true;
                Report();
            }

            var world = Singleton<GameWorld>.Instance;
            var raid = world != null && !(world is HideoutGameWorld) && (world.MainPlayer != null || Plugin.IsHeadless) && CoopHandler.TryGetCoopHandler(out _);
            if (!raid)
            {
                // Fika removes its network part when the host times out: still in the raid map = keep watching the host
                if (_inRaid && !Plugin.IsHeadless && world != null && !(world is HideoutGameWorld) && world.MainPlayer != null)
                {
                    HostCheck(now);
                    return;
                }
                _inRaid = false;
                _gameStarted = false;
                _deadBox = false;
                _hostGoneSince = -1f;
                _hostBox = false;
                return;
            }
            // the raid really started (START pressed, loading screen gone) - not just the map loaded and waiting for START
            if (!_inRaid && !Plugin.IsHeadless && !_gameStarted && Screen() != EEftScreenType.BattleUI) return;
            if (!_inRaid)
            {
                _inRaid = true;
                _raidStart = now;
                _killedChecked = false;
                _deadSeen = -1f;
                _hadHost = false;
                _hostGoneSince = -1f;
                _peersAt = Plugin.IsHeadless ? -1f : now + 45f;
                if (ServerPart.Available) Report();
            }
            if (Plugin.IsHeadless) return;

            // REJOIN: the character the host kept may have been killed while this player was away. "Dead" must be seen
            // twice, 3 s apart, in the first 20 s after the REJOIN (never on a normal raid start).
            var me = world.MainPlayer;
            if (!_killedChecked && now - _raidStart < 20f)
            {
                // dead = not alive AND Fika's raid result is "killed" (a player downed for a revive is not alive but not dead)
                var dead = FikaBackendUtils.IsReconnect && me != null && me.HealthController != null && !me.HealthController.IsAlive && KilledInRaid();
                if (!dead) _deadSeen = -1f;
                else if (_deadSeen < 0f) _deadSeen = now;
                else if (now - _deadSeen >= 3f)
                {
                    _killedChecked = true;
                    _deadBox = true;
                    Plugin.Log.LogInfo("Rejoined raid: the character was killed while this player was away.");
                    Show("You were killed while you were away from the raid (before your REJOIN). Your gear stayed on your body.", true);
                }
            }
            else _killedChecked = true;
            if (_deadBox && (me == null || me.HealthController == null || me.HealthController.IsAlive || !KilledInRaid())) _deadBox = false;

            HostCheck(now);

            if (_peersAt > 0f && now >= _peersAt)
            {
                _peersAt = -1f;
                if (ServerPart.Available) AskAboutTeammates();
            }
        }

        // ---------------- the raid host is gone ----------------
        private float _hostGoneSince = -1f, _hostSnoozeUntil;
        private bool _hadHost;
        private bool _hostBox;

        // Joined player: "silent" = nothing received from the host for 15 s while Fika still holds the connection (it gives up
        // after its own timeout, 30 s by default); "closed" = Fika gave up. Short drops (< 15 s) show nothing.
        private bool _hostClosed;
        private int _hostSilentSeconds;

        private void HostCheck(float now)
        {
            if (FikaBackendUtils.IsServer)
            {
                _hostGoneSince = -1f;
                _hostBox = false;
                _hostClosed = false;
                FriendsCheck(now);
                return;
            }
            var client = Singleton<FikaClient>.Instantiated ? Singleton<FikaClient>.Instance : null;
            var peer = client?.ServerConnection;
            var connected = peer != null && peer.ConnectionState == Fika.Core.Networking.LiteNetLib.ConnectionState.Connected;
            var silentMs = connected ? (int)peer.TimeSinceLastPacket : int.MaxValue;   // LiteNetLib: milliseconds
            if (connected && silentMs < 15000)
            {
                if (_hostBox) { Plugin.Log.LogInfo("Raid host: connection back - box closed."); ReleaseCursor(); }
                _hadHost = true;
                _hostGoneSince = -1f;
                _hostBox = false;
                _hostClosed = false;
                return;
            }
            if (!_hadHost) return;   // not connected yet in this raid (still joining): nothing is gone
            if (_hostGoneSince < 0f) _hostGoneSince = now;
            _hostSilentSeconds = connected ? silentMs / 1000 : 0;
            if (!connected && !_hostClosed)
            {
                _hostClosed = true;
                _hostBox = true;   // waiting can't help any more: show the box again even after WAIT
                Plugin.Log.LogWarning("Raid host: Fika closed the connection - offering BACK TO MENU.");
                return;
            }
            if (!_hostBox && now >= _hostSnoozeUntil)
            {
                _hostBox = true;
                Plugin.Log.LogWarning($"Raid host: nothing received for {silentMs / 1000} s - offering WAIT / BACK TO MENU.");
            }
        }

        // Hosting player: every teammate silent for 15 s (e.g. this PC's internet dropped) -> one small notice per drop.
        private float _friendsSilentSince = -1f;
        private bool _friendsNoticed, _hadFriends;

        private void FriendsCheck(float now)
        {
            try
            {
                if (Plugin.IsHeadless || !Singleton<FikaServer>.Instantiated) return;
                var server = Singleton<FikaServer>.Instance.NetServer;
                if (server == null) return;
                var count = 0;
                var anyAlive = false;
                foreach (var p in server)
                {
                    count++;
                    if (p.ConnectionState == Fika.Core.Networking.LiteNetLib.ConnectionState.Connected && p.TimeSinceLastPacket < 15000) anyAlive = true;
                }
                if (anyAlive)
                {
                    if (_friendsNoticed) Plugin.Log.LogInfo("Teammates: connection back.");
                    _hadFriends = true;
                    _friendsSilentSince = -1f;
                    _friendsNoticed = false;
                    return;
                }
                // every teammate left cleanly (extracted / closed their game) = not a connection problem
                if (count == 0) _friendsSilentSince = -1f;
                if (!_hadFriends || count == 0) return;
                if (_friendsSilentSince < 0f) _friendsSilentSince = now;
                if (!_friendsNoticed && now - _friendsSilentSince >= 1f)
                {
                    _friendsNoticed = true;
                    Plugin.Log.LogWarning($"Teammates: nothing received from any of them for 15 s ({count} connection(s) left).");
                    Show("Grove Coop Fixes: no connection to your teammates for 15 seconds. If your internet dropped, your raid goes on: they can REJOIN when it is back.", true);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogInfo("Teammate connection check skipped: " + ex.Message);
            }
        }

        private static void ReleaseCursor()
        {
            try
            {
                Cursor.visible = false;
                Cursor.lockState = CursorLockMode.Locked;
            }
            catch
            {
                // the game sets the cursor itself
            }
        }

        // ---------------- boxes ----------------
        private bool _deadBox;
        private float _deadSeen = -1f;
        private static Texture2D _px;
        private static GUIStyle _h1, _txt, _btn, _btn2, _small;
        private static float _k = -1f;
        private static readonly Color Gold = new Color(0.93f, 0.72f, 0.30f, 1f);
        private static readonly Color Red = new Color(0.78f, 0.20f, 0.18f, 1f);
        private static readonly Color Panel = new Color(0.075f, 0.082f, 0.09f, 0.97f);

        private void OnGUI()
        {
            if (Plugin.IsHeadless || (!_deadBox && !_hostBox)) return;
            try
            {
                var k = Mathf.Clamp(UnityEngine.Screen.height / 1080f, 0.7f, 2f);
                Styles(k);
                GUI.depth = -2000;
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
                if (_hostBox) DrawHostBox(k);
                else if (_deadBox) DrawDeadBox(k);
            }
            catch
            {
                // a box is only an offer
            }
        }

        private void DrawDeadBox(float k)
        {
            var box = Box(k, 640f, 250f, Red);
            GUI.Label(new Rect(box.x, box.y + 20f * k, box.width, 40f * k), "KILLED WHILE YOU WERE AWAY", _h1);
            GUI.Label(new Rect(box.x + 30f * k, box.y + 70f * k, box.width - 60f * k, 70f * k),
                "Your character died before your REJOIN. Your gear stayed on your body.", _txt);
            if (GUI.Button(new Rect(box.x + (box.width - 360f * k) / 2f, box.y + 150f * k, 360f * k, 52f * k), "GO TO RAID SUMMARY", _btn))
            {
                _deadBox = false;
                LeaveDead();
            }
            GUI.Label(new Rect(box.x, box.y + 212f * k, box.width, 26f * k), $"(the same as Fika's leave key: {ExtractKey()})", _small);
        }

        private void DrawHostBox(float k)
        {
            var box = Box(k, 700f, 290f, Gold);
            var menu = HostLostMenu.Available;
            string title, text;
            if (_hostClosed)
            {
                title = "CONNECTION TO THE HOST CLOSED";
                text = menu
                    ? "The connection to the raid host is gone. Go back to the menu: your raid is kept. REJOIN if the host is still in the raid, or LEAVE (free if the host crashed)."
                    : "The connection to the raid host is gone. Close the game and start it again: REJOIN if the host is still in the raid, or LEAVE (free if the host crashed).";
            }
            else
            {
                title = "LOST CONNECTION TO THE HOST";
                text = $"Nothing received from the raid host for {_hostSilentSeconds} seconds. It may come back by itself: WAIT. " +
                       (menu ? "BACK TO MENU keeps your raid: REJOIN it from the menu, or LEAVE (free if the host crashed)."
                             : "CLOSE GAME keeps your raid: REJOIN it at the next start, or LEAVE (free if the host crashed).");
            }
            GUI.Label(new Rect(box.x, box.y + 20f * k, box.width, 40f * k), title, _h1);
            GUI.Label(new Rect(box.x + 30f * k, box.y + 68f * k, box.width - 60f * k, 110f * k), text, _txt);
            var by = box.y + 190f * k;
            var leaveText = menu ? "BACK TO MENU" : "CLOSE GAME";
            Rect leaveRect;
            if (_hostClosed)
            {
                leaveRect = new Rect(box.x + (box.width - 360f * k) / 2f, by, 360f * k, 52f * k);
            }
            else
            {
                var bw = (box.width - 30f * k * 2 - 18f * k) / 2f;
                if (GUI.Button(new Rect(box.x + 30f * k, by, bw, 52f * k), "WAIT", _btn2))
                {
                    _hostBox = false;
                    _hostSnoozeUntil = Time.unscaledTime + 15f;
                    ReleaseCursor();
                    Plugin.Log.LogInfo("Lost host: the player chose WAIT.");
                    return;
                }
                leaveRect = new Rect(box.x + 30f * k + bw + 18f * k, by, bw, 52f * k);
            }
            if (GUI.Button(leaveRect, leaveText, _btn))
            {
                if (menu && HostLostMenu.Leave())
                {
                    _hostBox = false;
                    _hostClosed = false;
                    return;
                }
                Plugin.Log.LogWarning("Raid host gone: the player chose CLOSE GAME.");
                Application.Quit();
            }
            GUI.Label(new Rect(box.x, box.y + 252f * k, box.width, 26f * k),
                menu ? "Your raid is not ended: nothing is lost by going back to the menu." : "CLOSE GAME = the same as Alt+F4", _small);
        }

        private static Rect Box(float k, float w0, float h0, Color edge)
        {
            var w = w0 * k;
            var h = h0 * k;
            var box = new Rect((UnityEngine.Screen.width - w) / 2f, UnityEngine.Screen.height * 0.62f - h / 2f, w, h);
            Fill(new Rect(box.x - 2, box.y - 2, w + 4, h + 4), new Color(edge.r, edge.g, edge.b, 0.7f));
            Fill(box, Panel);
            Fill(new Rect(box.x, box.y, w, 5f * k), edge);
            return box;
        }

        // Fika's own raid result for this player is "killed" (not downed, not alive)
        private static bool KilledInRaid()
        {
            try
            {
                return CoopHandler.TryGetCoopHandler(out var handler) && handler.LocalGameInstance != null
                       && handler.LocalGameInstance.ExitStatus == ExitStatus.Killed;
            }
            catch
            {
                return false;
            }
        }

        // Exactly what Fika's leave key does for a joined player (CoopHandler.ProcessQuitting) - only for a killed character.
        private static void LeaveDead()
        {
            try
            {
                if (!CoopHandler.TryGetCoopHandler(out var handler) || handler.LocalGameInstance == null || handler.MyPlayer == null) return;
                if (!KilledInRaid())
                {
                    Plugin.Log.LogInfo("GO TO RAID SUMMARY ignored: the character is not dead (raid result: " + handler.LocalGameInstance.ExitStatus + ").");
                    return;
                }
                AccessTools.Field(typeof(CoopHandler), "_requestQuitGame")?.SetValue(handler, true);
                var game = handler.LocalGameInstance;
                Plugin.Log.LogInfo("Killed while away: GO TO RAID SUMMARY pressed.");
                game.Stop(handler.MyPlayer.ProfileId, game.ExitStatus, game.ExitLocation, 0f);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("GO TO RAID SUMMARY failed (Fika's leave key still works): " + ex.Message);
            }
        }

        private static string ExtractKey()
        {
            try { return Fika.Core.FikaPlugin.Instance.Settings.ExtractKey.Value.ToString(); }
            catch { return "F8"; }
        }

        private static void Fill(Rect r, Color c)
        {
            if (_px == null)
            {
                _px = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
                _px.SetPixel(0, 0, Color.white);
                _px.Apply();
            }
            var old = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, _px);
            GUI.color = old;
        }

        private static Texture2D Tex(Color c)
        {
            var t = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        private static void Styles(float k)
        {
            var lost = _btn == null || _btn.normal.background == null || _btn2 == null || _btn2.normal.background == null;
            if (Mathf.Abs(_k - k) < 0.01f && !lost) return;
            _k = k;
            int S(float px) => Mathf.Max(10, Mathf.RoundToInt(px * k));
            GUIStyle Label(int size, Color color, FontStyle font)
            {
                var s = new GUIStyle(GUI.skin.label) { fontSize = size, fontStyle = font, alignment = TextAnchor.UpperCenter, wordWrap = true };
                s.normal.textColor = color;
                return s;
            }
            GUIStyle Btn(Color text, Color bg, Color hover)
            {
                var s = new GUIStyle(GUI.skin.button) { fontSize = S(18), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
                s.normal.background = Tex(bg);
                s.hover.background = Tex(hover);
                s.active.background = Tex(hover);
                s.normal.textColor = s.hover.textColor = s.active.textColor = text;
                return s;
            }
            _h1 = Label(S(27), Gold, FontStyle.Bold);
            _txt = Label(S(17), new Color(0.88f, 0.88f, 0.86f, 1f), FontStyle.Normal);
            _small = Label(S(13), new Color(0.70f, 0.70f, 0.68f, 0.9f), FontStyle.Normal);
            _btn = Btn(Color.white, new Color(0.62f, 0.15f, 0.13f, 1f), new Color(0.78f, 0.20f, 0.18f, 1f));
            _btn2 = Btn(new Color(0.08f, 0.07f, 0.05f, 1f), Gold, new Color(1f, 0.82f, 0.42f, 1f));
        }

        // ---------------- server part ----------------

        private static void Report()
        {
            var body = JsonConvert.SerializeObject(new { Version = Plugin.ModVersion, Off = Plugin.SwitchedOff, Headless = Plugin.IsHeadless });
            Task.Run(async () =>
            {
                try { await RequestHandler.PostJsonAsync(ServerPart.Route + "report", body); }
                catch (Exception ex) { Plugin.Log.LogInfo("Could not tell the server part this PC's settings (" + ex.GetBaseException().Message + ")."); }
            });
        }

        private void AskAboutTeammates()
        {
            var ids = new HashSet<string>();
            string mine = null;
            try
            {
                mine = Singleton<GameWorld>.Instance?.MainPlayer?.ProfileId;
                if (CoopHandler.TryGetCoopHandler(out var coop) && coop.HumanPlayers != null)
                    foreach (var p in coop.HumanPlayers)
                        if (p != null && !string.IsNullOrEmpty(p.ProfileId)) ids.Add(p.ProfileId);
                if (!FikaBackendUtils.IsServer && !string.IsNullOrEmpty(FikaBackendUtils.GroupId)) ids.Add(FikaBackendUtils.GroupId);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogInfo("Teammate check skipped: " + ex.Message);
                return;
            }
            if (mine != null) ids.Remove(mine);
            if (ids.Count == 0) return;

            var body = JsonConvert.SerializeObject(new { Ids = ids.ToArray() });
            Task.Run(async () =>
            {
                try
                {
                    var answer = JObject.Parse(await RequestHandler.PostJsonAsync(ServerPart.Route + "peers", body));
                    var lines = new List<string>();
                    if (answer["peers"] is JArray peers)
                    {
                        foreach (var p in peers.OfType<JObject>())
                        {
                            var who = p.Value<bool?>("headless") == true ? "The headless host" : p.Value<string>("name") ?? "A teammate";
                            if (p.Value<bool?>("found") != true)
                            {
                                lines.Add($"{who}: no Grove Coop Fixes {Plugin.ModVersion} found (missing or an older version)");
                                continue;
                            }
                            var version = p.Value<string>("version");
                            if (version != Plugin.ModVersion) lines.Add($"{who}: Grove Coop Fixes {version} (you have {Plugin.ModVersion})");
                            var off = (p["off"] as JArray)?.Select(x => x.ToString()).Where(x => x.Length > 0).ToList() ?? new List<string>();
                            if (off.Count > 0) lines.Add($"{who}: {string.Join(", ", off)} OFF");
                        }
                    }
                    if (lines.Count == 0)
                    {
                        Plugin.Log.LogInfo($"Teammate check: all {ids.Count} other PC(s) in this raid have the same Grove Coop Fixes settings.");
                        return;
                    }
                    Plugin.Log.LogInfo("Teammate check: " + string.Join(" | ", lines));
                    var text = "Grove Coop Fixes - not the same for everyone in this raid:\n" + string.Join("\n", lines.Take(4)) + (lines.Count > 4 ? $"\n(+{lines.Count - 4} more in the log)" : "");
                    _main.Enqueue(() => Show(text, true));
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogInfo("Teammate check skipped: " + ex.GetBaseException().Message);
                }
            });
        }

        // ---------------- helpers ----------------

        private static EEftScreenType Screen()
        {
            try { return EftScreenManager.Instance?.CurrentScreenController?.ScreenType ?? EEftScreenType.None; }
            catch { return EEftScreenType.None; }
        }
    }
}
