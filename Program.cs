using System.Security.Cryptography;
using System.Text;

namespace HouseLogs;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        // --data <folder> anywhere on the command line: keep settings and logs there instead of beside the exe.
        string? folder = null;
        int di = Array.IndexOf(args, "--data");
        if (di >= 0 && di + 1 < args.Length)
        {
            folder = Path.GetFullPath(args[di + 1]);
            args = args.Where((_, i) => i != di && i != di + 1).ToArray();
        }

        // --selfcheck <outFile>: everything that can go wrong silently, against a made-up server. No network.
        if (args.Length == 2 && args[0] == "--selfcheck") return Checks.Run(args[1]) ? 0 : 1;

        ApplicationConfiguration.Initialize();

        // --uicheck <outFile> <png>: the real tray menu and window, against the made-up server. No network.
        if (args.Length == 3 && args[0] == "--uicheck") return Checks.RunUi(args[1], args[2]) ? 0 : 1;

        // --once <outFile>: one live check with the settings in the data folder, then a short report.
        if (args.Length == 2 && args[0] == "--once") return Checks.Once(folder ?? DefaultFolder(), args[1]) ? 0 : 1;

        folder ??= DefaultFolder();
        // One copy per data folder. Starting it again opens the window of the one already running.
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToUpperInvariant())))[..16];
        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\HouseLogs-" + key, out bool first);
        if (!first) { signal.Set(); return 0; }

        using var app = new TrayApp(folder);
        var wait = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => app.OpenFromOutside(), null, Timeout.Infinite, false);
        Application.Run(app);
        wait.Unregister(null);
        return 0;
    }

    /// <summary>"Data" beside the exe, or Documents\House Logs if the exe sits somewhere read-only.</summary>
    static string DefaultFolder()
    {
        string beside = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "Data");
        try
        {
            Directory.CreateDirectory(beside);
            string probe = Path.Combine(beside, ".write-test");
            File.WriteAllText(probe, ""); File.Delete(probe);
            return beside;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "House Logs");
        }
    }
}
