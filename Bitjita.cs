using System.Globalization;
using System.Net;
using System.Text.Json;

namespace HouseLogs;

public sealed class BitjitaException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>An entry as Bitjita returns it. BuildingName is empty once the chest no longer exists.</summary>
public sealed record RawEntry(long Id, int Region, string ObjectId, string Player, string Action, long Quantity,
    string Item, DateTimeOffset Time, string BuildingName, string Nickname)
{
    public LogEntry ToEntry(string chest) => new(Time, Player, Action, Quantity, Item, chest, $"{Region}-{Id}");
}

/// <summary>Read-only client for Bitjita's public API (https://bitjita.com/docs/api). No login, no key.</summary>
public sealed class Bitjita : IDisposable
{
    public const int PageSize = 1000;                       // the most the API returns at once
    readonly HttpClient _http;
    readonly TimeSpan _gap;                                 // 300 ms between requests stays under its 250 per minute
    long _lastTick;
    public int Requests { get; private set; }

    public Bitjita(HttpMessageHandler? handler = null, int gapMs = 300)
    {
        _gap = TimeSpan.FromMilliseconds(gapMs);
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        })
        { BaseAddress = new Uri("https://bitjita.com"), Timeout = TimeSpan.FromSeconds(45) };
        // The API asks callers to name the app. Nothing personal goes in here.
        _http.DefaultRequestHeaders.Add("User-Agent", "HouseLogs");
        _http.DefaultRequestHeaders.Add("x-app-identifier", "HouseLogs");
    }

    async Task<JsonDocument> Get(string url, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            var wait = _gap - TimeSpan.FromMilliseconds(Environment.TickCount64 - _lastTick);
            if (_lastTick != 0 && wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            _lastTick = Environment.TickCount64;
            Requests++;
            TimeSpan pause = TimeSpan.FromSeconds(_gap == TimeSpan.Zero ? 0 : attempt == 0 ? 2 : 6);
            string problem; HttpStatusCode? status = null;
            try
            {
                using var r = await _http.GetAsync(url, ct);
                if (r.IsSuccessStatusCode)
                {
                    await using var s = await r.Content.ReadAsStreamAsync(ct);
                    return await JsonDocument.ParseAsync(s, default, ct);
                }
                status = r.StatusCode;
                problem = $"Bitjita answered {(int)r.StatusCode} {r.StatusCode}";
                if (r.StatusCode == HttpStatusCode.TooManyRequests)
                    pause = TimeSpan.FromSeconds(Math.Clamp(r.Headers.RetryAfter?.Delta?.TotalSeconds ?? 30, 1, 120));
                else if ((int)r.StatusCode < 500) throw new BitjitaException(problem, status);
            }
            catch (HttpRequestException e) { problem = "Could not reach Bitjita: " + e.Message; }
            catch (IOException e) { problem = "Connection to Bitjita broke: " + e.Message; }
            catch (JsonException) { problem = "Bitjita sent something that is not valid data"; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { problem = "Bitjita took too long to answer"; }
            if (attempt >= 2) throw new BitjitaException(problem, status);
            await Task.Delay(pause, ct);
        }
    }

    /// <summary>The id for exactly this name (upper/lower case aside), or null. The API itself matches parts of names.</summary>
    public async Task<(string Id, string Name)?> FindPlayer(string name, CancellationToken ct)
    {
        using var d = await Get("/api/players?q=" + Uri.EscapeDataString(name), ct);
        foreach (var p in Items(d.RootElement, "players"))
            if (string.Equals(Str(p, "username"), name, StringComparison.OrdinalIgnoreCase))
                return (Str(p, "entityId"), Str(p, "username"));
        return null;
    }

    /// <summary>Every chest standing in the player's own house or houses now: id to display name. Null if there is no house.</summary>
    public async Task<Dictionary<string, string>?> HouseChests(string playerId, CancellationToken ct)
    {
        var houses = new List<string>();
        try
        {
            using var d = await Get($"/api/players/{playerId}/housing", ct);
            if (d.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var h in d.RootElement.EnumerateArray())
                    if (Str(h, "playerEntityId") == playerId) houses.Add(Str(h, "buildingEntityId"));
        }
        catch (BitjitaException e) when (e.Status == HttpStatusCode.NotFound) { }
        if (houses.Count == 0) return null;

        var chests = new Dictionary<string, string>();
        foreach (string h in houses)
        {
            using var d = await Get($"/api/players/{playerId}/housing/{h}", ct);
            foreach (var i in Items(d.RootElement, "inventories"))
                if (Str(i, "entityId") is { Length: > 0 } id)
                    chests[id] = ChestName(Str(i, "buildingNickname"), Str(i, "buildingName"), id);
        }
        return chests;
    }

    /// <summary>"Fishing (Talented Woodcraft Item Storage)". The type stays in because two chests can share a nickname.</summary>
    public static string ChestName(string nickname, string building, string id)
    {
        nickname = nickname.Trim(); building = building.Trim();
        if (building == "") return "Removed chest " + (id.Length > 6 ? id[^6..] : id);
        return nickname == "" ? building : $"{nickname} ({building})";
    }

    public Task<List<RawEntry>> ChestLog(string chestId, DateTimeOffset since, int maxPages, CancellationToken ct) =>
        Log("buildingEntityId=" + chestId, since, maxPages, ct);

    public Task<List<RawEntry>> PlayerLog(string playerId, DateTimeOffset since, CancellationToken ct) =>
        Log("playerEntityId=" + playerId, since, int.MaxValue, ct);

    async Task<List<RawEntry>> Log(string who, DateTimeOffset since, int maxPages, CancellationToken ct)
    {
        var all = new List<RawEntry>();
        string from = since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        long? after = null;
        for (int page = 0; page < maxPages; page++)
        {
            // Newest first. Despite its name, afterId asks for entries older than that id.
            using var d = await Get($"/api/logs/storage?{who}&limit={PageSize}&since={from}" + (after == null ? "" : $"&afterId={after}"), ct);
            var names = new Dictionary<(string, long), string>();
            foreach (var (list, type) in new[] { ("items", "item"), ("cargos", "cargo") })
                foreach (var i in Items(d.RootElement, list))
                    names[(type, Num(i, "id"))] = ItemName(Str(i, "name"), Str(i, "rarityStr"));
            int got = 0; long lowest = long.MaxValue;
            foreach (var l in Items(d.RootElement, "logs"))
            {
                got++;
                long id = Num(l, "id");
                lowest = Math.Min(lowest, id);
                if (!l.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) continue;
                string action = Str(data, "type") switch { "deposit_item" => "Deposited", "withdraw_item" => "Withdrew", _ => "" };
                if (action == "") continue;                 // the game has no other kinds today
                string type = Str(data, "item_type"); long itemId = Num(data, "item_id");
                string building = "", nick = "";
                if (l.TryGetProperty("building", out var b) && b.ValueKind == JsonValueKind.Object)
                { building = Str(b, "buildingName"); nick = Str(b, "buildingNickname"); }
                all.Add(new RawEntry(id, (int)Num(l, "regionId"), Str(l, "objectEntityId"), Str(l, "subjectName"), action,
                    Num(data, "quantity"), names.GetValueOrDefault((type, itemId)) ?? $"Unknown {type} {itemId}", Time(Str(l, "timestamp")), building, nick));
            }
            if (got < PageSize || lowest == after) break;
            after = lowest;
        }
        return all;
    }

    /// <summary>Rarity matters for gear, where every rarity shares one name.</summary>
    static string ItemName(string name, string rarity) =>
        rarity is "" or "Common" or "Default" ? name : $"{name} ({rarity})";

    /// <summary>"2026-12-17 00:09:31.70401+00": UTC with a two-digit offset.</summary>
    internal static DateTimeOffset Time(string s) =>
        DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : [];

    static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch { JsonValueKind.String => v.GetString()!, JsonValueKind.Number => v.GetRawText(), _ => "" } : "";

    static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n) ? n
            : v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out n) ? n : 0 : 0;

    public void Dispose() => _http.Dispose();
}
