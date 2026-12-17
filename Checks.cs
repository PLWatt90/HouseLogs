using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;

namespace HouseLogs;

/// <summary>A made-up Bitjita that follows the rules seen on the real one: newest first, pages by afterId, since, 404s.</summary>
sealed class FakeServer : HttpMessageHandler
{
    public sealed record Row(long Id, int Region, string Chest, string Player, bool Deposit, int Item, string Type, int Qty, DateTimeOffset Time);
    public readonly List<Row> Rows = [];
    public readonly Dictionary<string, (string Building, string Nick)> Buildings = [];   // everything still standing anywhere
    public readonly List<string> InHouse = [];
    public readonly HashSet<string> Broken = [];
    public bool HasHouse = true;
    public int Calls;
    public readonly List<string> Agents = [];
    long _next = 1000;

    public void Add(string chest, string player, DateTimeOffset t, bool deposit = true, int item = 1, string type = "item", int qty = 5, int region = 14) =>
        Rows.Add(new Row(_next++, region, chest, player, deposit, item, type, qty, t));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage m, CancellationToken ct)
    {
        Calls++;
        lock (Agents) Agents.Add(m.Headers.UserAgent.ToString());
        var q = HttpUtility.ParseQueryString(m.RequestUri!.Query);
        string path = m.RequestUri.AbsolutePath;
        HttpResponseMessage Json(object o) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json") };
        HttpResponseMessage Err(HttpStatusCode c) => new(c) { Content = new StringContent("{}") };

        if (path == "/api/players")
            return Task.FromResult(Json(new { players = new[] { new { entityId = "8", username = "Ash" }, new { entityId = "7", username = "Ashwood" } }
                .Where(p => p.username.Contains(q["q"]!, StringComparison.OrdinalIgnoreCase)) }));
        if (path == "/api/players/7/housing" && HasHouse)
            return Task.FromResult(Json(new[] { new { buildingEntityId = "500", playerEntityId = "7" }, new { buildingEntityId = "501", playerEntityId = "someone else" } }));
        if (path == "/api/players/7/housing/500")
            return Task.FromResult(Json(new { inventories = InHouse.Select(c => new { entityId = c, buildingName = Buildings[c].Building, buildingNickname = Buildings[c].Nick }) }));
        if (path == "/api/logs/storage")
        {
            string? b = q["buildingEntityId"], p = q["playerEntityId"];
            if (b != null && Broken.Contains(b)) return Task.FromResult(Err(HttpStatusCode.InternalServerError));
            var since = DateTimeOffset.Parse(q["since"]!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            long after = q["afterId"] is { } a ? long.Parse(a) : long.MaxValue;
            var hit = Rows.Where(r => (b == null || r.Chest == b) && (p == null || (p == "7" && r.Player == "Ashwood")) && r.Time >= since && r.Id < after)
                .OrderByDescending(r => r.Id).Take(int.Parse(q["limit"]!)).ToList();
            return Task.FromResult(Json(new
            {
                logs = hit.Select(r => new
                {
                    id = r.Id.ToString(), objectEntityId = r.Chest, subjectEntityId = "x", subjectName = r.Player, regionId = r.Region,
                    data = new { type = r.Deposit ? "deposit_item" : "withdraw_item", item_id = r.Item, quantity = r.Qty, item_type = r.Type },
                    timestamp = r.Time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture) + "+00",
                    building = new { buildingName = Buildings.TryGetValue(r.Chest, out var g) ? g.Building : null, buildingNickname = Buildings.TryGetValue(r.Chest, out g) ? g.Nick : null },
                }),
                items = new[] { new { id = 1, name = "Fine Leather", rarityStr = "Common" }, new { id = 2, name = "Iron Hammer", rarityStr = "Epic" } },
                cargos = new[] { new { id = 1, name = "Wood Trunk", rarityStr = "Common" } },
            }));
        }
        return Task.FromResult(Err(HttpStatusCode.NotFound));
    }

    public static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A small household: two chests, one removed chest used beside them, one chest in town, one removed chest in town.</summary>
    public static FakeServer House()
    {
        var f = new FakeServer();
        f.Buildings["100001"] = ("Item Storage", "Fishing"); f.Buildings["100002"] = ("Cargo Bin", "Gear | Mats\n"); f.Buildings["200001"] = ("Large Chest", "Town");
        f.InHouse.AddRange(["100001", "100002"]);
        f.Add("100009", "Ashwood", T0.AddDays(-9));                                     // removed, linked by the next line
        f.Add("100001", "Ashwood", T0.AddDays(-9).AddSeconds(3), item: 2);
        f.Add("100008", "Briar", T0.AddDays(-8));                                     // removed, linked through a housemate
        f.Add("100009", "Briar", T0.AddDays(-8).AddSeconds(4));
        f.Add("100008", "Ashwood", T0.AddDays(-8).AddHours(1));
        f.Add("200009", "Ashwood", T0.AddDays(-7));                                     // removed, but in town: 20 seconds away
        f.Add("100001", "Ashwood", T0.AddDays(-7).AddSeconds(20));
        f.Add("200009", "Stranger", T0.AddDays(-7).AddSeconds(21));                     // same second as Ashwood indoors, different player
        f.Add("200001", "Ashwood", T0.AddDays(-6));
        f.Add("100002", "Briar", T0.AddDays(-5), false, 1, "cargo", 2);
        f.Add("100001", "Clover", T0.AddDays(-4), false);
        return f;
    }
}

static class Checks
{
    sealed class Report(string path)
    {
        readonly StringBuilder _sb = new();
        public bool Ok { get; private set; } = true;
        public void Check(string what, bool ok, object? got = null)
        {
            _sb.AppendLine($"{(ok ? "ok  " : "FAIL")} {what}{(ok || got == null ? "" : $"  (got {got})")}");
            if (!ok) Ok = false;
        }
        public void Note(string s) => _sb.AppendLine("     " + s);
        public bool Finish() { _sb.AppendLine(Ok ? "ALL PASS" : "SOME CHECKS FAILED"); File.WriteAllText(path, _sb.ToString()); return Ok; }
    }

    static string TempFolder()
    {
        string d = Path.Combine(Path.GetTempPath(), "HouseLogs-check-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d); return d;
    }

    public static bool Run(string outFile)
    {
        var r = new Report(outFile);
        string dir = TempFolder();
        try { Offline(r, dir).GetAwaiter().GetResult(); }
        catch (Exception e) { r.Check("no unexpected error", false, e); }
        finally { Directory.Delete(dir, true); }
        return r.Finish();
    }

    static async Task Offline(Report r, string root)
    {
        var none = CancellationToken.None;
        var now = FakeServer.T0;
        int folders = 0;
        string New() { string d = Path.Combine(root, "t" + folders++); Directory.CreateDirectory(d); return d; }
        HouseWatcher Watch(FakeServer f, string dir, int keep = 30, string player = "Ashwood") =>
            new(new Bitjita(f, 0), new Settings { Player = player, KeepDays = keep }, dir, () => now);
        static string Fail(Func<Task> a) { try { a().GetAwaiter().GetResult(); return ""; } catch (Exception e) { return e.GetType().Name + ": " + e.Message; } }

        // First run and restart
        var f = FakeServer.House(); string dir = New(); var w = Watch(f, dir);
        string said = await w.Check(none); var log = w.Store.Read();
        r.Check("first run fetches the history", log.Count == 8, log.Count);
        r.Check("status line counts the chests", said == "Watching 2 chests, history from 2 removed", said);
        r.Check("oldest first", log.SequenceEqual(log.OrderBy(e => e.Time)));
        r.Check("removed house chest found by the owner's use", log.Count(e => e.Chest == "Removed chest 100009") == 2);
        r.Check("removed house chest found through a housemate", log.Count(e => e.Chest == "Removed chest 100008") == 2);
        r.Check("chests in town stay out", !log.Any(e => e.Chest.Contains("Town") || e.Chest.Contains("200009")));
        r.Check("cargo and items with the same number keep their own names", log.Any(e => e.Item == "Wood Trunk") && log.Any(e => e.Item == "Fine Leather"));
        r.Check("rarity shown when not common", log.Any(e => e.Item == "Iron Hammer (Epic)"));
        r.Check("deposits and withdrawals told apart", log.Count(e => e.Action == "Withdrew") == 2 && log.Single(e => e.Player == "Clover").Action == "Withdrew");
        r.Check("a nickname with | and a line break cannot break the file", log.Any(e => e.Chest == "Gear / Mats (Cargo Bin)"), string.Join(", ", log.Select(e => e.Chest).Distinct()));
        r.Check("requests name the app and nothing else", f.Agents.All(a => a == "HouseLogs"));
        string bytes = File.ReadAllText(w.Store.FilePath);
        await w.Check(none);
        r.Check("checking again writes no duplicates", File.ReadAllText(w.Store.FilePath) == bytes);
        for (int i = 0; i < 3; i++) await Watch(f, dir).Check(none);
        r.Check("restarting three times writes no duplicates", File.ReadAllText(w.Store.FilePath) == bytes);
        int before = f.Calls; await w.Check(none);
        r.Check("a quiet check costs 2 requests plus one per chest", f.Calls - before == 4, f.Calls - before);

        // New entries, before and after a restart and a week switched off
        now = now.AddMinutes(5); f.Add("100001", "Ashwood", now.AddMinutes(-1)); await w.Check(none);
        r.Check("a new entry is added once", w.Store.Read().Count == 9 && w.Store.Read()[^1].Time == DateTimeOffset.FromUnixTimeSeconds(now.AddMinutes(-1).ToUnixTimeSeconds()));
        f.Add("100001", "Ashwood", now.AddDays(1)); f.Add("100002", "Briar", now.AddDays(6)); now = now.AddDays(7); w = Watch(f, dir); await w.Check(none);
        r.Check("entries made while the app was off are picked up", w.Store.Read().Count == 11, w.Store.Read().Count);
        f.Add("100001", "Clover", now.AddMinutes(-70)); now = now.AddMinutes(5); await w.Check(none);
        r.Check("an entry that reaches Bitjita an hour late is picked up", w.Store.Read().Count == 12, w.Store.Read().Count);
        f.Buildings["100003"] = ("Item Storage", ""); f.InHouse.Add("100003"); f.Add("100003", "Ashwood", now.AddDays(-1)); await w.Check(none);
        r.Check("a new chest is noticed and its earlier entries read", w.Store.Read().Count(e => e.Chest == "Item Storage") == 1);
        f.InHouse.Remove("100003"); f.Buildings.Remove("100003"); f.Add("100003", "Ashwood", now); now = now.AddMinutes(5); await w.Check(none);
        r.Check("a chest removed later keeps its name and last entries", w.Store.Read().Count(e => e.Chest == "Item Storage") == 2);

        // Retention
        f = FakeServer.House(); dir = New(); now = FakeServer.T0; w = Watch(f, dir, 10); await w.Check(none);
        int all = w.Store.Read().Count;
        now = FakeServer.T0.AddDays(2); await w.Check(none); log = w.Store.Read();
        r.Check("entries past the keep period are removed", all == 8 && log.Count == 6 && log.All(e => e.Time >= now.AddDays(-10)), $"{all} then {log.Count}");
        await w.Check(none); await Watch(f, dir, 10).Check(none);
        r.Check("removed entries do not come back", w.Store.Read().Count == 6, w.Store.Read().Count);
        f.Add("100001", "Ashwood", now.AddMinutes(-1)); now = FakeServer.T0.AddDays(3.5); await w.Check(none); log = w.Store.Read();
        r.Check("old entries go as new ones arrive", log.Count == 3 && log[^1].Time > FakeServer.T0, log.Count);
        foreach (string c in new[] { "100001", "100002" }) f.Broken.Add(c);
        now = FakeServer.T0.AddDays(5.5); Fail(() => w.Check(none));
        r.Check("old entries go even while Bitjita is down", w.Store.Read().Count == 2, w.Store.Read().Count);
        f.Broken.Clear(); await Watch(f, dir, 30).Check(none);
        r.Check("a longer keep period brings the older entries back", w.Store.Read().Count == 9, w.Store.Read().Count);
        await Watch(f, dir, 7).Check(none);
        r.Check("a shorter keep period trims at once", w.Store.Read().All(e => e.Time >= now.AddDays(-7)) && w.Store.Read().Count > 0);

        // Things going wrong
        f = FakeServer.House(); dir = New(); now = FakeServer.T0; f.Broken.Add("100002"); w = Watch(f, dir);
        string err = Fail(() => w.Check(none));
        r.Check("a failing chest is reported", err.Contains("Bitjita answered 500"), err);
        r.Check("what arrived before the failure is kept", w.Store.Read().Count == 3, w.Store.Read().Count);
        f.Broken.Clear(); await Watch(f, dir).Check(none);
        r.Check("the next check completes it without duplicates", w.Store.Read().Count == 8, w.Store.Read().Count);
        File.Delete(w.Store.FilePath); await w.Check(none);
        r.Check("a deleted log file is filled again", w.Store.Read().Count == 8, w.Store.Read().Count);
        // Well inside a day, so the daily full re-read cannot hide a loss; older than the two-hour overlap by the next check.
        f.Add("100001", "Ashwood", now.AddHours(5)); f.Add("100002", "Ashwood", now.AddHours(5)); now = now.AddHours(10);
        using (new FileStream(w.Store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read)) err = Fail(() => w.Check(none));
        r.Check("a locked log file is reported, not emptied", err.Contains("in use") && w.Store.Read().Count == 8, err);
        now = now.AddMinutes(5); await w.Check(none);
        r.Check("entries held up by the lock arrive afterwards", w.Store.Read().Count == 10, w.Store.Read().Count);
        File.AppendAllText(w.Store.FilePath, "my own note\n"); f.Add("100001", "Ashwood", now); await w.Check(none);
        r.Check("a hand-edited line is kept in the .bak copy", File.ReadAllText(w.Store.FilePath + ".bak").Contains("my own note") && w.Store.Read().Count == 11);
        File.WriteAllText(Path.Combine(dir, "Ashwood.state.json"), "{ broken"); await Watch(f, dir).Check(none);
        r.Check("a damaged state file causes no duplicates", w.Store.Read().Count == 11, w.Store.Read().Count);
        string typo = New();
        r.Check("an unknown player is reported", (await Watch(f, typo, 30, "ashwo").Check(none)).Contains("knows no player"));
        r.Check("a mistyped name leaves no files behind", Directory.GetFileSystemEntries(typo).Length == 0);
        r.Check("a name in other letter case works", (await Watch(f, New(), 30, "ASHWOOD").Check(none)).StartsWith("Watching"));
        r.Check("a player without a house is reported", (await Watch(f, New(), 30, "Ash").Check(none)).Contains("has no house"));

        // More than one page
        f = FakeServer.House(); dir = New(); now = FakeServer.T0;
        for (int i = 0; i < 2500; i++) f.Add("100001", "Briar", now.AddHours(-2).AddSeconds(i));
        w = Watch(f, dir); await w.Check(none);
        r.Check("more than two pages of entries all arrive", w.Store.Read().Count == 2508, w.Store.Read().Count);

        // Search
        log = w.Store.Read();
        int Find(string p, string i, string c) => log.Count(e => LogStore.Matches(e, p, i, c));
        r.Check("search by player", Find("clover", "", "") == 1 && Find("bria", "", "") == 2503);
        r.Check("search by item", Find("", "hammer", "") == 1 && Find("", " TRUNK ", "") == 1, Find("", "hammer", ""));
        r.Check("search by chest", Find("", "", "removed") == 4 && Find("", "", "gear / mats") == 1, Find("", "", "removed"));
        r.Check("searches combine", Find("briar", "trunk", "gear") == 1 && Find("clover", "trunk", "") == 0);
        r.Check("filter by action", log.Count(e => LogStore.Matches(e, "", "", "", "Withdrew")) == 2 && log.Count(e => LogStore.Matches(e, "briar", "", "", "Withdrew")) == 1 && log.Count(e => LogStore.Matches(e, "", "", "", "Deposited")) == 2506);
        r.Check("each box searches only its own column", Find("fishing", "", "") == 0 && Find("", "briar", "") == 0 && Find("", "", "leather") == 0);

        // File format
        var sample = new LogEntry(new DateTimeOffset(2026, 7, 1, 1, 2, 3, TimeSpan.Zero), "A", "Deposited", 7, "B", "C", "14-9");
        r.Check("a line reads back as written", LogEntry.Parse(sample.ToLine()) is { } back && back == sample with { Time = back.Time } && back.Time == sample.Time, sample.ToLine());
    }

    /// <summary>An empty data folder: nothing is asked for or written until a name is typed and Check now pressed.</summary>
    static void FreshInstall(Report r, string png)
    {
        string dir = TempFolder();
        var f = FakeServer.House();
        // The made-up entries are from a fixed date, so give them today's for the default keep period.
        var shift = DateTimeOffset.UtcNow - FakeServer.T0;
        for (int i = 0; i < f.Rows.Count; i++) f.Rows[i] = f.Rows[i] with { Time = f.Rows[i].Time + shift };
        using (var app = new TrayApp(dir, () => new Bitjita(f, 0)))
        {
            async void Script(object? s, EventArgs e)
            {
                Application.Idle -= Script;
                try
                {
                    await Task.Delay(500);
                    var w = app.Window;
                    r.Check("fresh install: the window opens by itself", w is { Visible: true });
                    r.Check("fresh install: no player and no entries", w!.PlayerBox.Text == "" && w.List.VirtualListSize == 0);
                    using (var bmp = new Bitmap(w.Width, w.Height)) { w.DrawToBitmap(bmp, new Rectangle(Point.Empty, w.Size)); bmp.Save(png); }
                    w.CheckButton.PerformClick(); await Task.Delay(300);
                    r.Check("fresh install: Check now without a name asks for one", w.StatusLabel.Text.Contains("Enter a player name"), w.StatusLabel.Text);
                    r.Check("fresh install: nothing fetched or written so far", f.Calls == 0 && Directory.GetFileSystemEntries(dir).Length == 0);
                    w.PlayerBox.Text = " Ashwood "; w.CheckButton.PerformClick();
                    for (int i = 0; i < 200 && w.List.VirtualListSize < 8; i++) await Task.Delay(50);
                    r.Check("fresh install: a name and Check now load the history", w.List.VirtualListSize == 8, w.List.VirtualListSize);
                    r.Check("fresh install: the name is remembered", Settings.Load(dir).Player == "Ashwood");
                }
                catch (Exception x) { r.Check("fresh install: no unexpected error", false, x); }
                app.ExitItem.PerformClick();
            }
            Application.Idle += Script;
            Application.Run(app);
        }
        Directory.Delete(dir, true);
    }

    /// <summary>Drives the real tray icon, menu and window. Uses PerformClick, so it does not prove where Windows draws the icon.</summary>
    public static bool RunUi(string outFile, string png)
    {
        var r = new Report(outFile);
        FreshInstall(r, Path.ChangeExtension(png, ".fresh.png"));
        string dir = TempFolder();
        new Settings { Player = "Ashwood", KeepDays = 3650 }.Save(dir);
        var f = FakeServer.House();
        using (var app = new TrayApp(dir, () => new Bitjita(f, 0)))
        {
            async void Script(object? s, EventArgs e)
            {
                Application.Idle -= Script;
                async Task Until(Func<bool> ok) { for (int i = 0; i < 200 && !ok(); i++) await Task.Delay(50); }
                try
                {
                    r.Check("starts in the tray without a window", app.Tray.Visible && app.Window == null && Application.OpenForms.Count == 0);
                    r.Check("menu is Open and Exit", string.Join(",", app.Tray.ContextMenuStrip!.Items.Cast<ToolStripItem>().Select(i => i.Text)) == "Open,Exit");
                    await Until(() => app.Tray.Text.Contains("Watching"));
                    r.Check("tooltip shows the player and status", app.Tray.Text.Contains("Ashwood") && app.Tray.Text.Contains("Watching 2 chests"), app.Tray.Text);
                    app.OpenItem.PerformClick(); await Task.Delay(300);
                    var w = app.Window!;
                    r.Check("Open shows the window with the log, newest first", w.Visible && w.List.VirtualListSize == 8 && w.Rows[0].Player == "Clover", w.List.VirtualListSize);
                    var first = w.List.Items[0];
                    r.Check("row shows time, player, action, quantity, item, chest", first.SubItems.Count == 6 && first.SubItems[1].Text == "Clover" && first.SubItems[2].Text == "Withdrew" && first.SubItems[4].Text == "Fine Leather" && first.SubItems[5].Text == "Fishing (Item Storage)");
                    w.FindPlayer.Text = "briar"; r.Check("player box filters", w.List.VirtualListSize == 3 && w.Rows.All(x => x.Player == "Briar"), w.List.VirtualListSize);
                    w.ClearButton.PerformClick(); r.Check("Clear shows everything", w.List.VirtualListSize == 8);
                    w.FindItem.Text = "hammer"; r.Check("item box filters", w.List.VirtualListSize == 1);
                    w.FindItem.Text = ""; w.FindChest.Text = "removed"; r.Check("chest box filters", w.List.VirtualListSize == 4);
                    w.ClearButton.PerformClick(); w.FindAction.SelectedItem = "Withdraw";
                    r.Check("action list offers All, Withdraw, Deposit", string.Join(",", w.FindAction.Items.Cast<string>()) == "All,Withdraw,Deposit");
                    r.Check("Withdraw shows only withdrawals", w.List.VirtualListSize == 2 && w.Rows.All(x => x.Action == "Withdrew"), w.List.VirtualListSize);
                    w.FindPlayer.Text = "briar"; r.Check("action and player combine", w.List.VirtualListSize == 1);
                    w.FindPlayer.Text = ""; w.FindAction.SelectedItem = "Deposit"; r.Check("Deposit shows only deposits", w.List.VirtualListSize == 6 && w.Rows.All(x => x.Action == "Deposited"), w.List.VirtualListSize);
                    w.ClearButton.PerformClick(); r.Check("Clear sets the action back to All", w.FindAction.Text == "All" && w.List.VirtualListSize == 8);
                    w.FindChest.Text = "removed";
                    r.Check("count line shows the filter", w.CountLabel.Text == "4 of 8 entries", w.CountLabel.Text);
                    f.Add("100001", "Briar", DateTimeOffset.UtcNow); w.ClearButton.PerformClick(); w.CheckButton.PerformClick(); await Until(() => w.List.VirtualListSize == 9);
                    r.Check("Check now brings in a new entry while the window is open", w.List.VirtualListSize == 9, w.List.VirtualListSize);
                    foreach (Control a in w.Controls) foreach (Control b in w.Controls)
                        if (a != b && a.Bounds.IntersectsWith(b.Bounds)) r.Check($"controls do not overlap: {a.GetType().Name} '{a.Text}' and {b.GetType().Name} '{b.Text}'", false);
                    w.KeepBox.Value = 3600; w.SaveButton.PerformClick(); await Task.Delay(300);
                    r.Check("Save stores the settings", Settings.Load(dir).KeepDays == 3600);
                    using (var bmp = new Bitmap(w.Width, w.Height)) { w.DrawToBitmap(bmp, new Rectangle(Point.Empty, w.Size)); bmp.Save(png); }
                    w.Close(); await Task.Delay(300);
                    r.Check("closing the window leaves the app in the tray", w.IsDisposed && app.Window == null && app.Tray.Visible && !app.Exited);
                    app.OpenFromOutside(); await Task.Delay(300);
                    r.Check("starting the exe again opens the window", app.Window is { Visible: true });
                    app.ExitItem.PerformClick();
                    r.Check("Exit closes the window and removes the icon", app.Exited && !app.Tray.Visible && app.Window == null);
                }
                catch (Exception x) { r.Check("no unexpected error", false, x); Application.Exit(); }
            }
            Application.Idle += Script;
            Application.Run(app);
            r.Check("the program ends after Exit", true);
        }
        Directory.Delete(dir, true);
        return r.Finish();
    }

    public static bool Once(string folder, string outFile)
    {
        var r = new Report(outFile);
        var cfg = Settings.Load(folder);
        using var api = new Bitjita();
        try
        {
            var w = new HouseWatcher(api, cfg, folder); int had = w.Store.Read().Count;
            var sw = Stopwatch.StartNew();
            string said = Task.Run(() => w.Check(CancellationToken.None)).GetAwaiter().GetResult();
            var log = w.Store.Read();
            r.Note(said); r.Note($"{api.Requests} requests in {sw.Elapsed.TotalSeconds:0.0} s; {had} entries before, {log.Count} after");
            if (log.Count > 0) r.Note($"oldest {log[0].Time:yyyy-MM-dd HH:mm:ss zzz}, newest {log[^1].Time:yyyy-MM-dd HH:mm:ss zzz}");
            r.Check("no entry id appears twice", log.Select(e => e.Key).Distinct().Count() == log.Count);
            r.Check("nothing older than the keep period", log.All(e => e.Time >= DateTimeOffset.UtcNow.AddDays(-cfg.KeepDays).AddMinutes(-1)));
        }
        catch (Exception e) { r.Check("live check", false, e.Message); }
        return r.Finish();
    }
}
