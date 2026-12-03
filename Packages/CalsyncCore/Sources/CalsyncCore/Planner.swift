import Foundation

// MARK: - Matching

/// Python's `str.casefold()` for practical purposes: uppercasing first turns
/// `ß` into `SS`, so `Straße` and `STRASSE` normalize the same way.
private func caseFold(_ s: String) -> String {
    s.uppercased().lowercased()
}

private func dropLeadingWhitespace(_ s: Substring) -> Substring {
    s.drop(while: { $0.isWhitespace })
}

/// Strips a leading `copy:` or `[copy]`, case-folds, and collapses whitespace.
public func normTitle(_ title: String) -> String {
    var s = dropLeadingWhitespace(Substring(title))
    for prefix in ["copy:", "[copy]"] {
        let head = s.prefix(prefix.count)
        if head.count == prefix.count, head.lowercased() == prefix {
            s = dropLeadingWhitespace(s.dropFirst(prefix.count))
            break
        }
    }
    return caseFold(String(s))
        .split(whereSeparator: { $0.isWhitespace })
        .joined(separator: " ")
}

/// Equal after normalizing, or the shorter (at least `minPrefix` characters)
/// is a prefix of the longer. Lengths and prefixes are compared by Unicode
/// scalar, as Python does.
public func titlesMatch(_ a: String, _ b: String, minPrefix: Int) -> Bool {
    let na = normTitle(a).unicodeScalars, nb = normTitle(b).unicodeScalars
    if na.elementsEqual(nb) { return true }
    let (short, long) = na.count <= nb.count ? (na, nb) : (nb, na)
    return short.count >= minPrefix && long.starts(with: short)
}

public func sameMeeting(_ a: Event, _ b: Event, minPrefix: Int) -> Bool {
    a.slot == b.slot && titlesMatch(a.title, b.title, minPrefix: minPrefix)
}

/// The title a copy of `source` should have.
public func copyTitle(_ source: Event, _ settings: SyncSettings) -> String {
    if source.isPrivate { return settings.privateTitle }
    return source.title.isEmpty ? "(no title)" : source.title
}

// MARK: - Planning

public enum Action: Sendable, Hashable {
    case create(source: Event)
    case update(copy: Event, source: Event)
    case delete(copy: Event, reason: String)
}

/// Actions that copy `sourceSide`'s events onto the destination calendar,
/// in the same order calsync.py's `plan()` produces them.
public func plan(sourceSide: Side, sources sourceEvents: [Event], destination destinationEvents: [Event],
                 settings: SyncSettings, now: Date) -> [Action] {
    let minPrefix = settings.minPrefix
    let settle = TimeInterval(settings.settleSeconds)

    let sources = sourceEvents.filter { $0.mark == nil && $0.copyable }
    let natives = destinationEvents.filter { $0.mark == nil }

    // Ordered by first appearance, like a Python dict.
    var copyKeys: [String] = []
    var copies: [String: [Event]] = [:]
    for e in destinationEvents {
        guard let mark = e.mark, !mark.isEmpty, mark.hasPrefix("\(sourceSide.rawValue):") else { continue }
        if copies[mark] == nil { copyKeys.append(mark) }
        copies[mark, default: []].append(e)
    }

    var actions: [Action] = []
    var seen = Set<String>()
    for s in sources {
        seen.insert(s.key)
        var mine = copies[s.key] ?? []
        for extra in mine.dropFirst() {
            actions.append(.delete(copy: extra, reason: "duplicate copy"))
        }
        mine = Array(mine.prefix(1))
        if natives.contains(where: { sameMeeting(s, $0, minPrefix: minPrefix) }) {
            for c in mine {
                actions.append(.delete(copy: c, reason: "native event exists"))
            }
            continue
        }
        if let c = mine.first {
            if c.slot != s.slot || c.title != copyTitle(s, settings) {
                actions.append(.update(copy: c, source: s))
            }
        } else if now.timeIntervalSince(s.updated) >= settle {
            actions.append(.create(source: s))
        }
    }

    for key in copyKeys where !seen.contains(key) {
        for c in copies[key] ?? [] {
            actions.append(.delete(copy: c, reason: "source gone, declined, or freed"))
        }
    }
    return actions
}

// MARK: - Describing

/// Python's `repr()` of a string, close enough for log lines.
func pythonRepr(_ s: String) -> String {
    let quote: Character = (s.contains("'") && !s.contains("\"")) ? "\"" : "'"
    var out = String(quote)
    for ch in s {
        switch ch {
        case "\\": out += "\\\\"
        case "\n": out += "\\n"
        case "\r": out += "\\r"
        case "\t": out += "\\t"
        case quote: out += "\\\(quote)"
        default: out.append(ch)
        }
    }
    out.append(quote)
    return out
}

/// `google [2026-11-10 09:00Z] 'Lab meeting'`, as in calsync.py's log lines.
public func describe(_ e: Event) -> String {
    let when: String
    switch e.time {
    case .allDay(let start, _): when = start.iso
    case .timed(let start, _): when = logTimeUTC(start)
    }
    return "\(e.side.rawValue) [\(when)] \(pythonRepr(e.title))"
}

/// One log line for an action applied to `destination`.
public func describe(_ action: Action, destination: Side) -> String {
    switch action {
    case .create(let s):
        return "create in \(destination.rawValue): \(describe(s))"
    case .update(let c, let s):
        return "update in \(destination.rawValue): \(describe(c)) -> \(describe(s))"
    case .delete(let c, let reason):
        return "delete in \(destination.rawValue): \(describe(c)) (\(reason))"
    }
}
