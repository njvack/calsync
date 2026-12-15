using System.Text.Json;
using System.Text.Json.Nodes;

namespace Calsync.Core;

/// <summary>
/// Everything that used to live in config.toml, saved as JSON. Mirrors the
/// Mac app's AppSettings.
/// </summary>
public sealed class AppSettings
{
    public string GoogleClientId { get; set; } = "";
    /// <summary>The Desktop client's secret. Google says it isn't confidential in an installed app.</summary>
    public string GoogleClientSecret { get; set; } = "";
    public string GoogleCalendarId { get; set; } = new SyncSettings().GoogleCalendarId;
    public string MicrosoftClientId { get; set; } = "";
    public string MicrosoftTenantId { get; set; } = "";
    public int DaysBack { get; set; } = new SyncSettings().DaysBack;
    public int DaysAhead { get; set; } = new SyncSettings().DaysAhead;
    public int SettleSeconds { get; set; } = new SyncSettings().SettleSeconds;
    public int MinPrefix { get; set; } = new SyncSettings().MinPrefix;
    public string PrivateTitle { get; set; } = new SyncSettings().PrivateTitle;

    /// <summary>Replaces calsync.py's <c>-v</c>: log network failures as one line.</summary>
    public bool LogNetworkFailures { get; set; }

    /// <summary>Off on first launch, so the app doesn't race another computer before you're ready.</summary>
    public bool SyncAutomatically { get; set; }

    /// <summary>Set once the app has asked about starting with Windows, so it asks only once.</summary>
    public bool OfferedStartWithWindows { get; set; }

    /// <summary>Identifies this computer in the shared lease.</summary>
    public string MachineId { get; set; } = Guid.NewGuid().ToString().ToUpperInvariant();

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static AppSettings Load(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllBytes(path)) ?? new AppSettings()
                : new AppSettings();
        }
        catch (JsonException)
        {
            return new AppSettings();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(this, Options));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Problems that stop syncing, or null if the sync settings are usable.</summary>
    public string? SyncSettingsProblem =>
        DaysBack < 0 ? "Days back can't be negative."
        : DaysAhead < 1 ? "Days ahead must be at least 1."
        : SettleSeconds < 0 ? "Settle time can't be negative."
        : MinPrefix < 1 ? "Minimum prefix must be at least 1."
        : GoogleCalendarId.Trim().Length == 0 ? "Google calendar ID is empty."
        : null;

    public SyncSettings SyncSettings => new()
    {
        DaysBack = DaysBack,
        DaysAhead = DaysAhead,
        SettleSeconds = SettleSeconds,
        MinPrefix = MinPrefix,
        PrivateTitle = PrivateTitle,
        GoogleCalendarId = GoogleCalendarId.Trim(),
    };

    public OAuthConfig GoogleConfig() => OAuthConfig.Google(GoogleClientId, GoogleClientSecret);

    public OAuthConfig MicrosoftConfig() => OAuthConfig.Microsoft(MicrosoftClientId, MicrosoftTenantId);

    /// <summary>
    /// Reads the client ID and secret from the <c>client_secret_*.json</c> that
    /// Google Cloud Console downloads for a Desktop client.
    /// </summary>
    public void ImportGoogleClientJson(string json)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException) { throw new NotConfiguredException("That file isn't JSON."); }
        var client = root.Obj("installed")
            ?? throw new NotConfiguredException(
                "That file isn't for a Desktop app client. In Google Cloud Console, create a client of type Desktop app.");
        GoogleClientId = client.Str("client_id") ?? throw new NotConfiguredException("The file has no client_id.");
        GoogleClientSecret = client.Str("client_secret") ?? "";
    }
}
