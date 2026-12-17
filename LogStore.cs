using System.Globalization;
using System.Text;

namespace HouseLogs;

/// <summary>One deposit or withdrawal. Key is "region-id": the game numbers entries separately in each region.</summary>
public sealed record LogEntry(DateTimeOffset Time, string Player, string Action, long Quantity, string Item, string Chest, string Key)
{
    const string TimeFormat = "yyyy-MM-dd HH:mm:ss zzz";
    const string Sep = " | ";

    public string ToLine() => string.Join(Sep,
        Time.ToLocalTime().ToString(TimeFormat, CultureInfo.InvariantCulture), Clean(Player), Clean(Action),
        Quantity.ToString(CultureInfo.InvariantCulture), Clean(Item), Clean(Chest), Key);

    public static LogEntry? Parse(string line)
    {
        var p = line.Split(Sep);
        if (p.Length != 7) return null;
        if (!DateTimeOffset.TryParseExact(p[0], TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return null;
        if (!long.TryParse(p[3], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long q)) return null;
        if (!TryKey(p[6], out _, out _)) return null;
        return new LogEntry(t, p[1], p[2], q, p[4], p[5], p[6]);
    }

    /// <summary>Chest nicknames are typed by players, so keep them from breaking the line format.</summary>
    public static string Clean(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) sb.Append(c == '|' ? '/' : char.IsControl(c) || (int)c is 0x2028 or 0x2029 ? ' ' : c);
        string r = sb.ToString().Trim();
        return r == "" ? "?" : r;
    }

    static bool TryKey(string key, out int region, out long id)
    {
        region = 0; id = 0;
        int d = key.IndexOf('-');
        return d > 0 && int.TryParse(key.AsSpan(0, d), NumberStyles.None, CultureInfo.InvariantCulture, out region)
                     && long.TryParse(key.AsSpan(d + 1), NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }

    /// <summary>Oldest first. Within a second, the game's own numbering gives the order.</summary>
    public static int Compare(LogEntry a, LogEntry b)
    {
        int c = a.Time.ToUnixTimeSeconds().CompareTo(b.Time.ToUnixTimeSeconds());
        if (c != 0) return c;
        TryKey(a.Key, out int ra, out long ia); TryKey(b.Key, out int rb, out long ib);
        c = ra.CompareTo(rb);
        return c != 0 ? c : ia.CompareTo(ib);
    }
}

/// <summary>
/// The plain text .log file. The file itself is the record of what has been seen: every merge reads it back,
/// so nothing can be written twice, including after a restart.
/// </summary>
public sealed class LogStore(string path, string player)
{
    readonly object _gate = new();
    public string FilePath { get; } = path;
    public bool Exists => File.Exists(FilePath);

    public List<LogEntry> Read() => Read(out _);

    List<LogEntry> Read(out int unreadable)
    {
        unreadable = 0;
        var list = new List<LogEntry>();
        if (!File.Exists(FilePath)) return list;
        // An unreadable file must throw, not look empty, or the next write would wipe the history.
        using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs, Encoding.UTF8);
        while (r.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#') continue;
            if (LogEntry.Parse(line) is { } e) list.Add(e); else unreadable++;
        }
        return list;
    }

    /// <summary>Adds entries not already in the file and drops everything older than the cutoff.</summary>
    public (int Added, int Removed) Merge(IEnumerable<LogEntry> incoming, DateTimeOffset cutoff)
    {
        lock (_gate)
        {
            var old = Read(out int unreadable);
            var keys = new HashSet<string>(old.Count);
            var all = new List<LogEntry>(old.Count);
            foreach (var e in old)
                if (e.Time >= cutoff && keys.Add(e.Key)) all.Add(e);
            int removed = old.Count - all.Count, added = 0;
            foreach (var e in incoming)
                if (e.Time >= cutoff && keys.Add(e.Key)) { all.Add(e); added++; }
            if (added == 0 && removed == 0 && File.Exists(FilePath)) return (0, 0);

            // Lines edited by hand into something unreadable are kept in a copy rather than silently lost.
            if (unreadable > 0) File.Copy(FilePath, FilePath + ".bak", true);
            all.Sort(LogEntry.Compare);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string tmp = FilePath + ".tmp";
            using (var w = new StreamWriter(tmp, false, new UTF8Encoding(false)))
            {
                w.WriteLine($"# House Logs: storage in {player}'s house");
                w.WriteLine("# time | player | action | quantity | item | chest | entry id");
                foreach (var e in all) w.WriteLine(e.ToLine());
            }
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(tmp, FilePath, true); break; }      // a crash part-way leaves the old file whole
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Usually the window reading the file for a moment; otherwise another program holds it.
                    if (attempt >= 5) throw new IOException($"{Path.GetFileName(FilePath)} is in use by another program", e);
                    Thread.Sleep(100);
                }
            }
            return (added, removed);
        }
    }

    /// <summary>The search boxes and the action choice (empty for both actions): each narrows the list, upper and lower case alike.</summary>
    public static bool Matches(LogEntry e, string player, string item, string chest, string action = "") =>
        (action == "" || e.Action == action) && Has(e.Player, player) && Has(e.Item, item) && Has(e.Chest, chest);

    static bool Has(string text, string find) =>
        string.IsNullOrWhiteSpace(find) || text.Contains(find.Trim(), StringComparison.OrdinalIgnoreCase);
}
