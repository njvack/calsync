using System.Diagnostics;
using System.Security.Cryptography;
using Calsync.Core;

namespace Calsync.Tray;

internal static class Program
{
    /// <summary>%LOCALAPPDATA%\Calsync: settings, tokens and the log.</summary>
    public static readonly string DataDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Calsync");

    [STAThread]
    private static void Main()
    {
        // One copy per Windows user.
        using var mutex = new Mutex(true, @"Local\Calsync.Tray", out var first);
        if (!first) return;

        ApplicationConfiguration.Initialize();

        var settingsPath = Path.Combine(DataDir, "settings.json");
        var settings = AppSettings.Load(settingsPath);
        settings.Save(settingsPath); // Keeps the MachineId stable from the first launch.
        var tokens = new FileTokenStore(Path.Combine(DataDir, "tokens"),
            data => ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser),
            data => ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser));
        var log = new FileLog(Path.Combine(DataDir, "calsync.log"));
        var controller = new SyncController(settings, settingsPath, tokens, new HttpClientTransport(), log,
            Environment.MachineName);

        Application.Run(new TrayContext(controller));
    }

    public static void OpenInShell(string target) =>
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
}
