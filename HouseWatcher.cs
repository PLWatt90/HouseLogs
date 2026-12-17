namespace HouseLogs;

/// <summary>One player's house: fetches what is new, finds older chests, and keeps the log file and state up to date.</summary>
public sealed class HouseWatcher
{
    /// <summary>Re-read this much before the last check, in case Bitjita received entries late.</summary>
    static readonly TimeSpan Overlap = TimeSpan.FromHours(2);
    /// <summary>Keep checking a chest this long after it leaves the house listing (it may only be empty).</summary>
    static readonly TimeSpan Linger = TimeSpan.FromDays(7);
    static readonly TimeSpan Daily = TimeSpan.FromHours(24);
    /// <summary>
    /// A chest no longer in the house counts as one of its chests if a player used it and a known house chest within
    /// this many seconds: the game needs the player in reach of both, and a house interior is closed off from outside.
    /// </summary>
    public const int SameRoomSeconds = 5;

    readonly Bitjita _api;
    readonly Settings _cfg;
    readonly Func<DateTimeOffset> _now;
    readonly string _statePath;
    HouseState _state;

    public LogStore Store { get; }
    public event Action<string>? Progress;
    /// <summary>The log file changed.</summary>
    public event Action? Changed;

    public HouseWatcher(Bitjita api, Settings cfg, string folder, Func<DateTimeOffset>? now = null)
    {
        _api = api; _cfg = cfg; _now = now ?? (() => DateTimeOffset.UtcNow);
        Store = new LogStore(LogPath(folder, cfg.Player), cfg.Player);
        _statePath = Path.Combine(folder, Files.SafeName(cfg.Player) + ".state.json");
        _state = Files.LoadJson<HouseState>(_statePath) ?? new HouseState();
    }

    public static string LogPath(string folder, string player) => Path.Combine(folder, Files.SafeName(player) + ".log");

    DateTimeOffset Cutoff => _now().AddDays(-_cfg.KeepDays);

    void Merge(IEnumerable<LogEntry> entries)
    {
        var (added, removed) = Store.Merge(entries, Cutoff);
        if (added + removed > 0) Changed?.Invoke();
    }

    /// <summary>One check. Returns a line for the status bar; throws BitjitaException when the source cannot be read.</summary>
    public async Task<string> Check(CancellationToken ct)
    {
        if (Store.Exists) Merge([]);      // old entries go at their time even while Bitjita is unreachable

        if (_state.PlayerId == "")
        {
            Progress?.Invoke($"Looking up {_cfg.Player}...");
            if (await _api.FindPlayer(_cfg.Player, ct) is not { } p) return $"Bitjita knows no player called \"{_cfg.Player}\"";
            _state.PlayerId = p.Id;
        }

        var started = _now(); var cutoff = Cutoff;
        // Fill the whole period the first time, when the user keeps entries longer than before, or if the log was deleted.
        bool fill = _state.FilledFrom is not { } from || cutoff < from || !Store.Exists;
        bool full = fill || _state.LastFullPass is not { } last || started - last > Daily;
        if (fill) _state.LastChestSearch = null;

        var current = await _api.HouseChests(_state.PlayerId, ct);
        if (current == null && _state.Chests.Count == 0) return $"{_cfg.Player} has no house that Bitjita knows of";
        foreach (var (id, name) in current ?? [])
        {
            if (!_state.Chests.TryGetValue(id, out var c)) _state.Chests[id] = c = new Chest();
            c.Name = name; c.LastSeen = started;
        }

        var todo = _state.Chests.Where(c => fill || c.Value.SyncedTo == null || started - c.Value.LastSeen < Linger).ToList();
        var found = new List<LogEntry>(); var read = new List<Chest>();
        try
        {
            for (int i = 0; i < todo.Count; i++)
            {
                var (id, chest) = todo[i];
                Progress?.Invoke(full ? $"Reading the history of chest {i + 1} of {todo.Count}..." : $"Checking chest {i + 1} of {todo.Count}...");
                var since = full || chest.SyncedTo is not { } s || s - Overlap < cutoff ? cutoff : s - Overlap;
                foreach (var e in await _api.ChestLog(id, since, int.MaxValue, ct)) found.Add(e.ToEntry(chest.Name));
                read.Add(chest);
            }
        }
        finally
        {
            // Keep what arrived even if a later chest failed; chests not reached stay behind and are read next time.
            // A chest counts as read only once its entries are safely in the file (which may be locked by another program).
            Merge(found);
            foreach (var c in read) c.SyncedTo = started;
            SaveState();
        }
        if (full) { _state.FilledFrom = cutoff; _state.LastFullPass = started; SaveState(); }

        if (_state.LastChestSearch is not { } searched || started - searched > Daily)
        {
            await FindOlderChests(started, cutoff, ct);
            _state.LastChestSearch = started;
            SaveState();
        }
        int here = _state.Chests.Values.Count(c => c.LastSeen == started), older = _state.Chests.Count - here;
        return $"Watching {here} chest{(here == 1 ? "" : "s")}" + (older > 0 ? $", history from {older} removed" : "");
    }

    void SaveState() => Files.SaveJson(_statePath, _state);

    /// <summary>
    /// Chests taken out of the house before the app saw them. Bitjita keeps their entries but not their name or place,
    /// so they are recognised by use together with known house chests (see SameRoomSeconds).
    /// </summary>
    async Task FindOlderChests(DateTimeOffset started, DateTimeOffset cutoff, CancellationToken ct)
    {
        Progress?.Invoke("Looking for chests that were removed from the house...");
        var since = _state.LastChestSearch is { } l && l.AddDays(-1) > cutoff ? l.AddDays(-1) : cutoff;
        var candidates = (await _api.PlayerLog(_state.PlayerId, since, ct))
            .Where(e => e.ObjectId != "" && !_state.Chests.ContainsKey(e.ObjectId))
            .GroupBy(e => e.ObjectId).ToDictionary(g => g.Key, g => g.ToList());
        if (candidates.Count == 0) return;

        // For removed chests, other players' use is evidence too. Chests that still stand somewhere have to qualify on the owner's own use.
        int n = 0; var gone = candidates.Where(c => c.Value[0].BuildingName == "").Select(c => c.Key).ToList();
        foreach (string id in gone)
        {
            Progress?.Invoke($"Checking removed chest {++n} of {gone.Count}...");
            candidates[id].AddRange(await _api.ChestLog(id, since, 1, ct));
        }

        var house = new Dictionary<string, List<long>>();     // player to times of use of house chests, sorted
        void Use(string player, long t)
        {
            if (!house.TryGetValue(player, out var v)) house[player] = v = [];
            int at = v.BinarySearch(t); if (at < 0) v.Insert(~at, t);
        }
        bool Near(string player, long t)
        {
            if (!house.TryGetValue(player, out var v)) return false;
            int at = v.BinarySearch(t - SameRoomSeconds); if (at < 0) at = ~at;
            return at < v.Count && v[at] <= t + SameRoomSeconds;
        }
        foreach (var e in Store.Read()) Use(e.Player, e.Time.ToUnixTimeSeconds());

        // Each chest recognised can vouch for others that stood beside it, so repeat until nothing is added.
        var accepted = new List<string>();
        for (bool again = true; again;)
        {
            again = false;
            foreach (var (id, uses) in candidates.ToList())
            {
                if (!uses.Any(e => Near(LogEntry.Clean(e.Player), e.Time.ToUnixTimeSeconds()))) continue;
                foreach (var e in uses) Use(LogEntry.Clean(e.Player), e.Time.ToUnixTimeSeconds());
                candidates.Remove(id); accepted.Add(id); again = true;
            }
        }

        n = 0;
        foreach (string id in accepted)
        {
            Progress?.Invoke($"Reading the history of removed chest {++n} of {accepted.Count}...");
            var log = await _api.ChestLog(id, cutoff, int.MaxValue, ct);
            if (log.Count == 0) continue;
            string name = Bitjita.ChestName(log[0].Nickname, log[0].BuildingName, id);
            Merge(log.Select(e => e.ToEntry(name)));
            _state.Chests[id] = new Chest { Name = name, SyncedTo = started, LastSeen = log[0].BuildingName == "" ? null : started.AddSeconds(-1) };
            SaveState();
        }
    }
}

/// <summary>Runs the checks on a timer in the background. Events arrive on a worker thread.</summary>
public sealed class Monitor(string folder, Func<Bitjita>? api = null) : IDisposable
{
    CancellationTokenSource? _cts;
    SemaphoreSlim _wake = new(0);
    Task _run = Task.CompletedTask;

    public string Status { get; private set; } = "Not started";
    public event Action? StatusChanged, Changed;

    void Say(string s) { Status = s; StatusChanged?.Invoke(); }

    public void Start(Settings cfg)
    {
        Stop();
        cfg = cfg.Copy();      // the window may change its own copy while a check is running
        if (cfg.Player == "") { Say("Enter a player name, then press Check now"); return; }
        _cts = new CancellationTokenSource();
        _wake = new SemaphoreSlim(0);
        var (ct, wake, before) = (_cts.Token, _wake, _run);
        // The previous run must be finished before a new one touches the same files.
        _run = Task.Run(async () => { try { await before; } catch { } await Loop(cfg, wake, ct); });
    }

    public void CheckNow() { if (_wake.CurrentCount == 0) _wake.Release(); }

    async Task Loop(Settings cfg, SemaphoreSlim wake, CancellationToken ct)
    {
        using var client = api?.Invoke() ?? new Bitjita();
        int failures = 0;
        try
        {
            var watcher = new HouseWatcher(client, cfg, folder);
            watcher.Progress += Say;
            watcher.Changed += () => Changed?.Invoke();
            while (true)
            {
                double minutes = cfg.CheckMinutes;
                try
                {
                    string s = await watcher.Check(ct);
                    failures = 0;
                    Say($"{s}. Checked {DateTime.Now:HH:mm}");
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // Ease off while something is wrong, but no longer than an hour.
                    minutes = Math.Max(minutes, Math.Min(60, minutes * Math.Pow(2, Math.Min(failures++, 6))));
                    Say($"{e.Message}. Trying again at {DateTime.Now.AddMinutes(minutes):HH:mm}");
                }
                GC.Collect(2, GCCollectionMode.Aggressive, true, true);      // idle for minutes now: give the memory back
                await wake.WaitAsync(TimeSpan.FromMinutes(minutes), ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Stop() { _cts?.Cancel(); _cts = null; }

    public void Dispose()
    {
        Stop();
        try { _run.Wait(3000); } catch { }
    }
}
