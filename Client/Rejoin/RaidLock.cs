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
        private bool _rejoinImpossible;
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
            _rejoinImpossible = false;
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
            _rejoinImpossible = false;
            Plugin.Log.LogWarning($"Unfinished raid: {Str("map")} as {Str("side")}, started {Str("startedAt")} (own PC: {_lock.Value<bool?>("isHost")}, headless: {_lock.Value<bool?>("hostIsHeadless")}).");

            if (status.Value<bool?>("free") == true)
            {
                // The host crashed, or the raid never really started for this player: nothing to lose, no question.
                SetStep(Step.Busy);
                Watch(LeaveAsync(), "Release of the unfinished raid");
                return;
            }

            ShowLockScreen();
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
                if (_rejoinImpossible && view._reconnectButton != null) view._reconnectButton.Interactable = false;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Reconnect screen text not changed: " + ex.Message);
            }
        }

        private void OnRejoinClicked()
        {
            if (_step != Step.Showing || _lock == null) return;
            if (InRaidOrLoading()) return;
            if (_rejoinImpossible)
            {
                Notify("This raid cannot be rejoined any more. You can only LEAVE it.");
                return;
            }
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
            var refused = error as RejoinRefused;
            if (refused?.Final == true) _rejoinImpossible = true;
            Plugin.Log.LogWarning("Rejoin failed: " + error);
            Notify(refused?.Message ?? ("Could not rejoin the raid: " + error?.Message));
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
            {
                var playerHost = _lock.Value<bool?>("hostIsHeadless") != true;
                throw new RejoinRefused(playerHost
                    ? $"Your raid on {MapName()} is over, so it cannot be rejoined. If its host's game crashed, you are released without losing anything as soon as the host starts the game again - or LEAVE now."
                    : $"Your raid on {MapName()} is over, so it cannot be rejoined. You can only LEAVE it.", true);
            }

            var raid = found[0];
            // Fika lists raid members by their PMC profile id, scav raids included.
            var profileId = FikaBackendUtils.Profile?.ProfileId ?? session.Profile.Id;
            if (raid.Players == null || !raid.Players.TryGetValue(profileId, out var dead))
                throw new RejoinRefused("You are no longer part of that raid, so it cannot be rejoined. You can only LEAVE it.", true);
            if (dead)
                throw new RejoinRefused("Your character died in that raid while you were away. You can only LEAVE it.", true);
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

            if (Time.unscaledTime < _nextWatch) return;
            _nextWatch = Time.unscaledTime + 1f;
            if (_lock == null || InRaidOrLoading()) return;

            // The server may free the player meanwhile (the host's crash is reported when it starts again).
            if ((_step == Step.Showing || _step == Step.Confirming) && !_polling && Time.unscaledTime >= _nextPoll)
            {
                _nextPoll = Time.unscaledTime + 15f;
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
