using System.Text;

namespace Calsync.Core;

/// <summary>One change to make on the destination calendar.</summary>
public abstract record SyncAction
{
    private SyncAction() { }

    public sealed record Create(Event Source) : SyncAction;
    public sealed record Update(Event Copy, Event Source) : SyncAction;
    public sealed record Delete(Event Copy, string Reason) : SyncAction;
}

public static class Planner
{
    // MARK: Matching

    /// <summary>
    /// Python's <c>str.casefold()</c> for practical purposes. .NET's case
    /// mapping doesn't expand <c>ß</c>, so that's done by hand, making
    /// <c>Straße</c> and <c>STRASSE</c> normalize the same way.
    /// </summary>
    private static string CaseFold(string s) =>
        s.ToUpperInvariant().ToLowerInvariant().Replace("ß", "ss").Replace("ẞ", "ss");

    /// <summary>Strips a leading <c>copy:</c> or <c>[copy]</c>, case-folds, and collapses whitespace.</summary>
    public static string NormTitle(string title)
    {
        var s = title.TrimStart();
        foreach (var prefix in new[] { "copy:", "[copy]" })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                s = s[prefix.Length..].TrimStart();
                break;
            }
        }
        return string.Join(' ', CaseFold(s).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// Equal after normalizing, or the shorter (at least <paramref name="minPrefix"/>
    /// characters) is a prefix of the longer. Lengths are counted in Unicode
    /// scalars, as Python does.
    /// </summary>
    public static bool TitlesMatch(string a, string b, int minPrefix)
    {
        string na = NormTitle(a), nb = NormTitle(b);
        if (na == nb) return true;
        int la = ScalarCount(na), lb = ScalarCount(nb);
        var (shortS, shortLen, longS) = la <= lb ? (na, la, nb) : (nb, lb, na);
        return shortLen >= minPrefix && longS.StartsWith(shortS, StringComparison.Ordinal);
    }

    private static int ScalarCount(string s) => s.EnumerateRunes().Count();

    public static bool SameMeeting(Event a, Event b, int minPrefix) =>
        a.Slot == b.Slot && TitlesMatch(a.Title, b.Title, minPrefix);

    /// <summary>The title a copy of <paramref name="source"/> should have.</summary>
    public static string CopyTitle(Event source, SyncSettings settings) =>
        source.IsPrivate ? settings.PrivateTitle : source.Title.Length == 0 ? "(no title)" : source.Title;

    // MARK: Planning

    /// <summary>
    /// Actions that copy <paramref name="sourceSide"/>'s events onto the
    /// destination calendar, in the same order calsync.py's <c>plan()</c> produces them.
    /// </summary>
    public static List<SyncAction> Plan(Side sourceSide, IReadOnlyList<Event> sources,
        IReadOnlyList<Event> destination, SyncSettings settings, DateTimeOffset now)
    {
        var minPrefix = settings.MinPrefix;
        var settle = TimeSpan.FromSeconds(settings.SettleSeconds);

        var srcs = sources.Where(e => e.Mark is null && e.Copyable).ToList();
        var natives = destination.Where(e => e.Mark is null).ToList();

        // Ordered by first appearance, like a Python dict.
        var copyKeys = new List<string>();
        var copies = new Dictionary<string, List<Event>>();
        var prefix = sourceSide.Name() + ":";
        foreach (var e in destination)
        {
            if (string.IsNullOrEmpty(e.Mark) || !e.Mark.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (!copies.TryGetValue(e.Mark, out var list))
            {
                copyKeys.Add(e.Mark);
                copies[e.Mark] = list = [];
            }
            list.Add(e);
        }

        var actions = new List<SyncAction>();
        var seen = new HashSet<string>();
        foreach (var s in srcs)
        {
            seen.Add(s.Key);
            var mine = copies.GetValueOrDefault(s.Key) ?? [];
            foreach (var extra in mine.Skip(1))
                actions.Add(new SyncAction.Delete(extra, "duplicate copy"));
            var copy = mine.FirstOrDefault();
            if (natives.Any(n => SameMeeting(s, n, minPrefix)))
            {
                if (copy is not null) actions.Add(new SyncAction.Delete(copy, "native event exists"));
                continue;
            }
            if (copy is not null)
            {
                if (copy.Slot != s.Slot || copy.Title != CopyTitle(s, settings))
                    actions.Add(new SyncAction.Update(copy, s));
            }
            else if (now - s.Updated >= settle)
            {
                actions.Add(new SyncAction.Create(s));
            }
        }

        foreach (var key in copyKeys.Where(k => !seen.Contains(k)))
            foreach (var c in copies[key])
                actions.Add(new SyncAction.Delete(c, "source gone, declined, or freed"));
        return actions;
    }

    // MARK: Describing

    /// <summary>Python's <c>repr()</c> of a string, close enough for log lines.</summary>
    internal static string PythonRepr(string s)
    {
        var quote = s.Contains('\'') && !s.Contains('"') ? '"' : '\'';
        var sb = new StringBuilder().Append(quote);
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '\\': sb.Append(@"\\"); break;
                case '\n': sb.Append(@"\n"); break;
                case '\r': sb.Append(@"\r"); break;
                case '\t': sb.Append(@"\t"); break;
                default:
                    if (ch == quote) sb.Append('\\');
                    sb.Append(ch);
                    break;
            }
        }
        return sb.Append(quote).ToString();
    }

    /// <summary><c>google [2026-11-10 09:00Z] 'Lab meeting'</c>, as in calsync.py's log lines.</summary>
    public static string Describe(Event e)
    {
        var when = e.Time switch
        {
            EventTime.AllDay a => a.Start.Iso(),
            EventTime.Timed t => Timestamps.LogTimeUtc(t.Start),
            _ => throw new InvalidOperationException(),
        };
        return $"{e.Side.Name()} [{when}] {PythonRepr(e.Title)}";
    }

    /// <summary>One log line for an action applied to <paramref name="destination"/>.</summary>
    public static string Describe(SyncAction action, Side destination) => action switch
    {
        SyncAction.Create c => $"create in {destination.Name()}: {Describe(c.Source)}",
        SyncAction.Update u => $"update in {destination.Name()}: {Describe(u.Copy)} -> {Describe(u.Source)}",
        SyncAction.Delete d => $"delete in {destination.Name()}: {Describe(d.Copy)} ({d.Reason})",
        _ => throw new InvalidOperationException(),
    };
}
