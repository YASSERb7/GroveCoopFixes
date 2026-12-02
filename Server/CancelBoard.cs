using System.Collections.Concurrent;

namespace GroveCoopFixes.Server;

public record RaidIdRequest : SPTarkov.Server.Core.Models.Utils.IRequestData
{
    public string Raid { get; set; }      // Fika GroupId = the raid host's profile id (headless or player)
}

// CANCEL RAID (before START only). Every PC in the raid (players, a hosting player, the headless) asks the server once a
// second while the raid loads. The server is the referee: a raid is either cancelled or started, never both - the host
// asks /startraid before it lets START through, and a cancel after that is refused.
// A raid's entry is cleared when Fika creates the next match of the same host (a headless reuses its id every raid), and
// any entry is forgotten after 3 hours.
public sealed class CancelBoard
{
    private sealed class Entry
    {
        public string State = "open";     // open | started | cancelled
        public string By = "";
        public string ByName = "";
        public DateTime At = DateTime.UtcNow;
    }

    private readonly ConcurrentDictionary<string, Entry> _raids = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public void NewMatch(string host)
    {
        if (!string.IsNullOrEmpty(host)) _raids.TryRemove(host, out _);
    }

    private Entry Get(string raid)
    {
        foreach (var old in _raids.Where(kv => DateTime.UtcNow - kv.Value.At > TimeSpan.FromHours(3)).Select(kv => kv.Key).ToList())
            _raids.TryRemove(old, out _);
        return _raids.GetOrAdd(raid, _ => new Entry());
    }

    // A player pressed CANCEL RAID.
    public object Cancel(string raid, string who, string name, out bool changed)
    {
        changed = false;
        if (string.IsNullOrEmpty(raid)) return new { ok = false, reason = "unknown raid" };
        lock (_gate)
        {
            var e = Get(raid);
            if (e.State == "started") return new { ok = false, reason = "started" };
            if (e.State == "cancelled") return new { ok = true, by = e.ByName };
            e.State = "cancelled";
            e.By = who;
            e.ByName = name;
            e.At = DateTime.UtcNow;
            changed = true;
            return new { ok = true, by = name };
        }
    }

    public object State(string raid)
    {
        if (string.IsNullOrEmpty(raid)) return new { state = "open", by = "" };
        lock (_gate)
        {
            var e = Get(raid);
            return new { state = e.State, by = e.ByName };
        }
    }

    // The host wants to start: allowed unless the raid was cancelled first.
    public object Start(string raid, out bool refused, out string by)
    {
        refused = false;
        by = "";
        if (string.IsNullOrEmpty(raid)) return new { ok = true };
        lock (_gate)
        {
            var e = Get(raid);
            if (e.State == "cancelled")
            {
                refused = true;
                by = e.ByName;
                return new { ok = false, cancelled = true, by = e.ByName };
            }
            e.State = "started";
            e.At = DateTime.UtcNow;
            return new { ok = true };
        }
    }

    public bool IsCancelled(string raid)
    {
        lock (_gate) return !string.IsNullOrEmpty(raid) && _raids.TryGetValue(raid, out var e) && e.State == "cancelled";
    }
}
