using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;

namespace Calsync.Core;

/// <summary>How to talk to one OAuth provider.</summary>
public sealed record OAuthConfig
{
    /// <summary>"Google" or "Microsoft", for messages.</summary>
    public required string Name { get; init; }
    public required Uri AuthorizeUrl { get; init; }
    public required Uri TokenUrl { get; init; }
    public required string ClientId { get; init; }

    /// <summary>
    /// Google's Desktop clients have a secret that Google itself says isn't
    /// confidential in an installed app. Microsoft public clients have none.
    /// </summary>
    public string? ClientSecret { get; init; }

    /// <summary>The loopback redirect without a port, such as <c>http://127.0.0.1</c>.</summary>
    public required string RedirectBase { get; init; }

    public required IReadOnlyList<string> Scopes { get; init; }
    public IReadOnlyList<(string, string)> ExtraAuthorizeParams { get; init; } = [];

    /// <summary>Microsoft wants the scopes again on every refresh.</summary>
    public bool SendScopeOnRefresh { get; init; }

    /// <summary>
    /// Google with a Desktop-type OAuth client (the one calsync.py uses). Google
    /// allows only loopback redirects for these.
    /// </summary>
    public static OAuthConfig Google(string clientId, string? clientSecret)
    {
        const string suffix = ".apps.googleusercontent.com";
        clientId = clientId.Trim();
        if (!clientId.EndsWith(suffix, StringComparison.Ordinal) || clientId.Length <= suffix.Length)
            throw new NotConfiguredException($"Google client ID should end in {suffix}.");
        return new OAuthConfig
        {
            Name = "Google",
            AuthorizeUrl = new Uri("https://accounts.google.com/o/oauth2/v2/auth"),
            TokenUrl = new Uri("https://oauth2.googleapis.com/token"),
            ClientId = clientId,
            ClientSecret = string.IsNullOrWhiteSpace(clientSecret) ? null : clientSecret.Trim(),
            RedirectBase = "http://127.0.0.1",
            Scopes = ["openid", "email", "https://www.googleapis.com/auth/calendar.events"],
            ExtraAuthorizeParams = [("access_type", "offline"), ("prompt", "consent")],
        };
    }

    /// <summary>
    /// Microsoft identity platform v2 with a public client. Uses the
    /// <c>http://localhost</c> redirect registered for calsync.py under
    /// "Mobile and desktop applications"; Entra ignores the port.
    /// </summary>
    public static OAuthConfig Microsoft(string clientId, string tenantId)
    {
        if (!Guid.TryParse(clientId.Trim(), out _))
            throw new NotConfiguredException("Microsoft client ID should be a GUID.");
        var tenant = tenantId.Trim();
        if (tenant.Length == 0) throw new NotConfiguredException("Microsoft tenant ID is missing.");
        var baseUrl = $"https://login.microsoftonline.com/{tenant}/oauth2/v2.0";
        return new OAuthConfig
        {
            Name = "Microsoft",
            AuthorizeUrl = new Uri($"{baseUrl}/authorize"),
            TokenUrl = new Uri($"{baseUrl}/token"),
            ClientId = clientId.Trim(),
            RedirectBase = "http://localhost",
            Scopes = ["openid", "profile", "email", "offline_access", "Calendars.ReadWrite", "User.Read"],
            ExtraAuthorizeParams = [("prompt", "select_account")],
            SendScopeOnRefresh = true,
        };
    }
}

// MARK: Token storage

public sealed record TokenSet
{
    public required string RefreshToken { get; init; }
    public string? AccessToken { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>The signed-in account's email, for display.</summary>
    public string? Account { get; init; }
}

public interface ITokenStore
{
    TokenSet? Load(string key);
    void Save(TokenSet tokens, string key);
    void Delete(string key);
}

/// <summary>For tests and previews.</summary>
public sealed class InMemoryTokenStore(IDictionary<string, TokenSet>? items = null) : ITokenStore
{
    private readonly ConcurrentDictionary<string, TokenSet> _items = new(items ?? new Dictionary<string, TokenSet>());

    public TokenSet? Load(string key) => _items.GetValueOrDefault(key);
    public void Save(TokenSet tokens, string key) => _items[key] = tokens;
    public void Delete(string key) => _items.TryRemove(key, out _);
}

// MARK: PKCE

public sealed record Pkce
{
    public string Verifier { get; }
    public string Challenge { get; }

    public Pkce(string verifier)
    {
        Verifier = verifier;
        Challenge = Base64Url.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));
    }

    public static Pkce Random() => new(Base64Url.RandomString(32));
}

internal static class Base64Url
{
    public static string Encode(byte[] data) =>
        Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static string RandomString(int byteCount) => Encode(RandomNumberGenerator.GetBytes(byteCount));

    /// <summary>
    /// Reads the <c>email</c> (Google) or <c>preferred_username</c> (Microsoft)
    /// claim from an ID token without verifying it. It's only a display label.
    /// </summary>
    public static string? AccountFromIdToken(string? idToken)
    {
        var parts = idToken?.Split('.');
        if (parts is null || parts.Length < 2) return null;
        var b64 = parts[1].Replace('-', '+').Replace('_', '/');
        b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
        try
        {
            var obj = JsonNode.Parse(Convert.FromBase64String(b64));
            return obj.Str("email") ?? obj.Str("preferred_username");
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}

// MARK: Account auth

/// <summary>
/// Runs the browser part of a sign-in. The app implements this with a
/// loopback HTTP listener and the default browser.
/// </summary>
public interface IWebAuthenticator
{
    /// <summary>The redirect URI to send, given the provider's loopback base (no port).</summary>
    string RedirectUri(string redirectBase);

    /// <summary>Opens <paramref name="authorizeUrl"/> and returns the URL the provider redirected to.</summary>
    Task<Uri> AuthenticateAsync(Uri authorizeUrl, CancellationToken ct);
}

/// <summary>
/// Sign-in and token refresh for one account. Holds no state of its own; the
/// token store is the source of truth.
/// </summary>
public sealed class AccountAuth(
    OAuthConfig config, string storeKey, ITokenStore store, IHttpTransport transport,
    Func<DateTimeOffset>? now = null)
{
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);

    public OAuthConfig Config { get; } = config;
    public string StoreKey { get; } = storeKey;

    public Uri AuthorizeUrl(Pkce pkce, string state, string redirectUri)
    {
        List<(string, string)> q =
        [
            ("client_id", Config.ClientId),
            ("redirect_uri", redirectUri),
            ("response_type", "code"),
            ("scope", string.Join(' ', Config.Scopes)),
            ("code_challenge", pkce.Challenge),
            ("code_challenge_method", "S256"),
            ("state", state),
            .. Config.ExtraAuthorizeParams,
        ];
        return Http.MakeUrl(Config.AuthorizeUrl.AbsoluteUri, q);
    }

    /// <summary>Runs the whole browser sign-in and stores the tokens.</summary>
    public async Task<TokenSet> SignInAsync(IWebAuthenticator authenticator, CancellationToken ct = default)
    {
        var pkce = Pkce.Random();
        var state = Base64Url.RandomString(16);
        var redirectUri = authenticator.RedirectUri(Config.RedirectBase);
        var callback = await authenticator.AuthenticateAsync(AuthorizeUrl(pkce, state, redirectUri), ct)
            .ConfigureAwait(false);
        var items = HttpUtility.ParseQueryString(callback.Query);
        if (items["error"] is { } error)
            throw new NotConfiguredException($"{Config.Name} sign-in failed: {error} {items["error_description"]}");
        if (items["state"] != state)
            throw new BadResponseException($"{Config.Name} sign-in returned an unexpected state.");
        var code = items["code"] ?? throw new BadResponseException($"{Config.Name} sign-in returned no code.");
        return await ExchangeAsync(code, pkce, redirectUri, ct).ConfigureAwait(false);
    }

    /// <summary>Exchanges an authorization code for tokens and stores them.</summary>
    public async Task<TokenSet> ExchangeAsync(string code, Pkce pkce, string redirectUri, CancellationToken ct = default)
    {
        var resp = await TokenRequestAsync(
        [
            ("grant_type", "authorization_code"),
            ("code", code),
            ("redirect_uri", redirectUri),
            ("code_verifier", pkce.Verifier),
        ], ct).ConfigureAwait(false);
        var refresh = resp.Str("refresh_token")
            ?? throw new BadResponseException($"{Config.Name} didn't return a refresh token.");
        var tokens = new TokenSet
        {
            RefreshToken = refresh,
            AccessToken = resp.Str("access_token"),
            ExpiresAt = Expiry(resp),
            Account = Base64Url.AccountFromIdToken(resp.Str("id_token")),
        };
        store.Save(tokens, StoreKey);
        return tokens;
    }

    public void SignOut() => store.Delete(StoreKey);

    public TokenSet? CurrentTokens() => store.Load(StoreKey);

    /// <summary>A valid access token, refreshed if it has under 2 minutes left.</summary>
    public async Task<string> AccessTokenAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var tokens = store.Load(StoreKey) ?? throw new SignInRequiredException(Config.Name);
        if (!forceRefresh && tokens.AccessToken is { } cached && tokens.ExpiresAt is { } exp
            && exp - _now() > TimeSpan.FromSeconds(120))
            return cached;

        List<(string, string)> fields = [("grant_type", "refresh_token"), ("refresh_token", tokens.RefreshToken)];
        if (Config.SendScopeOnRefresh) fields.Add(("scope", string.Join(' ', Config.Scopes)));
        JsonObject resp;
        try
        {
            resp = await TokenRequestAsync(fields, ct).ConfigureAwait(false);
        }
        catch (ApiException e) when (e.Status == 401 || (e.Status == 400 && e.Message.Contains("invalid_grant")))
        {
            // invalid_grant: the refresh token was revoked or expired.
            throw new SignInRequiredException(Config.Name);
        }
        var access = resp.Str("access_token")
            ?? throw new BadResponseException($"{Config.Name} token refresh returned no access token.");
        tokens = tokens with
        {
            AccessToken = access,
            ExpiresAt = Expiry(resp),
            // Microsoft rotates refresh tokens.
            RefreshToken = resp.Str("refresh_token") ?? tokens.RefreshToken,
        };
        store.Save(tokens, StoreKey);
        return access;
    }

    private DateTimeOffset Expiry(JsonObject resp)
    {
        var seconds = resp["expires_in"] is JsonValue v && v.TryGetValue<double>(out var d) ? d : 3600;
        return _now().AddSeconds(seconds);
    }

    private async Task<JsonObject> TokenRequestAsync(List<(string, string)> fields, CancellationToken ct)
    {
        fields.Insert(1, ("client_id", Config.ClientId));
        if (Config.ClientSecret is { } secret) fields.Add(("client_secret", secret));
        using var req = new HttpRequestMessage(HttpMethod.Post, Config.TokenUrl)
        {
            Content = new StringContent(Http.FormBody(fields), Encoding.UTF8),
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        var resp = await transport.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.Status >= 400)
            throw new ApiException(resp.Status, $"{Config.Name} token request: {resp.Status} {Http.Truncate(resp.Body)}");
        return Http.JsonObject(resp.Body);
    }
}
