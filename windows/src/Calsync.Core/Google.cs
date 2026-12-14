using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Calsync.Core;

/// <summary>One calendar the engine can read and write.</summary>
public interface ICalendarProvider
{
    Side Side { get; }
    Task<List<Event>> ListAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct = default);
    Task CreateAsync(Event source, SyncSettings settings, CancellationToken ct = default);
    Task UpdateAsync(Event copy, Event source, SyncSettings settings, CancellationToken ct = default);
    Task DeleteAsync(Event copy, CancellationToken ct = default);
}

public static class Markers
{
    /// <summary>Key under which copies store their source. Shared with calsync.py.</summary>
    public const string MarkKey = "calsync_src";

    internal static string CopyDescription(Event source) => $"Copied from {source.Side.Name()} by calsync.";

    /// <summary>
    /// A token that's the same for the same source within a 10-minute window,
    /// so two computers creating the same copy at once collide, but a copy that
    /// was deleted can be created again later. Lowercase hex is valid as a
    /// Google event ID (which allows 0-9 and a-v).
    /// </summary>
    public static string IdempotencyToken(string sourceKey, DateTimeOffset at)
    {
        var bucket = at.ToUnixTimeSeconds() / 600;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"calsync|{sourceKey}|{bucket}"));
        return "cs" + Convert.ToHexStringLower(digest, 0, 16);
    }
}

/// <summary>Google Calendar API v3.</summary>
public sealed class GoogleCalendar(AccountAuth auth, IHttpTransport transport, string calendarId = "primary")
    : ICalendarProvider
{
    private readonly string _base =
        $"https://www.googleapis.com/calendar/v3/calendars/{Http.PathEscape(calendarId)}/events";

    public Side Side => Side.Google;

    private Task<byte[]> RequestAsync(HttpMethod method, Uri url, JsonObject? body = null,
        int[]? allowedErrors = null, CancellationToken ct = default) =>
        Http.AuthorizedRequestAsync(transport, auth, "Google", method, url, body, null, allowedErrors, ct);

    public async Task<List<Event>> ListAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct = default)
    {
        var events = new List<Event>();
        string? pageToken = null;
        do
        {
            List<(string, string)> q =
            [
                ("timeMin", Timestamps.IsoUtc(start)), ("timeMax", Timestamps.IsoUtc(end)),
                ("singleEvents", "true"), ("maxResults", "2500"), ("showDeleted", "false"),
            ];
            if (pageToken is not null) q.Add(("pageToken", pageToken));
            var data = Http.JsonObject(await RequestAsync(HttpMethod.Get, Http.MakeUrl(_base, q), ct: ct)
                .ConfigureAwait(false));
            foreach (var item in data.Arr("items"))
                events.Add(Parse(item as JsonObject ?? throw new BadResponseException("Google item isn't an object")));
            pageToken = data.Str("nextPageToken");
        } while (pageToken is not null);
        return events;
    }

    /// <summary>Mirrors calsync.py's <c>Google._parse</c>.</summary>
    public static Event Parse(JsonObject e)
    {
        var start = e.Obj("start");
        var end = e.Obj("end");
        if (e.Str("id") is not { } id || start is null || end is null)
            throw new BadResponseException("Google event is missing id, start, or end");

        EventTime time;
        if (start.Str("date") is { } sd)
        {
            if (Dates.ParseIso(sd) is not { } s || Dates.ParseIso(end.Str("date")) is not { } en)
                throw new BadResponseException($"Google event {id} has a bad all-day date");
            time = new EventTime.AllDay(s, en);
        }
        else
        {
            if (Timestamps.Parse(start.Str("dateTime")) is not { } s
                || Timestamps.Parse(end.Str("dateTime")) is not { } en)
                throw new BadResponseException($"Google event {id} has a bad dateTime");
            time = new EventTime.Timed(s, en);
        }
        var updated = Timestamps.Parse(e.Str("updated"))
            ?? throw new BadResponseException($"Google event {id} has no updated time");

        var me = e.Arr("attendees").OfType<JsonObject>().FirstOrDefault(a => a.Bool("self") == true);
        var response = me.Str("responseStatus");
        var eventType = e.Str("eventType") ?? "default";
        var copyable = e.Str("status") != "cancelled"
            && response != "declined"
            && e.Str("transparency") != "transparent"
            && eventType is not ("workingLocation" or "birthday");
        var visibility = e.Str("visibility");

        return new Event
        {
            Side = Side.Google,
            Id = id,
            Title = e.Str("summary") ?? "",
            Time = time,
            Updated = updated,
            Mark = e.Obj("extendedProperties").Obj("private").Str(Markers.MarkKey),
            Copyable = copyable,
            IsPrivate = visibility is "private" or "confidential",
            IsTentative = response == "tentative",
        };
    }

    /// <summary>Mirrors calsync.py's <c>Google._body</c>.</summary>
    public static JsonObject Body(Event src, SyncSettings settings)
    {
        var b = new JsonObject
        {
            ["summary"] = Planner.CopyTitle(src, settings),
            ["description"] = Markers.CopyDescription(src),
            ["transparency"] = "opaque",
            ["visibility"] = src.IsPrivate ? "private" : "default",
            ["reminders"] = new JsonObject { ["useDefault"] = false, ["overrides"] = new JsonArray() },
            ["extendedProperties"] = new JsonObject
            {
                ["private"] = new JsonObject { [Markers.MarkKey] = src.Key },
            },
        };
        switch (src.Time)
        {
            case EventTime.AllDay a:
                b["start"] = new JsonObject { ["date"] = a.Start.Iso() };
                b["end"] = new JsonObject { ["date"] = a.End.Iso() };
                break;
            case EventTime.Timed t:
                b["start"] = new JsonObject { ["dateTime"] = Timestamps.IsoUtc(t.Start) };
                b["end"] = new JsonObject { ["dateTime"] = Timestamps.IsoUtc(t.End) };
                break;
        }
        return b;
    }

    /// <summary>
    /// The copy gets an ID derived from its source, so if another computer
    /// creates the same copy at the same time, the second insert fails with
    /// 409 instead of making a duplicate.
    /// </summary>
    public async Task CreateAsync(Event source, SyncSettings settings, CancellationToken ct = default)
    {
        var b = Body(source, settings);
        b["id"] = Markers.IdempotencyToken(source.Key, DateTimeOffset.UtcNow);
        await RequestAsync(HttpMethod.Post, Http.MakeUrl(_base, [("sendUpdates", "none")]), b, [409], ct)
            .ConfigureAwait(false);
    }

    public async Task UpdateAsync(Event copy, Event source, SyncSettings settings, CancellationToken ct = default) =>
        await RequestAsync(HttpMethod.Patch, Http.MakeUrl($"{_base}/{Http.PathEscape(copy.Id)}", [("sendUpdates", "none")]),
            Body(source, settings), ct: ct).ConfigureAwait(false);

    public async Task DeleteAsync(Event copy, CancellationToken ct = default) =>
        await RequestAsync(HttpMethod.Delete, Http.MakeUrl($"{_base}/{Http.PathEscape(copy.Id)}", [("sendUpdates", "none")]),
            allowedErrors: [404, 410], ct: ct).ConfigureAwait(false);
}
