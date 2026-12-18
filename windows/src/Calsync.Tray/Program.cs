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
    private static int Main(string[] args)
    {
        var files = new AppFiles(DataDir);
        if (args.Length > 0) return RunCommandLine(files, args);

        // One tray app per Windows user.
        using var mutex = new Mutex(true, @"Local\Calsync.Tray", out var first);
        if (!first) return 0;

        ApplicationConfiguration.Initialize();
        var controller = MakeController(files, saveSettings: true);
        Application.Run(new TrayContext(controller));
        return 0;
    }

    /// <summary>
    /// <c>Calsync.exe -Once</c>: one sync with no window and no output, for
    /// Task Scheduler. The result is in the exit code and the log;
    /// calsync-cli.exe prints it.
    /// </summary>
    private static int RunCommandLine(AppFiles files, string[] args)
    {
        CliOptions options;
        try
        {
            options = CommandLine.Parse(args);
        }
        catch (CliUsageException e)
        {
            new FileLog(files.LogPath).Write($"command line: {e.Message}");
            return ExitCodes.Usage;
        }
        if (options.Command == CliCommand.Help)
        {
            MessageBox.Show(CommandLine.Usage, "Calsync");
            return ExitCodes.Ok;
        }
        var controller = MakeController(files, saveSettings: false);
        return CommandLine.RunAsync(controller, options, TextWriter.Null, TextWriter.Null).GetAwaiter().GetResult();
    }

    private static SyncController MakeController(AppFiles files, bool saveSettings) =>
        files.MakeController(
            data => ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser),
            data => ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser),
            new HttpClientTransport(), Environment.MachineName, saveSettings);

    public static void OpenInShell(string target) =>
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
}
