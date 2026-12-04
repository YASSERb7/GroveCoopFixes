using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Comfort.Common;
using Diz.Jobs;
using EFT;
using EFT.Bots;
using EFT.Communications;
using EFT.UI;
using EFT.UI.Screens;
using Fika.Core.Main.Utils;
using Fika.Core.Networking.Http;
using Fika.Core.UI.Custom;
using Fika.Core.UI.Models;
using HarmonyLib;
using JsonType;
using Newtonsoft.Json.Linq;
using SPT.Common.Http;
using SPT.Reflection.Utils;
using TMPro;
using UnityEngine;

namespace GroveCoopFixes
{
    // REJOIN / LEAVE screen after a crash (needs the server part).
    // A player whose game crashed or closed during a raid (or who lost the host) gets, in the main menu, the game's own
    // reconnect screen: REJOIN or LEAVE. Traders, hideout, stash/inventory and starting another raid wait until one of them
    // is chosen (the server refuses them meanwhile, so nothing can be duplicated).
    //  REJOIN: a raid hosted on a player's PC that Raid Recovery saved -> Raid Recovery resumes it (if installed);
    //          otherwise Fika's own reconnect into the host's raid (headless or friend), if the player is still in it alive.
    //  LEAVE (confirmed): with the server setting LeavePenalty on (default), it costs the same as dying in the raid (SPT's
    //          death rules); with it off, the gear from before the raid is kept.
    //  No screen and nothing lost when the host crashed or the player never got into the raid.
    // Players and a hosting player (not the headless).
    internal sealed class RaidLock : MonoBehaviour
    {
        private enum Step { Idle, Checking, Showing, Confirming, Busy }

        internal static RaidLock Instance;

        private const string PenaltyText =
            "You left this raid before it ended. REJOIN to go back in. If you LEAVE, you lose your gear like dying in the raid: weapons, armor, rig, backpack and pockets. Your secure container, armband, melee weapon and special slots are kept.";
        private const string NoPenaltyText =
            "You left this raid before it ended. REJOIN to go back in. If you LEAVE, the raid is over for you and you keep the gear you had before it.";

        private static readonly string[] WarningWords = { "penalty", "pénalité", "penalite", "штраф", "penalización", "penalidade" };

        private readonly ConcurrentQueue<Action> _main = new ConcurrentQueue<Action>();
        private Step _step = Step.Idle;
        private float _stepSince;
        private JObject _lock;
        private ReconnectionScreen.ReconnectionScreenController _screen;
        private float _fixTextAt;
        private float _nextWatch;
        private float _nextPoll;
        private volatile bool _polling;
        private float _leaveArmedUntil;
        private bool _closing;
        private bool _pendingCheck;

        internal static bool Apply(Harmony harmony, GameObject host)
        {
            var show = typeof(MenuScreen).GetMethods().FirstOrDefault(m => m.Name == "Show" && m.GetParameters().Length == 3);
            var started = AccessTools.Method(typeof(GameWorld), "OnGameStarted");
            if (show == null || started == null)
            {
                Plugin.Log.LogWarning("Rejoin screen: MenuScreen.Show / GameWorld.OnGameStarted not found (game changed) - fix off.");
                return false;
            }
            Instance = host.AddComponent<RaidLock>();
            harmony.Patch(show, postfix: new HarmonyMethod(typeof(RaidLock), nameof(MenuShownPostfix)));
            harmony.Patch(started, postfix: new HarmonyMethod(typeof(RaidLock), nameof(RaidStartedPostfix)));
            RaidRecoveryBridge.Apply(harmony);
            return true;
        }

        private static void MenuShownPostfix()
        {
            try { Instance?.OnMenuShown(); }
            catch (Exception ex) { Plugin.Log.LogError("Menu check failed: " + ex); }
        }

        private static void RaidStartedPostfix(GameWorld __instance)
        {
            try { Instance?.OnRaidStarted(__instance); }
            catch (Exception ex) { Plugin.Log.LogError("Raid start report failed: " + ex); }
        }

        // ---------------- raid side ----------------

        private void OnRaidStarted(GameWorld world)
        {
            var player = world?.MainPlayer;
            if (player == null || string.Equals(world.LocationId, "hideout", StringComparison.OrdinalIgnoreCase)) return;

            SetStep(Step.Idle);
            _lock = null;
            _screen = null;
            if (!ServerPart.Available) return;

            var isHost = FikaBackendUtils.IsServer;
            var body = new JObject
            {
                ["HostId"] = isHost ? player.ProfileId : FikaBackendUtils.GroupId,
                ["IsHost"] = isHost,
                ["HostIsHeadless"] = FikaBackendUtils.IsHeadlessGame,
                ["Map"] = world.LocationId,
                ["Side"] = player.Side == EPlayerSide.Savage ? "Savage" : "Pmc"
            }.ToString();
            Task.Run(async () =>
            {
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    try
                    {
                        await RequestHandler.PostJsonAsync(ServerPart.Route + "spawned", body);
                        return;
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.LogWarning($"Could not tell the server you are in the raid (try {attempt}/3): {ex.Message}");
                        await Task.Delay(3000);
                    }
                }
            });
        }

        // ---------------- menu side ----------------

        private void OnMenuShown()
        {
            if (_closing) return; // closing the rejoin/leave screen brings the main menu back
            // The Escape menu in a raid is the same MenuScreen: never check (or lock) while a raid runs or loads.
            if (InRaidOrLoading()) return;
            if (!ServerPart.Available)
            {
                ServerPart.Check();
                _pendingCheck = true;   // checked again as soon as the server part is known (Update)
                return;
            }
            SaveRescue.Instance?.CheckNotices();
            if (_step == Step.Busy && Time.unscaledTime - _stepSince < 180f) return; // rejoining / leaving
            if (_step == Step.Checking && Time.unscaledTime - _stepSince < 30f) return;
            if (_step == Step.Confirming) return; // the leave confirmation is open over the menu
            if (_step == Step.Showing)
            {
                ShowLockScreen();
                return;
            }

            SetStep(Step.Checking);
            Task.Run(async () =>
            {
                try
                {
                    var status = JObject.Parse(await RequestHandler.PostJsonAsync(ServerPart.Route + "status", "{}"));
                    _main.Enqueue(() => OnStatus(status));
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("Unfinished raid check failed: " + ex.Message);
                    _main.Enqueue(() => { if (_step == Step.Checking) SetStep(Step.Idle); });
                }
            });
        }

        private void OnStatus(JObject status)
        {
            if (_step != Step.Checking) return;
            if (InRaidOrLoading())
            {
                SetStep(Step.Idle);
                return;
            }
            if (status.Value<bool?>("locked") != true)
            {
                _lock = null;
                SetStep(Step.Idle);
                return;
            }
            // The server could not read this player's raid end and waits for the game's own copy (SaveRescue.cs).
            if (status.Value<bool?>("saveWaiting") == true)
            {
                _lock = null;
                SetStep(Step.Idle);
                SaveRescue.Instance?.Begin(status);
                return;
            }

            _lock = status;
            _live = Live.Checking;
            _liveAt = -1f;
            _nextLive = 0f;
            Plugin.Log.LogWarning($"Unfinished raid: {Str("map")} as {Str("side")}, started {Str("startedAt")} (own PC: {_lock.Value<bool?>("isHost")}, headless: {_lock.Value<bool?>("hostIsHeadless")}).");

            if (status.Value<bool?>("free") == true)
            {
                // The host crashed, or the raid never really started for this player: nothing to lose, no question.
                SetStep(Step.Busy);
                Watch(LeaveAsync(), "Release of the unfinished raid");
                return;
            }

            ShowLockScreen();
            if (ForceRejoin.TakeAutoRejoin())
            {
                _autoRejoinAt = Time.unscaledTime + 1.5f;
                Notify($"FORCE REJOIN: joining your raid on {MapName()} again...");
                return;
            }
            Notify(Penalty()
                ? $"Your raid on {MapName()} did not end. REJOIN it, or LEAVE it and lose your gear like dying (secure container kept)."
                : $"Your raid on {MapName()} did not end. REJOIN it, or LEAVE it (you keep the gear you had before it).");
        }

        private bool Penalty() => _lock?.Value<bool?>("penalty") == true;

        private void ShowLockScreen()
        {
            try
            {
                if (InRaidOrLoading()) return; // never over a raid
                var app = ClientAppUtils.GetMainApp();
                var session = app?.Session;
                if (session == null || _lock == null) return;

                var scav = IsScav();
                var profile = scav ? session.ProfileOfPet : session.Profile;
                var location = FindLocation(session, Str("map"));

                CloseLockScreen();

                _screen = new ReconnectionScreen.ReconnectionScreenController(profile, location, scav ? ESideType.Savage : ESideType.Pmc, false, true, session);
                _screen.OnReconnectAction += OnRejoinClicked;
                _screen.OnLeave += OnLeaveClicked;
                _screen.ShowScreen(EScreenState.Queued);
                MonoBehaviourSingleton<PreloaderUI>.Instance.SetMenuTaskBarVisibility(false);
                SetStep(Step.Showing);
                _fixTextAt = Time.unscaledTime + 0.3f;
                Plugin.Log.LogInfo("Rejoin/leave screen shown.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("The rejoin/leave screen could not be shown: " + ex);
            }
        }

        private void CloseLockScreen()
        {
            var screen = _screen;
            _screen = null;
            if (screen == null) return;
            _closing = true;
            try { screen.CloseScreen(); }
            catch (Exception ex) { Plugin.Log.LogWarning("The rejoin/leave screen did not close cleanly: " + ex.Message); }
            finally { _closing = false; }
        }

        // The game's text on this screen is about its own rules; put ours there, and grey out REJOIN when it is impossible.
        private void FixScreen()
        {
            try
            {
                var view = FindObjectOfType<ReconnectionScreen>();
                if (view == null) return;
                foreach (var text in view.GetComponentsInChildren<TMP_Text>(true))
                {
                    var current = text.text ?? "";
                    if (WarningWords.Any(w => current.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)) text.text = Penalty() ? PenaltyText : NoPenaltyText;
                }
                // REJOIN always stays clickable: the host may come back any time (the status panel says when it is worth it).
                if (view._reconnectButton != null) view._reconnectButton.Interactable = true;
                // the game's button words (RECONNECT / CONFIRM LEAVE) -> the words of our text and the mod page
                ButtonWord(view._reconnectButton, "REJOIN");
                ButtonWord(view._exitButton, "LEAVE");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Reconnect screen text not changed: " + ex.Message);
            }
        }

        private static void ButtonWord(DefaultUIButton button, string word)
        {
            try
            {
                if (button == null) return;
                var label = AccessTools.Field(typeof(DefaultUIButton), "_headerLabel")?.GetValue(button) as TMP_Text;
                if (label != null && label.text == word) return;
                button.SetRawText(word, label != null ? (int)label.fontSize : 36);
            }
            catch
            {
                // the game's own words stay
            }
        }

        // ---------------- live status of the unfinished raid (panel on the REJOIN / LEAVE screen) ----------------
        private enum Live { Checking, Running, Loading, NotRunning, NotListed, Dead, OwnRaid, NoServer }
        private Live _live = Live.Checking;
        private float _liveAt = -1f, _nextLive, _autoRejoinAt = -1f;
        private volatile bool _liveBusy;
        private GUIStyle _lTitle, _lText, _lSmall;
        private static Texture2D _lPx;

        private void PollLive()
        {
            if (_lock == null || _liveBusy) return;
            if (_lock.Value<bool?>("isHost") == true) { SetLive(Live.OwnRaid); return; }
            var hostId = Str("hostId");
            RaidSettings settings;
            string profileId;
            try
            {
                var app = ClientAppUtils.GetMainApp();
                var location = FindLocation(app?.Session, Str("map"));
                if (app == null || location == null || string.IsNullOrEmpty(hostId)) { SetLive(Live.NotRunning); return; }
                settings = app._raidSettings;
                settings.Side = IsScav() ? ESideType.Savage : ESideType.Pmc;
                settings.SelectedLocation = location;
                profileId = FikaBackendUtils.Profile?.ProfileId ?? app.Session.Profile.Id;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogInfo("Raid status check skipped: " + ex.Message);
                return;
            }
            _liveBusy = true;
            Task.Run(() =>
            {
                Live state;
                try
                {
                    var found = (FikaRequestHandler.LocationRaids(settings) ?? Array.Empty<LobbyEntry>()).Where(r => r.ServerId == hostId).ToArray();
                    var raid = found.Length > 0 ? found[0] : default;
                    if (found.Length == 0) state = Live.NotRunning;
                    else if (raid.Players == null || !raid.Players.TryGetValue(profileId, out var dead)) state = Live.NotListed;
                    else if (dead) state = Live.Dead;
                    else state = raid.Status == LobbyEntry.ELobbyStatus.IN_GAME ? Live.Running : Live.Loading;
                }
                catch
                {
                    state = Live.NoServer;
                }
                _main.Enqueue(() => { SetLive(state); _liveBusy = false; });
            });
        }

        private void SetLive(Live state)
        {
            if (state != _live) Plugin.Log.LogInfo($"Unfinished raid status: {_live} -> {state}.");
            _live = state;
            _liveAt = Time.unscaledTime;
        }

        private void OnGUI()
        {
            if (_step != Step.Showing || _lock == null || InRaidOrLoading()) return;
            try
            {
                var k = Mathf.Clamp(UnityEngine.Screen.height / 1080f, 0.7f, 2f);
                if (_lTitle == null || _lPx == null)
                {
                    _lPx = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
                    _lPx.SetPixel(0, 0, Color.white);
                    _lPx.Apply();
                    _lTitle = new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
                    _lText = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.UpperLeft, wordWrap = true };
                    _lSmall = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleRight };
                }
                _lTitle.fontSize = Mathf.RoundToInt(21 * k);
                _lText.fontSize = Mathf.RoundToInt(15 * k);
                _lSmall.fontSize = Mathf.RoundToInt(12 * k);

                Color c;
                string title, text;
                var free = !Penalty();
                switch (_live)
                {
                    case Live.Running:
                        c = new Color(0.30f, 0.80f, 0.36f, 1f);
                        title = "RAID RUNNING - READY TO REJOIN";
                        text = "The host's raid is running and your character is waiting in it. Press REJOIN.";
                        break;
                    case Live.Loading:
                        c = new Color(0.95f, 0.72f, 0.25f, 1f);
                        title = "RAID LOADING";
                        text = "The host's raid is starting up. Press REJOIN in a moment.";
                        break;
                    case Live.Dead:
                        c = new Color(0.55f, 0.55f, 0.55f, 1f);
                        title = "NOTHING TO REJOIN";
                        text = "Your character died in that raid while you were away. LEAVE to go back to the menu.";
                        break;
                    case Live.OwnRaid:
                        c = new Color(0.55f, 0.55f, 0.55f, 1f);
                        title = "THIS RAID RAN ON YOUR PC";
                        text = "It closed with your game, so it can't be rejoined." + (free ? " LEAVE costs nothing." : "");
                        break;
                    case Live.NoServer:
                        c = new Color(0.85f, 0.25f, 0.22f, 1f);
                        title = "CAN'T REACH THE SERVER";
                        text = "Checking again every few seconds.";
                        break;
                    case Live.NotListed:
                        c = new Color(0.85f, 0.25f, 0.22f, 1f);
                        title = "RAID RUNNING - YOU ARE NOT IN IT";
                        text = "The host's raid no longer lists you as a player, so there is nothing to rejoin.";
                        break;
                    case Live.Checking:
                        c = new Color(0.55f, 0.55f, 0.55f, 1f);
                        title = "CHECKING YOUR RAID...";
                        text = "";
                        break;
                    default:
                        c = new Color(0.85f, 0.25f, 0.22f, 1f);
                        title = "WAITING FOR THE HOST";
                        text = "Your raid is not running right now. Keep this screen open: it turns green as soon as the host's raid is back." +
                               (_lock.Value<bool?>("hostIsHeadless") == true ? "" : " If the host's game crashed, LEAVE becomes free when the host starts the game again.");
                        break;
                }

                var w = 780f * k;
                var h = 96f * k;
                var r = new Rect((UnityEngine.Screen.width - w) / 2f, UnityEngine.Screen.height * 0.085f, w, h);
                var old = GUI.color;
                GUI.color = new Color(0.06f, 0.065f, 0.07f, 0.93f);
                GUI.DrawTexture(r, _lPx);
                GUI.color = c;
                GUI.DrawTexture(new Rect(r.x, r.y, 6f * k, h), _lPx);
                // pulsing dot while waiting, steady when there is something to do
                var pulse = _live == Live.NotRunning || _live == Live.Checking || _live == Live.Loading ? 0.55f + 0.45f * Mathf.Abs(Mathf.Sin(Time.unscaledTime * 2.2f)) : 1f;
                GUI.color = new Color(c.r, c.g, c.b, pulse);
                var d = 16f * k;
                GUI.DrawTexture(new Rect(r.x + 22f * k, r.y + 18f * k, d, d), _lPx);
                GUI.color = old;
                _lTitle.normal.textColor = c;
                _lText.normal.textColor = new Color(0.88f, 0.88f, 0.86f, 1f);
                _lSmall.normal.textColor = new Color(0.6f, 0.6f, 0.58f, 1f);
                GUI.Label(new Rect(r.x + 50f * k, r.y + 8f * k, w - 230f * k, 36f * k), title, _lTitle);
                var ago = _liveAt < 0f ? "" : $"checked {Mathf.Max(0, Mathf.RoundToInt(Time.unscaledTime - _liveAt))} s ago";
                GUI.Label(new Rect(r.x + w - 190f * k, r.y + 8f * k, 175f * k, 36f * k), ago, _lSmall);
                GUI.Label(new Rect(r.x + 50f * k, r.y + 44f * k, w - 70f * k, h - 48f * k), text, _lText);
            }
            catch
            {
                // the panel is only information
            }
        }

        private void OnRejoinClicked()
        {
            if (_step != Step.Showing || _lock == null) return;
            if (InRaidOrLoading()) return;
            SetStep(Step.Busy);
            CloseLockScreen();
            Notify($"Rejoining your raid on {MapName()}...");
            RejoinAsync().ContinueWith(t =>
            {
                var error = t.Exception?.GetBaseException();
                _main.Enqueue(() => OnRejoinFailed(error));
            }, TaskContinuationOptions.OnlyOnFaulted);
        }

        private void OnRejoinFailed(Exception error)
        {
            // Never final: the player can press REJOIN again (the host may come back later).
            var refused = error as RejoinRefused;
            Plugin.Log.LogWarning("Rejoin not possible right now: " + (refused?.Message ?? error?.ToString()));
            Notify(refused?.Message ?? ("Could not rejoin the raid: " + error?.Message));
            _nextLive = 0f;   // refresh the status panel at once
            if (_lock != null) ShowLockScreen();
        }

        private async Task RejoinAsync()
        {
            var ticket = JObject.Parse(await RequestHandler.PostJsonAsync(ServerPart.Route + "rejoin", "{}"));
            if (ticket.Value<bool?>("ok") != true) throw new RejoinRefused(ticket.Value<string>("reason") ?? "The server refused the rejoin.", false);

            // Raid hosted on a player's PC: Raid Recovery (if installed) saved it and puts it back.
            var pending = await RaidRecoveryBridge.GetPendingAsync();
            if (pending != null)
            {
                _main.Enqueue(() =>
                {
                    if (!RaidRecoveryBridge.Resume(pending)) OnRejoinFailed(new RejoinRefused("Raid Recovery could not resume this raid.", false));
                });
                return;
            }

            if (_lock.Value<bool?>("isHost") == true)
                throw new RejoinRefused("This raid ran on your own PC and closed with your game, so it cannot be rejoined. You can only LEAVE it.", true);

            await FikaReconnectAsync();
        }

        // Fika's own reconnect, as when clicking the raid in the Fika raid list: the host gives back the character.
        private async Task FikaReconnectAsync()
        {
            var app = ClientAppUtils.GetMainApp() ?? throw new InvalidOperationException("game application not found");
            var session = app.Session;
            var hostId = Str("hostId");
            if (string.IsNullOrEmpty(hostId))
                throw new RejoinRefused("The server does not know which raid you were in, so it cannot be rejoined. You can only LEAVE it.", true);

            var location = FindLocation(session, Str("map")) ?? throw new RejoinRefused($"Map {Str("map")} not found.", true);
            var scav = IsScav();
            var settings = app._raidSettings;
            settings.Side = scav ? ESideType.Savage : ESideType.Pmc;
            settings.SelectedDateTime = string.Equals(Str("timeVariant"), "PAST", StringComparison.OrdinalIgnoreCase) ? EDateTime.PAST : EDateTime.CURR;
            settings.SelectedLocation = location;
            AccessTools.PropertySetter(typeof(FikaBackendUtils), nameof(FikaBackendUtils.IsScav))?.Invoke(null, new object[] { scav });

            var raids = FikaRequestHandler.LocationRaids(settings) ?? Array.Empty<LobbyEntry>();
            var found = raids.Where(r => r.ServerId == hostId).ToArray();
            if (found.Length == 0)
                throw new RejoinRefused($"Nothing to rejoin right now: your raid on {MapName()} is not running (its host is not back). Keep this screen open - press REJOIN again when the status turns green.", false);

            var raid = found[0];
            // Fika lists raid members by their PMC profile id, scav raids included.
            var profileId = FikaBackendUtils.Profile?.ProfileId ?? session.Profile.Id;
            if (raid.Players == null || !raid.Players.TryGetValue(profileId, out var dead))
                throw new RejoinRefused("Nothing to rejoin: the host's raid no longer lists you as a player.", false);
            if (dead)
                throw new RejoinRefused("Nothing to rejoin: your character died in that raid while you were away.", false);
            if (raid.Status != LobbyEntry.ELobbyStatus.IN_GAME)
                throw new RejoinRefused("That raid is still loading. Try REJOIN again in a moment.", false);

            AccessTools.PropertySetter(typeof(FikaBackendUtils), nameof(FikaBackendUtils.HostLocationId))?.Invoke(null, new object[] { raid.Location });
            Plugin.Log.LogInfo($"Rejoining the raid of {hostId} on {raid.Location} with Fika's reconnect.");
            if (!await MatchMakerUIScript.JoinMatch(profileId, hostId, null, true))
                throw new RejoinRefused("Could not reach the raid host. Try REJOIN again.", false);

            await StartRaid(app, location);
        }

        // TarkovApplication.InternalStartGame, but with the exact map (it picks the first map whose id CONTAINS the name,
        // so "Sandbox" could start "Sandbox_high").
        private static async Task StartRaid(TarkovApplication app, LocationSettings.Location location)
        {
            var settings = app._raidSettings;
            settings.SelectedLocation = location;
            settings.RaidMode = ERaidMode.Local;
            settings.BotSettings = new BotControllerSettings(false, EBotAmount.AsOnline);
            var menu = AccessTools.Field(typeof(TarkovApplication), "_menuOperation")?.GetValue(app) as MainMenuShowOperation;
            if (menu != null) menu.IsInSession = true;
            try
            {
                Singleton<JobScheduler>.Instance.SetForceMode(true);
                app.CurrentTotalRaidNum++;
                await app.LocalGameMatching(default(TimeAndWeatherSettings));
            }
            catch (Exception ex)
            {
                app.HandleError("Local game matching", ex);
            }
            Singleton<JobScheduler>.Instance.SetForceMode(false);
        }

        private void OnLeaveClicked()
        {
            if (_step != Step.Showing) return;
            if (Time.unscaledTime < _leaveArmedUntil)
            {
                // Second press after the confirmation window failed to open.
                _leaveArmedUntil = 0f;
                SetStep(Step.Busy);
                CloseLockScreen();
                Watch(LeaveAsync(), "Leaving the raid");
                return;
            }
            SetStep(Step.Confirming);
            CloseLockScreen();
            string question;
            if (!Penalty()) question = "Leave this raid for good?\n\nThe raid is over for you. You keep the gear you had before it.";
            else if (IsScav()) question = "Leave this raid for good? Your scav and everything it carries is lost.";
            else question = "Leave this raid for good?\n\nYou LOSE your gear like dying in the raid: weapons, armor, rig, backpack and everything in your pockets.\nYour secure container, armband, melee weapon and special slots are kept.";
            if (_live == Live.Running) question = "YOUR RAID IS STILL RUNNING - you can REJOIN it instead.\n\n" + question;
            else if (Penalty() && _live == Live.NotRunning && _lock?.Value<bool?>("hostIsHeadless") != true)
                question += "\n\nIf the host's game crashed, wait: LEAVE becomes free as soon as the host starts the game again.";
            try
            {
                ItemUiContext.Instance.ShowMessageWindow(question, ConfirmLeave, CancelLeave, "LEAVE THE RAID");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Leave confirmation window failed: " + ex.Message);
                CancelLeave();
                _leaveArmedUntil = Time.unscaledTime + 10f;
                Notify("Press LEAVE again within 10 seconds to confirm.");
            }
        }

        private void ConfirmLeave()
        {
            if (_step != Step.Confirming) return;
            SetStep(Step.Busy);
            Watch(LeaveAsync(), "Leaving the raid");
        }

        private void CancelLeave()
        {
            if (_step != Step.Confirming) return;
            ShowLockScreen();
        }

        private async Task LeaveAsync()
        {
            JObject result;
            try
            {
                result = JObject.Parse(await RequestHandler.PostJsonAsync(ServerPart.Route + "leave", "{}"));
            }
            catch (Exception ex)
            {
                _main.Enqueue(() =>
                {
                    Notify("Could not reach the server: " + ex.Message);
                    ShowLockScreen();
                });
                return;
            }
            if (result.Value<bool?>("ok") != true)
            {
                _main.Enqueue(() =>
                {
                    Notify("Leaving failed: " + (result.Value<string>("reason") ?? "server error"));
                    ShowLockScreen();
                });
                return;
            }

            // Raid Recovery (if installed) must not offer this raid again later.
            if (RaidRecoveryBridge.Installed)
            {
                try { await RequestHandler.PostJsonAsync("/raid-recovery/discard", "{}"); }
                catch { /* its server part is not installed */ }
            }

            var penalty = result.Value<bool?>("penalty") == true;
            var scav = result.Value<bool?>("scav") == true;
            var reason = result.Value<string>("reason");
            string message;
            if (penalty) message = scav ? "You left the raid: your scav's gear is lost." : "You left the raid: your gear is lost like a death. Secure container, armband, melee weapon and special slots were kept.";
            else if (reason == "saveFailed") message = "The server could not save your last raid. Nothing was lost: you keep the gear you had before that raid.";
            else if (reason == "host") message = "The raid host crashed: nothing was lost, you keep the gear you had before that raid.";
            else if (reason == "noPenalty") message = "You left the raid. You keep the gear you had before it.";
            else message = "Your last raid did not start for you: nothing was lost.";

            await ReloadMenuAsync(message);
        }

        // Fresh profile from the server and a clean main menu (no leftovers of the lock screen).
        internal Task ReloadMenuAsync(string message)
        {
            var tcs = new TaskCompletionSource<bool>();
            _main.Enqueue(async () =>
            {
                try
                {
                    var app = ClientAppUtils.GetMainApp();
                    var session = app.Session;
                    await session.GetProfiles();
                    await DataPrepareOperation.SelectProfile(session);
                    _lock = null;
                    await app.ComebackToMainMenu();
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning("Profile/menu reload failed: " + ex.Message);
                }
                finally
                {
                    _lock = null;
                    SetStep(Step.Idle);
                    MonoBehaviourSingleton<PreloaderUI>.Instance.SetMenuTaskBarVisibility(true);
                    Notify(message);
                    tcs.TrySetResult(true);
                }
            });
            return tcs.Task;
        }

        private void OnPoll(JObject status)
        {
            if (_step != Step.Showing && _step != Step.Confirming) return;
            if (status.Value<bool?>("locked") != true)
            {
                Plugin.Log.LogInfo("The server no longer has an unfinished raid for this player - lock removed.");
                SetStep(Step.Busy);
                CloseLockScreen();
                Watch(ReloadMenuAsync("Your unfinished raid was cleared by the server."), "Menu reload after the lock was cleared");
                return;
            }
            if (status.Value<bool?>("free") == true)
            {
                Plugin.Log.LogInfo("The server freed this raid (its host crashed) - leaving it without losing anything.");
                _lock = status;
                SetStep(Step.Busy);
                CloseLockScreen();
                Watch(LeaveAsync(), "Release of the unfinished raid");
            }
        }

        // ---------------- Raid Recovery callbacks (see RaidRecoveryBridge) ----------------

        internal void RecoveryRefused()
        {
            if (_lock == null) return;
            _main.Enqueue(ShowLockScreen);
        }

        internal void RecoveryFailed()
        {
            if (_lock == null) return;
            _main.Enqueue(ShowLockScreen);
        }

        // ---------------- loop ----------------

        private void Update()
        {
            while (_main.TryDequeue(out var action))
            {
                try { action(); }
                catch (Exception ex) { Plugin.Log.LogError("Rejoin screen step failed: " + ex); }
            }

            if (_pendingCheck && !ServerPart.Missing && ServerPart.Available)
            {
                _pendingCheck = false;
                if (!InRaidOrLoading()) OnMenuShown();
            }
            else if (_pendingCheck && ServerPart.Missing)
            {
                _pendingCheck = false;   // asked again at the next menu
            }

            if (_step == Step.Showing && _fixTextAt > 0f && Time.unscaledTime >= _fixTextAt)
            {
                _fixTextAt = 0f;
                FixScreen();
            }

            // FORCE REJOIN: press REJOIN by itself once the screen is up
            if (_autoRejoinAt > 0f && Time.unscaledTime >= _autoRejoinAt)
            {
                _autoRejoinAt = -1f;
                if (_step == Step.Showing)
                {
                    Plugin.Log.LogInfo("FORCE REJOIN: REJOIN pressed automatically.");
                    OnRejoinClicked();
                }
            }

            if (Time.unscaledTime < _nextWatch) return;
            _nextWatch = Time.unscaledTime + 1f;
            if (_lock == null || InRaidOrLoading()) return;

            // status panel: is the host's raid running / is this player still in it (every 4 s while the screen is up)
            if (_step == Step.Showing && Time.unscaledTime >= _nextLive)
            {
                _nextLive = Time.unscaledTime + 4f;
                PollLive();
            }

            // The server may free the player meanwhile (the host's crash is reported when it starts again).
            if ((_step == Step.Showing || _step == Step.Confirming) && !_polling && Time.unscaledTime >= _nextPoll)
            {
                _nextPoll = Time.unscaledTime + 5f;
                _polling = true;
                Task.Run(async () =>
                {
                    try
                    {
                        var status = JObject.Parse(await RequestHandler.PostJsonAsync(ServerPart.Route + "status", "{}"));
                        _main.Enqueue(() => OnPoll(status));
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.LogWarning("Unfinished raid re-check failed: " + ex.Message);
                    }
                    finally
                    {
                        _polling = false;
                    }
                });
            }

            // Keep the lock: if anything closed the rejoin/leave screen or opened another screen, put it back.
            var screens = EftScreenManager.Instance;
            if (_step == Step.Showing && screens != null && !screens.CheckCurrentScreen(EEftScreenType.Reconnect))
            {
                Plugin.Log.LogInfo("The rejoin/leave screen was closed while the raid is unfinished - showing it again.");
                ShowLockScreen();
            }
            else if (_step == Step.Confirming && (Time.unscaledTime - _stepSince > 90f
                     || (screens != null && !screens.CheckCurrentScreen(EEftScreenType.MainMenu) && !screens.CheckCurrentScreen(EEftScreenType.Reconnect))))
            {
                ShowLockScreen();
            }
            else if (_step == Step.Busy && Time.unscaledTime - _stepSince > 180f)
            {
                Plugin.Log.LogWarning("Rejoin/leave took too long - showing the rejoin/leave screen again.");
                ShowLockScreen();
            }
        }

        // ---------------- helpers ----------------

        private void SetStep(Step step)
        {
            _step = step;
            _stepSince = Time.unscaledTime;
        }

        internal static bool InRaidOrLoading()
        {
            if (Singleton<GameWorld>.Instantiated || Singleton<AbstractGame>.Instantiated) return true;
            var app = ClientAppUtils.GetMainApp();
            var menu = app == null ? null : AccessTools.Field(typeof(TarkovApplication), "_menuOperation")?.GetValue(app) as MainMenuShowOperation;
            return menu != null && menu.IsInSession;
        }

        private string Str(string key) => _lock?.Value<string>(key);

        private bool IsScav() => string.Equals(Str("side"), "Savage", StringComparison.OrdinalIgnoreCase);

        private string MapName()
        {
            try
            {
                var location = FindLocation(ClientAppUtils.GetMainApp()?.Session, Str("map"));
                if (location != null) return location.LocalizedName;
            }
            catch
            {
                // fall back to the id
            }
            return Str("map") ?? "a map";
        }

        private static LocationSettings.Location FindLocation(IEftSession session, string map)
        {
            if (session?.LocationSettings?.locations == null || string.IsNullOrEmpty(map)) return null;
            return session.LocationSettings.locations.Values.FirstOrDefault(l => string.Equals(l.Id, map, StringComparison.OrdinalIgnoreCase));
        }

        private void Watch(Task task, string what)
        {
            task.ContinueWith(t =>
            {
                Plugin.Log.LogError($"{what} failed: {t.Exception?.GetBaseException()}");
                _main.Enqueue(() => { if (_lock != null) ShowLockScreen(); else SetStep(Step.Idle); });
            }, TaskContinuationOptions.OnlyOnFaulted);
        }

        internal static void Notify(string message)
        {
            try
            {
                NotificationManager.DisplayMessageNotification(message, ENotificationDurationType.Long, ENotificationIconType.Alert, null);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Notification failed: " + ex.Message);
            }
        }

        private sealed class RejoinRefused : Exception
        {
            public readonly bool Final;

            public RejoinRefused(string message, bool final) : base(message)
            {
                Final = final;
            }
        }
    }
}
