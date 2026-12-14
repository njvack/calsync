using System.Globalization;

namespace Calsync.Core;

/// <summary>
/// Which calendar an event lives on. The lowercase names appear in sync
/// markers (<c>google:&lt;id&gt;</c>), so they must match what calsync.py wrote.
/// </summary>
public enum Side { Google, Outlook }

public static class SideExtensions
{
    public static Side Other(this Side side) => side == Side.Google ? Side.Outlook : Side.Google;

    /// <summary>The name used in markers and log lines.</summary>
    public static string Name(this Side side) => side == Side.Google ? "google" : "outlook";
}

/// <summary>
/// When an event happens. End is exclusive. This is the "slot" that the
/// matching rules compare, so timed and all-day events never match.
/// </summary>
public abstract record EventTime
{
    private EventTime() { }

    public sealed record Timed(DateTimeOffset Start, DateTimeOffset End) : EventTime;

    /// <summary>All-day dates, with no time or zone.</summary>
    public sealed record AllDay(DateOnly Start, DateOnly End) : EventTime;

    public bool IsAllDay => this is AllDay;
}

/// <summary>A calendar event from either side, normalized.</summary>
public sealed record Event
{
    public required Side Side { get; init; }
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required EventTime Time { get; init; }
    public required DateTimeOffset Updated { get; init; }

    /// <summary>The source key if this is one of our copies (<c>google:&lt;id&gt;</c>), else null.</summary>
    public string? Mark { get; init; }

    /// <summary>False for declined, cancelled, free, and working-location events.</summary>
    public bool Copyable { get; init; } = true;

    public bool IsPrivate { get; init; }
    public bool IsTentative { get; init; }

    /// <summary>The value stored in the marker of a copy of this event.</summary>
    public string Key => $"{Side.Name()}:{Id}";

    public EventTime Slot => Time;
}

/// <summary>Settings that control a sync pass. Defaults match calsync.py's DEFAULTS.</summary>
public sealed record SyncSettings
{
    public int DaysBack { get; init; } = 1;
    public int DaysAhead { get; init; } = 60;
    public int SettleSeconds { get; init; } = 60;
    public int MinPrefix { get; init; } = 4;
    public string PrivateTitle { get; init; } = "Busy";
    public string GoogleCalendarId { get; init; } = "primary";
}

internal static class Dates
{
    /// <summary>Parses <c>YYYY-MM-DD</c>.</summary>
    public static DateOnly? ParseIso(string? s) =>
        s is not null && DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var d) ? d : null;

    public static string Iso(this DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The date of <paramref name="instant"/> as seen in <paramref name="zone"/>.</summary>
    public static DateOnly DateIn(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);
}
