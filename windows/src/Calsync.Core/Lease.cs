using System.Text.Json.Nodes;

namespace Calsync.Core;

/// <summary>Who is asking for the lease.</summary>
/// <param name="Id">Stable per installation.</param>
/// <param name="Name">Shown to other computers, e.g. "Nate's ThinkPad".</param>
public sealed record LeaseOwner(string Id, string Name);

public abstract record LeaseStatus
{
    private LeaseStatus() { }

    public sealed record Held : LeaseStatus;
    public sealed record HeldByOther(string Name, DateTimeOffset Until) : LeaseStatus;
}

/// <summary>Makes sure only one computer syncs at a time.</summary>
public interface ISyncLease
{
    Task<LeaseStatus> AcquireAsync(DateTimeOffset now, CancellationToken ct = default);
    Task ReleaseAsync(CancellationToken ct = default);
}

/// <summary>
/// A lease stored on a hidden event on the Google calendar, far outside the
/// sync window (1 January 2000). Updates use the event's ETag with If-Match,
/// so two computers can't both take the lease: the slower one gets HTTP 412.
/// The Mac app uses the same event, so Macs and PCs share one lease.
/// </summary>
/// <remarks>
/// The holder renews the lease once less than half of the TTL is left, so the
/// event is written every few minutes, not every pass. If the holder goes to
/// sleep, another computer takes over once the lease expires.
/// </remarks>
public sealed class GoogleCalendarLease(
    AccountAuth auth, IHttpTransport transport, string calendarId, LeaseOwner owner, TimeSpan? ttl = null)
    : ISyncLease
{
    /// <summary>Google IDs allow only 0-9 and a-v.</summary>
    public const string EventId = "calsnclease0";
    internal const string OwnerKey = "calsync_lease_owner";
    internal const string NameKey = "calsync_lease_name";
    internal const string UntilKey = "calsync_lease_until";

    private readonly TimeSpan _ttl = ttl ?? TimeSpan.FromMinutes(10);
    private readonly string _eventsUrl =
        $"https://www.googleapis.com/calendar/v3/calendars/{Http.PathEscape(calendarId)}/events";

    private sealed record Current(string? ETag, string? OwnerId, string? OwnerName, DateTimeOffset? Until, bool Cancelled);

    private Uri EventUrl(bool sendUpdates = false) =>
        Http.MakeUrl($"{_eventsUrl}/{EventId}", sendUpdates ? [("sendUpdates", "none")] : null);

    private Task<byte[]> RequestAsync(HttpMethod method, Uri url, JsonObject? body = null,
        Dictionary<string, string>? headers = null, int[]? allowedErrors = null, CancellationToken ct = default) =>
        Http.AuthorizedRequestAsync(transport, auth, "Google", method, url, body, headers, allowedErrors, ct);

    private async Task<Current?> FetchAsync(CancellationToken ct)
    {
        var obj = Http.JsonObject(await RequestAsync(HttpMethod.Get, EventUrl(), allowedErrors: [404, 410], ct: ct)
            .ConfigureAwait(false));
        if (obj["id"] is null) return null; // 404 body
        var props = obj.Obj("extendedProperties").Obj("private");
        return new Current(
            obj.Str("etag"), props.Str(OwnerKey), props.Str(NameKey),
            Timestamps.Parse(props.Str(UntilKey)), obj.Str("status") == "cancelled");
    }

    private JsonObject Body(DateTimeOffset until) => new()
    {
        ["id"] = EventId,
        ["summary"] = "calsync lock (please don't delete)",
        ["description"] = "Lets calsync run on more than one computer without two of them syncing at once.",
        ["start"] = new JsonObject { ["date"] = "2000-01-01" },
        ["end"] = new JsonObject { ["date"] = "2000-01-02" },
        ["status"] = "confirmed",
        ["transparency"] = "transparent",
        ["visibility"] = "private",
        ["reminders"] = new JsonObject { ["useDefault"] = false, ["overrides"] = new JsonArray() },
        ["extendedProperties"] = new JsonObject
        {
            ["private"] = new JsonObject
            {
                [OwnerKey] = owner.Id,
                [NameKey] = owner.Name,
                [UntilKey] = Timestamps.IsoUtc(until),
            },
        },
    };

    public async Task<LeaseStatus> AcquireAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var until = now + _ttl;
        var current = await FetchAsync(ct).ConfigureAwait(false);
        if (current is null)
        {
            // No lock event yet, so create it.
            var created = await RequestAsync(HttpMethod.Post, Http.MakeUrl(_eventsUrl, [("sendUpdates", "none")]),
                Body(until), allowedErrors: [409], ct: ct).ConfigureAwait(false);
            if (Http.TryJsonObject(created)?["id"] is not null) return new LeaseStatus.Held();
            // 409: the ID exists but we can't read it, which happens after the
            // event was deleted. Overwrite it to bring it back. (If another
            // computer created it a moment ago, both may sync once; copies are
            // created with IDs that make that harmless.)
            await RequestAsync(HttpMethod.Put, EventUrl(sendUpdates: true), Body(until), ct: ct).ConfigureAwait(false);
            return new LeaseStatus.Held();
        }

        var live = !current.Cancelled && (current.Until ?? DateTimeOffset.MinValue) > now;
        if (live && current.OwnerId != owner.Id)
            return new LeaseStatus.HeldByOther(current.OwnerName ?? "another computer", current.Until!.Value);
        if (live && current.Until!.Value - now > _ttl / 2)
            return new LeaseStatus.Held(); // Ours, with plenty of time left.

        // Take or renew it, but only if nobody changed it since we looked.
        var headers = new Dictionary<string, string>();
        if (current.ETag is { } etag) headers["If-Match"] = etag;
        var data = await RequestAsync(HttpMethod.Put, EventUrl(sendUpdates: true), Body(until), headers, [412], ct)
            .ConfigureAwait(false);
        return Http.TryJsonObject(data)?["id"] is not null
            ? new LeaseStatus.Held()
            : new LeaseStatus.HeldByOther("another computer", until);
    }

    /// <summary>Lets another computer take over right away, for example before sleep.</summary>
    public async Task ReleaseAsync(CancellationToken ct = default)
    {
        var current = await FetchAsync(ct).ConfigureAwait(false);
        if (current is null || current.Cancelled || current.OwnerId != owner.Id) return;
        var headers = new Dictionary<string, string>();
        if (current.ETag is { } etag) headers["If-Match"] = etag;
        await RequestAsync(HttpMethod.Put, EventUrl(sendUpdates: true), Body(DateTimeOffset.UnixEpoch), headers,
            [412], ct).ConfigureAwait(false);
    }
}
