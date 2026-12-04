using System.Reflection;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Callbacks;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Generators.Bot;
using SPTarkov.Server.Core.Helpers.InRaid;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Match;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Routers;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils;
using Range = SemanticVersioning.Range;
using Version = SemanticVersioning.Version;
using Path = System.IO.Path;

namespace GroveCoopFixes.Server;

public record ModMetadata : IModMetadata
{
    public string ModGuid { get; init; } = "com.grovecoopfixes.common";   // = the id on the SPT Forge (1.0.0: com.grovecoopfixes.server)
    public string Name { get; init; } = "Grove Coop Fixes";
    public string Author { get; init; } = "Grove of Tarkov";
    public List<string> Contributors { get; init; }
    public Version Version { get; init; } = new("1.1.0");
    public Range SptVersion { get; init; } = new("~4.1.6");
    public List<string> Incompatibilities { get; init; }
    public Dictionary<string, Range> ModDependencies { get; init; }
    public string Url { get; init; }
    public bool HasPrepatcher { get; init; } = false;
    public string License { get; init; } = "MIT";
}

// Sent by every PC at game start and raid start: its Grove Coop Fixes version and the personal fixes it has switched off.
public record ReportRequest : IRequestData
{
    public string Version { get; set; }
    public List<string> Off { get; set; }
    public bool Headless { get; set; }
}

// A player asks about the other PCs in his raid (profile ids).
public record PeersRequest : IRequestData
{
    public List<string> Ids { get; set; }
}

// Sent by the client plugin when the player's character is in the raid.
public record SpawnedRequest : IRequestData
{
    public string HostId { get; set; }        // Fika raid host (headless or player) profile id
    public bool IsHost { get; set; }          // this player hosts the raid on his own PC
    public bool HostIsHeadless { get; set; }
    public string Map { get; set; }
    public string Side { get; set; }
}

// Sent by the headless when it starts after it closed in the middle of a raid.
public record HostCrashRequest : IRequestData
{
    public string StartedAt { get; set; }     // UTC ISO time the cut raid started on the headless
}

public record EmptyRequest : IRequestData;

// The game's own copy of a raid end the server could not read (client SaveRescue.cs).
public record ResaveRequest : IRequestData
{
    public string Json { get; set; }
}

// One unfinished raid of one player. Created at /client/match/local/start, removed at /client/match/local/end.
// Interrupted = the player came back to the menu (or restarted the game) without ending the raid.
public sealed class LockEntry
{
    public string ProfileId { get; set; }
    public string Nickname { get; set; }
    public string Map { get; set; }
    public string Side { get; set; }
    public string TimeVariant { get; set; }
    public DateTime StartedAt { get; set; }
    public bool Spawned { get; set; }
    public DateTime? SpawnedAt { get; set; }
    public string HostId { get; set; }
    public bool IsHost { get; set; }
    public bool HostIsHeadless { get; set; }
    public bool Interrupted { get; set; }
    public DateTime? InterruptedAt { get; set; }
    public bool HostCrashed { get; set; }
    public bool EndFailed { get; set; }       // the server could not read the raid end (save rescue)
    public DateTime? EndFailedAt { get; set; }
    public string EndFailReason { get; set; }
    public bool Resaved { get; set; }         // the game's own copy of the raid end was applied
    public DateTime? RejoinUntil { get; set; }
    public int Rejoins { get; set; }
}

// config.json next to this dll (read at start; CancelRaid and LeavePenalty also while the server runs).
public sealed class CoopFixesConfig
{
    // Master switch of the server part: REJOIN / LEAVE rules, save rescue and CANCEL RAID.
    public bool Enabled { get; set; } = true;
    // LEAVE of an unfinished raid costs the same as dying in it (like live Tarkov). false = the gear from before the raid is kept.
    public bool LeavePenalty { get; set; } = true;
    // CANCEL RAID button while a raid loads (before START).
    public bool CancelRaid { get; set; } = true;
    // Minutes a player's game has to send its own copy of a raid end the server could not read.
    public int SaveRescueMinutes { get; set; } = 10;
    // Minutes a REJOIN may take from the click until the player is back in the raid.
    public int RejoinTicketMinutes { get; set; } = 10;
    // Profile copies kept in user/grove-coop-fixes/backups (one is made before every LEAVE penalty).
    public int BackupsToKeep { get; set; } = 60;
    // 0 = a raid counts as entered when the player's game says so (recommended). >0 = also after this many minutes.
    public int MinutesUntilEntered { get; set; } = 0;
}

// Rules for players whose game crashed or closed during a raid, save rescue and the CANCEL RAID referee.
//  - While such a raid is unfinished the player can only rejoin it or leave it: trading, hideout, inventory moves and
//    starting another raid are refused (so nothing can be duplicated or lost between the raid and the stash).
//  - LEAVE: like dying in the raid when LeavePenalty is on (SPT's own death rules, SPT_Data/configs/lostondeath.json),
//    otherwise the gear from before the raid is kept.
//  - Nothing is lost when the raid host (headless or the hosting player) crashed, or the player never got into the raid.
// State: user/grove-coop-fixes/locks.json, log: user/logs/grove-coop-fixes.log, profile copies: user/grove-coop-fixes/backups/.
[Injectable(InjectionType.Singleton, TypePriority = OnLoadOrder.PostLoad)]
public class CoopFixes(
    ISptLogger<CoopFixes> logger,
    SaveServer saveServer,
    ProfileHelper profileHelper,
    InRaidHelper inRaidHelper,
    PlayerScavGenerator playerScavGenerator,
    HttpResponseUtil httpResponseUtil,
    EventOutputHolder eventOutputHolder,
    JsonUtil jsonUtil,
    TimeUtil timeUtil,
    MatchCallbacks matchCallbacks,
    SPTarkov.Server.Core.Services.Commerce.MailSendService mailSendService) : IOnLoad
{
    internal static CoopFixes Instance;

    private readonly ISptLogger<CoopFixes> _log = logger;
    private readonly HttpResponseUtil _http = httpResponseUtil;
    private readonly EventOutputHolder _events = eventOutputHolder;

    private static readonly string Dir = Path.Combine("user", "grove-coop-fixes");
    private static readonly string LocksFile = Path.Combine(Dir, "locks.json");
    private static readonly string BackupDir = Path.Combine(Dir, "backups");
    private static readonly string NoticesFile = Path.Combine(Dir, "notices.json");
    private static readonly string LogFile = Path.Combine("user", "logs", "grove-coop-fixes.log");
    private static readonly string RaidRecoveryDir = Path.Combine("user", "raid-recovery");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly object _noticeGate = new();
    private Dictionary<string, LockEntry> _locks = new();
    private DateTime _locksWrittenAt;
    private CoopFixesConfig _config = new();
    private string _cfgPath;
    private DateTime _cfgAt;
    private Timer _rescueTimer;
    internal readonly CancelBoard Board = new();

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        Instance = this;
        _cfgPath = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!, "config.json");
        ReadConfig();
        Directory.CreateDirectory(Dir);
        lock (_gate) Load();

        var harmony = new Harmony("com.grovecoopfixes.server");
        var ok = Patch(harmony, typeof(MatchCallbacks), "StartLocalRaidAsync", nameof(StartLocalRaidPrefix))
                 & Patch(harmony, typeof(MatchCallbacks), "EndLocalRaidAsync", nameof(EndLocalRaidPrefix))
                 & Patch(harmony, typeof(GameCallbacks), "GameStart", nameof(GameStartPrefix))
                 & Patch(harmony, typeof(ItemEventCallbacks), "HandleEvents", nameof(HandleEventsPrefix));

        _rescueTimer = new Timer(_ => { ExpireRescues(); HostGoneCheck(); }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        HttpGuard.Warn = m => _log.Warning(m);
        HttpGuard.EndFailed = OnEndFailed;
        HttpGuard.Apply(harmony, m => _log.Info(m), m => _log.Error(m));

        // Fika server (optional): a new match of a host clears the CANCEL RAID state of that host's previous raid.
        var createMatch = AccessTools.Method(AccessTools.TypeByName("FikaServer.Services.MatchService"), "CreateMatch");
        if (createMatch != null) harmony.Patch(createMatch, prefix: new HarmonyMethod(typeof(CoopFixes), nameof(CreateMatchPrefix)));
        else _log.Warning("[Grove Coop Fixes] Fika server MatchService.CreateMatch not found - CANCEL RAID state is kept 3 hours per host instead.");
        // Fika server (optional): its list of connected headless clients, to see when a headless is gone for good (HostGoneCheck).
        var startHeadless = AccessTools.Method(AccessTools.TypeByName("FikaServer.Services.Headless.HeadlessService"), "StartHeadlessRaid");
        if (startHeadless != null) harmony.Patch(startHeadless, prefix: new HarmonyMethod(typeof(CoopFixes), nameof(StartHeadlessRaidPrefix)));

        int open;
        lock (_gate) open = _locks.Count;
        _log.Success($"[Grove Coop Fixes] Server part 1.1.0 loaded: {(_config.Enabled ? "ON" : "OFF (config.json)")}" +
                     $"{(ok ? "" : " - some SPT hooks were NOT found, see the errors above")}, leaving an unfinished raid costs gear: {(_config.LeavePenalty ? "yes" : "no")}, " +
                     $"CANCEL RAID: {(_config.CancelRaid ? "on" : "off")}, {open} unfinished raid(s) waiting.");
        return Task.CompletedTask;
    }

    // ---------------- config ----------------

    private void ReadConfig()
    {
        try
        {
            if (!File.Exists(_cfgPath)) return;
            _cfgAt = File.GetLastWriteTimeUtc(_cfgPath);
            _config = JsonSerializer.Deserialize<CoopFixesConfig>(File.ReadAllText(_cfgPath),
                new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, PropertyNameCaseInsensitive = true, AllowTrailingCommas = true }) ?? new CoopFixesConfig();
        }
        catch (Exception ex)
        {
            _log.Warning($"[Grove Coop Fixes] config.json unreadable ({ex.Message}), using the previous / default settings.");
        }
    }

    // CancelRaid / LeavePenalty switches work without a server restart.
    private void ConfigFresh()
    {
        try
        {
            if (_cfgPath != null && File.Exists(_cfgPath) && File.GetLastWriteTimeUtc(_cfgPath) != _cfgAt)
            {
                ReadConfig();
                _log.Info($"[Grove Coop Fixes] config.json re-read: CANCEL RAID {(_config.CancelRaid ? "on" : "off")}, leave penalty {(_config.LeavePenalty ? "on" : "off")}.");
            }
        }
        catch
        {
            // keep the settings we have
        }
    }

    private bool Patch(Harmony harmony, Type type, string method, string prefix)
    {
        var target = AccessTools.Method(type, method);
        if (target == null)
        {
            _log.Error($"[Grove Coop Fixes] {type.Name}.{method} not found - SPT changed, this rule is OFF.");
            return false;
        }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(CoopFixes), prefix));
        return true;
    }

    // ---------------- state ----------------

    private void Load()
    {
        try
        {
            if (!File.Exists(LocksFile))
            {
                _locks = new Dictionary<string, LockEntry>();
                _locksWrittenAt = DateTime.MinValue;
                return;
            }
            var list = JsonSerializer.Deserialize<List<LockEntry>>(File.ReadAllText(LocksFile)) ?? [];
            _locks = list.Where(l => !string.IsNullOrEmpty(l.ProfileId)).GroupBy(l => l.ProfileId).ToDictionary(g => g.Key, g => g.Last());
            _locksWrittenAt = File.GetLastWriteTimeUtc(LocksFile);
        }
        catch (Exception ex)
        {
            _log.Error($"[Grove Coop Fixes] {LocksFile} unreadable ({ex.Message}) - starting with no unfinished raids.");
            _locks = new Dictionary<string, LockEntry>();
        }
    }

    // Re-reads the file when it was changed by hand while the server runs.
    private void Refresh()
    {
        try
        {
            if (File.Exists(LocksFile) && File.GetLastWriteTimeUtc(LocksFile) != _locksWrittenAt) Load();
        }
        catch
        {
            // keep the state we have
        }
    }

    private void Save()
    {
        try
        {
            var tmp = LocksFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_locks.Values.ToList(), JsonOptions), new UTF8Encoding(false));
            File.Move(tmp, LocksFile, true);
            _locksWrittenAt = File.GetLastWriteTimeUtc(LocksFile);
        }
        catch (Exception ex)
        {
            _log.Error($"[Grove Coop Fixes] could not save {LocksFile}: {ex.Message}");
        }
    }

    private LockEntry Get(string pid)
    {
        Refresh();
        return _locks.TryGetValue(pid, out var e) ? e : null;
    }

    private void Log(string pid, string text)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {NameOf(pid)}  {text}";
        _log.Info("[Grove Coop Fixes] " + line.Substring(21));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
            File.AppendAllText(LogFile, line + Environment.NewLine, new UTF8Encoding(false));
        }
        catch
        {
            // the console line is enough
        }
    }

    private string NameOf(string pid)
    {
        try
        {
            var nick = profileHelper.GetPmcProfile(new MongoId(pid))?.Info?.Nickname;
            return string.IsNullOrEmpty(nick) ? pid : $"{nick} ({pid})";
        }
        catch
        {
            return pid;
        }
    }

    private string Nick(string pid)
    {
        try
        {
            var nick = profileHelper.GetPmcProfile(new MongoId(pid))?.Info?.Nickname;
            return string.IsNullOrEmpty(nick) ? "A player" : nick;
        }
        catch
        {
            return "A player";
        }
    }

    // Fika's headless profiles are named "headless_...".
    private bool IsHeadless(string pid)
    {
        try
        {
            var nick = profileHelper.GetPmcProfile(new MongoId(pid))?.Info?.Nickname;
            return nick != null && nick.StartsWith("headless_", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private bool Entered(LockEntry e) => e.Spawned || (_config.MinutesUntilEntered > 0 && DateTime.UtcNow - e.StartedAt > TimeSpan.FromMinutes(_config.MinutesUntilEntered));

    // Nothing to lose and nothing to ask: the host crashed, the raid end could not be saved, or the player never got in.
    private bool Free(LockEntry e) => !Entered(e) || e.HostCrashed || e.EndFailed;

    private bool SaveWaiting(LockEntry e) => e != null && e.EndFailed && !e.Resaved && e.EndFailedAt.HasValue
                                             && DateTime.UtcNow - e.EndFailedAt.Value < TimeSpan.FromMinutes(Math.Max(1, _config.SaveRescueMinutes));

    // Waiting in the menu for the player to rejoin or leave: everything else is refused.
    private bool Blocks(LockEntry e) => e != null && (SaveWaiting(e) || (e.Interrupted && !Free(e)));

    private static readonly Dictionary<string, string> MapNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["laboratory"] = "Labs", ["bigmap"] = "Customs", ["rezervbase"] = "Reserve", ["tarkovstreets"] = "Streets of Tarkov",
        ["sandbox"] = "Ground Zero", ["sandbox_high"] = "Ground Zero", ["factory4_day"] = "Factory", ["factory4_night"] = "Factory",
        ["woods"] = "Woods", ["shoreline"] = "Shoreline", ["interchange"] = "Interchange", ["lighthouse"] = "Lighthouse", ["labyrinth"] = "Labyrinth"
    };

    private static string MapName(string map) => string.IsNullOrEmpty(map) ? "a map" : MapNames.GetValueOrDefault(map, map);

    private static bool Same(string a, string b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

    // ---------------- SPT route hooks ----------------

    // /client/match/local/start: opens the raid; refuses any other raid while one is waiting for rejoin/leave.
    public static bool StartLocalRaidPrefix(StartLocalRaidRequestData info, MongoId sessionID, ref ValueTask<string> __result)
    {
        var me = Instance;
        if (me == null || !me._config.Enabled) return true;
        try
        {
            var pid = sessionID.ToString();
            if (me.IsHeadless(pid)) return true;
            string refuse = null;
            lock (me._gate)
            {
                var now = DateTime.UtcNow;
                var e = me.Get(pid);
                if (e != null)
                {
                    var sameRaid = Same(e.Map, info?.Location) && Same(e.Side, info?.PlayerSide);
                    var ticket = e.RejoinUntil.HasValue && e.RejoinUntil.Value > now;
                    if (me.SaveWaiting(e))
                    {
                        refuse = $"Your last raid on {MapName(e.Map)} is still being saved - try again in a moment.";
                        me.Log(pid, $"tried to start {info?.Location} while the raid end on {e.Map} is being rescued - refused.");
                    }
                    else if (me.Free(e))
                    {
                        me._locks.Remove(pid);
                        me.Log(pid, $"old raid on {e.Map} dropped without penalty ({(e.EndFailed ? "its end could not be saved" : e.HostCrashed ? "its host crashed" : "never entered")}).");
                        e = null;
                    }
                    else if (ticket && sameRaid)
                    {
                        e.Interrupted = false;
                        e.InterruptedAt = null;
                        e.RejoinUntil = null;
                        e.Rejoins++;
                        me.Save();
                        me.Log(pid, $"REJOINS the raid on {e.Map} (rejoin #{e.Rejoins}).");
                        return true;
                    }
                    else
                    {
                        if (!e.Interrupted)
                        {
                            e.Interrupted = true;
                            e.InterruptedAt = now;
                            me.Save();
                        }
                        refuse = $"You still have an unfinished raid on {MapName(e.Map)}. Rejoin it or leave it from the main menu first.";
                        me.Log(pid, $"tried to start {info?.Location} ({info?.PlayerSide}) while the raid on {e.Map} is unfinished - refused.");
                    }
                }

                if (refuse == null)
                {
                    me._locks[pid] = new LockEntry
                    {
                        ProfileId = pid,
                        Nickname = me.NameOf(pid),
                        Map = info?.Location,
                        Side = info?.PlayerSide,
                        TimeVariant = info?.TimeVariant,
                        StartedAt = now
                    };
                    me.Save();
                    me.Log(pid, $"raid started: {info?.Location} as {info?.PlayerSide}.");
                    return true;
                }
            }

            __result = new ValueTask<string>(me._http.GetBody<object>(null, BackendErrorCodes.PlayerInRaid, refuse));
            return false;
        }
        catch (Exception ex)
        {
            me._log.Error($"[Grove Coop Fixes] raid start check failed, raid allowed: {ex.Message}");
            return true;
        }
    }

    // /client/match/local/end: the raid ended normally (extract, death, MIA, transit...) - SPT applies the result.
    public static void EndLocalRaidPrefix(EndLocalRaidRequestData info, MongoId sessionID)
    {
        var me = Instance;
        if (me == null) return;
        try
        {
            var pid = sessionID.ToString();
            lock (me._gate)
            {
                var e = me.Get(pid);
                if (e == null) return;
                me._locks.Remove(pid);
                me.Save();
                me.Log(pid, $"raid on {e.Map} ended normally ({info?.Results?.Result}).");
            }
        }
        catch (Exception ex)
        {
            me._log.Error($"[Grove Coop Fixes] raid end bookkeeping failed: {ex.Message}");
        }
    }

    // /client/game/start: the game was (re)started. An open raid now means the game closed or crashed in it.
    public static void GameStartPrefix(MongoId sessionID)
    {
        var me = Instance;
        if (me == null || !me._config.Enabled) return;
        try
        {
            var pid = sessionID.ToString();
            lock (me._gate)
            {
                var e = me.Get(pid);
                if (e == null) return;
                var changed = false;
                if (!e.Interrupted)
                {
                    e.Interrupted = true;
                    e.InterruptedAt = DateTime.UtcNow;
                    changed = true;
                    me.Log(pid, $"game restarted during the raid on {e.Map} - must rejoin or leave.");
                }
                // This player hosted the raid on his own PC: the other players in it lost their host.
                if (e.IsHost)
                {
                    foreach (var other in me._locks.Values.Where(l => l.ProfileId != pid && l.HostId == pid && !l.HostCrashed))
                    {
                        other.HostCrashed = true;
                        changed = true;
                        me.Log(other.ProfileId, $"host {me.NameOf(pid)} crashed - leaving the raid on {other.Map} costs nothing.");
                    }
                }
                if (changed) me.Save();
            }
        }
        catch (Exception ex)
        {
            me._log.Error($"[Grove Coop Fixes] game start check failed: {ex.Message}");
        }
    }

    // /client/game/profile/items/moving: every trade, hideout, inventory, insurance and quest action.
    public static bool HandleEventsPrefix(MongoId sessionID, ref ValueTask<string> __result)
    {
        var me = Instance;
        if (me == null || !me._config.Enabled) return true;
        try
        {
            LockEntry e;
            lock (me._gate) e = me.Get(sessionID.ToString());
            if (!me.Blocks(e)) return true;

            var message = me.SaveWaiting(e)
                ? $"Your raid on {MapName(e.Map)} is being saved - one moment."
                : $"Unfinished raid on {MapName(e.Map)}: rejoin it or leave it first.";
            var output = me._events.GetOutput(sessionID);
            me._http.AppendErrorToOutput(output, message, BackendErrorCodes.PlayerInRaid);
            var body = me._http.GetBody(output, BackendErrorCodes.PlayerInRaid, message);
            me._events.ResetOutput(sessionID);
            __result = new ValueTask<string>(body);
            return false;
        }
        catch (Exception ex)
        {
            me._log.Error($"[Grove Coop Fixes] menu action check failed, action allowed: {ex.Message}");
            return true;
        }
    }

    // ---------------- routes for the client plugin ----------------

    public ValueTask<string> Hello()
    {
        ConfigFresh();
        return Json(new { mod = "grove-coop-fixes", version = "1.1.0", enabled = _config.Enabled, leavePenalty = _config.LeavePenalty, cancelRaid = _config.Enabled && _config.CancelRaid });
    }

    public ValueTask<string> Status(MongoId sessionId)
    {
        ConfigFresh();
        var pid = sessionId.ToString();
        lock (_gate)
        {
            var e = Get(pid);
            if (e == null || !_config.Enabled) return Json(new { locked = false });
            // The client asks from the main menu: being there with an open raid means it was cut.
            if (!e.Interrupted)
            {
                e.Interrupted = true;
                e.InterruptedAt = DateTime.UtcNow;
                Save();
                Log(pid, $"back in the menu without ending the raid on {e.Map} - must rejoin or leave.");
            }
            var free = Free(e);
            return Json(new
            {
                locked = true,
                map = e.Map,
                side = e.Side,
                timeVariant = e.TimeVariant,
                startedAt = e.StartedAt.ToString("O"),
                entered = Entered(e),
                hostId = e.HostId,
                isHost = e.IsHost,
                hostIsHeadless = e.HostIsHeadless,
                hostCrashed = e.HostCrashed,
                endFailed = e.EndFailed,
                saveWaiting = SaveWaiting(e),
                free,
                penalty = !free && _config.LeavePenalty,
                rejoins = e.Rejoins
            });
        }
    }

    public ValueTask<string> Spawned(SpawnedRequest r, MongoId sessionId)
    {
        var pid = sessionId.ToString();
        if (!_config.Enabled || IsHeadless(pid)) return Json(new { ok = false });
        lock (_gate)
        {
            // Only a raid opened by /client/match/local/start counts (not the hideout, not a raid that already ended).
            var e = Get(pid);
            if (e == null) return Json(new { ok = false });
            e.Spawned = true;
            e.SpawnedAt = DateTime.UtcNow;
            e.HostId = r?.HostId;
            e.IsHost = r?.IsHost ?? false;
            e.HostIsHeadless = r?.HostIsHeadless ?? false;
            e.Interrupted = false;
            e.InterruptedAt = null;
            e.RejoinUntil = null;
            Save();
            Log(pid, $"in the raid on {e.Map} (host: {(e.IsHost ? "own PC" : e.HostIsHeadless ? "headless" : NameOf(e.HostId ?? ""))}).");
        }
        return Json(new { ok = true });
    }

    // The client is about to go back into its unfinished raid: allows one raid start of that raid.
    public ValueTask<string> Rejoin(MongoId sessionId)
    {
        var pid = sessionId.ToString();
        lock (_gate)
        {
            var e = Get(pid);
            if (e == null) return Json(new { ok = false, reason = "No unfinished raid." });
            e.RejoinUntil = DateTime.UtcNow.AddMinutes(Math.Max(1, _config.RejoinTicketMinutes));
            Save();
            Log(pid, $"asked to rejoin the raid on {e.Map}.");
            return Json(new { ok = true });
        }
    }

    public async ValueTask<string> Leave(MongoId sessionId)
    {
        ConfigFresh();
        var pid = sessionId.ToString();
        LockEntry e;
        lock (_gate) e = Get(pid);
        if (e == null) return JsonText(new { ok = true, penalty = false, removed = 0 });

        if (SaveWaiting(e)) return JsonText(new { ok = false, reason = "saving" });
        if (Free(e) || !_config.Enabled || !_config.LeavePenalty)
        {
            lock (_gate)
            {
                _locks.Remove(pid);
                Save();
            }
            DeleteRaidRecoverySnapshot(pid);
            var reason = e.EndFailed ? "saveFailed" : e.HostCrashed ? "host" : !Entered(e) ? "notEntered" : "noPenalty";
            Log(pid, $"left the raid on {e.Map} without penalty ({reason}).");
            return JsonText(new { ok = true, penalty = false, removed = 0, reason });
        }

        try
        {
            Backup(pid);
            int removed;
            string what;
            if (Same(e.Side, "Savage"))
            {
                removed = profileHelper.GetScavProfile(sessionId)?.Inventory?.Items?.Count ?? 0;
                playerScavGenerator.Generate(sessionId);
                var pmc = profileHelper.GetPmcProfile(sessionId);
                if (pmc?.Info != null) pmc.Info.LastTimePlayedAsSavage = timeUtil.GetTimeStamp();
                what = "scav gear lost, new scav after the cooldown";
            }
            else
            {
                removed = Strip(profileHelper.GetPmcProfile(sessionId), sessionId);
                what = $"{removed} item(s) deleted like a death (secure container, armband, melee, special slots kept)";
            }
            await saveServer.SaveProfileAsync(sessionId);
            lock (_gate)
            {
                _locks.Remove(pid);
                Save();
            }
            DeleteRaidRecoverySnapshot(pid);
            Log(pid, $"LEFT the unfinished raid on {e.Map} as {e.Side}: {what}.");
            return JsonText(new { ok = true, penalty = true, removed, scav = Same(e.Side, "Savage") });
        }
        catch (Exception ex)
        {
            _log.Error($"[Grove Coop Fixes] leave penalty failed for {NameOf(pid)}: {ex}");
            return JsonText(new { ok = false, reason = ex.Message });
        }
    }

    // The headless started again after it closed in the middle of a raid: free the players of that raid.
    public ValueTask<string> HostCrash(HostCrashRequest r, MongoId sessionId)
    {
        var host = sessionId.ToString();
        if (!IsHeadless(host)) return Json(new { ok = false });
        var since = DateTime.MinValue;
        if (DateTime.TryParse(r?.StartedAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var t)) since = t.ToUniversalTime().AddMinutes(-10);
        var freed = 0;
        lock (_gate)
        {
            // Players of that raid: those whose game reported this host, and those still loading into it when it crashed.
            foreach (var e in _locks.Values.Where(l => !l.HostCrashed && l.StartedAt >= since && (l.HostId == host || (!l.Spawned && string.IsNullOrEmpty(l.HostId)))))
            {
                e.HostCrashed = true;
                freed++;
                Log(e.ProfileId, $"the headless crashed during the raid on {e.Map} - leaving it costs nothing.");
            }
            if (freed > 0) Save();
        }
        if (freed > 0) _log.Warning($"[Grove Coop Fixes] The headless closed in the middle of a raid (started {r?.StartedAt}): {freed} player(s) can leave it without penalty.");
        return Json(new { ok = true, freed });
    }

    // ---------------- save rescue ----------------
    // HttpGuard: /client/match/local/end failed on the server side (upload cut / connection dropped). Nothing of the raid
    // was applied. The player's game kept the exact raid end it sent and sends it again from the main menu via /resave.
    // Anti-abuse: accepted ONCE, only for this player's raid whose end failed, only within SaveRescueMinutes; until then the
    // player can't trade, move items or start a raid. No copy within the time = released without penalty.

    private static string FailReason(Exception ex)
    {
        var all = ex == null ? "" : ex.ToString();
        if (all.Contains("MinRequestBodyDataRate") || all.Contains("data arriving too slowly") || all.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            return "your connection to the server was too slow / lost data right at the end of the raid, so the raid result did not arrive in one piece";
        if (all.Contains("reset", StringComparison.OrdinalIgnoreCase) || all.Contains("aborted", StringComparison.OrdinalIgnoreCase) || all.Contains("closed", StringComparison.OrdinalIgnoreCase))
            return "your connection to the server dropped right at the end of the raid, so the raid result did not arrive";
        return "the server had an error while reading the raid result";
    }

    private void OnEndFailed(string pid, Exception ex)
    {
        if (!_config.Enabled) return;
        string map;
        lock (_gate)
        {
            var e = Get(pid);
            if (e == null || e.EndFailed) return;
            e.EndFailed = true;
            e.EndFailedAt = DateTime.UtcNow;
            e.EndFailReason = FailReason(ex);
            map = e.Map;
            Save();
            Log(pid, $"the raid end on {e.Map} could not be read by the server ({e.EndFailReason}) - waiting up to {_config.SaveRescueMinutes} min for the game's own copy.");
        }
        _log.Warning($"[Grove Coop Fixes] Raid end of {NameOf(pid)} on {map} failed on the server - save rescue started.");
    }

    public async ValueTask<string> Resave(ResaveRequest r, MongoId sessionId)
    {
        var pid = sessionId.ToString();
        LockEntry e;
        lock (_gate)
        {
            e = Get(pid);
            if (e == null || !e.EndFailed) return JsonText(new { ok = false, reason = "nothing" });   // already saved, or never failed
            if (e.Resaved) return JsonText(new { ok = false, reason = "done" });
            if (!SaveWaiting(e)) return JsonText(new { ok = false, reason = "expired" });
        }

        EndLocalRaidRequestData info;
        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(r?.Json ?? "");
            var results = node?["results"];
            var owner = results?["ProfileId"]?.ToString() ?? results?["profile"]?["_id"]?.ToString() ?? "";
            var scavId = profileHelper.GetScavProfile(sessionId)?.Id.ToString() ?? "";
            if (owner != pid && owner != scavId)
            {
                Log(pid, $"save rescue REFUSED: the copy belongs to another profile ({owner}).");
                return JsonText(new { ok = false, reason = "wrong profile" });
            }
            info = jsonUtil.Deserialize<EndLocalRaidRequestData>(r.Json) ?? throw new InvalidDataException("empty raid end");
        }
        catch (Exception ex)
        {
            Log(pid, $"save rescue REFUSED: the copy could not be read ({ex.Message}).");
            return JsonText(new { ok = false, reason = "unreadable" });
        }

        lock (_gate)
        {
            e = Get(pid);
            if (e == null || !e.EndFailed || e.Resaved || !SaveWaiting(e)) return JsonText(new { ok = false, reason = "done" });
            e.Resaved = true;      // once only, also if two requests arrive together
            Save();
        }
        var map = e.Map;
        var reason = e.EndFailReason ?? "";
        try
        {
            await matchCallbacks.EndLocalRaidAsync("/client/match/local/end", info, sessionId);
        }
        catch (Exception ex)
        {
            _log.Error($"[Grove Coop Fixes] save rescue for {NameOf(pid)} failed inside SPT: {ex}");
            Log(pid, $"save rescue of the raid on {map} FAILED inside the server ({ex.Message}).");
            return JsonText(new { ok = false, reason = "server error" });
        }
        Log(pid, $"SAVE RESCUE: the raid on {map} was saved from the game's own copy (result {info.Results?.Result}).");
        _log.Success($"[Grove Coop Fixes] Save rescue: {NameOf(pid)}'s raid on {map} saved from the game's copy.");
        Mail(sessionId, $"Your raid on {MapName(map)} was saved automatically. At the end of the raid {reason}. Your game kept the result and sent it again: XP, quest progress, found-in-raid loot and your gear are all saved as if nothing happened.");
        return JsonText(new { ok = true, map, reason });
    }

    // The game has no copy (other PC, file lost): release now instead of waiting.
    public ValueTask<string> ResaveNone(MongoId sessionId)
    {
        var pid = sessionId.ToString();
        LockEntry e;
        lock (_gate)
        {
            e = Get(pid);
            if (e == null || !SaveWaiting(e)) return Json(new { ok = false });
            _locks.Remove(pid);
            Save();
        }
        ReleaseUnsaved(pid, e, "the game had no copy of the raid result");
        return Json(new { ok = true });
    }

    private void ExpireRescues()
    {
        try
        {
            List<LockEntry> expired;
            lock (_gate)
            {
                Refresh();
                expired = _locks.Values.Where(l => l.EndFailed && !l.Resaved && l.EndFailedAt.HasValue && !SaveWaiting(l)
                                                   && DateTime.UtcNow - l.EndFailedAt.Value < TimeSpan.FromHours(6)).ToList();
                foreach (var l in expired) _locks.Remove(l.ProfileId);
                if (expired.Count > 0) Save();
            }
            foreach (var l in expired) ReleaseUnsaved(l.ProfileId, l, $"no copy arrived within {_config.SaveRescueMinutes} minutes");
        }
        catch (Exception ex)
        {
            _log.Warning("[Grove Coop Fixes] save rescue timer: " + ex.Message);
        }
    }

    private void ReleaseUnsaved(string pid, LockEntry e, string why)
    {
        DeleteRaidRecoverySnapshot(pid);
        Log(pid, $"save rescue gave up ({why}) - the raid on {e.Map} is released without penalty (gear from before the raid kept).");
        _log.Warning($"[Grove Coop Fixes] Save rescue for {NameOf(pid)} gave up ({why}) - released without penalty. Found loot of that raid is lost.");
        var text = $"Your raid on {MapName(e.Map)} could not be saved: {e.EndFailReason ?? "the server could not read the raid result"}, and {why}. Nothing was taken from you: you keep the gear you had before that raid.";
        Mail(new MongoId(pid), text);
        AddNotice(pid, "warn", "LAST RAID COULD NOT BE SAVED", text);
    }

    private void Mail(MongoId sessionId, string text)
    {
        try { mailSendService.SendSystemMessageToPlayer(sessionId, text, null); }
        catch (Exception ex) { _log.Warning("[Grove Coop Fixes] System message not sent: " + ex.Message); }
    }

    // ---------------- notices (big message in the main menu, each shown once) ----------------

    public sealed class Notice
    {
        public string Title { get; set; }
        public string Text { get; set; }
        public string Kind { get; set; } = "info";     // ok | warn | info
        public DateTime At { get; set; } = DateTime.UtcNow;
    }

    private Dictionary<string, List<Notice>> ReadNotices()
    {
        try
        {
            return File.Exists(NoticesFile)
                ? JsonSerializer.Deserialize<Dictionary<string, List<Notice>>>(File.ReadAllText(NoticesFile)) ?? new()
                : new();
        }
        catch (Exception ex)
        {
            _log.Warning("[Grove Coop Fixes] notices.json unreadable: " + ex.Message);
            return new();
        }
    }

    private void WriteNotices(Dictionary<string, List<Notice>> all)
    {
        try
        {
            var tmp = NoticesFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(all, JsonOptions), new UTF8Encoding(false));
            File.Move(tmp, NoticesFile, true);
        }
        catch (Exception ex)
        {
            _log.Warning("[Grove Coop Fixes] notices.json not saved: " + ex.Message);
        }
    }

    private void AddNotice(string pid, string kind, string title, string text)
    {
        lock (_noticeGate)
        {
            var all = ReadNotices();
            if (!all.TryGetValue(pid, out var list)) all[pid] = list = new List<Notice>();
            list.Add(new Notice { Kind = kind, Title = title, Text = text });
            WriteNotices(all);
        }
    }

    public ValueTask<string> Notices(MongoId sessionId)
    {
        var pid = sessionId.ToString();
        List<Notice> mine = null;
        lock (_noticeGate)
        {
            if (!File.Exists(NoticesFile)) return Json(new { notices = Array.Empty<object>() });
            var all = ReadNotices();
            if (all.Remove(pid, out var kept) && kept != null)
            {
                mine = kept;
                WriteNotices(all);
            }
        }
        if (mine == null || mine.Count == 0) return Json(new { notices = Array.Empty<object>() });
        Log(pid, $"shown {mine.Count} notice(s): {string.Join(" | ", mine.Select(n => n.Title))}");
        return Json(new { notices = mine.Select(n => new { kind = n.Kind, title = n.Title, text = n.Text }) });
    }

    // ---------------- teammate check ----------------
    // Kept in memory only (every PC sends it again at each raid start). Nothing is written to disk.

    private sealed record PcReport(string Version, List<string> Off, bool Headless);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PcReport> _reports = new();

    public ValueTask<string> ReportRoute(ReportRequest r, MongoId sessionId)
    {
        var version = (r?.Version ?? "?").Trim();
        if (version.Length > 20) version = version[..20];
        var off = (r?.Off ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Take(30).Select(x => x.Length > 80 ? x[..80] : x).ToList();
        _reports[sessionId.ToString()] = new PcReport(version, off, r?.Headless ?? false);
        return Json(new { ok = true });
    }

    public ValueTask<string> PeersRoute(PeersRequest r)
    {
        var peers = (r?.Ids ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Take(20).Select(id =>
        {
            var headless = IsHeadless(id);
            if (_reports.TryGetValue(id, out var rep))
                return (object)new { name = Nick(id), headless = headless || rep.Headless, found = true, version = rep.Version, off = rep.Off };
            return new { name = Nick(id), headless, found = false, version = "", off = new List<string>() };
        }).ToList();
        return Json(new { peers });
    }

    // ---------------- CANCEL RAID ----------------

    private bool CancelOn() => _config.Enabled && _config.CancelRaid;

    public ValueTask<string> CancelRoute(RaidIdRequest r, MongoId sessionId)
    {
        ConfigFresh();
        if (!CancelOn()) return Json(new { ok = false, reason = "off" });
        var pid = sessionId.ToString();
        var answer = Board.Cancel(r?.Raid, pid, Nick(pid), out var changed);
        if (changed) Log(pid, $"CANCELLED the raid of host {NameOf(r?.Raid ?? "")} before START - every player goes back to the menu, nothing lost.");
        return Json(answer);
    }

    public ValueTask<string> CancelStateRoute(RaidIdRequest r)
    {
        ConfigFresh();
        return CancelOn() ? Json(Board.State(r?.Raid)) : Json(new { state = "off", by = "" });
    }

    public ValueTask<string> StartRaidRoute(RaidIdRequest r, MongoId sessionId)
    {
        var answer = Board.Start(r?.Raid, out var refused, out var by);
        if (refused) Log(sessionId.ToString(), $"START refused: the raid was already cancelled by {by}.");
        return Json(answer);
    }

    // A PC that left a cancelled raid: its player's open raid (never entered) is dropped at once, without penalty.
    public ValueTask<string> CancelAckRoute(RaidIdRequest r, MongoId sessionId)
    {
        var pid = sessionId.ToString();
        if (IsHeadless(pid) || !Board.IsCancelled(r?.Raid)) return Json(new { ok = false });
        lock (_gate)
        {
            var e = Get(pid);
            if (e != null && !e.Spawned)
            {
                _locks.Remove(pid);
                Save();
                Log(pid, $"left the cancelled raid on {e.Map} - nothing lost.");
            }
        }
        DeleteRaidRecoverySnapshot(pid);
        return Json(new { ok = true });
    }

    public static void CreateMatchPrefix(MongoId sessionId)
    {
        try { Instance?.Board.NewMatch(sessionId.ToString()); }
        catch
        {
            // the board forgets old raids after 3 hours anyway
        }
    }

    // ---------------- headless gone for good ----------------
    // A headless that crashed and never starts again would leave its players with only "LEAVE = lose gear". Fika's server
    // drops a headless from its client list when its connection closes. A player who is out of a headless raid gets that raid
    // freed (leave without loss) only when that headless has been GONE from the list for 3 minutes in a row. A headless that
    // is still connected (raid running, raid ended normally, rejoin window) never triggers this, so closing the game to
    // escape a death can't use it. Unknown state (Fika server not found / no headless raid since the server start) = nothing.
    private static object _headlessService;
    private readonly Dictionary<string, DateTime> _hostGoneSince = new();

    public static void StartHeadlessRaidPrefix(object __instance)
    {
        _headlessService ??= __instance;
    }

    // true = connected, false = not connected, null = can't tell
    private static bool? HeadlessConnected(string hostId)
    {
        try
        {
            if (_headlessService == null || string.IsNullOrEmpty(hostId)) return null;
            var clients = AccessTools.Property(_headlessService.GetType(), "HeadlessClients")?.GetValue(_headlessService) as System.Collections.IDictionary;
            if (clients == null) return null;
            foreach (var key in clients.Keys)
                if (string.Equals(key?.ToString(), hostId, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        catch
        {
            return null;
        }
    }

    private void HostGoneCheck()
    {
        try
        {
            if (!_config.Enabled || _headlessService == null) return;
            var freed = new List<LockEntry>();
            lock (_gate)
            {
                Refresh();
                // every unfinished headless raid: time how long its headless is gone (from the moment it disappears) ...
                var open = _locks.Values.Where(l => l.HostIsHeadless && !l.IsHost && Entered(l) && !l.HostCrashed && !l.EndFailed
                                                    && !string.IsNullOrEmpty(l.HostId)).ToList();
                foreach (var host in _hostGoneSince.Keys.Where(h => open.All(l => l.HostId != h)).ToList()) _hostGoneSince.Remove(host);
                foreach (var e in open)
                {
                    var connected = HeadlessConnected(e.HostId);
                    if (connected != false)
                    {
                        _hostGoneSince.Remove(e.HostId);
                        continue;
                    }
                    if (!_hostGoneSince.TryGetValue(e.HostId, out var since)) _hostGoneSince[e.HostId] = since = DateTime.UtcNow;
                    // ... but free only players who are out of the raid (game restarted / back in the menu)
                    if (!e.Interrupted || DateTime.UtcNow - since < TimeSpan.FromMinutes(3)) continue;
                    e.HostCrashed = true;
                    freed.Add(e);
                }
                if (freed.Count > 0) Save();
            }
            foreach (var e in freed) Log(e.ProfileId, $"the headless of the raid on {e.Map} has been gone for 3 minutes (crashed, not started again) - leaving it costs nothing.");
        }
        catch (Exception ex)
        {
            _log.Warning("[Grove Coop Fixes] headless gone check: " + ex.Message);
        }
    }

    // ---------------- penalty ----------------

    // Exactly what SPT deletes when a PMC dies in a raid (InRaidHelper.DeleteInventory, rules in lostondeath.json).
    private int Strip(PmcData pmc, MongoId sessionId)
    {
        if (pmc?.Inventory?.Items == null) throw new InvalidOperationException("PMC profile has no inventory");
        var before = pmc.Inventory.Items.Count;
        inRaidHelper.DeleteInventory(pmc, sessionId);
        return before - pmc.Inventory.Items.Count;
    }

    private void Backup(string pid)
    {
        try
        {
            Directory.CreateDirectory(BackupDir);
            var nick = profileHelper.GetPmcProfile(new MongoId(pid))?.Info?.Nickname ?? "player";
            var safe = new string(nick.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
            var file = Path.Combine(BackupDir, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_{safe}_{pid}.json");
            File.WriteAllText(file, jsonUtil.Serialize(saveServer.GetProfile(new MongoId(pid)), true), new UTF8Encoding(false));
            foreach (var old in new DirectoryInfo(BackupDir).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc).Skip(Math.Max(5, _config.BackupsToKeep)))
            {
                old.Delete();
            }
        }
        catch (Exception ex)
        {
            _log.Warning($"[Grove Coop Fixes] profile copy before the penalty failed: {ex.Message}");
        }
    }

    // Raid Recovery (if installed) would otherwise offer to resume (and give back the gear of) a raid that was left.
    private static void DeleteRaidRecoverySnapshot(string pid)
    {
        foreach (var suffix in new[] { ".json", ".prev.json", ".json.tmp" })
        {
            try
            {
                var f = Path.Combine(RaidRecoveryDir, pid + suffix);
                if (File.Exists(f)) File.Delete(f);
            }
            catch
            {
                // nothing to delete
            }
        }
    }

    private static ValueTask<string> Json(object o) => new(JsonSerializer.Serialize(o));

    private static string JsonText(object o) => JsonSerializer.Serialize(o);
}

[Injectable]
public class CoopFixesRouter(JsonUtil jsonUtil, CoopFixes fixes) : StaticRouter(jsonUtil, [
    new RouteAction<EmptyRequest>("/grove-coop-fixes/hello",
        async (url, info, sessionId, output, token) => await fixes.Hello()),
    new RouteAction<EmptyRequest>("/grove-coop-fixes/status",
        async (url, info, sessionId, output, token) => await fixes.Status(sessionId)),
    new RouteAction<SpawnedRequest>("/grove-coop-fixes/spawned",
        async (url, info, sessionId, output, token) => await fixes.Spawned(info, sessionId)),
    new RouteAction<EmptyRequest>("/grove-coop-fixes/rejoin",
        async (url, info, sessionId, output, token) => await fixes.Rejoin(sessionId)),
    new RouteAction<EmptyRequest>("/grove-coop-fixes/leave",
        async (url, info, sessionId, output, token) => await fixes.Leave(sessionId)),
    new RouteAction<HostCrashRequest>("/grove-coop-fixes/hostcrash",
        async (url, info, sessionId, output, token) => await fixes.HostCrash(info, sessionId)),
    new RouteAction<RaidIdRequest>("/grove-coop-fixes/cancel",
        async (url, info, sessionId, output, token) => await fixes.CancelRoute(info, sessionId)),
    new RouteAction<RaidIdRequest>("/grove-coop-fixes/cancelstate",
        async (url, info, sessionId, output, token) => await fixes.CancelStateRoute(info)),
    new RouteAction<RaidIdRequest>("/grove-coop-fixes/startraid",
        async (url, info, sessionId, output, token) => await fixes.StartRaidRoute(info, sessionId)),
    new RouteAction<RaidIdRequest>("/grove-coop-fixes/cancelack",
        async (url, info, sessionId, output, token) => await fixes.CancelAckRoute(info, sessionId)),
    new RouteAction<ResaveRequest>("/grove-coop-fixes/resave",
        async (url, info, sessionId, output, token) => await fixes.Resave(info, sessionId)),
    new RouteAction<EmptyRequest>("/grove-coop-fixes/resavenone",
        async (url, info, sessionId, output, token) => await fixes.ResaveNone(sessionId)),
    new RouteAction<EmptyRequest>("/grove-coop-fixes/notices",
        async (url, info, sessionId, output, token) => await fixes.Notices(sessionId)),
    new RouteAction<ReportRequest>("/grove-coop-fixes/report",
        async (url, info, sessionId, output, token) => await fixes.ReportRoute(info, sessionId)),
    new RouteAction<PeersRequest>("/grove-coop-fixes/peers",
        async (url, info, sessionId, output, token) => await fixes.PeersRoute(info))
]);
