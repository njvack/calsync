using System.Net.Http;
using Calsync.Core;
using static Calsync.Core.Tests.TestSupport;

namespace Calsync.Core.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "calsync-test-" + Guid.NewGuid());
    public TempDir() => Directory.CreateDirectory(Path);
    public void Dispose() => Directory.Delete(Path, recursive: true);
}

public class LoopbackAuthenticatorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Plays the browser: requests a favicon first, then follows the redirect.</summary>
    private static async Task Browse(string redirect, string query)
    {
        using var http = new HttpClient();
        var favicon = await http.GetAsync($"{redirect}/favicon.ico");
        Assert.Equal(404, (int)favicon.StatusCode);
        var page = await http.GetStringAsync($"{redirect}/?{query}");
        Assert.Contains("Signed in", page);
    }

    [Fact]
    public async Task ReturnsTheRedirect()
    {
        Uri? opened = null;
        using var auth = new LoopbackAuthenticator(u => opened = u);
        var redirect = auth.RedirectUri("http://127.0.0.1");
        Assert.Matches(@"^http://127\.0\.0\.1:\d+$", redirect);
        var waiting = auth.AuthenticateAsync(new Uri("https://example.com/authorize"), Ct);
        await Browse(redirect, "code=abc&state=xyz");
        var callback = await waiting;
        Assert.Equal(new Uri("https://example.com/authorize"), opened);
        Assert.Equal("?code=abc&state=xyz", callback.Query);
    }

    [Fact]
    public async Task WorksForLocalhost()
    {
        using var auth = new LoopbackAuthenticator(_ => { });
        var redirect = auth.RedirectUri("http://localhost");
        var waiting = auth.AuthenticateAsync(new Uri("https://example.com/"), Ct);
        await Browse(redirect, "error=access_denied");
        Assert.Equal("?error=access_denied", (await waiting).Query);
    }

    [Fact]
    public async Task TimesOut()
    {
        using var auth = new LoopbackAuthenticator(_ => { }) { Timeout = TimeSpan.FromMilliseconds(200) };
        auth.RedirectUri("http://127.0.0.1");
        await Assert.ThrowsAsync<NotConfiguredException>(() => auth.AuthenticateAsync(new Uri("https://example.com/"), Ct));
    }

    [Fact]
    public async Task FullSignInWithAccountAuth()
    {
        const string idToken = "x.eyJlbWFpbCI6ICJtZUBleGFtcGxlLmNvbSJ9.y";
        var transport = new FakeTransport(_ =>
            (200, $$"""{"access_token": "at1", "refresh_token": "rt1", "expires_in": 3599, "id_token": "{{idToken}}"}"""));
        var auth = new AccountAuth(OAuthConfig.Google("123-abc.apps.googleusercontent.com", "shh"), "g",
            new InMemoryTokenStore(), transport);
        Uri? opened = null;
        var browserOpened = new TaskCompletionSource();
        using var browser = new LoopbackAuthenticator(u => { opened = u; browserOpened.SetResult(); });
        var signIn = auth.SignInAsync(browser, Ct);
        await browserOpened.Task;
        var q = System.Web.HttpUtility.ParseQueryString(opened!.Query);
        await Browse(q["redirect_uri"]!, $"code=abc&state={q["state"]}");
        var tokens = await signIn;
        Assert.Equal("me@example.com", tokens.Account);
        Assert.Equal(q["redirect_uri"], transport.Requests[0].Form["redirect_uri"]);
    }
}

public class FileTokenStoreTests
{
    // Stands in for DPAPI: reversible, and visibly not plain JSON.
    private static byte[] Flip(byte[] b) => b.Select(x => (byte)~x).ToArray();

    [Fact]
    public void RoundTripsAndDeletes()
    {
        using var dir = new TempDir();
        var store = new FileTokenStore(dir.Path, Flip, Flip);
        Assert.Null(store.Load("google"));
        var tokens = new TokenSet { RefreshToken = "rt", AccessToken = "at", ExpiresAt = Utc(2026, 12, 1), Account = "me@x" };
        store.Save(tokens, "google");
        Assert.Equal(tokens, store.Load("google"));
        Assert.DoesNotContain("rt", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(dir.Path, "google.token"))));
        store.Delete("google");
        Assert.Null(store.Load("google"));
    }

    [Fact]
    public void UnreadableFileMeansSignedOut()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "google.token"), "garbage");
        Assert.Null(new FileTokenStore(dir.Path, Flip, Flip).Load("google"));
    }
}

public class AppSettingsTests
{
    [Fact]
    public void SavesAndLoads()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "sub", "settings.json");
        var fresh = AppSettings.Load(path);
        Assert.False(fresh.SyncAutomatically);
        Assert.Equal("primary", fresh.GoogleCalendarId);
        fresh.MicrosoftTenantId = "tid";
        fresh.DaysAhead = 30;
        fresh.Save(path);
        var loaded = AppSettings.Load(path);
        Assert.Equal("tid", loaded.MicrosoftTenantId);
        Assert.Equal(30, loaded.SyncSettings.DaysAhead);
        Assert.Equal(fresh.MachineId, loaded.MachineId);
    }

    [Fact]
    public void Problems()
    {
        Assert.Null(new AppSettings().SyncSettingsProblem);
        Assert.NotNull(new AppSettings { DaysAhead = 0 }.SyncSettingsProblem);
        Assert.NotNull(new AppSettings { GoogleCalendarId = " " }.SyncSettingsProblem);
    }

    [Fact]
    public void ImportsDesktopClientJson()
    {
        var s = new AppSettings();
        s.ImportGoogleClientJson("""
            {"installed": {"client_id": "123-abc.apps.googleusercontent.com", "client_secret": "GOCSPX-x",
              "redirect_uris": ["http://localhost"]}}
            """);
        Assert.Equal("123-abc.apps.googleusercontent.com", s.GoogleClientId);
        Assert.Equal("GOCSPX-x", s.GoogleConfig().ClientSecret);
        Assert.Throws<NotConfiguredException>(() => s.ImportGoogleClientJson("""{"web": {"client_id": "x"}}"""));
        Assert.Throws<NotConfiguredException>(() => s.ImportGoogleClientJson("nope"));
    }
}

public class SyncControllerTests
{
    private static SyncController Controller(TempDir dir, ITokenStore tokens, IHttpTransport transport) =>
        new(new AppSettings
            {
                GoogleClientId = "123-abc.apps.googleusercontent.com",
                MicrosoftClientId = "00000000-0000-0000-0000-000000000001",
                MicrosoftTenantId = "t",
            },
            Path.Combine(dir.Path, "settings.json"), tokens, transport,
            new FileLog(Path.Combine(dir.Path, "calsync.log")), "Test PC");

    [Fact]
    public async Task StatusBeforeSignIn()
    {
        using var dir = new TempDir();
        var transport = new FakeTransport(_ => (500, ""));
        var c = Controller(dir, new InMemoryTokenStore(), transport);
        Assert.False(c.IsSignedIn);
        Assert.Equal("Sign in to both calendars to sync", c.StatusLine);
        Assert.True(c.NeedsAttention);
        Assert.False(c.HasError);
        await c.SyncNowAsync();
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task SyncsAndReportsErrors()
    {
        using var dir = new TempDir();
        var tokens = new InMemoryTokenStore(new Dictionary<string, TokenSet>
        {
            ["google"] = new() { RefreshToken = "rt", AccessToken = "at", ExpiresAt = DateTimeOffset.MaxValue, Account = "me@gmail" },
            ["microsoft"] = new() { RefreshToken = "rt", AccessToken = "at", ExpiresAt = DateTimeOffset.MaxValue },
        });
        var fail = false;
        var transport = new FakeTransport(req =>
            req.Url.AbsolutePath.EndsWith("/events/calsnclease0") && req.Method == HttpMethod.Get ? (404, "{}")
            : req.Url.AbsolutePath.EndsWith("/events") && req.Method == HttpMethod.Post ? (200, """{"id": "calsnclease0"}""")
            : fail ? (403, "forbidden")
            : req.Url.Host == "graph.microsoft.com" ? (200, """{"value": []}""")
            : (200, """{"items": []}"""));
        var c = Controller(dir, tokens, transport);
        var changes = 0;
        c.Changed += () => changes++;
        Assert.Equal("me@gmail", c.AccountLabel(Account.Google));
        Assert.Equal("signed in", c.AccountLabel(Account.Microsoft));
        Assert.Equal("Automatic sync is off", c.StatusLine);
        await c.ScheduledPassAsync();
        Assert.Empty(transport.Requests);

        await c.SyncNowAsync();
        Assert.Null(c.LastError);
        Assert.StartsWith("Synced at", c.StatusLine);
        Assert.Equal(2, changes);

        fail = true;
        await c.SyncNowAsync();
        Assert.True(c.HasError);
        Assert.Contains("403", c.StatusLine);
        Assert.Contains("error: ApiError", File.ReadAllText(c.Log.Path));

        c.SignOut(Account.Microsoft);
        Assert.False(c.IsSignedIn);
    }
}
