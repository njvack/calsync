using System.Globalization;

namespace Calsync.Core;

public static class Timestamps
{
    /// <summary>
    /// Parses ISO 8601 timestamps from either API, like calsync.py's parse_ts.
    /// Accepts any number of fractional digits (Graph sends 7; they are
    /// truncated to microseconds), <c>Z</c>, <c>±HH:MM</c>, <c>±HHMM</c>, or no
    /// zone at all (treated as UTC).
    /// </summary>
    public static DateTimeOffset? Parse(string? s)
    {
        if (s is null) return null;
        var i = 0;

        int? Digits(int n)
        {
            if (i + n > s.Length) return null;
            var v = 0;
            for (var k = 0; k < n; k++)
            {
                var c = s[i + k];
                if (c is < '0' or > '9') return null;
                v = v * 10 + (c - '0');
            }
            i += n;
            return v;
        }

        bool Expect(char c)
        {
            if (i >= s.Length || s[i] != c) return false;
            i++;
            return true;
        }

        if (Digits(4) is not { } year || !Expect('-') || Digits(2) is not { } month || !Expect('-')
            || Digits(2) is not { } day || !(Expect('T') || Expect(' '))
            || Digits(2) is not { } hour || !Expect(':') || Digits(2) is not { } minute || !Expect(':')
            || Digits(2) is not { } second)
            return null;

        var micros = 0;
        if (i < s.Length && s[i] == '.')
        {
            i++;
            var count = 0;
            while (i < s.Length && s[i] is >= '0' and <= '9')
            {
                if (count < 6) micros = micros * 10 + (s[i] - '0');
                count++;
                i++;
            }
            if (count == 0) return null;
            for (var k = count; k < 6; k++) micros *= 10;
        }

        var offset = 0;
        if (i < s.Length)
        {
            if (s[i] is 'Z' or 'z')
            {
                i++;
            }
            else if (s[i] is '+' or '-')
            {
                var sign = s[i] == '+' ? 1 : -1;
                i++;
                if (Digits(2) is not { } oh) return null;
                Expect(':');
                if (Digits(2) is not { } om) return null;
                offset = sign * (oh * 3600 + om * 60);
            }
            else
            {
                return null;
            }
        }
        if (i != s.Length) return null;

        try
        {
            var baseTime = new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.Zero);
            return baseTime.AddTicks(micros * 10L).AddSeconds(-offset);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary><c>2026-11-10T09:00:00Z</c>. Used in query strings and Google bodies.</summary>
    internal static string IsoUtc(DateTimeOffset d) =>
        d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary><c>2026-11-10T09:00:00</c>, for Graph bodies with <c>timeZone: UTC</c>.</summary>
    internal static string IsoUtcNoZone(DateTimeOffset d) =>
        d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary><c>2026-11-10 09:00Z</c>, the format calsync.py uses in log lines.</summary>
    internal static string LogTimeUtc(DateTimeOffset d) =>
        d.UtcDateTime.ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture);

    /// <summary>The sync window: midnight UTC of <c>now - DaysBack</c> through <c>now + DaysAhead</c>.</summary>
    public static (DateTimeOffset Start, DateTimeOffset End) SyncWindow(SyncSettings settings, DateTimeOffset now)
    {
        var back = now.ToUniversalTime().AddDays(-settings.DaysBack);
        var start = new DateTimeOffset(back.Year, back.Month, back.Day, 0, 0, 0, TimeSpan.Zero);
        return (start, now.AddDays(settings.DaysAhead));
    }
}
