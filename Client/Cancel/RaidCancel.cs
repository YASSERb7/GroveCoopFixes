using System;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.Communications;
using Fika.Core.Main.GameMode;
using Fika.Core.Main.Utils;
using Fika.Core.Networking;
using Fika.Core.Networking.Http;
using Fika.Core.Networking.Models;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace GroveCoopFixes
{
    // CANCEL RAID (needs the server part) - any player can cancel a raid while it loads, until START is pressed.
    // One cancel ends the raid for EVERYONE in it (players back to the main menu, the headless restarts like after every
    // raid), with no loss and no rejoin: nothing of a raid is saved before START, so the gear simply stays as it was.
    //  - The server is the referee: every PC asks it once a second while the raid loads; the raid host asks it before it
    //    lets START through, so a raid is either cancelled or started, never both.
    //  - Players: the game goes straight back to the main menu (no game restart). Never through the game's raid end (that
    //    would count as "left the raid" = gear lost). Instead:
    //      map still loading -> Fika's raid creation is skipped (no raid was opened on the server yet);
    //      waiting for START -> Fika's waiting loops are frozen, the raid objects cleaned like Fika's own raid end, the
    //      profile is read again from the server, then the game's "matching failed" path unloads the map and shows the
    //      menu (no session-end screens, no save).
    //  - Headless: closes; the Fika Headless Manager starts it again (as after every raid).
    // The button can be moved / resized in F12 (Grove Coop Fixes > Cancel raid).
    internal static class RaidCancel
    {
        private enum Cancel { None, Pending, TearingDown, Done }

        internal static bool Enabled;
        private static bool _headless;

        // per raid (reset when the game starts loading a raid)
        private static bool _loading;
        private static bool _started;
        private static Cancel _state = Cancel.None;
        private static string _by = "";
        private static float _cancelAt;
        private static bool _freeze;
        private static bool _parked;
        private static bool _createSkipped;
        private static bool _gameCreated;
        private static object _approved;          // the controller whose START the server allowed
        private static bool _asking;
        private static float _suppressErrorsUntil;
        private static bool _serverOff;           // the server owner switched CANCEL RAID off

        // UI (players)
        private static bool _confirm;
        private static bool _sending;
        private static string _toast = "";
        private static float _toastUntil;
        private static float _bannerUntil;

        private static volatile bool _polling;
        private static volatile string _polled;     // "cancelled|<by>" / "started" / "off" from the worker thread

        private static MethodInfo _raidStartedSetter;

        public static bool Apply(Harmony harmony, bool headless)
        {
            _headless = headless;
            var matching = AccessTools.Method(typeof(TarkovApplication), "LocalGameMatching");
            _raidStartedSetter = AccessTools.PropertySetter(typeof(BaseGameController), "RaidStarted");
            var hostStart = LoopOf(typeof(HostGameController), "WaitForHostToStart");
            var clientStart = LoopOf(typeof(ClientGameController), "WaitForHostToStart");
            var clientLoad = LoopOf(typeof(ClientGameController), "WaitForHostToLoad");
            var create = AccessTools.Method(AccessTools.TypeByName("Fika.Core.Main.Patches.LocalGame.TarkovApplication_LocalGameCreator_Patch"), "CreateFikaGame");
            var handleError = AccessTools.Method(typeof(TarkovApplication), "HandleError", new[] { typeof(string), typeof(Exception) });

            var missing = matching == null ? "TarkovApplication.LocalGameMatching" : _raidStartedSetter == null ? "BaseGameController.RaidStarted"
                : hostStart == null ? "HostGameController.WaitForHostToStart" : clientStart == null ? "ClientGameController.WaitForHostToStart"
                : clientLoad == null ? "ClientGameController.WaitForHostToLoad" : create == null ? "Fika CreateFikaGame"
                : handleError == null ? "TarkovApplication.HandleError" : null;
            if (missing != null)
            {
                Plugin.Log.LogWarning($"Cancel raid: {missing} not found (game or Fika changed) - off.");
                return false;
            }

            harmony.Patch(matching, prefix: new HarmonyMethod(typeof(RaidCancel), nameof(MatchingPrefix)));
            harmony.Patch(_raidStartedSetter, prefix: new HarmonyMethod(typeof(RaidCancel), nameof(RaidStartedPrefix)));
            var loop = new HarmonyMethod(typeof(RaidCancel), nameof(LoopPrefix));
            harmony.Patch(hostStart, prefix: loop);
            harmony.Patch(clientStart, prefix: loop);
            harmony.Patch(clientLoad, prefix: loop);
            harmony.Patch(create, prefix: new HarmonyMethod(typeof(RaidCancel), nameof(CreatePrefix)));
            harmony.Patch(handleError, prefix: new HarmonyMethod(typeof(RaidCancel), nameof(HandleErrorPrefix)));
            Enabled = true;
            return true;
        }

        private static MethodBase LoopOf(Type type, string method)
        {
            var m = AccessTools.Method(type, method);
            var sm = m?.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType;
            return sm == null ? null : AccessTools.Method(sm, "MoveNext");
        }

        // ---------------- patches ----------------

        // A raid starts loading on this PC.
        private static void MatchingPrefix(bool inTransition)
        {
            _loading = Enabled && !inTransition;
            _started = false;
            _state = Cancel.None;
            _by = "";
            _freeze = false;
            _parked = false;
            _createSkipped = false;
            _gameCreated = false;
            _approved = null;
            _asking = false;
            _confirm = false;
            _sending = false;
            _polled = null;
            _serverOff = false;
            try { ServerPart.Check(); } catch { /* asked again next raid */ }
        }

        // Fika's waiting loops: frozen once the raid is cancelled here (the raid's start code never runs again).
        private static bool LoopPrefix()
        {
            if (!_freeze) return true;
            _parked = true;
            return false;
        }

        // Fika is about to create the raid (map loaded). Cancelled meanwhile = skip it: nothing was opened anywhere yet.
        private static bool CreatePrefix(ref Task __result)
        {
            _gameCreated = true;
            if (_state != Cancel.Pending || _headless) return true;
            _createSkipped = true;
            __result = Task.CompletedTask;
            Plugin.Log.LogInfo("Cancel raid: the raid was not created (cancelled while the map was loading).");
            return false;
        }

        // START: the raid host lets the raid start only once the server agrees (it may have been cancelled a moment ago).
        private static bool RaidStartedPrefix(object __instance, bool value)
        {
            try
            {
                if (!value || !_loading) return true;
                if (!FikaBackendUtils.IsServer)
                {
                    _started = true;
                    return true;
                }
                if (ReferenceEquals(_approved, __instance)) return true;
                if (_state != Cancel.None) return false;          // cancelled: START does nothing
                if (ServerPart.Missing) return true;              // no referee on this server: plain Fika
                var raid = RaidId();
                if (string.IsNullOrEmpty(raid)) return true;
                if (_asking) return false;
                _asking = true;
                var controller = __instance;
                Task.Run(async () =>
                {
                    string by = null;
                    try
                    {
                        var request = SPT.Common.Http.RequestHandler.PostJsonAsync(ServerPart.Route + "startraid", Body(raid));
                        if (await Task.WhenAny(request, Task.Delay(4000)) == request)
                        {
                            var answer = JObject.Parse(await request);
                            if (answer.Value<bool?>("cancelled") == true) by = answer.Value<string>("by") ?? "A player";
                        }
                        else Plugin.Log.LogWarning("Cancel raid: the server did not answer the START check in 4 s - the raid starts.");
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.LogWarning("Cancel raid: START check failed (the raid starts): " + ex.Message);
                    }
                    Main(() =>
                    {
                        _asking = false;
                        if (by != null)
                        {
                            OnCancelled(by);
                            return;
                        }
                        _approved = controller;
                        _started = true;
                        try { _raidStartedSetter.Invoke(controller, new object[] { true }); }
                        catch (Exception ex) { Plugin.Log.LogError("Cancel raid: could not start the raid after the check: " + ex); }
                    });
                });
                return false;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Cancel raid: START check skipped: " + ex.Message);
                return true;
            }
        }

        // The cancelled raid's left-over loading code may still fail; that is not an error the player should see.
        private static bool HandleErrorPrefix(string matchingName, Exception e)
        {
            if (Time.unscaledTime > _suppressErrorsUntil) return true;
            Plugin.Log.LogInfo($"Cancel raid: error of the cancelled raid ignored ({matchingName}): {e?.GetBaseException().Message}");
            return false;
        }

        // ---------------- loop ----------------

        private static readonly System.Collections.Concurrent.ConcurrentQueue<Action> Queue = new System.Collections.Concurrent.ConcurrentQueue<Action>();

        private static void Main(Action a) => Queue.Enqueue(a);

        public static IEnumerator Run()
        {
            var wait = new WaitForSecondsRealtime(0.25f);
            var nextPoll = 0f;
            while (true)
            {
                yield return wait;
                try
                {
                    while (Queue.TryDequeue(out var a))
                    {
                        try { a(); }
                        catch (Exception ex) { Plugin.Log.LogError("Cancel raid step failed: " + ex); }
                    }
                    Tick(ref nextPoll);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("Cancel raid check failed: " + ex.Message);
                }
            }
        }

        private static void Tick(ref float nextPoll)
        {
            if (!_loading) return;

            if (_state == Cancel.None)
            {
                if (!_started && LocalRaidStarted()) _started = true;
                if (_started) return;

                var polled = _polled;
                if (polled != null)
                {
                    _polled = null;
                    if (polled.StartsWith("cancelled|", StringComparison.Ordinal)) OnCancelled(polled.Substring(10));
                    else if (polled == "started") _started = true;
                    else if (polled == "off") _serverOff = true;
                    return;
                }
                if (_polling || Time.unscaledTime < nextPoll || !ServerPart.Available) return;
                var raid = RaidId();
                if (string.IsNullOrEmpty(raid)) return;
                nextPoll = Time.unscaledTime + 1f;
                _polling = true;
                Task.Run(async () =>
                {
                    try
                    {
                        var answer = JObject.Parse(await SPT.Common.Http.RequestHandler.PostJsonAsync(ServerPart.Route + "cancelstate", Body(raid)));
                        var state = answer.Value<string>("state");
                        if (state == "cancelled") _polled = "cancelled|" + (answer.Value<string>("by") ?? "A player");
                        else if (state == "started") _polled = "started";
                        else if (state == "off") _polled = "off";
                    }
                    catch
                    {
                        // next second
                    }
                    finally
                    {
                        _polling = false;
                    }
                });
                return;
            }

            if (_state != Cancel.Pending || _headless) return;

            // Players: leave as soon as the raid's loading code is parked somewhere safe.
            var waited = Time.unscaledTime - _cancelAt;
            var hostDelay = FikaBackendUtils.IsServer ? 3f : 0f;   // the host goes last, so the others are not "disconnected" first
            if (waited < hostDelay) return;
            if (_createSkipped || (_gameCreated && _parked) || waited > (_gameCreated ? 20f : 150f))
            {
                _state = Cancel.TearingDown;
                Teardown().ContinueWith(t =>
                {
                    if (t.IsFaulted) Plugin.Log.LogError("Cancel raid: leaving the raid failed: " + t.Exception?.GetBaseException());
                });
            }
        }

        private static bool LocalRaidStarted()
        {
            try
            {
                return Singleton<IFikaGame>.Instantiated && Singleton<IFikaGame>.Instance.GameController != null && Singleton<IFikaGame>.Instance.GameController.RaidStarted;
            }
            catch
            {
                return false;
            }
        }

        // ---------------- cancel ----------------

        private static void PressCancel()
        {
            var raid = RaidId();
            if (_sending || string.IsNullOrEmpty(raid)) return;
            _sending = true;
            Task.Run(async () =>
            {
                string by = null, refused = null;
                try
                {
                    var answer = JObject.Parse(await SPT.Common.Http.RequestHandler.PostJsonAsync(ServerPart.Route + "cancel", Body(raid)));
                    if (answer.Value<bool?>("ok") == true) by = answer.Value<string>("by") ?? MyName();
                    else
                    {
                        var reason = answer.Value<string>("reason");
                        if (reason == "off") _serverOff = true;
                        refused = reason == "started" ? "Too late: the raid has already started." : reason == "off" ? "Cancelling raids is switched off on the server." : "The raid could not be cancelled.";
                    }
                }
                catch (Exception ex)
                {
                    refused = "The server could not be reached - the raid was not cancelled.";
                    Plugin.Log.LogWarning("Cancel raid request failed: " + ex.Message);
                }
                Main(() =>
                {
                    _sending = false;
                    _confirm = false;
                    if (by != null) OnCancelled(by);
                    else Toast(refused);
                });
            });
        }

        private static void OnCancelled(string by)
        {
            if (_state != Cancel.None) return;
            _state = Cancel.Pending;
            _by = string.IsNullOrEmpty(by) ? "A player" : by;
            _cancelAt = Time.unscaledTime;
            _confirm = false;
            Plugin.Log.LogWarning($"Cancel raid: the raid was cancelled by {_by} before START - leaving it (nothing lost).");

            if (_headless)
            {
                try { HeadlessCrash.DeleteMarker(); } catch (Exception ex) { Plugin.Log.LogWarning("Cancel raid: " + ex.Message); }
                Task.Run(async () =>
                {
                    await Task.Delay(5000);   // the players leave first
                    Main(() =>
                    {
                        if (HeadlessRestart.ManagerRunning())
                            Plugin.Log.LogInfo("Cancel raid: closing the headless (the Fika Headless Manager starts it again).");
                        else
                            HeadlessRestart.StartAfterExit();
                        Application.Quit();
                    });
                });
                return;
            }

            _freeze = true;
            _suppressErrorsUntil = Time.unscaledTime + 240f;
            _bannerUntil = float.MaxValue;
            try
            {
                NotificationManager.DisplayMessageNotification($"Raid cancelled by {_by}. Nothing was lost - back to the main menu.", ENotificationDurationType.Long, ENotificationIconType.Alert, null);
            }
            catch
            {
                // the banner says it too
            }
        }

        private static async Task Teardown()
        {
            var app = SPT.Reflection.Utils.ClientAppUtils.GetMainApp();
            var session = app?.Session;
            var raid = RaidId();
            var profileId = session?.Profile?.Id ?? FikaBackendUtils.Profile?.ProfileId ?? "";
            Plugin.Log.LogInfo($"Cancel raid: leaving ({(_createSkipped ? "map loaded, raid never created" : _parked ? "waiting for START" : "loading")}).");

            // Like Fika's own raid end, without saving anything.
            var game = Singleton<IFikaGame>.Instantiated ? Singleton<IFikaGame>.Instance as CoopGame : null;
            if (game != null)
            {
                Step("Fika leave", () => FikaRequestHandler.RaidLeave(new PlayerLeftRequest(FikaBackendUtils.Profile?.ProfileId ?? profileId)));
                Step("players", () => game.CleanUp());
                Step("coop handler", () =>
                {
                    var handler = game.GameController?.CoopHandler;
                    if (handler != null) UnityEngine.Object.Destroy(handler);
                });
                Step("status", () => AccessTools.PropertySetter(typeof(AbstractGame), "Status")?.Invoke(game, new object[] { GameStatus.Stopped }));
            }
            else
            {
                Step("Fika state", FikaBackendUtils.CleanUpVariables);
            }

            try { await SPT.Common.Http.RequestHandler.PostJsonAsync(ServerPart.Route + "cancelack", Body(raid)); }
            catch (Exception ex) { Plugin.Log.LogWarning("Cancel raid: server not told (the raid lock frees itself): " + ex.Message); }

            if (session != null)
            {
                try
                {
                    await session.GetProfiles();
                    await DataPrepareOperation.SelectProfile(session);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("Cancel raid: profile reload failed: " + ex.Message);
                }
            }

            Step("job mode", () => { if (Singleton<Diz.Jobs.JobScheduler>.Instantiated) Singleton<Diz.Jobs.JobScheduler>.Instance.SetForceMode(false); });
            _state = Cancel.Done;
            _loading = false;
            _bannerUntil = Time.unscaledTime + 25f;

            if (app == null || session == null)
            {
                Plugin.Log.LogError("Cancel raid: game application not found - please restart the game.");
                return;
            }
            // Fika's raid creation switches the game's notifications off; when it was skipped (map loaded, raid never
            // created) they are still on and OnGameEnd's NotificationManager.Activate() throws, which stops the way back
            // to the menu. Already off (waiting for START) = nothing to do.
            try
            {
                if (Singleton<NotificationManager>.Instantiated && Singleton<NotificationManager>.Instance.Activated)
                    Singleton<NotificationManager>.Instance.Deactivate();
            }
            catch (Exception e) { Plugin.Log.LogWarning("Cancel raid: could not switch the notifications off (" + e.Message + ")"); }
            var location = app._raidSettings?.SelectedLocation;
            app.OnGameEnd(profileId, session.ProfileOfPet, location, new Result<ExitStatus, TimeSpan, EFT.Utilities.ClientMetrics> { Error = "Raid cancelled" });
            Plugin.Log.LogInfo("Cancel raid: back to the main menu.");

            // Fika's network part normally goes with the raid map; make sure it is gone once the menu is back.
            await Task.Delay(15000);
            Main(() =>
            {
                if (_loading) return;   // a new raid is already loading
                try
                {
                    if (Singleton<IFikaNetworkManager>.Instantiated)
                    {
                        NetManagerUtils.DestroyNetManager(FikaBackendUtils.IsServer);
                        Plugin.Log.LogInfo("Cancel raid: left-over Fika network part closed.");
                    }
                }
                catch (Exception ex) { Plugin.Log.LogWarning("Cancel raid: network clean-up: " + ex.Message); }
            });
        }

        private static void Step(string what, Action a)
        {
            try { a(); }
            catch (Exception ex) { Plugin.Log.LogWarning($"Cancel raid: {what} step failed (continuing): {ex.Message}"); }
        }

        // ---------------- helpers ----------------

        private static string RaidId()
        {
            try { return FikaBackendUtils.GroupId ?? ""; }
            catch { return ""; }
        }

        private static string Body(string raid) => new JObject { ["Raid"] = raid }.ToString();

        private static string MyName()
        {
            try { return FikaBackendUtils.Profile?.Nickname ?? "You"; }
            catch { return "You"; }
        }

        private static void Toast(string text)
        {
            _toast = text ?? "";
            _toastUntil = Time.unscaledTime + 6f;
        }

        private static bool CanCancel()
        {
            if (_headless || !Enabled || _serverOff || !_loading || _started || _state != Cancel.None) return false;
            if (!ServerPart.Available || !ServerPart.CancelRaid || !Settings.CancelButton.Value) return false;
            if (FikaBackendUtils.IsReconnect || FikaBackendUtils.IsSpectator) return false;
            return !string.IsNullOrEmpty(RaidId());
        }

        // ---------------- drawing (players) ----------------

        private static Texture2D _px;
        private static GUIStyle _btn, _cap, _bannerCap, _h1, _txt, _yes, _no, _toastStyle, _bigRed;
        private static float _k = -1f, _kb = -1f;

        private static readonly Color Gold = new Color(0.93f, 0.72f, 0.30f, 1f);
        private static readonly Color Red = new Color(0.78f, 0.20f, 0.18f, 1f);
        private static readonly Color Panel = new Color(0.075f, 0.082f, 0.09f, 0.97f);

        private static void Fill(Rect r, Color c)
        {
            if (_px == null)
            {
                _px = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave }; // survives the asset unloading of map loading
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
            var t = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave }; // map loading unloads unused assets
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        private static GUIStyle Label(int size, Color color, FontStyle font, TextAnchor anchor)
        {
            var s = new GUIStyle(GUI.skin.label) { fontSize = size, fontStyle = font, alignment = anchor, wordWrap = true };
            s.normal.textColor = color;
            return s;
        }

        private static GUIStyle Btn(int size, Color text, Color bg, Color hover)
        {
            var s = new GUIStyle(GUI.skin.button) { fontSize = size, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            s.normal.background = Tex(bg);
            s.hover.background = Tex(hover);
            s.active.background = Tex(hover);
            s.normal.textColor = text;
            s.hover.textColor = text;
            s.active.textColor = text;
            return s;
        }

        // k = screen scale (confirm box, banner); kb = button scale (screen scale x the "Size" setting)
        private static void Styles(float k, float kb)
        {
            var lost = _btn == null || _btn.normal.background == null || _yes == null || _yes.normal.background == null
                       || _no == null || _no.normal.background == null;
            if (Mathf.Abs(_k - k) < 0.01f && Mathf.Abs(_kb - kb) < 0.01f && !lost) return;
            _k = k;
            _kb = kb;
            int S(float px) => Mathf.Max(10, Mathf.RoundToInt(px * k));
            int B(float px) => Mathf.Max(8, Mathf.RoundToInt(px * kb));
            _btn = Btn(B(19), new Color(1f, 0.30f, 0.26f, 1f), new Color(0.07f, 0.07f, 0.08f, 0.95f), new Color(0.18f, 0.07f, 0.07f, 1f));
            _btn.hover.textColor = new Color(1f, 0.45f, 0.40f, 1f);
            _btn.active.textColor = new Color(1f, 0.45f, 0.40f, 1f);
            _cap = Label(B(13), new Color(0.80f, 0.80f, 0.78f, 0.9f), FontStyle.Normal, TextAnchor.UpperCenter);
            _bannerCap = Label(S(13), new Color(0.80f, 0.80f, 0.78f, 0.9f), FontStyle.Normal, TextAnchor.UpperCenter);
            _h1 = Label(S(28), Gold, FontStyle.Bold, TextAnchor.MiddleCenter);
            _bigRed = Label(S(34), new Color(0.95f, 0.36f, 0.32f, 1f), FontStyle.Bold, TextAnchor.MiddleCenter);
            _txt = Label(S(17), new Color(0.88f, 0.88f, 0.86f, 1f), FontStyle.Normal, TextAnchor.UpperCenter);
            _yes = Btn(S(17), Color.white, new Color(0.62f, 0.15f, 0.13f, 1f), new Color(0.78f, 0.20f, 0.18f, 1f));
            _no = Btn(S(17), new Color(0.08f, 0.07f, 0.05f, 1f), Gold, new Color(1f, 0.82f, 0.42f, 1f));
            _toastStyle = Label(S(17), Color.white, FontStyle.Bold, TextAnchor.MiddleCenter);
        }

        public static void OnGUI()
        {
            if (_headless || !Enabled) return;
            var showButton = CanCancel();
            var showBanner = Time.unscaledTime < _bannerUntil && _by.Length > 0;
            var showToast = Time.unscaledTime < _toastUntil;
            if (!showButton && !showBanner && !showToast && !_confirm) return;

            var k = Mathf.Clamp(Screen.height / 1080f, 0.7f, 2f);
            var kb = k * Mathf.Clamp(Settings.CancelSize.Value, 50, 200) / 100f;
            Styles(k, kb);
            GUI.depth = -2000;

            if (showBanner)
            {
                DrawBanner(k);
                return;
            }

            if (showButton && !_confirm)
            {
                // F12 position (% of the screen) - always kept fully on screen
                var w = 300f * kb;
                var h = 56f * kb;
                var capGap = 6f * kb;
                var capH = 26f * kb;
                var x = Mathf.Clamp(Settings.CancelX.Value / 100f * Screen.width, 2f, Mathf.Max(2f, Screen.width - w - 2f));
                var y = Mathf.Clamp(Settings.CancelY.Value / 100f * Screen.height, 2f, Mathf.Max(2f, Screen.height - h - capGap - capH - 2f));
                var r = new Rect(x, y, w, h);
                var cap = new Rect(r.x, r.yMax + capGap, r.width, capH);
                Fill(new Rect(r.x - 2f, r.y - 2f, r.width + 4f, r.height + 4f), Red);
                Fill(cap, Panel);
                if (GUI.Button(r, "CANCEL RAID", _btn)) _confirm = true;
                GUI.Label(cap, "Before START only - nothing is lost", _cap);
            }

            if (_confirm)
            {
                if (!showButton) _confirm = false;
                else DrawConfirm(k);
            }

            if (showToast)
            {
                var t = new Rect((Screen.width - 620f * k) / 2f, Screen.height * 0.18f, 620f * k, 54f * k);
                Fill(t, new Color(0.10f, 0.10f, 0.11f, 0.95f));
                Fill(new Rect(t.x, t.y, 5f * k, t.height), Gold);
                GUI.Label(t, _toast, _toastStyle);
            }
        }

        private static void DrawConfirm(float k)
        {
            Fill(new Rect(0, 0, Screen.width, Screen.height), new Color(0f, 0f, 0f, 0.6f));
            var w = 660f * k;
            var h = 300f * k;
            var box = new Rect((Screen.width - w) / 2f, (Screen.height - h) / 2f, w, h);
            Fill(new Rect(box.x - 2, box.y - 2, w + 4, h + 4), new Color(Red.r, Red.g, Red.b, 0.7f));
            Fill(box, Panel);
            Fill(new Rect(box.x, box.y, w, 5f * k), Red);
            GUI.Label(new Rect(box.x, box.y + 22f * k, w, 40f * k), "Cancel this raid for everyone?", _h1);
            GUI.Label(new Rect(box.x + 34f * k, box.y + 78f * k, w - 68f * k, 110f * k),
                "Every player in this raid goes back to the main menu.\nNothing is lost: your gear and money stay as they were.\nA raid cannot be cancelled after START.", _txt);
            var bw = (w - 34f * k * 2 - 18f * k) / 2f;
            var by = box.y + h - 82f * k;
            if (_sending)
            {
                GUI.Label(new Rect(box.x, by, w, 50f * k), "Cancelling...", _h1);
                return;
            }
            if (GUI.Button(new Rect(box.x + 34f * k, by, bw, 52f * k), "NO, KEEP LOADING", _no)) _confirm = false;
            else if (GUI.Button(new Rect(box.x + 34f * k + bw + 18f * k, by, bw, 52f * k), "YES, CANCEL THE RAID", _yes)) PressCancel();
        }

        private static void DrawBanner(float k)
        {
            var w = 720f * k;
            var h = 190f * k;
            var box = new Rect((Screen.width - w) / 2f, Screen.height * 0.30f, w, h);
            Fill(new Rect(box.x - 2, box.y - 2, w + 4, h + 4), new Color(Gold.r, Gold.g, Gold.b, 0.6f));
            Fill(box, Panel);
            Fill(new Rect(box.x, box.y, w, 5f * k), Red);
            GUI.Label(new Rect(box.x, box.y + 22f * k, w, 46f * k), "RAID CANCELLED", _bigRed);
            GUI.Label(new Rect(box.x + 24f * k, box.y + 78f * k, w - 48f * k, 34f * k), _by + " cancelled the raid before it started.", _txt);
            var after = _state == Cancel.Done ? "Nothing was lost. You can start a new raid." : "Nothing was lost. Going back to the main menu...";
            GUI.Label(new Rect(box.x + 24f * k, box.y + 116f * k, w - 48f * k, 34f * k), after, _bannerCap);
        }
    }
}
