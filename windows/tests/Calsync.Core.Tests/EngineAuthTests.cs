using System.Net.Sockets;
using Calsync.Core;
using static Calsync.Core.Tests.TestSupport;

namespace Calsync.Core.Tests;

public class EngineTests
{
    private static readonly DateTimeOffset Now = Utc(2026, 11, 9, 21);
    private static readonly DateTimeOffset Old = Now.AddHours(-1);

    private static Event Ev(Side side, string id, string title, int h, string? mark = null) => new()
    {
        Side = side, Id = id, Title = title, Updated = Old, Mark = mark,
        Time = new EventTime.Timed(Utc(2026, 11, 10, h), Utc(2026, 11, 10, h + 1)),
    };

    private static SyncEngine Engine(FakeCalendar g, FakeCalendar o, LogCollector log, bool verbose = false,
        PassGate? gate = null) =>
        new(g, o, new SyncSettings(), log.Append, gate: gate, verbose: verbose, now: () => Now);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AppliesBothDirectionsInOrder()
    {
        var g = new FakeCalendar(Side.Google, Ev(Side.Google, "g1", "Lab", 9));
        var o = new FakeCalendar(Side.Outlook, Ev(Side.Outlook, "o1", "Standup", 10));
        var log = new LogCollector();
        var r = await Engine(g, o, log).RunPassAsync(ct: Ct);
        Assert.False(r.Outcome.IsError);
        Assert.Equal(["create google:g1"], o.Writes);
        Assert.Equal(["create outlook:o1"], g.Writes);
        Assert.Equal(["create in outlook: google [2026-11-10 09:00Z] 'Lab'",
                      "create in google: outlook [2026-11-10 10:00Z] 'Standup'"], log.Lines);
    }

    [Fact]
    public async Task FetchFailureMeansNoWrites()
    {
        var g = new FakeCalendar(Side.Google, Ev(Side.Google, "g1", "Lab", 9));
        var o = new FakeCalendar(Side.Outlook, Ev(Side.Outlook, "o1", "Standup", 10))
        {
            ListError = new ApiException(403, "Graph GET x: 403 nope"),
        };
        var log = new LogCollector();
        var r = await Engine(g, o, log).RunPassAsync(ct: Ct);
        Assert.Empty(g.Writes);
        Assert.Empty(o.Writes);
        Assert.IsType<PassOutcome.Failure>(r.Outcome);
        Assert.Equal(["error: ApiError: Graph GET x: 403 nope"], log.Lines);
    }

    [Fact]
    public async Task DryRunWritesNothing()
    {
        var g = new FakeCalendar(Side.Google, Ev(Side.Google, "g1", "Lab", 9));
        var o = new FakeCalendar(Side.Outlook);
        var log = new LogCollector();
        var r = await Engine(g, o, log).RunPassAsync(dryRun: true, ct: Ct);
        Assert.Equal(["create in outlook: google [2026-11-10 09:00Z] 'Lab'"], r.Actions.Select(a => a.Line));
        Assert.Empty(o.Writes);
        Assert.Empty(log.Lines);
    }

    [Fact]
    public async Task ConcurrentPassesRunOnce()
    {
        var g = new FakeCalendar(Side.Google, Ev(Side.Google, "g1", "Lab", 9)) { ListDelay = TimeSpan.FromMilliseconds(200) };
        var o = new FakeCalendar(Side.Outlook);
        var log = new LogCollector();
        var gate = new PassGate();
        var e1 = Engine(g, o, log, gate: gate);
        var e2 = Engine(g, o, log, gate: gate);
        var results = await Task.WhenAll(e1.RunPassAsync(ct: Ct), e2.RunPassAsync(ct: Ct));
        Assert.Single(results, r => r.Outcome is PassOutcome.AlreadyRunning);
        Assert.Equal(1, g.ListCalls);
        Assert.Equal(["create google:g1"], o.Writes);

        // The gate opens again once the pass is done.
        g.ListDelay = null;
        var r3 = await e1.RunPassAsync(ct: Ct);
        Assert.False(r3.Outcome.IsError);
        Assert.IsNotType<PassOutcome.AlreadyRunning>(r3.Outcome);
    }

    [Fact]
    public async Task DryRunIgnoresGate()
    {
        var g = new FakeCalendar(Side.Google, Ev(Side.Google, "g1", "Lab", 9)) { ListDelay = TimeSpan.FromMilliseconds(200) };
        var o = new FakeCalendar(Side.Outlook);
        var e = Engine(g, o, new LogCollector());
        var real = e.RunPassAsync(ct: Ct);
        await Task.Delay(50, Ct);
        var dry = await e.RunPassAsync(dryRun: true, ct: Ct);
        await real;
        Assert.Single(dry.Actions);
        Assert.IsNotType<PassOutcome.AlreadyRunning>(dry.Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransientIsQuietUnlessVerbose(bool verbose)
    {
        var g = new FakeCalendar(Side.Google) { ListError = new HttpRequestException("timed out") };
        var log = new LogCollector();
        var r = await Engine(g, new FakeCalendar(Side.Outlook), log, verbose).RunPassAsync(ct: Ct);
        Assert.IsType<PassOutcome.TransientFailure>(r.Outcome);
        Assert.False(r.Outcome.IsError);
        Assert.Equal(verbose ? 1 : 0, log.Lines.Count);
    }

    [Fact]
    public async Task SignInRequired()
    {
        var g = new FakeCalendar(Side.Google) { ListError = new SignInRequiredException("Google") };
        var r = await Engine(g, new FakeCalendar(Side.Outlook), new LogCollector()).RunPassAsync(ct: Ct);
        Assert.Equal(new PassOutcome.SignInRequired("Google"), r.Outcome);
    }

    [Fact]
    public void Classification()
    {
        Assert.True(Errors.IsTransient(new ApiException(429, "")));
        Assert.True(Errors.IsTransient(new ApiException(502, "")));
        Assert.False(Errors.IsTransient(new ApiException(403, "")));
        Assert.False(Errors.IsTransient(new ApiException(400, "")));
        Assert.True(Errors.IsTransient(new HttpRequestException("no network")));
        Assert.True(Errors.IsTransient(new SocketException()));
        Assert.True(Errors.IsTransient(new TaskCanceledException("timeout", new TimeoutException())));
        Assert.False(Errors.IsTransient(new TaskCanceledException()));
        Assert.False(Errors.IsTransient(new SignInRequiredException("Google")));
    }

    [Fact]
    public async Task ListsAndDeletesCopies()
    {
        var g = new FakeCalendar(Side.Google, Ev(Side.Google, "g1", "Lab", 9), Ev(Side.Google, "c1", "X", 9, mark: "outlook:o1"));
        var o = new FakeCalendar(Side.Outlook, Ev(Side.Outlook, "c2", "Lab", 9, mark: "google:g1"));
        var e = Engine(g, o, new LogCollector());
        var copies = await e.ListCopiesAsync(Ct);
        Assert.Equal(["c1", "c2"], copies.Select(c => c.Event.Id));
        Assert.Equal(2, await e.DeleteCopiesAsync(copies, Ct));
        Assert.Equal(["delete c1"], g.Writes);
        Assert.Equal(["delete c2"], o.Writes);
    }
}

public class AuthTests
{
    private static readonly DateTimeOffset Now = Utc(2026, 11, 9, 21);
    private const string GoogleClient = "123-abc.apps.googleusercontent.com";
    private const string MicrosoftClient = "00000000-0000-0000-0000-000000000001";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Answers the browser step as if the user signed in.</summary>
    private sealed class FakeBrowser(string code) : IWebAuthenticator
    {
        public string? RedirectBase;
        public Uri? AuthorizeUrl;

        public string RedirectUri(string redirectBase)
        {
            RedirectBase = redirectBase;
            return $"{redirectBase}:51234";
        }

        public Task<Uri> AuthenticateAsync(Uri authorizeUrl, CancellationToken ct)
        {
            AuthorizeUrl = authorizeUrl;
            var state = System.Web.HttpUtility.ParseQueryString(authorizeUrl.Query)["state"];
            return Task.FromResult(new Uri($"{RedirectBase}:51234/?code={code}&state={state}"));
        }
    }

    [Fact]
    public void PkceMatchesReference() =>
        Assert.Equal("v-S_RNv8BB9RWy_0HD_EN6-g1xASkAUx_8PEz8YQBto",
            new Pkce("dBjftJeZ4CVP-mB92K1uhbjmgfkjzs9Tx0cnJ6U8bKE").Challenge);

    [Fact]
    public void GoogleConfig()
    {
        var c = OAuthConfig.Google(GoogleClient, "shh");
        Assert.Equal("http://127.0.0.1", c.RedirectBase);
        Assert.Equal("shh", c.ClientSecret);
        Assert.Null(OAuthConfig.Google(GoogleClient, " ").ClientSecret);
        Assert.Throws<NotConfiguredException>(() => OAuthConfig.Google("nope", null));
    }

    [Fact]
    public void MicrosoftConfig()
    {
        var c = OAuthConfig.Microsoft(MicrosoftClient, "tid");
        Assert.Equal("http://localhost", c.RedirectBase);
        Assert.Equal("https://login.microsoftonline.com/tid/oauth2/v2.0/token", c.TokenUrl.AbsoluteUri);
        Assert.Contains("offline_access", c.Scopes);
        Assert.Contains("Calendars.ReadWrite", c.Scopes);
        Assert.Null(c.ClientSecret);
        Assert.Throws<NotConfiguredException>(() => OAuthConfig.Microsoft("nope", "tid"));
        Assert.Throws<NotConfiguredException>(() => OAuthConfig.Microsoft(MicrosoftClient, " "));
    }

    [Fact]
    public void AuthorizeUrl()
    {
        var auth = new AccountAuth(OAuthConfig.Google(GoogleClient, null), "g", new InMemoryTokenStore(),
            new FakeTransport(_ => (500, "")));
        var pkce = new Pkce("dBjftJeZ4CVP-mB92K1uhbjmgfkjzs9Tx0cnJ6U8bKE");
        var q = System.Web.HttpUtility.ParseQueryString(auth.AuthorizeUrl(pkce, "s1", "http://127.0.0.1:5000").Query);
        Assert.Equal(pkce.Challenge, q["code_challenge"]);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.Equal("offline", q["access_type"]);
        Assert.Equal("s1", q["state"]);
        Assert.Equal("http://127.0.0.1:5000", q["redirect_uri"]);
        Assert.Contains("https://www.googleapis.com/auth/calendar.events", q["scope"]);
    }

    [Fact]
    public async Task SignInExchangesCodeAndStores()
    {
        const string idToken = "x.eyJlbWFpbCI6ICJtZUBleGFtcGxlLmNvbSJ9.y";
        var transport = new FakeTransport(_ =>
            (200, $$"""{"access_token": "at1", "refresh_token": "rt1", "expires_in": 3599, "id_token": "{{idToken}}"}"""));
        var store = new InMemoryTokenStore();
        var auth = new AccountAuth(OAuthConfig.Google(GoogleClient, "shh"), "g", store, transport, () => Now);
        var browser = new FakeBrowser("abc");
        var tokens = await auth.SignInAsync(browser, Ct);
        Assert.Equal("http://127.0.0.1", browser.RedirectBase);
        Assert.Equal("me@example.com", tokens.Account);
        Assert.Equal("rt1", store.Load("g")?.RefreshToken);
        var fields = transport.Requests[0].Form;
        Assert.Equal("authorization_code", fields["grant_type"]);
        Assert.Equal(GoogleClient, fields["client_id"]);
        Assert.Equal("shh", fields["client_secret"]);
        Assert.Equal("abc", fields["code"]);
        Assert.Equal("http://127.0.0.1:51234", fields["redirect_uri"]);
        Assert.True(fields.ContainsKey("code_verifier"));
        Assert.Equal("at1", await auth.AccessTokenAsync(ct: Ct));
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task SignInRejectsWrongState()
    {
        var auth = new AccountAuth(OAuthConfig.Google(GoogleClient, null), "g", new InMemoryTokenStore(),
            new FakeTransport(_ => (500, "")));
        var browser = new WrongStateBrowser();
        await Assert.ThrowsAsync<BadResponseException>(() => auth.SignInAsync(browser, Ct));
    }

    private sealed class WrongStateBrowser : IWebAuthenticator
    {
        public string RedirectUri(string redirectBase) => $"{redirectBase}:1";
        public Task<Uri> AuthenticateAsync(Uri authorizeUrl, CancellationToken ct) =>
            Task.FromResult(new Uri("http://127.0.0.1:1/?code=abc&state=forged"));
    }

    [Fact]
    public async Task RefreshRotatesToken()
    {
        var transport = new FakeTransport(_ => (200, """{"access_token": "at2", "refresh_token": "rt2", "expires_in": 3600}"""));
        var store = new InMemoryTokenStore(new Dictionary<string, TokenSet>
        {
            ["m"] = new() { RefreshToken = "rt1", AccessToken = "at1", ExpiresAt = Now.AddSeconds(60) },
        });
        var auth = new AccountAuth(OAuthConfig.Microsoft(MicrosoftClient, "t"), "m", store, transport, () => Now);
        Assert.Equal("at2", await auth.AccessTokenAsync(ct: Ct));
        var fields = transport.Requests[0].Form;
        Assert.Equal("refresh_token", fields["grant_type"]);
        Assert.Equal("rt1", fields["refresh_token"]);
        Assert.Contains("offline_access", fields["scope"]);
        Assert.False(fields.ContainsKey("client_secret"));
        Assert.Equal("rt2", store.Load("m")?.RefreshToken);
    }

    [Fact]
    public async Task RevokedTokenNeedsSignIn()
    {
        var transport = new FakeTransport(_ => (400, """{"error": "invalid_grant"}"""));
        var store = new InMemoryTokenStore(new Dictionary<string, TokenSet> { ["g"] = new() { RefreshToken = "rt1" } });
        var auth = new AccountAuth(OAuthConfig.Google(GoogleClient, null), "g", store, transport);
        var e = await Assert.ThrowsAsync<SignInRequiredException>(() => auth.AccessTokenAsync(ct: Ct));
        Assert.Equal("Google", e.Account);
    }

    [Fact]
    public async Task RetriesOnceOn401()
    {
        var transport = new FakeTransport(req =>
            req.Url.Host == "oauth2.googleapis.com" ? (200, """{"access_token": "fresh", "expires_in": 3600}""")
            : req.Header("Authorization") == "Bearer fresh" ? (200, """{"items": []}""")
            : (401, ""));
        var g = new GoogleCalendar(SignedInAuth(transport), transport);
        Assert.Empty(await g.ListAsync(Now, Now, Ct));
        Assert.Equal(3, transport.Requests.Count);
    }
}
