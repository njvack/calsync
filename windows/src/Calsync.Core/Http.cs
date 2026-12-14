using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Calsync.Core;

/// <summary>A response with its body already read.</summary>
public sealed record HttpResult(int Status, byte[] Body)
{
    public string Text => Encoding.UTF8.GetString(Body);
}

/// <summary>Sends HTTP requests. The real one wraps HttpClient; tests use a fake.</summary>
public interface IHttpTransport
{
    Task<HttpResult> SendAsync(HttpRequestMessage request, CancellationToken ct = default);
}

public sealed class HttpClientTransport : IHttpTransport
{
    private readonly HttpClient _client;

    /// <summary>
    /// calsync.py used a 10 s connect and 60 s read timeout. This uses a 10 s
    /// connect timeout and caps the whole request at 2 minutes.
    /// </summary>
    public HttpClientTransport()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        _client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(2) };
    }

    public async Task<HttpResult> SendAsync(HttpRequestMessage request, CancellationToken ct = default)
    {
        using var resp = await _client.SendAsync(request, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return new HttpResult((int)resp.StatusCode, body);
    }
}

/// <summary>Errors from a sync pass, classified the way calsync.py classifies them.</summary>
public abstract class SyncException(string message) : Exception(message)
{
    /// <summary>The kind, like calsync.py's <c>type(e).__name__</c>.</summary>
    public abstract string Kind { get; }
}

/// <summary>An API returned an error status.</summary>
public sealed class ApiException(int status, string message) : SyncException(message)
{
    public int Status { get; } = status;
    public override string Kind => "ApiError";
}

/// <summary>The account isn't signed in, or its refresh token was rejected.</summary>
public sealed class SignInRequiredException(string account)
    : SyncException($"{account} sign-in expired or missing; sign in again in Settings.")
{
    public string Account { get; } = account;
    public override string Kind => "SignInRequired";
}

/// <summary>Settings are missing or invalid (for example, no client ID).</summary>
public sealed class NotConfiguredException(string message) : SyncException(message)
{
    public override string Kind => "NotConfigured";
}

/// <summary>A response didn't have the shape we expected.</summary>
public sealed class BadResponseException(string message) : SyncException(message)
{
    public override string Kind => "BadResponse";
}

public static class Errors
{
    /// <summary>
    /// Network failures (timeouts, connection errors, HTTP 429/5xx) are
    /// transient: they're silent by default and the next pass catches up.
    /// </summary>
    public static bool IsTransient(Exception error) => error switch
    {
        ApiException e => e.Status == 429 || e.Status >= 500,
        HttpRequestException => true,
        // HttpClient reports its own timeout as a cancellation.
        TaskCanceledException e => e.InnerException is TimeoutException,
        System.Net.Sockets.SocketException => true,
        IOException => true,
        _ => false,
    };

    /// <summary>The type name and message, like calsync.py's <c>{type(e).__name__}: {e}</c>.</summary>
    public static string Summary(Exception error) => error switch
    {
        SyncException e => $"{e.Kind}: {e.Message}",
        _ => $"{error.GetType().Name}: {error.Message}",
    };
}

internal static class Http
{
    /// <summary>Characters left alone in query values: Foundation's urlQueryAllowed, less <c>&amp;=+</c>.</summary>
    private const string QueryAllowed = "-._~!$'()*,;:@/?";

    /// <summary>Characters left alone in a path segment: Foundation's urlPathAllowed, less <c>/</c>.</summary>
    private const string PathAllowed = "-._~!$&'()*+,;=:@";

    /// <summary>Characters left alone in form bodies.</summary>
    private const string FormAllowed = "-._~";

    internal static string Escape(string s, string allowed)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            var c = (char)b;
            if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || allowed.Contains(c))) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    internal static string PathEscape(string s) => Escape(s, PathAllowed);

    internal static Uri MakeUrl(string baseUrl, IEnumerable<(string Name, string Value)>? query = null)
    {
        var pairs = query?.Select(q => $"{Escape(q.Name, QueryAllowed)}={Escape(q.Value, QueryAllowed)}").ToList();
        return new Uri(pairs is { Count: > 0 } ? $"{baseUrl}?{string.Join('&', pairs)}" : baseUrl);
    }

    internal static JsonObject JsonObject(byte[] data)
    {
        try
        {
            return JsonNode.Parse(data) as JsonObject ?? throw new BadResponseException("Expected a JSON object");
        }
        catch (System.Text.Json.JsonException e)
        {
            throw new BadResponseException($"Bad JSON: {e.Message}");
        }
    }

    /// <summary>Like <see cref="JsonObject"/>, but null when the body isn't a JSON object.</summary>
    internal static JsonObject? TryJsonObject(byte[] data)
    {
        try { return JsonNode.Parse(data) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Form-encodes a token request body.</summary>
    internal static string FormBody(IEnumerable<(string Name, string Value)> fields) =>
        string.Join('&', fields.Select(f => $"{Escape(f.Name, FormAllowed)}={Escape(f.Value, FormAllowed)}"));

    internal static string Truncate(byte[] body) =>
        Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, 500));

    /// <summary>
    /// Sends an authorized request, retrying once with a fresh token on 401,
    /// and throws <see cref="ApiException"/> for any status of 400 or more
    /// that isn't in <paramref name="allowedErrors"/>.
    /// </summary>
    internal static async Task<byte[]> AuthorizedRequestAsync(
        IHttpTransport transport, AccountAuth auth, string label, HttpMethod method, Uri url,
        JsonObject? body = null, IReadOnlyDictionary<string, string>? headers = null,
        IReadOnlyCollection<int>? allowedErrors = null, CancellationToken ct = default)
    {
        var forceRefresh = false;
        while (true)
        {
            var token = await auth.AccessTokenAsync(forceRefresh, ct).ConfigureAwait(false);
            using var req = new HttpRequestMessage(method, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            foreach (var (k, v) in headers ?? new Dictionary<string, string>())
                req.Headers.TryAddWithoutValidation(k, v);
            if (body is not null)
                req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            var resp = await transport.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.Status == 401 && !forceRefresh)
            {
                forceRefresh = true;
                continue;
            }
            if (resp.Status >= 400 && !(allowedErrors?.Contains(resp.Status) ?? false))
                throw new ApiException(resp.Status,
                    $"{label} {method} {url.AbsoluteUri}: {resp.Status} {Truncate(resp.Body)}");
            return resp.Body;
        }
    }
}

/// <summary>Small helpers for reading loosely typed JSON.</summary>
internal static class Json
{
    public static string? Str(this JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool? Bool(this JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public static JsonObject? Obj(this JsonNode? node, string key) =>
        node is JsonObject o ? o[key] as JsonObject : null;

    public static JsonArray Arr(this JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonArray a ? a : [];
}
