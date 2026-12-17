using System.Text.Json;

namespace HouseLogs;

public sealed class Settings
{
    public string Player { get; set; } = "";
    public int KeepDays { get; set; } = 30;
    public int CheckMinutes { get; set; } = 5;

    public const int MaxKeepDays = 3650, MaxCheckMinutes = 1440;

    internal static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static Settings Load(string folder)
    {
        var s = Files.LoadJson<Settings>(Path.Combine(folder, "settings.json")) ?? new Settings();
        s.Player = (s.Player ?? "").Trim();
        s.KeepDays = Math.Clamp(s.KeepDays, 1, MaxKeepDays);
        s.CheckMinutes = Math.Clamp(s.CheckMinutes, 1, MaxCheckMinutes);
        return s;
    }

    public Settings Copy() => (Settings)MemberwiseClone();

    public void Save(string folder) => Files.SaveJson(Path.Combine(folder, "settings.json"), this);
}

/// <summary>What the app knows about the house between runs. The entries themselves live only in the .log file.</summary>
public sealed class HouseState
{
    public string PlayerId { get; set; } = "";
    /// <summary>How far back the log has been filled. Null until the first full pass has finished.</summary>
    public DateTimeOffset? FilledFrom { get; set; }
    public DateTimeOffset? LastFullPass { get; set; }
    /// <summary>Last search for chests that had already been removed from the house.</summary>
    public DateTimeOffset? LastChestSearch { get; set; }
    public Dictionary<string, Chest> Chests { get; set; } = [];
}

public sealed class Chest
{
    public string Name { get; set; } = "";
    /// <summary>Last time the house listing contained this chest; null if it was only found through old entries.</summary>
    public DateTimeOffset? LastSeen { get; set; }
    /// <summary>Entries up to here are in the log.</summary>
    public DateTimeOffset? SyncedTo { get; set; }
}

static class Files
{
    public static T? LoadJson<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Settings.Json); }
        catch (JsonException) { return null; }      // damaged: start afresh, the log file is untouched
    }

    public static void SaveJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value, Settings.Json));
        File.Move(path + ".tmp", path, true);
    }

    public static string SafeName(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        return new string(s.Select(c => bad.Contains(c) ? '_' : c).ToArray());
    }
}
