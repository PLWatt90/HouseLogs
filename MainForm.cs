using System.Diagnostics;

namespace HouseLogs;

/// <summary>The log window. Closing it disposes it; the tray icon and the checks carry on.</summary>
public sealed class MainForm : Form
{
    readonly string _folder;
    readonly Settings _cfg;
    readonly Monitor _monitor;
    readonly Action _settingsChanged;

    internal readonly TextBox PlayerBox = new(), FindPlayer = new(), FindItem = new(), FindChest = new();
    internal readonly NumericUpDown KeepBox = new(), EveryBox = new();
    internal readonly Button SaveButton = new(), ClearButton = new(), CheckButton = new(), FolderButton = new();
    internal readonly ComboBox FindAction = new();
    internal readonly ListView List = new();
    internal readonly Label CountLabel = new(), StatusLabel = new();
    List<LogEntry> _all = [], _shown = [];
    internal IReadOnlyList<LogEntry> Rows => _shown;

    public MainForm(string folder, Settings cfg, Monitor monitor, Icon icon, Action settingsChanged)
    {
        (_folder, _cfg, _monitor, _settingsChanged) = (folder, cfg, monitor, settingsChanged);
        SuspendLayout();        // so the controls are scaled for the screen along with the window
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 9f);
        Text = "House Logs";
        Icon = icon;
        ClientSize = new Size(940, 560);
        MinimumSize = new Size(956, 320);
        StartPosition = FormStartPosition.CenterScreen;

        Label L(string t, int x, int y) => Add(new Label { Text = t, AutoSize = true }, x, y + 4);
        T Add<T>(T c, int x, int y, int w = 0, int h = 25, AnchorStyles a = AnchorStyles.Top | AnchorStyles.Left) where T : Control
        {
            c.Location = new Point(x, y); if (w > 0) c.Size = new Size(w, h); c.Anchor = a; Controls.Add(c); return c;
        }

        const int r1 = 10, r2 = 44;
        L("House of", 10, r1); Add(PlayerBox, 72, r1, 150);
        L("Keep entries for", 236, r1); Add(KeepBox, 336, r1, 60); L("days", 400, r1);
        L("Check every", 446, r1); Add(EveryBox, 522, r1, 60); L("minutes", 586, r1);
        Add(SaveButton, 646, r1 - 1, 70, 27); SaveButton.Text = "Save";
        Add(CheckButton, 722, r1 - 1, 90, 27); CheckButton.Text = "Check now";
        Add(FolderButton, 818, r1 - 1, 112, 27); FolderButton.Text = "Open log folder";
        PlayerBox.PlaceholderText = "player name";
        KeepBox.Minimum = 1; KeepBox.Maximum = Settings.MaxKeepDays;
        EveryBox.Minimum = 1; EveryBox.Maximum = Settings.MaxCheckMinutes;
        (PlayerBox.Text, KeepBox.Value, EveryBox.Value) = (cfg.Player, cfg.KeepDays, cfg.CheckMinutes);

        L("Search player", 10, r2); Add(FindPlayer, 96, r2, 130);
        L("Action", 238, r2); Add(FindAction, 284, r2, 100);
        L("Item", 396, r2); Add(FindItem, 430, r2, 168);
        L("Chest", 610, r2); Add(FindChest, 650, r2, 162);
        Add(ClearButton, 818, r2 - 1, 112, 27); ClearButton.Text = "Clear";

        Add(List, 10, 80, 920, 446, AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom);
        List.View = View.Details; List.FullRowSelect = true; List.VirtualMode = true; List.HideSelection = false;
        foreach (var (t, w, al) in new[] { ("Time", 130, 0), ("Player", 110, 0), ("Action", 75, 0), ("Quantity", 65, 1), ("Item", 230, 0), ("Chest", 285, 0) })
            List.Columns.Add(t, w, (HorizontalAlignment)al);
        List.RetrieveVirtualItem += (_, e) =>
        {
            var x = _shown[e.ItemIndex];
            e.Item = new ListViewItem([x.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), x.Player, x.Action, x.Quantity.ToString("N0"), x.Item, x.Chest])
            { ForeColor = x.Action == "Withdrew" ? Color.FromArgb(170, 60, 20) : SystemColors.WindowText };
        };
        typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(List, true);

        Add(StatusLabel, 10, 533, 640, 20, AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom); StatusLabel.AutoEllipsis = true;
        Add(CountLabel, 660, 533, 270, 20, AnchorStyles.Right | AnchorStyles.Bottom); CountLabel.TextAlign = ContentAlignment.TopRight;

        foreach (var b in new[] { FindPlayer, FindItem, FindChest }) b.TextChanged += (_, _) => Filter(false);
        FindAction.DropDownStyle = ComboBoxStyle.DropDownList;
        FindAction.Items.AddRange(["All", "Withdraw", "Deposit"]);
        FindAction.SelectedIndex = 0;
        FindAction.SelectedIndexChanged += (_, _) => Filter(false);
        ClearButton.Click += (_, _) => { FindPlayer.Text = FindItem.Text = FindChest.Text = ""; FindAction.SelectedIndex = 0; };
        SaveButton.Click += (_, _) => SaveSettings();
        PlayerBox.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; SaveSettings(); } };
        CheckButton.Click += (_, _) => CheckNow();
        FolderButton.Click += (_, _) => { Directory.CreateDirectory(_folder); Process.Start(new ProcessStartInfo(_folder) { UseShellExecute = true }); };
        ResumeLayout(false);
        PerformLayout();

        Reload();
        ShowStatus();
    }

    /// <summary>Takes a changed name or number first, so on a fresh install typing a name and pressing this is all it needs.</summary>
    void CheckNow()
    {
        bool changed = PlayerBox.Text.Trim() != _cfg.Player || KeepBox.Value != _cfg.KeepDays || EveryBox.Value != _cfg.CheckMinutes;
        if (changed || _cfg.Player == "") SaveSettings(); else _monitor.CheckNow();
    }

    void SaveSettings()
    {
        string name = PlayerBox.Text.Trim();
        if (name == "") { StatusLabel.Text = "Enter a player name, then press Check now"; PlayerBox.Focus(); return; }
        (_cfg.Player, _cfg.KeepDays, _cfg.CheckMinutes) = (name, (int)KeepBox.Value, (int)EveryBox.Value);
        try { _cfg.Save(_folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { StatusLabel.Text = "Could not save the settings: " + e.Message; return; }
        _settingsChanged();
        Reload();
    }

    public void ShowStatus() => StatusLabel.Text = _monitor.Status;

    /// <summary>Read the log file again, newest first.</summary>
    public void Reload()
    {
        try
        {
            _all = _cfg.Player == "" ? [] : new LogStore(HouseWatcher.LogPath(_folder, _cfg.Player), _cfg.Player).Read();
            _all.Reverse();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { StatusLabel.Text = "Could not read the log: " + e.Message; return; }
        Text = _cfg.Player == "" ? "House Logs" : $"House Logs - {_cfg.Player}";
        Filter(true);
    }

    void Filter(bool keepPlace)
    {
        // New entries come in at the top: if the user has scrolled down, keep the same entry in view.
        int top = keepPlace && List.IsHandleCreated && _shown.Count > 0 ? List.TopItem?.Index ?? 0 : 0;
        string? anchor = top > 0 && top < _shown.Count ? _shown[top].Key : null;
        string action = FindAction.SelectedIndex switch { 1 => "Withdrew", 2 => "Deposited", _ => "" };
        _shown = _all.Where(e => LogStore.Matches(e, FindPlayer.Text, FindItem.Text, FindChest.Text, action)).ToList();
        List.SelectedIndices.Clear();
        List.VirtualListSize = _shown.Count;
        if (anchor != null && _shown.FindIndex(e => e.Key == anchor) is >= 0 and var i) List.TopItem = List.Items[i];
        else if (_shown.Count > 0 && List.IsHandleCreated) List.EnsureVisible(0);
        List.Invalidate();
        CountLabel.Text = _shown.Count == _all.Count ? $"{_all.Count:N0} entries" : $"{_shown.Count:N0} of {_all.Count:N0} entries";
    }
}
