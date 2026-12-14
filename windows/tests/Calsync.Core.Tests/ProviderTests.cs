using System.Text.Json.Nodes;
using Calsync.Core;
using static Calsync.Core.Tests.TestSupport;

namespace Calsync.Core.Tests;

public class GoogleParseTests
{
    private static readonly DateTimeOffset Old = Utc(2026, 11, 1);

    internal static JsonObject GEvent(string extra = "") => Obj($$"""
        {"id": "g1", "summary": "Lab meeting", "updated": "2026-11-01T12:00:00.000Z",
         "start": {"dateTime": "2026-11-10T09:00:00-06:00"}, "end": {"dateTime": "2026-11-10T10:00:00-06:00"}
         {{(extra.Length == 0 ? "" : ", " + extra)}}}
        """);

    [Fact]
    public void Timed()
    {
        var e = GoogleCalendar.Parse(GEvent());
        Assert.Equal(new EventTime.Timed(Utc(2026, 11, 10, 15), Utc(2026, 11, 10, 16)), e.Time);
        Assert.True(e.Title == "Lab meeting" && e.Copyable && !e.IsPrivate && !e.IsTentative && e.Mark is null);
        Assert.Equal(Utc(2026, 11, 1, 12), e.Updated);
    }

    [Fact]
    public void AllDay()
    {
        var raw = GEvent();
        raw["start"] = new JsonObject { ["date"] = "2026-11-26" };
        raw["end"] = new JsonObject { ["date"] = "2026-11-27" };
        Assert.Equal(new EventTime.AllDay(new DateOnly(2026, 11, 26), new DateOnly(2026, 11, 27)),
            GoogleCalendar.Parse(raw).Time);
    }

    [Theory]
    [InlineData("""
        "status": "cancelled"
        """, false)]
    [InlineData("""
        "transparency": "transparent"
        """, false)]
    [InlineData("""
        "eventType": "workingLocation"
        """, false)]
    [InlineData("""
        "eventType": "birthday"
        """, false)]
    [InlineData("""
        "attendees": [{"email": "a@x", "responseStatus": "accepted"}, {"self": true, "responseStatus": "declined"}]
        """, false)]
    [InlineData("""
        "attendees": [{"email": "a@x", "responseStatus": "declined"}]
        """, true)]
    [InlineData("""
        "eventType": "focusTime"
        """, true)]
    public void Copyable(string extra, bool expected) =>
        Assert.Equal(expected, GoogleCalendar.Parse(GEvent(extra)).Copyable);

    [Fact]
    public void Flags()
    {
        Assert.True(GoogleCalendar.Parse(GEvent("\"visibility\": \"private\"")).IsPrivate);
        Assert.True(GoogleCalendar.Parse(GEvent("\"visibility\": \"confidential\"")).IsPrivate);
        Assert.True(GoogleCalendar.Parse(GEvent("""
            "attendees": [{"self": true, "responseStatus": "tentative"}]
            """)).IsTentative);
        Assert.Equal("outlook:abc", GoogleCalendar.Parse(GEvent("""
            "extendedProperties": {"private": {"calsync_src": "outlook:abc"}}
            """)).Mark);
    }

    [Fact]
    public void BodyMatchesScript()
    {
        var src = new Event
        {
            Side = Side.Outlook, Id = "abc", Title = "Lab meeting", Updated = Old, IsPrivate = true,
            Time = new EventTime.Timed(Utc(2026, 11, 10, 15), Utc(2026, 11, 10, 16)),
        };
        var expected = Obj("""
            {"start": {"dateTime": "2026-11-10T15:00:00Z"}, "end": {"dateTime": "2026-11-10T16:00:00Z"},
             "summary": "Busy", "description": "Copied from outlook by calsync.",
             "transparency": "opaque", "visibility": "private",
             "reminders": {"useDefault": false, "overrides": []},
             "extendedProperties": {"private": {"calsync_src": "outlook:abc"}}}
            """);
        Assert.True(JsonNode.DeepEquals(expected, GoogleCalendar.Body(src, new SyncSettings())));
    }

    [Fact]
    public void AllDayBody()
    {
        var src = new Event
        {
            Side = Side.Outlook, Id = "abc", Title = "Holiday", Updated = Old,
            Time = new EventTime.AllDay(new DateOnly(2026, 11, 26), new DateOnly(2026, 11, 27)),
        };
        var b = GoogleCalendar.Body(src, new SyncSettings());
        Assert.True(JsonNode.DeepEquals(Obj("""{"date": "2026-11-26"}"""), b["start"]));
        Assert.True(JsonNode.DeepEquals(Obj("""{"date": "2026-11-27"}"""), b["end"]));
        Assert.Equal("default", (string?)b["visibility"]);
    }

    [Fact]
    public async Task ListFollowsPages()
    {
        var transport = new FakeTransport(req => req.Query("pageToken") is null
            ? (200, """{"items": [{"id": "a", "updated": "2026-11-01T00:00:00Z", "start": {"date": "2026-11-26"}, "end": {"date": "2026-11-27"}}], "nextPageToken": "p2"}""")
            : (200, """{"items": [{"id": "b", "updated": "2026-11-01T00:00:00Z", "start": {"date": "2026-11-27"}, "end": {"date": "2026-11-28"}}]}"""));
        var g = new GoogleCalendar(SignedInAuth(transport), transport);
        var events = await g.ListAsync(Utc(2026, 11, 8), Utc(2027, 1, 8, 12, 30), TestContext.Current.CancellationToken);
        Assert.Equal(["a", "b"], events.Select(e => e.Id));
        var first = transport.Requests[0];
        Assert.Equal("/calendar/v3/calendars/primary/events", first.Url.AbsolutePath);
        Assert.Equal("2026-11-08T00:00:00Z", first.Query("timeMin"));
        Assert.Equal("2027-01-08T12:30:00Z", first.Query("timeMax"));
        Assert.Equal("true", first.Query("singleEvents"));
        Assert.Equal("2500", first.Query("maxResults"));
        Assert.Equal("false", first.Query("showDeleted"));
        Assert.Equal("Bearer at", first.Header("Authorization"));
        Assert.Equal("p2", transport.Requests[1].Query("pageToken"));
    }

    [Fact]
    public async Task Writes()
    {
        var transport = new FakeTransport(req => req.Method == HttpMethod.Delete ? (410, "gone") : (200, "{}"));
        var g = new GoogleCalendar(SignedInAuth(transport), transport);
        var src = new Event { Side = Side.Outlook, Id = "abc", Title = "X", Time = new EventTime.Timed(Old, Old), Updated = Old };
        var copy = src with { Side = Side.Google, Id = "c1", Mark = "outlook:abc" };
        var ct = TestContext.Current.CancellationToken;
        await g.CreateAsync(src, new SyncSettings(), ct);
        await g.UpdateAsync(copy, src, new SyncSettings(), ct);
        await g.DeleteAsync(copy, ct);
        var r = transport.Requests;
        Assert.Equal(["POST", "PATCH", "DELETE"], r.Select(x => x.Method.Method));
        Assert.All(r, x => Assert.Equal("none", x.Query("sendUpdates")));
        Assert.EndsWith("/events/c1", r[1].Url.AbsolutePath);
    }

    [Fact]
    public async Task ErrorsCarryStatus()
    {
        var transport = new FakeTransport(_ => (503, "busy"));
        var g = new GoogleCalendar(SignedInAuth(transport), transport);
        var e = await Assert.ThrowsAsync<ApiException>(() => g.ListAsync(Old, Old, TestContext.Current.CancellationToken));
        Assert.True(Errors.IsTransient(e));
    }
}

public class GraphParseTests
{
    private static readonly DateTimeOffset Old = Utc(2026, 11, 1);
    private static readonly TimeZoneInfo Chicago = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");

    private static JsonObject OEvent(string extra = "") => Obj($$"""
        {"id": "o1", "subject": "Lab meeting", "lastModifiedDateTime": "2026-11-01T12:00:00.1234567Z",
         "isAllDay": false, "showAs": "busy",
         "start": {"dateTime": "2026-11-10T15:00:00.0000000", "timeZone": "UTC"},
         "end": {"dateTime": "2026-11-10T16:00:00.0000000", "timeZone": "UTC"}
         {{(extra.Length == 0 ? "" : ", " + extra)}}}
        """);

    [Fact]
    public void Timed()
    {
        var e = GraphCalendar.Parse(OEvent(), Chicago);
        Assert.Equal(new EventTime.Timed(Utc(2026, 11, 10, 15), Utc(2026, 11, 10, 16)), e.Time);
        Assert.True(e.Side == Side.Outlook && e.Copyable && e.Mark is null);
    }

    [Fact]
    public void AllDayUsesLocalTimeZone()
    {
        // The America/Chicago case from python/tests/test_plan.py.
        var raw = OEvent();
        raw["isAllDay"] = true;
        raw["subject"] = "Holiday";
        raw["start"] = new JsonObject { ["dateTime"] = "2026-11-26T06:00:00.0000000" };
        raw["end"] = new JsonObject { ["dateTime"] = "2026-11-27T06:00:00.0000000" };
        Assert.Equal(new EventTime.AllDay(new DateOnly(2026, 11, 26), new DateOnly(2026, 11, 27)),
            GraphCalendar.Parse(raw, Chicago).Time);
    }

    [Fact]
    public void NotCopyable()
    {
        Assert.False(GraphCalendar.Parse(OEvent("\"isCancelled\": true"), Chicago).Copyable);
        Assert.False(GraphCalendar.Parse(OEvent("""
            "responseStatus": {"response": "declined"}
            """), Chicago).Copyable);
        var free = OEvent(); free["showAs"] = "free";
        Assert.False(GraphCalendar.Parse(free, Chicago).Copyable);
        var elsewhere = OEvent(); elsewhere["showAs"] = "workingElsewhere";
        Assert.False(GraphCalendar.Parse(elsewhere, Chicago).Copyable);
    }

    [Fact]
    public void Flags()
    {
        Assert.True(GraphCalendar.Parse(OEvent("\"sensitivity\": \"confidential\""), Chicago).IsPrivate);
        Assert.True(GraphCalendar.Parse(OEvent("""
            "responseStatus": {"response": "tentativelyAccepted"}
            """), Chicago).IsTentative);
        var tent = OEvent(); tent["showAs"] = "tentative";
        Assert.True(GraphCalendar.Parse(tent, Chicago).IsTentative);
        // Graph may change the id's case; calsync.py compares case-insensitively.
        var marked = GraphCalendar.Parse(OEvent("""
            "singleValueExtendedProperties": [{"id": "String {6F1C2A8E-4B7D-4E2A-9C51-3D8E0F7A2B94} Name calsync_src", "value": "google:g1"}]
            """), Chicago);
        Assert.Equal("google:g1", marked.Mark);
    }

    [Fact]
    public void TimedBodyMatchesScript()
    {
        var src = new Event
        {
            Side = Side.Google, Id = "g1", Title = "Lab meeting", Updated = Old, IsTentative = true,
            Time = new EventTime.Timed(Utc(2026, 11, 10, 15), Utc(2026, 11, 10, 16)),
        };
        var expected = Obj($$"""
            {"isAllDay": false,
             "start": {"dateTime": "2026-11-10T15:00:00", "timeZone": "UTC"},
             "end": {"dateTime": "2026-11-10T16:00:00", "timeZone": "UTC"},
             "subject": "Lab meeting",
             "body": {"contentType": "text", "content": "Copied from google by calsync."},
             "showAs": "tentative", "sensitivity": "normal", "isReminderOn": false,
             "singleValueExtendedProperties": [{"id": "{{GraphCalendar.MarkPropertyId}}", "value": "google:g1"}]}
            """);
        Assert.True(JsonNode.DeepEquals(expected, GraphCalendar.Body(src, new SyncSettings(), null)));
    }

    [Fact]
    public async Task WritesAndMailboxTimeZone()
    {
        var transport = new FakeTransport(req =>
            req.Url.AbsolutePath.EndsWith("/mailboxSettings/timeZone")
                ? (200, """{"value": "Central Standard Time"}""")
                : req.Method == HttpMethod.Delete ? (404, "") : (201, "{}"));
        var o = new GraphCalendar(SignedInAuth(transport, "Microsoft"), transport, Chicago);
        var src = new Event
        {
            Side = Side.Google, Id = "g1", Title = "Holiday", Updated = Old,
            Time = new EventTime.AllDay(new DateOnly(2026, 11, 26), new DateOnly(2026, 11, 27)),
        };
        var copy = src with { Side = Side.Outlook, Id = "c1", Mark = "google:g1" };
        var ct = TestContext.Current.CancellationToken;
        await o.CreateAsync(src, new SyncSettings(), ct);
        await o.UpdateAsync(copy, src, new SyncSettings(), ct);
        await o.DeleteAsync(copy, ct);

        var r = transport.Requests;
        Assert.Equal(["GET", "POST", "PATCH", "DELETE"], r.Select(x => x.Method.Method));
        Assert.All(r, x => Assert.Equal("outlook.timezone=\"UTC\"", x.Header("Prefer")));
        var created = r[1].Json!;
        Assert.True((bool)created["isAllDay"]!);
        Assert.True(JsonNode.DeepEquals(
            Obj("""{"dateTime": "2026-11-26T00:00:00", "timeZone": "Central Standard Time"}"""), created["start"]));
        Assert.NotNull(created["singleValueExtendedProperties"]);
        Assert.Null(r[2].Json!["singleValueExtendedProperties"]);
        Assert.Equal("/v1.0/me/events/c1", r[2].Url.AbsolutePath);
    }

    [Fact]
    public async Task ListQueryAndPaging()
    {
        var transport = new FakeTransport(req => req.Url.AbsoluteUri.Contains("skip=1")
            ? (200, """{"value": []}""")
            : (200, """{"value": [], "@odata.nextLink": "https://graph.microsoft.com/v1.0/me/calendarView?skip=1"}"""));
        var o = new GraphCalendar(SignedInAuth(transport, "Microsoft"), transport);
        await o.ListAsync(Utc(2026, 11, 8), Utc(2027, 1, 8), TestContext.Current.CancellationToken);
        var first = transport.Requests[0];
        Assert.Equal(2, transport.Requests.Count);
        Assert.Equal("2026-11-08T00:00:00Z", first.Query("startDateTime"));
        Assert.Equal("250", first.Query("$top"));
        Assert.Equal($"singleValueExtendedProperties($filter=id eq '{GraphCalendar.MarkPropertyId}')", first.Query("$expand"));
        Assert.StartsWith("id,subject,start,end,isAllDay", first.Query("$select"));
        // Graph wants a literal $ in parameter names.
        Assert.Contains("?startDateTime=", first.Url.OriginalString);
        Assert.Contains("&$top=250", first.Url.OriginalString);
    }
}
