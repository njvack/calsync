using System.Text.Json.Nodes;
using System.Web;
using Calsync.Core;

namespace Calsync.Core.Tests;

/// <summary>A request as the fake transport saw it, with its body read.</summary>
public sealed record SentRequest(HttpMethod Method, Uri Url, IReadOnlyDictionary<string, string> Headers, string? Body)
{
    public string? Query(string name) => HttpUtility.ParseQueryString(Url.Query)[name];
    public string? Header(string name) => Headers.GetValueOrDefault(name);
    public JsonObject? Json => Body is null ? null : JsonNode.Parse(Body) as JsonObject;

    public Dictionary<string, string> Form =>
        (Body ?? "").Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(kv => Uri.UnescapeDataString(kv[0]), kv => kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : "");
}

/// <summary>Records requests and answers them from a handler.</summary>
public sealed class FakeTransport(Func<SentRequest, (int Status, string Body)> handler) : IHttpTransport
{
    private readonly List<SentRequest> _requests = [];
    private readonly Lock _lock = new();

    public IReadOnlyList<SentRequest> Requests { get { lock (_lock) return [.. _requests]; } }

    public async Task<HttpResult> SendAsync(HttpRequestMessage request, CancellationToken ct = default)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        var sent = new SentRequest(request.Method, request.RequestUri!, headers, body);
        lock (_lock) _requests.Add(sent);
        var (status, text) = handler(sent);
        return new HttpResult(status, System.Text.Encoding.UTF8.GetBytes(text));
    }
}

public static class TestSupport
{
    public static DateTimeOffset Utc(int y, int mo, int d, int h = 0, int mi = 0, int s = 0) =>
        new(y, mo, d, h, mi, s, TimeSpan.Zero);

    public static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    /// <summary>An auth whose access token is always valid.</summary>
    public static AccountAuth SignedInAuth(IHttpTransport transport, string name = "Google")
    {
        var store = new InMemoryTokenStore(new Dictionary<string, TokenSet>
        {
            ["acct"] = new() { RefreshToken = "rt", AccessToken = "at", ExpiresAt = DateTimeOffset.MaxValue },
        });
        var config = name == "Google"
            ? OAuthConfig.Google("123-abc.apps.googleusercontent.com", "secret")
            : OAuthConfig.Microsoft("00000000-0000-0000-0000-000000000001", "t");
        return new AccountAuth(config, "acct", store, transport);
    }
}

/// <summary>An in-memory calendar that records writes.</summary>
public sealed class FakeCalendar(Side side, params Event[] events) : ICalendarProvider
{
    private readonly Lock _lock = new();
    private readonly List<string> _writes = [];
    private int _listCalls;

    public Side Side { get; } = side;
    public List<Event> Events { get; } = [.. events];
    public Exception? ListError { get; set; }
    public Exception? WriteError { get; set; }
    public TimeSpan? ListDelay { get; set; }

    public IReadOnlyList<string> Writes { get { lock (_lock) return [.. _writes]; } }
    public int ListCalls => Volatile.Read(ref _listCalls);

    public async Task<List<Event>> ListAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _listCalls);
        if (ListDelay is { } delay) await Task.Delay(delay, ct);
        if (ListError is { } e) throw e;
        return [.. Events];
    }

    private Task Write(string line)
    {
        if (WriteError is { } e) throw e;
        lock (_lock) _writes.Add(line);
        return Task.CompletedTask;
    }

    public Task CreateAsync(Event source, SyncSettings settings, CancellationToken ct = default) =>
        Write($"create {source.Key}");

    public Task UpdateAsync(Event copy, Event source, SyncSettings settings, CancellationToken ct = default) =>
        Write($"update {copy.Id}");

    public Task DeleteAsync(Event copy, CancellationToken ct = default) => Write($"delete {copy.Id}");
}

public sealed class LogCollector
{
    private readonly Lock _lock = new();
    private readonly List<string> _lines = [];

    public IReadOnlyList<string> Lines { get { lock (_lock) return [.. _lines]; } }
    public void Append(string s) { lock (_lock) _lines.Add(s); }
}
