using System.Text.Json.Nodes;
using Calsync.Core;
using static Calsync.Core.Tests.TestSupport;

namespace Calsync.Core.Tests;

public class MailboxTimeZoneTests
{
    private static readonly DateTimeOffset Now = Utc(2026, 12, 3, 15);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Central Standard Time", "America/Chicago")]
    [InlineData("Tokyo Standard Time", "Asia/Tokyo")]
    [InlineData("America/Denver", "America/Denver")]
    public void MapsWindowsAndIanaNames(string mailbox, string iana)
    {
        var tz = GraphCalendar.MailboxTimeZone(mailbox);
        Assert.NotNull(tz);
        // Compare by behavior: the zone's ID is a Windows name on Windows and an IANA name elsewhere.
        var expected = TimeZoneInfo.FindSystemTimeZoneById(iana);
        foreach (var month in new[] { 1, 7 })
        {
            var instant = Utc(2026, month, 15, 12);
            Assert.Equal(expected.GetUtcOffset(instant), tz.GetUtcOffset(instant));
        }
    }

    [Fact]
    public void UnknownNameIsNull() => Assert.Null(GraphCalendar.MailboxTimeZone("Not A Zone"));

    [Fact]
    public async Task AllDayEventsUseMailboxZone()
    {
        // A Tokyo all-day event on Nov 26 starts at 15:00 UTC on Nov 25. Read
        // with this computer's zone (UTC here) it would land on Nov 25.
        var transport = new FakeTransport(req => req.Url.AbsolutePath.EndsWith("/mailboxSettings/timeZone")
            ? (200, """{"value": "Tokyo Standard Time"}""")
            : (200, """
                {"value": [{"id": "o1", "subject": "Holiday", "isAllDay": true, "showAs": "busy",
                  "lastModifiedDateTime": "2026-11-01T00:00:00Z",
                  "start": {"dateTime": "2026-11-25T15:00:00.0000000"}, "end": {"dateTime": "2026-11-26T15:00:00.0000000"}}]}
                """));
        var o = new GraphCalendar(SignedInAuth(transport, "Microsoft"), transport, TimeZoneInfo.Utc);
        var events = await o.ListAsync(Now, Now, Ct);
        Assert.Equal(new EventTime.AllDay(new DateOnly(2026, 11, 26), new DateOnly(2026, 11, 27)), events[0].Time);
    }

    [Fact]
    public async Task NoMailboxLookupWithoutAllDayEvents()
    {
        var transport = new FakeTransport(_ => (200, """{"value": []}"""));
        var o = new GraphCalendar(SignedInAuth(transport, "Microsoft"), transport);
        await o.ListAsync(Now, Now, Ct);
        Assert.Single(transport.Requests);
    }
}

public class IdempotentCreateTests
{
    private static readonly DateTimeOffset Now = Utc(2026, 12, 3, 15);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void TokenIsStableWithinTenMinutes()
    {
        var a = Markers.IdempotencyToken("google:g1", Utc(2026, 12, 3, 15, 0, 1));
        Assert.Equal(a, Markers.IdempotencyToken("google:g1", Utc(2026, 12, 3, 15, 9, 59)));
        Assert.NotEqual(a, Markers.IdempotencyToken("google:g1", Utc(2026, 12, 3, 15, 10, 0)));
        Assert.NotEqual(a, Markers.IdempotencyToken("google:g2", Utc(2026, 12, 3, 15, 0, 1)));
        // Valid as a Google event ID: 5-1024 characters from 0-9 and a-v.
        Assert.InRange(a.Length, 5, 1024);
        Assert.All(a, c => Assert.Contains(c, "0123456789abcdefghijklmnopqrstuv"));
    }

    [Fact]
    public void TokenUsesSameRecipeAsSwift()
    {
        // The Mac app must compute the same ID, or a Mac and a PC could both
        // create the same copy: SHA-256 of "calsync|<key>|<10-minute bucket>",
        // first 16 bytes in hex. 2026-01-07T00:00Z is bucket 2946240.
        Assert.Equal("cs" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                "calsync|google:g1|2946240"u8.ToArray()), 0, 16),
            Markers.IdempotencyToken("google:g1", Utc(2026, 1, 7, 0, 0, 0)));
    }

    [Fact]
    public async Task GoogleCreateSendsIdAndAcceptsConflict()
    {
        var transport = new FakeTransport(_ => (409, """{"error": {"code": 409, "message": "duplicate"}}"""));
        var g = new GoogleCalendar(SignedInAuth(transport), transport);
        var src = new Event { Side = Side.Outlook, Id = "o1", Title = "X", Time = new EventTime.Timed(Now, Now), Updated = Now };
        var before = DateTimeOffset.UtcNow;
        await g.CreateAsync(src, new SyncSettings(), Ct);
        var expected = new[] { before, DateTimeOffset.UtcNow }.Select(d => Markers.IdempotencyToken("outlook:o1", d));
        Assert.Contains((string?)transport.Requests[0].Json!["id"], expected);
    }

    [Fact]
    public async Task GraphCreateSendsTransactionId()
    {
        var transport = new FakeTransport(_ => (201, "{}"));
        var o = new GraphCalendar(SignedInAuth(transport, "Microsoft"), transport);
        var src = new Event { Side = Side.Google, Id = "g1", Title = "X", Time = new EventTime.Timed(Now, Now), Updated = Now };
        var before = DateTimeOffset.UtcNow;
        await o.CreateAsync(src, new SyncSettings(), Ct);
        var expected = new[] { before, DateTimeOffset.UtcNow }.Select(d => Markers.IdempotencyToken("google:g1", d));
        Assert.Contains((string?)transport.Requests[0].Json!["transactionId"], expected);
    }
}

/// <summary>A fake Google lock event with ETags, shared by "computers".</summary>
internal sealed class LockServer
{
    private readonly Lock _lock = new();
    private JsonObject? _event;
    private int _version;
    private readonly List<string> _writes = [];

    public IReadOnlyList<string> Writes { get { lock (_lock) return [.. _writes]; } }

    public void Seed(string owner, string name, DateTimeOffset until, bool cancelled = false)
    {
        lock (_lock)
        {
            _version++;
            _event = new JsonObject
            {
                ["id"] = GoogleCalendarLease.EventId,
                ["etag"] = $"\"{_version}\"",
                ["status"] = cancelled ? "cancelled" : "confirmed",
                ["extendedProperties"] = new JsonObject
                {
                    ["private"] = new JsonObject
                    {
                        ["calsync_lease_owner"] = owner,
                        ["calsync_lease_name"] = name,
                        ["calsync_lease_until"] = Timestamps.IsoUtc(until),
                    },
                },
            };
        }
    }

    public string? Owner
    {
        get { lock (_lock) return (string?)_event?["extendedProperties"]?["private"]?["calsync_lease_owner"]; }
    }

    public (int, string) Handle(SentRequest req)
    {
        lock (_lock)
        {
            switch (req.Method.Method)
            {
                case "GET":
                    return _event is null ? (404, """{"error": {"code": 404}}""") : (200, _event.ToJsonString());
                case "POST":
                    _writes.Add("POST");
                    return _event is not null ? (409, """{"error": {"code": 409}}""") : Store(req);
                case "PUT":
                    _writes.Add("PUT");
                    if (req.Header("If-Match") is { } match && match != (string?)_event?["etag"])
                        return (412, """{"error": {"code": 412}}""");
                    return Store(req);
                default:
                    return (400, "");
            }
        }
    }

    private (int, string) Store(SentRequest req)
    {
        _version++;
        var e = req.Json!;
        e["etag"] = $"\"{_version}\"";
        _event = e;
        return (200, e.ToJsonString());
    }
}

public class LeaseTests
{
    private static readonly DateTimeOffset Now = Utc(2026, 12, 3, 15);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static GoogleCalendarLease Lease(LockServer server, string id)
    {
        var transport = new FakeTransport(server.Handle);
        return new GoogleCalendarLease(SignedInAuth(transport), transport, "primary", new LeaseOwner(id, $"Mac {id}"));
    }

    [Fact]
    public async Task CreatesLockWhenMissing()
    {
        var server = new LockServer();
        Assert.IsType<LeaseStatus.Held>(await Lease(server, "a").AcquireAsync(Now, Ct));
        Assert.Equal("a", server.Owner);
    }

    [Fact]
    public async Task RespectsAnotherComputersLiveLease()
    {
        var server = new LockServer();
        server.Seed("b", "Mac b", Now.AddSeconds(300));
        Assert.Equal(new LeaseStatus.HeldByOther("Mac b", Now.AddSeconds(300)), await Lease(server, "a").AcquireAsync(Now, Ct));
        Assert.Empty(server.Writes);
    }

    [Fact]
    public async Task TakesOverExpiredLease()
    {
        var server = new LockServer();
        server.Seed("b", "Mac b", Now.AddSeconds(-1));
        Assert.IsType<LeaseStatus.Held>(await Lease(server, "a").AcquireAsync(Now, Ct));
        Assert.Equal("a", server.Owner);
    }

    [Fact]
    public async Task RestoresDeletedLockEvent()
    {
        var server = new LockServer();
        server.Seed("b", "Mac b", Now.AddSeconds(300), cancelled: true);
        Assert.IsType<LeaseStatus.Held>(await Lease(server, "a").AcquireAsync(Now, Ct));
    }

    [Fact]
    public async Task RenewsOnlyWhenHalfUsed()
    {
        var server = new LockServer();
        var a = Lease(server, "a");
        Assert.IsType<LeaseStatus.Held>(await a.AcquireAsync(Now, Ct));
        Assert.IsType<LeaseStatus.Held>(await a.AcquireAsync(Now.AddSeconds(90), Ct));
        Assert.Equal(["POST"], server.Writes);
        Assert.IsType<LeaseStatus.Held>(await a.AcquireAsync(Now.AddSeconds(400), Ct));
        Assert.Equal(["POST", "PUT"], server.Writes);
    }

    [Fact]
    public async Task SecondComputerIsLockedOut()
    {
        var server = new LockServer();
        Assert.IsType<LeaseStatus.Held>(await Lease(server, "a").AcquireAsync(Now, Ct));
        var status = Assert.IsType<LeaseStatus.HeldByOther>(await Lease(server, "b").AcquireAsync(Now, Ct));
        Assert.Equal("Mac a", status.Name);
    }

    [Fact]
    public async Task ReleaseHandsOver()
    {
        var server = new LockServer();
        var a = Lease(server, "a");
        Assert.IsType<LeaseStatus.Held>(await a.AcquireAsync(Now, Ct));
        await a.ReleaseAsync(Ct);
        Assert.IsType<LeaseStatus.Held>(await Lease(server, "b").AcquireAsync(Now, Ct));
    }
}

public class EngineLeaseTests
{
    private static readonly DateTimeOffset Now = Utc(2026, 12, 3, 15);

    private sealed class FixedLease(LeaseStatus status) : ISyncLease
    {
        public Task<LeaseStatus> AcquireAsync(DateTimeOffset now, CancellationToken ct = default) => Task.FromResult(status);
        public Task ReleaseAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task SkipsWhenAnotherComputerSyncs()
    {
        var ct = TestContext.Current.CancellationToken;
        var g = new FakeCalendar(Side.Google, new Event
        {
            Side = Side.Google, Id = "g1", Title = "Lab", Time = new EventTime.Timed(Now, Now), Updated = DateTimeOffset.MinValue,
        });
        var o = new FakeCalendar(Side.Outlook);
        var engine = new SyncEngine(g, o, new SyncSettings(), _ => { },
            lease: new FixedLease(new LeaseStatus.HeldByOther("Mac b", Now)), now: () => Now);
        var r = await engine.RunPassAsync(ct: ct);
        Assert.Equal(new PassOutcome.Skipped("Mac b"), r.Outcome);
        Assert.Empty(o.Writes);
        // A dry run doesn't need the lease.
        var preview = await engine.RunPassAsync(dryRun: true, ct: ct);
        Assert.Single(preview.Actions);
    }
}
