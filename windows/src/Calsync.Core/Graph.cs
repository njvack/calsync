using System.Text.Json.Nodes;

namespace Calsync.Core;

/// <summary>Microsoft Graph v1.0, default calendar.</summary>
/// <param name="fallbackTimeZone">
/// All-day events are read back as dates in the mailbox's time zone, so every
/// computer agrees on them. This is used only if the mailbox's zone has a name
/// we can't map.
/// </param>
public sealed class GraphCalendar(AccountAuth auth, IHttpTransport transport, TimeZoneInfo? fallbackTimeZone = null)
    : ICalendarProvider
{
    /// <summary>
    /// The Graph single-value extended property holding the marker. Must match
    /// calsync.py exactly so the app recognizes the script's copies.
    /// </summary>
    public const string MarkPropertyId = "String {6f1c2a8e-4b7d-4e2a-9c51-3d8e0f7a2b94} Name calsync_src";

    private const string Base = "https://graph.microsoft.com/v1.0";

    private readonly TimeZoneInfo _fallbackTimeZone = fallbackTimeZone ?? TimeZoneInfo.Local;
    private string? _mailboxTimeZone;

    public Side Side => Side.Outlook;

    /// <summary>
    /// Maps Graph's mailbox time zone (usually a Windows name such as "Central
    /// Standard Time", sometimes an IANA name) to a time zone. .NET accepts
    /// both kinds of name on every platform.
    /// </summary>
    public static TimeZoneInfo? MailboxTimeZone(string name) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(name, out var tz) ? tz : null;

    private static readonly Dictionary<string, string> PreferUtc = new() { ["Prefer"] = "outlook.timezone=\"UTC\"" };

    private Task<byte[]> RequestAsync(HttpMethod method, Uri url, JsonObject? body = null,
        int[]? allowedErrors = null, CancellationToken ct = default) =>
        Http.AuthorizedRequestAsync(transport, auth, "Graph", method, url, body, PreferUtc, allowedErrors, ct);

    /// <summary>Needed so all-day copies land on the right date in Outlook.</summary>
    internal async Task<string> MailboxTzAsync(CancellationToken ct)
    {
        if (_mailboxTimeZone is not null) return _mailboxTimeZone;
        var data = Http.JsonObject(await RequestAsync(HttpMethod.Get,
            Http.MakeUrl($"{Base}/me/mailboxSettings/timeZone"), ct: ct).ConfigureAwait(false));
        return _mailboxTimeZone = data.Str("value")
            ?? throw new BadResponseException("Graph mailboxSettings/timeZone returned no value");
    }

    public async Task<List<Event>> ListAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken ct = default)
    {
        Uri? url = Http.MakeUrl($"{Base}/me/calendarView",
        [
            ("startDateTime", Timestamps.IsoUtc(start)),
            ("endDateTime", Timestamps.IsoUtc(end)),
            ("$top", "250"),
            ("$select", "id,subject,start,end,isAllDay,lastModifiedDateTime,showAs,"
                + "sensitivity,responseStatus,isCancelled,type"),
            ("$expand", $"singleValueExtendedProperties($filter=id eq '{MarkPropertyId}')"),
        ]);
        var items = new List<JsonObject>();
        while (url is not null)
        {
            var data = Http.JsonObject(await RequestAsync(HttpMethod.Get, url, ct: ct).ConfigureAwait(false));
            items.AddRange(data.Arr("value").OfType<JsonObject>());
            url = data.Str("@odata.nextLink") is { } next ? new Uri(next) : null;
        }
        var hasAllDay = items.Any(i => i.Bool("isAllDay") == true);
        var tz = hasAllDay ? await AllDayTimeZoneAsync(ct).ConfigureAwait(false) : _fallbackTimeZone;
        return items.Select(i => Parse(i, tz)).ToList();
    }

    /// <summary>The mailbox's time zone, for reading all-day events.</summary>
    internal async Task<TimeZoneInfo> AllDayTimeZoneAsync(CancellationToken ct) =>
        MailboxTimeZone(await MailboxTzAsync(ct).ConfigureAwait(false)) ?? _fallbackTimeZone;

    /// <summary>Mirrors calsync.py's <c>Outlook._parse</c>.</summary>
    public static Event Parse(JsonObject e, TimeZoneInfo allDayTimeZone)
    {
        if (e.Str("id") is not { } id
            || Timestamps.Parse(e.Obj("start").Str("dateTime")) is not { } s
            || Timestamps.Parse(e.Obj("end").Str("dateTime")) is not { } en)
            throw new BadResponseException("Graph event is missing id, start, or end");
        var updated = Timestamps.Parse(e.Str("lastModifiedDateTime"))
            ?? throw new BadResponseException($"Graph event {id} has no lastModifiedDateTime");
        EventTime time = e.Bool("isAllDay") == true
            // Returned as UTC; shift back to the mailbox's zone to recover the dates.
            ? new EventTime.AllDay(Dates.DateIn(s, allDayTimeZone), Dates.DateIn(en, allDayTimeZone))
            : new EventTime.Timed(s, en);

        var mark = e.Arr("singleValueExtendedProperties").OfType<JsonObject>()
            .FirstOrDefault(p => string.Equals(p.Str("id"), MarkPropertyId, StringComparison.OrdinalIgnoreCase))
            .Str("value");
        var response = e.Obj("responseStatus").Str("response");
        var showAs = e.Str("showAs");
        var sensitivity = e.Str("sensitivity");
        var copyable = e.Bool("isCancelled") != true
            && response != "declined"
            && showAs is not ("free" or "workingElsewhere");

        return new Event
        {
            Side = Side.Outlook,
            Id = id,
            Title = e.Str("subject") ?? "",
            Time = time,
            Updated = updated,
            Mark = mark,
            Copyable = copyable,
            IsPrivate = sensitivity is "private" or "confidential",
            IsTentative = response == "tentativelyAccepted" || showAs == "tentative",
        };
    }

    /// <summary>
    /// Mirrors calsync.py's <c>Outlook._body</c>. <paramref name="mailboxTimeZone"/>
    /// is only used for all-day events.
    /// </summary>
    public static JsonObject Body(Event src, SyncSettings settings, string? mailboxTimeZone)
    {
        var b = new JsonObject
        {
            ["subject"] = Planner.CopyTitle(src, settings),
            ["body"] = new JsonObject { ["contentType"] = "text", ["content"] = Markers.CopyDescription(src) },
            ["showAs"] = src.IsTentative ? "tentative" : "busy",
            ["sensitivity"] = src.IsPrivate ? "private" : "normal",
            ["isReminderOn"] = false,
            ["singleValueExtendedProperties"] = new JsonArray(
                new JsonObject { ["id"] = MarkPropertyId, ["value"] = src.Key }),
        };
        switch (src.Time)
        {
            case EventTime.AllDay a:
                var tz = mailboxTimeZone ?? "UTC";
                b["isAllDay"] = true;
                b["start"] = new JsonObject { ["dateTime"] = $"{a.Start.Iso()}T00:00:00", ["timeZone"] = tz };
                b["end"] = new JsonObject { ["dateTime"] = $"{a.End.Iso()}T00:00:00", ["timeZone"] = tz };
                break;
            case EventTime.Timed t:
                b["isAllDay"] = false;
                b["start"] = new JsonObject { ["dateTime"] = Timestamps.IsoUtcNoZone(t.Start), ["timeZone"] = "UTC" };
                b["end"] = new JsonObject { ["dateTime"] = Timestamps.IsoUtcNoZone(t.End), ["timeZone"] = "UTC" };
                break;
        }
        return b;
    }

    private async Task<JsonObject> BodyAsync(Event src, SyncSettings settings, CancellationToken ct)
    {
        var tz = src.Time.IsAllDay ? await MailboxTzAsync(ct).ConfigureAwait(false) : null;
        return Body(src, settings, tz);
    }

    /// <summary>
    /// <c>transactionId</c> makes a repeated create (from another computer, or
    /// a retry) return the existing event instead of making a second one.
    /// </summary>
    public async Task CreateAsync(Event source, SyncSettings settings, CancellationToken ct = default)
    {
        var b = await BodyAsync(source, settings, ct).ConfigureAwait(false);
        b["transactionId"] = Markers.IdempotencyToken(source.Key, DateTimeOffset.UtcNow);
        await RequestAsync(HttpMethod.Post, Http.MakeUrl($"{Base}/me/events"), b, [409], ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(Event copy, Event source, SyncSettings settings, CancellationToken ct = default)
    {
        var b = await BodyAsync(source, settings, ct).ConfigureAwait(false);
        b.Remove("singleValueExtendedProperties");
        await RequestAsync(HttpMethod.Patch, Http.MakeUrl($"{Base}/me/events/{Http.PathEscape(copy.Id)}"), b, ct: ct)
            .ConfigureAwait(false);
    }

    public async Task DeleteAsync(Event copy, CancellationToken ct = default) =>
        await RequestAsync(HttpMethod.Delete, Http.MakeUrl($"{Base}/me/events/{Http.PathEscape(copy.Id)}"),
            allowedErrors: [404], ct: ct).ConfigureAwait(false);
}
