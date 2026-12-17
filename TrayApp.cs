namespace HouseLogs;

/// <summary>The app itself: a tray icon with Open and Exit. The window exists only while it is open.</summary>
public sealed class TrayApp : ApplicationContext
{
    readonly string _folder;
    readonly Settings _cfg;
    readonly Monitor _monitor;
    readonly Control _ui = new();           // brings worker-thread events onto the window thread
    readonly Icon _icon;
    internal readonly NotifyIcon Tray = new();
    internal readonly ToolStripItem OpenItem, ExitItem;
    internal MainForm? Window { get; private set; }
    internal bool Exited { get; private set; }

    public TrayApp(string folder, Func<Bitjita>? api = null)
    {
        _folder = folder;
        _cfg = Settings.Load(folder);
        _ = _ui.Handle;
        _icon = LoadIcon(SystemInformation.SmallIconSize);
        _monitor = new Monitor(folder, api);
        _monitor.StatusChanged += () => Post(() => { SetTip(); Window?.ShowStatus(); });
        _monitor.Changed += () => Post(() => Window?.Reload());

        var menu = new ContextMenuStrip();
        OpenItem = menu.Items.Add("Open", null, (_, _) => Open());
        OpenItem.Font = new Font(OpenItem.Font, FontStyle.Bold);
        ExitItem = menu.Items.Add("Exit", null, (_, _) => Exit());
        Tray.ContextMenuStrip = menu;
        Tray.Icon = _icon;
        Tray.DoubleClick += (_, _) => Open();
        SetTip();
        Tray.Visible = true;

        _monitor.Start(_cfg);
        if (_cfg.Player == "") Open();      // nothing to do until a name is given
    }

    internal static Icon LoadIcon(Size size) =>
        new(typeof(TrayApp).Assembly.GetManifestResourceStream("house.ico")!, size);

    void Post(Action a)
    {
        try { if (!Exited && _ui.IsHandleCreated) _ui.BeginInvoke(() => { if (!Exited) a(); }); }
        catch (InvalidOperationException) { }       // closing down
    }

    void SetTip()
    {
        string t = $"House Logs{(_cfg.Player == "" ? "" : " - " + _cfg.Player)}\n{_monitor.Status}";
        Tray.Text = t.Length > 127 ? t[..124] + "..." : t;
    }

    /// <summary>Called from another thread when the exe is started a second time.</summary>
    public void OpenFromOutside() => Post(Open);

    public void Open()
    {
        if (Window == null)
        {
            Window = new MainForm(_folder, _cfg, _monitor, LoadIcon(new Size(256, 256)), () => _monitor.Start(_cfg));
            Window.FormClosed += (_, _) => { Window = null; _ui.BeginInvoke(() => GC.Collect(2, GCCollectionMode.Aggressive, true, true)); };
            Window.Show();
        }
        if (Window.WindowState == FormWindowState.Minimized) Window.WindowState = FormWindowState.Normal;
        Window.Activate();
    }

    void Exit()
    {
        if (Exited) return;
        Exited = true;
        Tray.Visible = false;
        Window?.Close();
        _monitor.Dispose();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _monitor.Dispose(); Tray.Dispose(); _icon.Dispose(); _ui.Dispose(); }
        base.Dispose(disposing);
    }
}
