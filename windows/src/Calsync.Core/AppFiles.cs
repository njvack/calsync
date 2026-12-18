namespace Calsync.Core;

/// <summary>
/// Where the app keeps its settings, tokens, log and lock file, and how to
/// build a <see cref="SyncController"/> from them. Calsync.exe and
/// calsync-cli.exe share one folder, so they share sign-ins.
/// </summary>
public sealed class AppFiles(string directory)
{
    public string Directory { get; } = directory;
    public string SettingsPath => Path.Combine(Directory, "settings.json");
    public string TokensDirectory => Path.Combine(Directory, "tokens");
    public string LogPath => Path.Combine(Directory, "calsync.log");
    public string LockPath => Path.Combine(Directory, "sync.lock");

    /// <param name="protect">Encrypts tokens before they're written (DPAPI on Windows).</param>
    /// <param name="unprotect">Decrypts them.</param>
    /// <param name="saveSettings">
    /// Writes the settings back, which keeps the machine ID stable from the
    /// first launch. The command line leaves the file alone.
    /// </param>
    public SyncController MakeController(Func<byte[], byte[]> protect, Func<byte[], byte[]> unprotect,
        IHttpTransport transport, string machineName, bool saveSettings)
    {
        var settings = AppSettings.Load(SettingsPath);
        if (saveSettings) settings.Save(SettingsPath);
        var tokens = new FileTokenStore(TokensDirectory, protect, unprotect);
        return new SyncController(settings, SettingsPath, tokens, transport, new FileLog(LogPath), machineName,
            LockPath);
    }
}
