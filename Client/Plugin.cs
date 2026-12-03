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
    // and writes one line in the log. On an SPT/Fika version it was not tested on, the whole mod stays off.
    [BepInPlugin(Guid, ModName, ModVersion)]
    [BepInDependency("com.fika.core", BepInDependency.DependencyFlags.HardDependency)]
    [BepInDependency("com.fika.headless", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("com.vektys.raidrecovery", BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.grovecoopfixes.common";
        public const string ModName = "Grove Coop Fixes";
        public const string ModVersion = "1.0.0";

        internal static readonly Version TestedSpt = new Version(4, 1, 6);
        internal static readonly Version TestedFika = new Version(2, 4, 6);

        internal static Plugin Instance;
        internal static ManualLogSource Log;
        internal static bool IsHeadless;

        private readonly List<string> _on = new List<string>();
        private readonly List<string> _off = new List<string>();
        private bool _active;

        private void Awake()
        {
            Instance = this;
            Log = Logger;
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
            if (!tested && !Settings.AllowUntested.Value)
            {
                var off = $"OFF - made for SPT {TestedSpt} + Fika {TestedFika}, this game has SPT {Show(spt)} + Fika {Show(fika)}. Nothing was changed. Wait for a Grove Coop Fixes update.";
                Settings.Status.Value = off;
                Log.LogWarning(off);
                return;
            }

            var h = new Harmony(Guid);
            var player = !IsHeadless;

            // 1. sync & network
            Fix("Skip unreadable network messages", Settings.NetworkGuard, true, () => NetworkGuard.Apply(h));
            Fix("Clear stuck inventory actions", Settings.StuckActions, true, () => BusyActions.Apply(h));
            Fix("Same item id for stack splits", Settings.SplitIds, true, () => ItemIdFix.Apply(h));
            Fix("Revived teammate body", Settings.ReviveBody, player, () => ReviveBodyFix.Apply(h));
            // 2. loading
            Fix("Faster co-op loading", Settings.CoopLoading, player, () => CoopLoading.Apply(h));
            Fix("Loading screen freeze guard", Settings.LoadingFreeze, player, () => TweenGuard.Apply(h));
            Fix("Hold early weather requests", Settings.WeatherHold, true, () => WeatherHold.Apply(h));
            // 3. rejoin
            Fix("Crash keeps the raid open for a rejoin", Settings.CrashWait, IsHeadless, () => HeadlessCrash.ApplyCrashWait(h));
            Fix("Rejoin help on the raid host", null, Settings.RejoinCleanCopy.Value || Settings.RejoinTraps.Value || Settings.RejoinAi.Value,
                () => RejoinHost.Apply(h, Settings.RejoinCleanCopy.Value, Settings.RejoinTraps.Value, Settings.RejoinAi.Value));
            Fix("Rejoin / leave screen after a crash", Settings.RejoinScreen, player, () => RaidLock.Apply(h, gameObject));
            Fix("Headless crash report (frees the players)", Settings.RejoinScreen, IsHeadless, () => HeadlessCrash.ApplyMarker());
            // 4. cancel raid
            Fix("Cancel raid", Settings.CancelRaid, true, () => RaidCancel.Apply(h, IsHeadless));
            // 5. saving
            Fix("Save rescue", Settings.SaveRescue, player, () => SaveRescue.Apply(h, gameObject));
            // 6. game fixes
            Fix("Free finished raids from memory", Settings.MenuMemory, player, () => MenuMemory.Apply());
            Fix("Scope error guard", Settings.ScopeGuard, player, () => OpticGuard.Apply(h));
            Fix("Stuck item icon guard", Settings.IconGuard, player, () => DragGuard.Apply(h));

            _active = true;
            var where = IsHeadless ? "headless" : "player";
            Settings.Status.Value = (tested ? "" : "UNTESTED VERSION - ") + $"Active ({where}): {_on.Count} fixes on" +
                                    (_off.Count > 0 ? $", {_off.Count} off" : "") + $". Made for SPT {TestedSpt} + Fika {TestedFika}.";
            Log.LogInfo($"{ModName} {ModVersion} active on this {where} PC: {_on.Count} on ({string.Join(", ", _on)})" +
                        (_off.Count > 0 ? $"; off: {string.Join(", ", _off)}" : "") + ".");
            if (!tested) Log.LogWarning($"Running on an untested version (SPT {Show(spt)} + Fika {Show(fika)}) because 'Run on untested versions' is on.");
        }

        private void Start()
        {
            if (!_active) return;
            // Is the server part installed? (REJOIN screen, save rescue and CANCEL RAID need it.) Asked early, so the answer
            // is there before the main menu shows.
            if (RaidLock.Instance != null || RaidCancel.Enabled || SaveRescue.Instance != null) ServerPart.Check();
            // coroutines live on this plugin's object (BepInEx keeps it for the whole game session)
            if (RaidCancel.Enabled) StartCoroutine(RaidCancel.Run());
            if (ReviveBodyFix.Enabled) StartCoroutine(ReviveBodyFix.Run());
            if (MenuMemory.Enabled) StartCoroutine(MenuMemory.Run());
        }

        private void Update()
        {
            if (!_active) return;
            Guarded("stuck action check", BusyActions.Tick);
            Guarded("co-op loading", CoopLoading.Tick);
        }

        private void OnGUI()
        {
            if (_active) RaidCancel.OnGUI();
        }

        private void Fix(string name, ConfigEntry<bool> on, bool here, Func<bool> apply)
        {
            if (!here) return;   // not used on this kind of PC (headless / player)
            if (on != null && !on.Value)
            {
                _off.Add(name);
                Log.LogInfo($"{name}: switched off in the settings.");
                return;
            }
            try
            {
                if (apply()) _on.Add(name);
                else _off.Add(name);
            }
            catch (Exception ex)
            {
                _off.Add(name);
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

    // F12 settings. Only safe things are visible; the fix switches are under F12 "Advanced settings" (for troubleshooting).
    internal static class Settings
    {
        internal static ConfigEntry<string> Status;
        internal static ConfigEntry<bool> AllowUntested;

        internal static ConfigEntry<bool> CancelButton;
        internal static ConfigEntry<float> CancelX, CancelY;
        internal static ConfigEntry<int> CancelSize;

        internal static ConfigEntry<bool> NetworkGuard, StuckActions, SplitIds, ReviveBody, CoopLoading, LoadingFreeze, WeatherHold,
            CrashWait, RejoinCleanCopy, RejoinTraps, RejoinAi, RejoinScreen, CancelRaid, SaveRescue, MenuMemory, ScopeGuard, IconGuard;

        private const string StatusSection = "0. Status";
        private const string CancelSection = "1. Cancel raid";
        private const string FixSection = "2. Fix switches (advanced)";

        internal static void Bind(ConfigFile c)
        {
            Status = c.Bind(StatusSection, "Grove Coop Fixes", "starting...",
                new ConfigDescription("What the mod is doing on this PC (set by the mod at every game start).", null,
                    new ConfigurationManagerAttributes { ReadOnly = true, HideDefaultButton = true, Order = 2 }));
            AllowUntested = c.Bind(StatusSection, "Run on untested versions", false,
                new ConfigDescription("Off = the mod only runs on the SPT/Fika versions it was tested on (safe). On = at your own risk. Restart the game after changing.", null,
                    new ConfigurationManagerAttributes { IsAdvanced = true, Order = 1 }));

            CancelButton = c.Bind(CancelSection, "Show CANCEL RAID button", true,
                new ConfigDescription("While a raid loads (before START), a CANCEL RAID button sends everyone back to the menu with nothing lost. Off = the button is hidden on this PC.", null,
                    new ConfigurationManagerAttributes { Order = 4 }));
            CancelX = c.Bind(CancelSection, "Position left - right (%)", 1.25f,
                new ConfigDescription("Where the button sits, from the left edge (0) to the right edge (100) of the screen. Moves live on the loading screen.",
                    new AcceptableValueRange<float>(0f, 100f), new ConfigurationManagerAttributes { Order = 3 }));
            CancelY = c.Bind(CancelSection, "Position up - down (%)", 42f,
                new ConfigDescription("Where the button sits, from the top (0) to the bottom (100) of the screen. The bottom-left corner is Fika's player list.",
                    new AcceptableValueRange<float>(0f, 100f), new ConfigurationManagerAttributes { Order = 2 }));
            CancelSize = c.Bind(CancelSection, "Size (%)", 100,
                new ConfigDescription("Size of the button.", new AcceptableValueRange<int>(50, 200), new ConfigurationManagerAttributes { Order = 1 }));

            var order = 100;
            ConfigEntry<bool> Switch(string name, string what) =>
                c.Bind(FixSection, name, true, new ConfigDescription(what + " Restart the game after changing. Leave on unless you are looking for a problem.", null,
                    new ConfigurationManagerAttributes { IsAdvanced = true, Order = order-- }));

            NetworkGuard = Switch("Skip unreadable network messages", "A network message the game cannot read no longer throws away the other messages that arrived with it (items, bodies, hands out of sync).");
            StuckActions = Switch("Clear stuck inventory actions", "An inventory action that never finished is cleared after a while, so hands/looting work again.");
            SplitIds = Switch("Same item id for stack splits", "Another player's stack split gets the same item id on every PC.");
            ReviveBody = Switch("Revived teammate body", "A revived teammate no longer turns invisible / silent on other screens (only matters when Fika's revive is on).");
            CoopLoading = Switch("Faster co-op loading", "Loading work runs every frame until the raid starts (co-op loot loading took minutes).");
            LoadingFreeze = Switch("Loading screen freeze guard", "The loading screen can no longer freeze at 90% after the game's UI animation list overflows.");
            WeatherHold = Switch("Hold early weather requests", "Raid host: a player who asks for the weather before it is ready gets it as soon as it is ready (no endless 'generating weather').");
            CrashWait = Switch("Crash keeps the raid open for a rejoin", "Headless: a player whose game crashed gets Fika's rejoin wait instead of the raid ending at once.");
            RejoinCleanCopy = Switch("Clean copy for a rejoining player", "Raid host: a rejoining player starts with no stuck actions on the host.");
            RejoinTraps = Switch("Trap state for a rejoining player", "Raid host: a rejoining player gets the current Labyrinth trap state.");
            RejoinAi = Switch("AI sees a rejoined player", "Raid host: the AI treats a rejoined player as an enemy again.");
            RejoinScreen = Switch("Rejoin / leave screen after a crash", "After a crash or closed game in a raid, the game's own REJOIN / LEAVE screen (needs the server part).");
            CancelRaid = Switch("Cancel raid", "The CANCEL RAID feature (needs the server part).");
            SaveRescue = Switch("Save rescue", "Keeps a copy of the raid end and sends it again if the upload was cut (needs the server part).");
            MenuMemory = Switch("Free finished raids from memory", "Finished raids are released from memory (the game kept every raid until it was closed).");
            ScopeGuard = Switch("Scope error guard", "A scope error in the menu can no longer stop the next raid from loading.");
            IconGuard = Switch("Stuck item icon guard", "No item icon stuck in the middle of the screen after moving/merging stacks.");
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
