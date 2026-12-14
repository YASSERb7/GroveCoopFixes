using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace GroveCoopFixes
{
    // Grove Coop Fixes - fixes for co-op raids with Fika.
    //
    // Works with every kind of group: a headless, a player hosting the raid on his own PC, and solo raids.
    // Install it on EVERY PC of the group (players, the PC that hosts, the headless) + the server part on the server.
    //
    // How it changes things: only in memory while the game runs (Harmony patches). No file of the game, SPT, Fika or any
    // other mod is changed. Each fix first checks that the game/Fika code it needs is there; if not, that fix stays off
    // and writes one line in the log. On an SPT/Fika version it was not tested on, everything still runs and a small
    // notification at every game start says so (the player decides: keep playing, go back, or wait for an update).
    //
    // Group fixes (REJOIN / LEAVE, save rescue, CANCEL RAID) have no player switch: one PC with them off would break them
    // for the others. Personal fixes have a switch (F12 advanced), default on; anything a player turns off is reminded at
    // every game start and shown to the teammates at raid start (Notices.cs).
    [BepInPlugin(Guid, ModName, ModVersion)]
    [BepInDependency("com.fika.core", BepInDependency.DependencyFlags.HardDependency)]
    [BepInDependency("com.fika.headless", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("com.vektys.raidrecovery", BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BaseUnityPlugin
    {
        // The id registered for the mod on the SPT Forge (client and server part use the same one since 1.1.0;
        // before: com.grovecoopfixes.client / com.grovecoopfixes.server).
        public const string Guid = "com.grovecoopfixes.common";
        private const string OldGuid = "com.grovecoopfixes.client";
        public const string ModName = "Grove Coop Fixes";
        public const string ModVersion = "1.3.4";
        internal const string DisplayVersion = "1.3.4";

        internal static readonly Version TestedSpt = new Version(4, 1, 6);
        internal static readonly Version TestedFika = new Version(2, 4, 6);

        internal static Plugin Instance;
        internal static ManualLogSource Log;
        internal static bool IsHeadless;

        private readonly List<string> _on = new List<string>();
        private readonly List<string> _off = new List<string>();
        private bool _active;

        // 1.0.0 kept its settings in com.grovecoopfixes.client.cfg: carry them over once, so nobody loses them.
        private void KeepOldSettings()
        {
            try
            {
                var old = System.IO.Path.Combine(BepInEx.Paths.ConfigPath, OldGuid + ".cfg");
                if (!System.IO.File.Exists(old) || System.IO.File.Exists(Config.ConfigFilePath)) return;
                System.IO.File.Copy(old, Config.ConfigFilePath);
                Config.Reload();
                Log.LogInfo("Settings of the older version carried over (" + OldGuid + ".cfg).");
            }
            catch (Exception ex)
            {
                Log.LogWarning("Older settings not carried over (defaults used): " + ex.Message);
            }
        }

        private void Awake()
        {
            Instance = this;
            Log = Logger;
            KeepOldSettings();
            try
            {
                Start0();
            }
            catch (Exception ex)
            {
                // never let a start problem go unnoticed (Unity would only write it into its own log)
                _active = false;
                Log.LogError($"{ModName} could not start, nothing of it is active: {ex}");
            }
        }

        private void Start0()
        {
            IsHeadless = Chainloader.PluginInfos.ContainsKey("com.fika.headless");
            Settings.Bind(Config);

            var fika = VersionOf("com.fika.core");
            var spt = SptVersion();
            var tested = Same(fika, TestedFika) && Same(spt, TestedSpt);
            if (!tested)
            {
                var what = new List<string>();
                if (!Same(spt, TestedSpt)) what.Add($"SPT {Show(spt)}");
                if (!Same(fika, TestedFika)) what.Add($"Fika {Show(fika)}");
                UntestedText = $"Grove Coop Fixes was tested on SPT {TestedSpt} + Fika {TestedFika}. You have {string.Join(" + ", what)}: not tested yet. " +
                               "If you have problems, go back to the tested version or wait for a Grove Coop Fixes update.";
                Log.LogWarning(UntestedText);
            }

            var h = new Harmony(Guid);
            var player = !IsHeadless;

            // 1. sync & network
            Fix("Skip unreadable network messages", Settings.NetworkGuard, true, () => NetworkGuard.Apply(h));
            Fix("Clear stuck inventory actions", Settings.StuckActions, true, () => BusyActions.Apply(h));
            Fix("Auto Unstuck", Settings.AutoUnstuck, player, () => AutoUnstuck.Apply(h));
            Fix("Same item id for stack splits", Settings.SplitIds, true, () => ItemIdFix.Apply(h));
            Fix("Lock shared items while a magazine is loaded or unloaded", Settings.LockShared, true, () => ContainerLock.Apply(h));
            Fix("Revived teammate body", Settings.ReviveBody, player, () => ReviveBodyFix.Apply(h));
            // 2. loading
            Fix("Faster co-op loading", Settings.CoopLoading, player, () => CoopLoading.Apply(h));
            Fix("Loading screen freeze guard", Settings.LoadingFreeze, player, () => TweenGuard.Apply(h));
            Fix("Hold early weather requests", Settings.WeatherHold, true, () => WeatherHold.Apply(h));
            // 3. rejoin
            Fix("Crash keeps the raid open for a rejoin", Settings.CrashWait, IsHeadless, () => HeadlessCrash.ApplyCrashWait(h));
            Fix("Clean copy for a rejoining player", Settings.RejoinCleanCopy, true, () => true);
            Fix("Trap state for a rejoining player", Settings.RejoinTraps, true, () => true);
            Fix("AI sees a rejoined player", Settings.RejoinAi, true, () => true);
            Fix("Clean loot list for a rejoining player", Settings.RejoinLootClean, true, () => LootIdFix.Apply(h));
            Fix("Movement reset for a rejoining player", Settings.RejoinMovement, true, () => RejoinMovement.Apply(h));
            if (RejoinMovement.HandledByHrw) Settings.SetLine("Movement reset for a rejoining player", "active (handled by Headless Rejoin Window)");
            if (Settings.RejoinCleanCopy.Value || Settings.RejoinTraps.Value || Settings.RejoinAi.Value)
                Group("Rejoin help on the raid host", true, () => RejoinHost.Apply(h, Settings.RejoinCleanCopy.Value, Settings.RejoinTraps.Value, Settings.RejoinAi.Value), false);
            if (_off.Contains("Rejoin help on the raid host"))
                foreach (var n in new[] { "Clean copy for a rejoining player", "Trap state for a rejoining player", "AI sees a rejoined player" })
                    if (_on.Remove(n)) { _off.Add(n); Settings.SetLine(n, "off - the game/Fika code it repairs was not found (see the log)"); }
            // group fixes: always on (no switch - a PC with them off would break them for the other players)
            Group("Rejoin / leave screen after a crash", player, () => RaidLock.Apply(h, gameObject), true);
            Group("Headless crash report (frees the players)", IsHeadless, () => HeadlessCrash.ApplyMarker(), false);
            Group("Cancel raid", true, () => RaidCancel.Apply(h, IsHeadless), true);
            Group("Save rescue", player, () => SaveRescue.Apply(h, gameObject), true);
            Fix("Black screen during a rejoin", Settings.RejoinScreen, player, () => RejoinCover.Create(gameObject));
            Fix("Keep raid stats after a rejoin", Settings.RejoinStats, player, () => RaidStats.Apply(h, gameObject));
            // 4. game fixes
            Fix("Free finished raids from memory", Settings.MenuMemory, player, () => MenuMemory.Apply());
            Fix("Scope error guard", Settings.ScopeGuard, player, () => OpticGuard.Apply(h));
            Fix("Stuck item icon guard", Settings.IconGuard, player, () => DragGuard.Apply(h));
            Fix("No gun left drawn on bodies", Settings.BodyGun, player, () => BodyModelGuard.Apply(h));
            // 5. extras
            if (player) Guarded("network display", () => NetHud.Create(gameObject));
            Guarded("notices", () => Notices.Create(gameObject, h));
            if (IsHeadless) Guarded("headless manager check", HeadlessRestart.CheckAtStart);

            _active = true;
            var where = IsHeadless ? "headless" : "player";
            Settings.Status.Value = (tested ? "" : "UNTESTED VERSION - ") + $"v{DisplayVersion} active ({where}): {_on.Count} fixes on" +
                                    (_off.Count > 0 ? $", {_off.Count} off" : "") + $". Tested on SPT {TestedSpt} + Fika {TestedFika}.";
            Log.LogInfo($"{ModName} {DisplayVersion} active on this {where} PC: {_on.Count} on ({string.Join(", ", _on)})" +
                        (_off.Count > 0 ? $"; off: {string.Join(", ", _off)}" : "") + ".");
        }

        // The key that opens the BepInEx settings window on this PC (ConfigurationManager: F1 on a clean SPT install, many
        // modded installs use F12). Read from its config file; "F12 / F1" if it can't be read.
        internal static string SettingsKey
        {
            get
            {
                if (_settingsKey != null) return _settingsKey;
                _settingsKey = "F12 / F1";
                try
                {
                    var cfg = System.IO.Path.Combine(BepInEx.Paths.ConfigPath, "com.bepis.bepinex.configurationmanager.cfg");
                    if (System.IO.File.Exists(cfg))
                        foreach (var line in System.IO.File.ReadAllLines(cfg))
                        {
                            var l = line.Trim();
                            if (!l.StartsWith("Show config manager", StringComparison.OrdinalIgnoreCase) || !l.Contains("=")) continue;
                            var key = l.Substring(l.IndexOf('=') + 1).Trim();
                            if (key.Length > 0 && key.Length <= 20) _settingsKey = key;
                            break;
                        }
                }
                catch
                {
                    // keep "F12 / F1"
                }
                return _settingsKey;
            }
        }
        private static string _settingsKey;

        // Text of the "not tested on this version" notification (null = tested versions).
        internal static string UntestedText;

        // Names of the personal fixes this player switched off (shown at game start and to the teammates at raid start).
        internal static List<string> SwitchedOff => Instance?._switchedOff ?? new List<string>();
        private readonly List<string> _switchedOff = new List<string>();

        // Group fixes whose F12 line depends on the server part (updated once its answer is known).
        private readonly List<string> _needsServer = new List<string>();
        private bool _serverShown;

        private void Start()
        {
            if (!_active) return;
            // Is the server part installed? (REJOIN screen, save rescue and CANCEL RAID need it.) Asked early, so the answer
            // is there before the main menu shows.
            ServerPart.Check();
            // coroutines live on this plugin's object (BepInEx keeps it for the whole game session)
            if (RaidCancel.Enabled) StartCoroutine(RaidCancel.Run());
            if (ReviveBodyFix.Enabled) StartCoroutine(ReviveBodyFix.Run());
            if (MenuMemory.Enabled) StartCoroutine(MenuMemory.Run());
            if (RejoinMovement.Enabled) StartCoroutine(RejoinMovement.Run());
        }

        private void Update()
        {
            if (!_active) return;
            Guarded("stuck action check", BusyActions.Tick);
            Guarded("auto unstuck", AutoUnstuck.Tick);
            Guarded("shared item lock", ContainerLock.Tick);
            Guarded("co-op loading", CoopLoading.Tick);
            if (!_serverShown && (ServerPart.Available || ServerPart.Missing))
            {
                _serverShown = true;
                foreach (var name in _needsServer)
                {
                    var text = ServerPart.Missing ? "off - the server part is not installed on the server"
                        : name == "Cancel raid" && !ServerPart.CancelRaid ? "off - turned off by the server owner"
                        : "active (always on)";
                    Settings.SetLine(name, text);
                }
            }
            else if (!_serverShown && _needsServer.Count > 0) ServerPart.Check();
        }

        private void OnGUI()
        {
            if (_active) RaidCancel.OnGUI();
        }

        // A personal fix: F12 switch, its own status line.
        private void Fix(string name, ConfigEntry<bool> on, bool here, Func<bool> apply)
        {
            if (!here) return;   // not used on this kind of PC (headless / player)
            if (on != null && !on.Value)
            {
                _off.Add(name);
                _switchedOff.Add(name);
                Settings.SetLine(name, $"OFF - you turned it off ({SettingsKey} > Advanced settings)");
                Log.LogInfo($"{name}: switched off in the settings.");
                return;
            }
            try
            {
                if (apply())
                {
                    _on.Add(name);
                    Settings.SetLine(name, "active");
                }
                else
                {
                    _off.Add(name);
                    Settings.SetLine(name, "off - the game/Fika code it repairs was not found (see the log)");
                }
            }
            catch (Exception ex)
            {
                _off.Add(name);
                Settings.SetLine(name, "off - could not start (see the log)");
                Log.LogError($"{name}: could not be turned on, it stays off ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        // A group fix: no switch, always on. needsServer = its status line waits for the server part's answer.
        private void Group(string name, bool here, Func<bool> apply, bool needsServer)
        {
            if (!here) return;
            try
            {
                if (apply())
                {
                    _on.Add(name);
                    if (needsServer)
                    {
                        _needsServer.Add(name);
                        Settings.SetLine(name, "active (always on) - checking the server part...");
                    }
                    else if (name != "Rejoin help on the raid host") Settings.SetLine(name, "active (always on)");
                }
                else
                {
                    _off.Add(name);
                    Settings.SetLine(name, "off - the game/Fika code it repairs was not found (see the log)");
                }
            }
            catch (Exception ex)
            {
                _off.Add(name);
                Settings.SetLine(name, "off - could not start (see the log)");
                Log.LogError($"{name}: could not be turned on, it stays off ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private static float _nextError;

        internal static void Guarded(string what, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                if (UnityEngine.Time.realtimeSinceStartup < _nextError) return;
                _nextError = UnityEngine.Time.realtimeSinceStartup + 30f;
                Log.LogError($"{what} failed: {ex}");
            }
        }

        // ---------------- versions ----------------

        private static Version VersionOf(string guid) =>
            Chainloader.PluginInfos.TryGetValue(guid, out var info) && info?.Metadata != null ? info.Metadata.Version : null;

        private static Version SptVersion()
        {
            foreach (var info in Chainloader.PluginInfos.Values)
            {
                if (info?.Metadata != null && string.Equals(info.Metadata.Name, "SPT.Core", StringComparison.OrdinalIgnoreCase))
                    return info.Metadata.Version;
            }
            return VersionOf("com.SPT.custom");
        }

        private static bool Same(Version have, Version want) =>
            have != null && have.Major == want.Major && have.Minor == want.Minor && Math.Max(0, have.Build) == want.Build;

        private static string Show(Version v) => v == null ? "?" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    // F12 settings. Visible: status, one line per fix, cancel button, network display. The switches of the personal fixes
    // are under F12 "Advanced settings" (for troubleshooting). Group fixes have no switch.
    internal static class Settings
    {
        internal static ConfigEntry<string> Status;

        internal static ConfigEntry<bool> CancelButton;
        internal static ConfigEntry<float> CancelX, CancelY;
        internal static ConfigEntry<int> CancelSize;

        internal static ConfigEntry<bool> ShowPing, ShowCard;

        internal static ConfigEntry<bool> NetworkGuard, StuckActions, AutoUnstuck, SplitIds, LockShared, ReviveBody, CoopLoading, LoadingFreeze, WeatherHold,
            CrashWait, RejoinCleanCopy, RejoinTraps, RejoinAi, RejoinLootClean, RejoinMovement, RejoinScreen, RejoinStats, MenuMemory, ScopeGuard, IconGuard, BodyGun;

        internal static ConfigEntry<KeyboardShortcut> UnstuckKey;
        internal static ConfigEntry<bool> DesyncHint;

        internal static readonly KeyboardShortcut DefaultUnstuckShortcut =
            new KeyboardShortcut(UnityEngine.KeyCode.RightArrow, UnityEngine.KeyCode.LeftAlt);


        // what comes back when a personal fix is off (said once when it is switched off)
        internal static readonly Dictionary<string, string> Risk = new Dictionary<string, string>();

        private const string StatusSection = "0. Status";
        private const string CancelSection = "1. Cancel raid";
        private const string NetSection = "2. Network display";
        private const string FixSection = "3. Fix switches (advanced)";
        private const string UnstuckSection = "4. Auto Unstuck";

        private static ConfigFile _config;
        private static int _lineOrder = 900;
        private static readonly Dictionary<string, ConfigEntry<string>> Lines = new Dictionary<string, ConfigEntry<string>>();

        // One read-only line per fix in "0. Status".
        internal static void SetLine(string name, string text)
        {
            try
            {
                if (!Lines.TryGetValue(name, out var line))
                {
                    line = _config.Bind(StatusSection, name, "", new ConfigDescription("What this fix is doing on this PC (set by the mod).", null,
                        new ConfigurationManagerAttributes { ReadOnly = true, HideDefaultButton = true, Order = _lineOrder-- }));
                    Lines[name] = line;
                }
                line.Value = text;
            }
            catch
            {
                // a status line is only information
            }
        }

        internal static void Bind(ConfigFile c)
        {
            _config = c;
            Status = c.Bind(StatusSection, "Grove Coop Fixes", "starting...",
                new ConfigDescription("What the mod is doing on this PC (set by the mod at every game start).", null,
                    new ConfigurationManagerAttributes { ReadOnly = true, HideDefaultButton = true, Order = 1000 }));

            CancelButton = c.Bind(CancelSection, "Show CANCEL RAID button", true,
                new ConfigDescription("While a raid loads (before START), a CANCEL RAID button sends everyone back to the menu with nothing lost. Off = the button is hidden on this PC (you still go back to the menu when a teammate cancels).", null,
                    new ConfigurationManagerAttributes { Order = 4 }));
            CancelX = c.Bind(CancelSection, "Position left - right (%)", 1.25f,
                new ConfigDescription("Where the button sits, from the left edge (0) to the right edge (100) of the screen. Moves live on the loading screen.",
                    new AcceptableValueRange<float>(0f, 100f), new ConfigurationManagerAttributes { Order = 3 }));
            CancelY = c.Bind(CancelSection, "Position up - down (%)", 42f,
                new ConfigDescription("Where the button sits, from the top (0) to the bottom (100) of the screen. The bottom-left corner is Fika's player list.",
                    new AcceptableValueRange<float>(0f, 100f), new ConfigurationManagerAttributes { Order = 2 }));
            CancelSize = c.Bind(CancelSection, "Size (%)", 100,
                new ConfigDescription("Size of the button.", new AcceptableValueRange<int>(50, 200), new ConfigurationManagerAttributes { Order = 1 }));

            ShowPing = c.Bind(NetSection, "Show ping and packet loss in raid", true,
                new ConfigDescription("A small line at the top left during a raid: your ping to the raid host and lost packets (a loss stays shown 30 s). Works at once.", null,
                    new ConfigurationManagerAttributes { Order = 2 }));
            ShowCard = c.Bind(NetSection, "Show connection card after the raid", true,
                new ConfigDescription("On the raid summary: that raid's average ping, jitter, packet loss and a ping graph. Works at once.", null,
                    new ConfigurationManagerAttributes { Order = 1 }));

            UnstuckKey = c.Bind(UnstuckSection, "Manual Unstuck shortcut", DefaultUnstuckShortcut,
                new ConfigDescription("Backup shortcut (default Left Alt + Right Arrow) to clear stuck hands/pickup manually while protecting active reloads under 6 seconds. Automatic unstuck always stays ON.", null,
                    new ConfigurationManagerAttributes { Order = 2, Browsable = !Plugin.IsHeadless }));
            if (UnstuckKey.Value.MainKey == UnityEngine.KeyCode.F13)
            {
                UnstuckKey.Value = DefaultUnstuckShortcut;
                c.Save();
                Plugin.Log.LogInfo("Auto Unstuck: cleared saved phantom F13 shortcut back to Left Alt + Right Arrow.");
            }
            DesyncHint = c.Bind(UnstuckSection, "Warn when the game looks out of sync", true,
                new ConfigDescription("Show a reminder to open Escape -> FORCE REJOIN when the host refuses several actions or auto unstuck stops retrying.", null,
                    new ConfigurationManagerAttributes { Order = 1, Browsable = !Plugin.IsHeadless }));

            var order = 100;
            ConfigEntry<bool> Switch(string name, string what, string risk, bool headlessOnly = false)
            {
                Risk[name] = risk;
                // the setting keeps its name in the .cfg file (players' choices stay); the settings window shows "(restart needed)"
                var e = c.Bind(FixSection, name, true, new ConfigDescription(what + " Only affects this PC. RESTART THE GAME after changing it. Leave on unless you are looking for a problem.", null,
                    new ConfigurationManagerAttributes { IsAdvanced = true, Order = order--, DispName = name + "  (restart needed)",
                        Browsable = headlessOnly && !Plugin.IsHeadless ? false : (bool?)null }));
                e.SettingChanged += (sender, args) => Notices.Switched(name, e.Value);
                return e;
            }

            NetworkGuard = Switch("Skip unreadable network messages", "A network message the game cannot read no longer throws away the other messages that arrived with it (items, bodies, hands out of sync).",
                "items, bodies and other players' actions may go out of sync on your screen");
            StuckActions = Switch("Clear stuck inventory actions", "An inventory action that never finished is cleared after a while, so hands/looting work again.",
                "stuck hands and items you can't pick up may come back");
            AutoUnstuck = Switch("Auto Unstuck", "Stops aiming-animation crashes, clears locks right when the host refuses an action, and unsticks broken hands/pickup states automatically (reloads, meds, surgery and AI are protected).",
                "rejected weapon swaps or pickup states may leave your hands stuck");
            SplitIds = Switch("Same item id for stack splits", "Another player's stack split gets the same item id on every PC.",
                "other players' split stacks may look wrong on your screen");
            LockShared = Switch("Lock shared items while a magazine is loaded or unloaded", "Two players can no longer load/unload the same thing in a shared bag, body or container at the same moment, and a bag cannot be picked up while someone works inside it. The raid host decides who is first; if it does not answer, nothing changes.",
                "two players doing the same thing in a shared bag at once can leave one of them with stuck hands or a ghost backpack");
            ReviveBody = Switch("Revived teammate body", "A revived teammate no longer turns invisible / silent on other screens (only matters when Fika's revive is on).",
                "revived teammates may turn invisible on your screen");
            CoopLoading = Switch("Faster co-op loading", "Loading work runs every frame until the raid starts (co-op loot loading took minutes).",
                "co-op raids may load slowly for you");
            LoadingFreeze = Switch("Loading screen freeze guard", "The loading screen can no longer freeze at 90% after the game's UI animation list overflows.",
                "your loading screen may freeze at 90%");
            WeatherHold = Switch("Hold early weather requests", "Raid host: a player who asks for the weather before it is ready gets it as soon as it is ready (no endless 'generating weather').",
                "when you host, a teammate may get stuck at 'generating weather'");
            CrashWait = Switch("Crash keeps the raid open for a rejoin", "Headless: a player whose game crashed gets Fika's rejoin wait instead of the raid ending at once.",
                "on this headless, a crashed player's raid may end at once", headlessOnly: true);
            RejoinCleanCopy = Switch("Clean copy for a rejoining player", "Raid host: a rejoining player starts with no stuck actions on the host.",
                "when you host, a rejoined teammate may have stuck hands");
            RejoinTraps = Switch("Trap state for a rejoining player", "Raid host: a rejoining player gets the current Labyrinth trap state.",
                "when you host, a rejoined teammate may die on traps the group made safe");
            RejoinAi = Switch("AI sees a rejoined player", "Raid host: the AI treats a rejoined player as an enemy again.",
                "when you host, the AI may ignore a rejoined teammate");
            RejoinLootClean = Switch("Clean loot list for a rejoining player", "Raid host: strips ghost loose item IDs already carried by living players and duplicate container IDs when sending world loot.",
                "a rejoining teammate may hit duplicate item ID errors");
            RejoinMovement = Switch("Movement reset for a rejoining player", "Fixes rejoined player snapshotter resets when health bars are missing and clears stale host movement buffers after 3 s.",
                "a rejoined teammate may freeze on the raid host");
            RejoinScreen = Switch("Black screen during a rejoin", "From the FORCE REJOIN / REJOIN click until the loading screen, a black 'Rejoining your raid...' screen covers the main menu so nothing can be clicked in between (closes by itself after 2 minutes at most).",
                "the main menu shows for a few seconds during a rejoin");
            RejoinStats = Switch("Keep raid stats after a rejoin", "Kills, kill list, XP, distance, looted money and time in raid from before a rejoin still count in the raid summary (saved every 5 s on this PC). Quests are not touched.",
                "the raid summary after a rejoin only shows what happened after the rejoin");
            MenuMemory = Switch("Free finished raids from memory", "Finished raids are released from memory (the game kept every raid until it was closed).",
                "memory use may grow with every raid until you restart the game");
            ScopeGuard = Switch("Scope error guard", "A scope error in the menu can no longer stop the next raid from loading.",
                "a raid may fail to load with 'Local game matching failed'");
            IconGuard = Switch("Stuck item icon guard", "No item icon stuck in the middle of the screen after moving/merging stacks.",
                "an item icon may get stuck in the middle of your screen");
            BodyGun = Switch("No gun left drawn on bodies", "A gun taken from a body is no longer still drawn on its back or sling. The game could finish loading the gun picture after the gun was already taken.",
                "a gun you took from a body may still show on that body");
        }
    }

    // Read by BepInEx ConfigurationManager (F12) through its field names.
#pragma warning disable 0649, 0169
    internal sealed class ConfigurationManagerAttributes
    {
        public bool? ShowRangeAsPercent;
        public Action<ConfigEntryBase> CustomDrawer;
        public bool? Browsable;
        public string Category;
        public object DefaultValue;
        public bool? HideDefaultButton;
        public bool? HideSettingName;
        public string Description;
        public string DispName;
        public int? Order;
        public bool? ReadOnly;
        public bool? IsAdvanced;
        public Func<object, string> ObjToStr;
        public Func<string, object> StrToObj;
    }
#pragma warning restore 0649, 0169
}
