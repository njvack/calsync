using Calsync.Core;
using static Calsync.Core.Tests.TestSupport;

namespace Calsync.Core.Tests;

// One-for-one port of python/tests/test_plan.py (by way of the Swift tests),
// plus extra matching cases.

public class PlannerTests
{
    private static readonly DateTimeOffset Now = Utc(2026, 11, 9, 21);
    private static readonly DateTimeOffset Old = Now.AddHours(-1);
    private static readonly SyncSettings Settings = new();

    private static DateTimeOffset T(int h) => Utc(2026, 11, 10, h);

    internal static Event Ev(Side side, string id, string title, int h, string? mark = null,
        DateTimeOffset? updated = null, bool copyable = true, bool isPrivate = false) => new()
    {
        Side = side, Id = id, Title = title, Time = new EventTime.Timed(T(h), T(h + 1)),
        Updated = updated ?? Old, Mark = mark, Copyable = copyable, IsPrivate = isPrivate,
    };

    private static List<string> Kinds(IEnumerable<SyncAction> actions) => actions.Select(a => a switch
    {
        SyncAction.Create c => $"create {c.Source.Id}",
        SyncAction.Update u => $"update {u.Copy.Id}",
        SyncAction.Delete d => $"delete {d.Copy.Id}",
        _ => throw new InvalidOperationException(),
    }).ToList();

    private static List<SyncAction> P(Side side, Event[] src, Event[] dst) =>
        Planner.Plan(side, src, dst, Settings, Now);

    private const Side G = Side.Google;
    private const Side O = Side.Outlook;

    [Fact]
    public void PlainCopy() => Assert.Equal(["create g1"], Kinds(P(G, [Ev(G, "g1", "Lab mtg", 9)], [])));

    [Fact]
    public void UnsettledWaits() => Assert.Empty(P(G, [Ev(G, "g1", "Lab mtg", 9, updated: Now)], []));

    [Fact]
    public void NativeWithPrefixTitleSuppressesCopy() =>
        Assert.Empty(P(G, [Ev(G, "g1", "Lab meeting", 9)], [Ev(O, "o1", "Lab meeting - room 3", 9)]));

    [Fact]
    public void NativeAppearedDeletesOurCopy() =>
        Assert.Equal(["delete c1"], Kinds(P(G, [Ev(G, "g1", "Lab meeting", 9)],
            [Ev(O, "o1", "Lab meeting", 9), Ev(O, "c1", "Lab meeting", 9, mark: "google:g1")])));

    [Fact]
    public void CopiesNeverBecomeSources() =>
        Assert.Empty(P(O, [Ev(O, "c1", "X meeting", 9, mark: "google:g1")], [Ev(G, "g1", "X meeting", 9)]));

    [Fact]
    public void SourceMovedUpdates() =>
        Assert.Equal(["update c1"], Kinds(P(G, [Ev(G, "g1", "Lab meeting", 10)],
            [Ev(O, "c1", "Lab meeting", 9, mark: "google:g1")])));

    [Fact]
    public void SourceDeletedDeletesCopyOnly() =>
        Assert.Equal(["delete c1"], Kinds(P(G, [],
            [Ev(O, "c1", "A", 9, mark: "google:g1"), Ev(O, "c2", "B", 9, mark: "outlook:zzz")])));

    [Fact]
    public void DeclinedDeletesCopy() =>
        Assert.Equal(["delete c1"], Kinds(P(G, [Ev(G, "g1", "A meeting", 9, copyable: false)],
            [Ev(O, "c1", "A meeting", 9, mark: "google:g1")])));

    [Fact]
    public void ShortPrefixDoesNotOverMatch() =>
        Assert.Equal(["create g1"], Kinds(P(G, [Ev(G, "g1", "1:1", 9)], [Ev(O, "o1", "1:1 planning", 9)])));

    [Fact]
    public void DifferentTimeCopies() =>
        Assert.Equal(["create g1"], Kinds(P(G, [Ev(G, "g1", "Lab", 9)], [Ev(O, "o1", "Lab", 10)])));

    [Fact]
    public void PrivateTitle() =>
        Assert.Empty(P(G, [Ev(G, "g1", "Doctor", 9, isPrivate: true)], [Ev(O, "c1", "Busy", 9, mark: "google:g1")]));

    [Fact]
    public void DuplicateCopies() =>
        Assert.Equal(["delete c2"], Kinds(P(G, [Ev(G, "g1", "Lab", 9)],
            [Ev(O, "c1", "Lab", 9, mark: "google:g1"), Ev(O, "c2", "Lab", 9, mark: "google:g1")])));

    [Fact]
    public void TitleChangeUpdates() =>
        Assert.Equal(["update c1"], Kinds(P(G, [Ev(G, "g1", "Lab meeting (moved rooms)", 9)],
            [Ev(O, "c1", "Lab meeting", 9, mark: "google:g1")])));

    [Fact]
    public void EmptyTitleCopiesAsNoTitle()
    {
        var src = Ev(G, "g1", "", 9);
        Assert.Equal("(no title)", Planner.CopyTitle(src, Settings));
        Assert.Empty(P(G, [src], [Ev(O, "c1", "(no title)", 9, mark: "google:g1")]));
    }

    [Fact]
    public void MixedOrderMatchesScript()
    {
        // Order: per source (duplicates, then native/update/create), then orphans.
        Event[] src = [Ev(G, "g1", "Alpha meeting", 9), Ev(G, "g2", "Beta meeting", 10), Ev(G, "g3", "Gamma meeting", 11)];
        Event[] dst =
        [
            Ev(O, "c9", "Orphan", 8, mark: "google:gone"),
            Ev(O, "c1", "Alpha meeting", 9, mark: "google:g1"),
            Ev(O, "c1b", "Alpha meeting", 9, mark: "google:g1"),
            Ev(O, "o2", "Beta meeting", 10),
            Ev(O, "c2", "Beta meeting", 10, mark: "google:g2"),
        ];
        Assert.Equal(["delete c1b", "delete c2", "create g3", "delete c9"], Kinds(P(G, src, dst)));
    }

    [Fact]
    public void AllDayAndTimedDontMatch()
    {
        var allDay = new Event
        {
            Side = G, Id = "g1", Title = "Holiday", Updated = Old,
            Time = new EventTime.AllDay(new DateOnly(2026, 11, 10), new DateOnly(2026, 11, 11)),
        };
        var timed = new Event
        {
            Side = O, Id = "o1", Title = "Holiday", Updated = Old,
            Time = new EventTime.Timed(Utc(2026, 11, 10), Utc(2026, 11, 11)),
        };
        Assert.Equal(["create g1"], Kinds(P(G, [allDay], [timed])));
    }

    [Fact]
    public void DefaultsMatchScript()
    {
        // calsync.py: DEFAULTS, and google.calendar_id defaults to "primary".
        var d = new SyncSettings();
        Assert.Equal(1, d.DaysBack);
        Assert.Equal(60, d.DaysAhead);
        Assert.Equal(60, d.SettleSeconds);
        Assert.Equal(4, d.MinPrefix);
        Assert.Equal("Busy", d.PrivateTitle);
        Assert.Equal("primary", d.GoogleCalendarId);
    }

    [Fact]
    public void Window()
    {
        var n = Utc(2026, 11, 9, 21, 30);
        var (t0, t1) = Timestamps.SyncWindow(Settings, n);
        Assert.Equal(Utc(2026, 11, 8), t0);
        Assert.Equal(n.AddDays(60), t1);
    }
}

public class MatchingTests
{
    [Fact]
    public void Normalizes()
    {
        Assert.Equal("lab meeting", Planner.NormTitle("  Copy:  Lab   Meeting "));
        Assert.Equal("lab meeting", Planner.NormTitle("[COPY] Lab\tmeeting"));
        Assert.Equal("lab meeting", Planner.NormTitle("Lab  meeting"));
        Assert.Equal("copycat review", Planner.NormTitle("Copycat review"));
    }

    [Fact]
    public void CaseFolds() => Assert.True(Planner.TitlesMatch("Straße", "STRASSE", 4));

    [Fact]
    public void PrefixRules()
    {
        Assert.True(Planner.TitlesMatch("Lab", "Lab", 4));
        Assert.False(Planner.TitlesMatch("Lab", "Lab meeting", 4));
        Assert.True(Planner.TitlesMatch("Lab ", "lab meeting", 3));
        Assert.True(Planner.TitlesMatch("Copy: Lab meeting", "Lab meeting - room 3", 4));
    }

    [Fact]
    public void PythonReprQuotes()
    {
        Assert.Equal("'Lab'", Planner.PythonRepr("Lab"));
        Assert.Equal("\"Nate's\"", Planner.PythonRepr("Nate's"));
        Assert.Equal("'a\\'b\"c'", Planner.PythonRepr("a'b\"c"));
    }

    [Fact]
    public void DescribesLikeScript()
    {
        var e = PlannerTests.Ev(Side.Google, "g1", "Lab meeting", 9);
        Assert.Equal("create in outlook: google [2026-11-10 09:00Z] 'Lab meeting'",
            Planner.Describe(new SyncAction.Create(e), Side.Outlook));
    }
}

public class TimestampTests
{
    private static DateTimeOffset T(int h) => Utc(2026, 11, 10, h);

    [Fact]
    public void GraphSevenDigits()
    {
        Assert.Equal(T(15), Timestamps.Parse("2026-11-10T15:00:00.0000000"));
        var d = Timestamps.Parse("2026-11-09T20:59:44.1234567Z")!.Value;
        Assert.Equal(1_234_560, (d - Utc(2026, 11, 9, 20, 59, 44)).Ticks);
    }

    [Fact]
    public void Offsets()
    {
        Assert.Equal(T(15), Timestamps.Parse("2026-11-10T09:00:00-06:00"));
        Assert.Equal(T(15), Timestamps.Parse("2026-11-10T15:00:00Z"));
        Assert.Equal(T(15).AddSeconds(0.5), Timestamps.Parse("2026-11-10T15:00:00.5+0000"));
        Assert.Null(Timestamps.Parse("2026-11-10"));
        Assert.Null(Timestamps.Parse("garbage"));
    }

    [Fact]
    public void Formats()
    {
        Assert.Equal("2026-11-10T09:00:00Z", Timestamps.IsoUtc(T(9)));
        Assert.Equal("2026-11-10T09:00:00", Timestamps.IsoUtcNoZone(T(9)));
    }
}
