# Plan: rewrite calsync as a native Swift macOS app

## Goal

Replace `calsync.py` and its launchd job with a menu bar app that does exactly what the script does today, nothing more. Same sync window, same matching rules, same copy format, same failure behavior. The app should be able to take over from the script on the same calendars without creating duplicates or orphaning existing copies.

Scope is personal use. Public distribution is covered only in the last section, and only where it would change the architecture.

## Decisions already made

- **OAuth directly, not EventKit.** EventKit can't store our sync marker on events, gives no control over when writes reach the server, exposes attendees read-only, and depends on accounts being set up in Calendar.app.
- **ASWebAuthenticationSession** for sign-in, with PKCE.
- **Keychain** for tokens.
- **URLSession** against the Google Calendar v3 and Microsoft Graph v1.0 REST APIs. No Google or Microsoft SDKs.
- **SwiftUI `MenuBarExtra`** for the UI, with no Dock icon (`LSUIElement`).
- **`SMAppService.mainApp`** for launch at login, replacing `local.calsync.plist`.

## What the script does today (the parity spec)

This is the behavior the Swift app must reproduce. Line references are to `calsync.py` at the time of writing.

### Commands

| Script | App equivalent |
| --- | --- |
| `auth` (browser sign-in to Google, then Microsoft) | "Sign in to Google…" / "Sign in to Microsoft…" in Settings |
| `auth --only google\|microsoft` | Each account signs in separately anyway |
| `auth --device` (Microsoft device-code flow) | Dropped. ASWebAuthenticationSession covers the case it existed for. Easy to add later if an org policy blocks the browser flow. |
| `run` every 90 s via launchd `StartInterval`, plus `RunAtLoad` | Timer every 90 s while awake, a pass on wake from sleep, and a pass at launch |
| `run --dry-run` | "Preview" window listing planned actions without applying them |
| `ours` | "Show copies…" listing every event the app created |
| `ours --delete` | "Remove all copies…" with a confirmation dialog |
| `-v` | "Log network failures" setting |
| `--debug` | Not needed; full errors go to the unified log (`os.Logger`) |

### Configuration (`config.toml`)

| Key | Default | App storage |
| --- | --- | --- |
| `microsoft.client_id`, `microsoft.tenant_id` | none | Settings, `UserDefaults` |
| `google.client_secret_file` | none | Replaced by a Google client ID (iOS client type, no secret; see Auth) |
| `google.calendar_id` | `primary` | Settings |
| `sync.days_back` | 1 | Settings |
| `sync.days_ahead` | 60 | Settings |
| `sync.settle_seconds` | 60 | Settings |
| `sync.min_prefix` | 4 | Settings |
| `sync.private_title` | `Busy` | Settings |

### Sync window

`t0` is midnight UTC of `now - days_back`, `t1` is `now + days_ahead` (not rounded). Both lists are fetched with this window.

### Fetching

**Google:** `GET /calendars/{calendar_id}/events` with `timeMin`, `timeMax`, `singleEvents=true`, `maxResults=2500`, `showDeleted=false`, following `nextPageToken`.

**Graph:** `GET /me/calendarView` with `startDateTime`, `endDateTime`, `$top=250`, `$select=id,subject,start,end,isAllDay,lastModifiedDateTime,showAs,sensitivity,responseStatus,isCancelled,type`, and `$expand=singleValueExtendedProperties($filter=id eq '<MS_PROP_ID>')`, following `@odata.nextLink`. Every Graph request sends `Prefer: outlook.timezone="UTC"`. Note that Graph reads the default calendar only (`/me/calendarView`), while writes go to `/me/events`, which also means the default calendar.

### Normalized event

Each event becomes `{side, id, title, allDay, start, end, updated, mark, copyable, private, tentative}`. `start`/`end` are UTC instants for timed events and calendar dates for all-day events, with `end` exclusive. The "slot" is `(allDay, start, end)`.

**Google parsing:**

- All-day if `start.date` is present.
- `mark` is `extendedProperties.private.calsync_src`.
- `copyable` is false if `status == cancelled`, my attendee entry (`self: true`) has `responseStatus == declined`, `transparency == transparent`, or `eventType` is `workingLocation` or `birthday`.
- `private` if `visibility` is `private` or `confidential`.
- `tentative` if my `responseStatus == tentative`.

**Graph parsing:**

- `start.dateTime`/`end.dateTime` come back as UTC without a zone suffix and with 7 fractional digits. Truncate to microseconds and treat as UTC.
- If `isAllDay`, convert the UTC instants to the **Mac's local time zone** and take the dates. (This is what the script does. It's right as long as the Mac and the mailbox share a time zone. Keep it for parity; see "Known quirks".)
- `mark` is the value of the single-value extended property whose id matches `MS_PROP_ID`, compared case-insensitively.
- `copyable` is false if `isCancelled`, `responseStatus.response == declined`, or `showAs` is `free` or `workingElsewhere`.
- `private` if `sensitivity` is `private` or `confidential`.
- `tentative` if `responseStatus.response == tentativelyAccepted` or `showAs == tentative`.

### The sync marker (must not change)

Every copy carries `"<source side>:<source event id>"`, for example `google:abc123`.

- Google: `extendedProperties.private.calsync_src`.
- Graph: single-value extended property `String {6f1c2a8e-4b7d-4e2a-9c51-3d8e0f7a2b94} Name calsync_src`.

The Swift app must use the same key, GUID, and value format, so it recognizes copies the script made. This is what makes the switchover safe.

### Matching

- `normTitle`: strip a leading `copy:` or `[copy]` (case-insensitive, with surrounding whitespace), case-fold, collapse runs of whitespace to one space, trim.
- `titlesMatch(a, b)`: equal after normalizing, or the shorter is at least `min_prefix` characters and the longer starts with it.
- `sameMeeting(a, b)`: same slot and titles match.
- `copyTitle(src)`: `private_title` if the source is private, else the source title, or `(no title)` if it is empty.

### Reconcile (`plan`, run once per direction)

For direction `src → dst`:

1. Sources are `src` events with no mark that are copyable.
2. Natives are `dst` events with no mark.
3. Copies are `dst` events whose mark starts with `"<src side>:"`, grouped by mark.
4. For each source, in order:
   - Delete every copy after the first for that mark ("duplicate copy").
   - If any native is the same meeting, delete the remaining copy ("native event exists") and move on.
   - If a copy exists and its slot or title differs from what the source would produce, update it.
   - If no copy exists and `now - source.updated >= settle_seconds`, create one.
5. Delete every copy whose mark wasn't seen as a source ("source gone, declined, or freed").

Note that `updated` is the only state used for settling. The script keeps no local database, and the app shouldn't either.

### Writing copies

**Google body** (`POST`/`PATCH ...?sendUpdates=none`): `start`/`end` as `{date}` or `{dateTime}` (UTC ISO 8601), `summary` = copy title, `description` = `Copied from <side> by calsync.`, `transparency: opaque`, `visibility: private` if the source is private else `default`, `reminders: {useDefault: false, overrides: []}`, and the marker. Tentative is not carried to Google.

**Graph body** (`POST /me/events`, `PATCH /me/events/{id}`): for all-day, `isAllDay: true` with `start`/`end` at `T00:00:00` in the mailbox time zone (`GET /me/mailboxSettings/timeZone`, fetched once and cached); for timed, `isAllDay: false` with `start`/`end` as `yyyy-MM-ddTHH:mm:ss` and `timeZone: UTC`. `subject` = copy title, `body: {contentType: text, content: "Copied from <side> by calsync."}`, `showAs` = `tentative` if the source is tentative else `busy`, `sensitivity` = `private` or `normal`, `isReminderOn: false`, and the marker. **Updates omit the extended property.**

**Deletes:** Google ignores 404 and 410; Graph ignores 404. Google deletes send `sendUpdates=none`.

### Order of a pass and failure handling

1. Get fresh access tokens for both accounts. If either can't be refreshed, log "sign-in expired" and stop.
2. Fetch both calendars. **Any fetch error aborts the pass with no writes.**
3. Plan `google → outlook`, then `outlook → google`.
4. Apply the Outlook actions, then the Google actions, in plan order. An error stops the pass; the next pass reconciles whatever happened.
5. Every create, update, and delete is logged as one line, for example `create in outlook: google [2026-11-10 09:00Z] 'Lab meeting'`.

Errors are classified:

- **Transient**: connection errors, timeouts, HTTP 429, HTTP 5xx. Silent unless the verbose setting is on, then one line. Not shown as an error state.
- **Everything else** (401 after refresh, 403, 400, expired sign-in): always logged as one line, and the app should show it in the menu bar.

HTTP timeouts are 10 s to connect and 60 s to read.

### Known quirks to keep (and test)

- Outlook all-day events are read using the Mac's time zone but written using the mailbox time zone.
- `t0` is rounded to midnight UTC, not local midnight.
- Old CalendarBridge "Copy:" events count as natives, so they suppress copies.

## Architecture

```
Calsync.xcodeproj
├── Calsync (app target)
│   ├── CalsyncApp.swift        MenuBarExtra, Settings scene
│   ├── Scheduler.swift         90 s timer, wake notifications, Sync Now
│   ├── AppState.swift          observable status for the UI
│   └── Views/                  menu, Settings, Preview, Copies
└── Packages/CalsyncCore (local Swift package)
    ├── Model/                  Event, EventTime, LocalDate, SyncSettings
    ├── Matching.swift          normTitle, titlesMatch, sameMeeting, copyTitle
    ├── Planner.swift           plan(), Action
    ├── Providers/              CalendarProvider protocol, GoogleCalendar, GraphCalendar
    ├── Auth/                   OAuthClient (PKCE, token refresh), TokenStore protocol, KeychainTokenStore
    ├── HTTP.swift              URLSession wrapper, timeouts, error classification
    └── SyncEngine.swift        one pass: fetch, plan, apply, log
```

Key points:

- **`CalsyncCore` is a Swift package** so its logic can be tested with `swift test` without launching the app. `Model`, `Matching`, and `Planner` use only Foundation, so they can also run on Linux CI if that's ever useful. Anything touching AuthenticationServices or Security lives behind protocols (`TokenStore`, `WebAuthenticator`) so tests can use fakes.
- **`CalendarProvider` protocol** with `list(from:to:)`, `create(from:)`, `update(_:from:)`, `delete(_:)`, and `side`. The engine sees two providers and doesn't know which is which. Tests use an in-memory fake.
- **Event times** are an enum, `.timed(start: Date, end: Date)` or `.allDay(start: LocalDate, end: LocalDate)`, so the slot comparison can't mix the two.
- **`SyncEngine` is an actor.** One pass at a time; a timer tick during a pass is skipped, which matches launchd not starting a second copy of the job.
- **Stateless sync.** Like the script, nothing is persisted except settings and tokens.
- **Logging** uses `os.Logger` (subsystem = bundle ID) for everything, and also appends the action and error lines to a log file with the same format as today, so `tail -f` keeps working. "Open Log" in the menu opens it in Console.
- **App Sandbox on**, with only the outgoing network entitlement. It costs nothing for this app and keeps the App Store option open. The log file then lives in the app's container under `Library/Logs`.

### Auth details

- **Google:** create a new OAuth client of type **iOS** in the existing Google Cloud project, using the app's bundle ID. Google only allows custom-scheme redirects for iOS-type clients, and they have no client secret, which is what a native app wants. Redirect URI is the reversed client ID, `com.googleusercontent.apps.<id>:/oauthredirect`. Scope `https://www.googleapis.com/auth/calendar.events`. Request `access_type=offline` and `prompt=consent` to get a refresh token. Token endpoint `https://oauth2.googleapis.com/token`.
- **Microsoft:** in the existing Entra app registration, add a redirect URI under "Mobile and desktop applications" with a custom scheme, `msauth.<bundle id>://auth`. Authority `https://login.microsoftonline.com/<tenant_id>/oauth2/v2.0/`. Scopes `Calendars.ReadWrite User.Read offline_access`. Microsoft rotates refresh tokens, so save the new one after every refresh.
- **Keychain:** one generic-password item per account (`service = <bundle id>`, `account = google|microsoft`) holding the refresh token and the cached access token with its expiry. Access tokens are refreshed when they have less than 2 minutes left, or on a 401.
- **Signing:** build with a stable signing identity (a free Apple ID "Personal Team" in Xcode is enough). With ad-hoc signing, every rebuild changes the code signature and macOS asks again for Keychain access. `SMAppService` also behaves better with a real signature.
- **Google token lifetime:** if the Google Cloud project's publishing status is "Testing", refresh tokens expire after 7 days. The script has the same constraint, so whatever status works today keeps working.

### UI

Menu bar extra (SF Symbol `arrow.triangle.2.circlepath`, with a warning variant when the last pass had a non-transient error):

- Status line: "Synced 2 min ago" or the last error, such as "Microsoft sign-in expired".
- Sync Now
- Preview… (dry run)
- Show copies… (a window with a Remove All button and a confirmation)
- Open Log
- Settings…
- Quit

Settings window: account section (sign in / sign out / signed-in email for each account, client and tenant IDs), sync section (calendar ID, window, settle time, min prefix, private title, verbose logging), a "Sync automatically" toggle (off on first launch, so the app doesn't race the launchd job before switchover), and a "Launch at login" toggle.

## Running on more than one computer

The script assumed one machine. The app can run on several (a desk Mac and a laptop, or later an iPhone) without them fighting:

- **All-day dates come from the mailbox's time zone**, not the computer's. Graph's `mailboxSettings/timeZone` is usually a Windows name ("Central Standard Time"), mapped to IANA with CLDR's table. Without this, a laptop in another zone would read all-day copies as being on a different date and keep "fixing" them.
- **A lease.** A hidden event on the Google calendar, on 1 January 2000 (far outside any sync window), records which computer is syncing and until when. Before a pass that writes, the app reads it: if another computer's lease is still valid, the pass is skipped and the menu says who is syncing. Taking or renewing the lease is a `PUT` with `If-Match` on the event's ETag, so two computers can't both win. Leases last 10 minutes and are renewed once half is used, so the event is written every 5 minutes or so, not every pass. The app releases the lease before the Mac sleeps, so another computer takes over at its next pass. Previews don't need the lease.
- **Repeatable creates.** Each copy is created with a token derived from its source key and the current 10-minute window: as the event ID on Google (which rejects a second insert with 409) and as `transactionId` on Graph (which exists to stop duplicate creates). A 409 counts as success. Because the token changes every 10 minutes, a copy that was deleted can still be created again later.

## Testing approach

- **Planner and matching:** port every case in `tests/test_plan.py` one-for-one to Swift Testing, plus cases for case folding (`ß`), Unicode whitespace, `[copy]` prefixes, all-day vs timed slots that share dates, and `(no title)`.
- **Parsing and request bodies:** JSON fixtures captured from the real APIs (scrubbed), fed through the providers with a `URLProtocol` stub. Assert on the parsed `Event`s and on the exact JSON bodies sent for create and update. The Python script can produce reference bodies for the same fixtures to confirm they match.
- **Engine:** fake providers that record calls and can be told to fail. Check that a fetch failure means zero writes, that error classification is right, and that Preview makes no write calls.
- **Live:** a manual checklist against a pair of scratch calendars before switching over, then a side-by-side check against the script (below).

## Switchover from the script

1. Build and install the app in `/Applications`. Sign in to both accounts.
2. With the launchd job still running, open Preview. Because the marker format is identical, it should show "nothing to do" (or only actions the script would also take on its next pass; compare with `calsync.py run --dry-run`).
3. Stop the launchd job: `launchctl bootout gui/$(id -u)/local.calsync`, and remove `~/Library/LaunchAgents/local.calsync.plist`.
4. Turn on syncing and "Launch at login" in the app.
5. After a day, check the log for unexpected creates or deletes. `calsync.py ours` still works as an independent audit of the copies.

The Python script stays in the repo until the app has run cleanly for a while.

## Steps (GitHub issues)

Each step can be built and tested on its own, in this order. #5 and #6 can be done in either order, and so can #8 and #9.

| # | Issue | Depends on |
| --- | --- | --- |
| 1 | #4 Set up Xcode project and CalsyncCore package | |
| 2 | #5 Port event model, matching, and planner to Swift | #4 |
| 3 | #6 Replace config.toml with app settings | #4 |
| 4 | #7 Sign in with OAuth and store tokens in Keychain | #6 |
| 5 | #8 Add Google Calendar API client | #5, #7 |
| 6 | #9 Add Microsoft Graph calendar client | #5, #7 |
| 7 | #10 Add sync engine that runs one pass | #8, #9 |
| 8 | #11 Add scheduler and menu bar UI | #10 |
| 9 | #12 Add launch at login and switch over from the script | #11 |

## What it would take to make this work for everyone

None of this is in the issues. It's here so the personal-use design doesn't close doors.

**Google.** We'd ship our own OAuth client instead of having each user create one. `calendar.events` is a *sensitive* scope (not *restricted*), so Google requires OAuth app verification: a verified domain, homepage, privacy policy, a scope justification, and a demo video. It does not require the paid third-party security assessment that restricted scopes (Gmail, Drive) do. Until verified, users see an "unverified app" warning and the app is capped at 100 users. API quota is per project, and polling every 90 s costs roughly a thousand list requests per user per day, so at scale we'd move to incremental sync with `syncToken` and possibly push notifications, and request a quota increase.

**Microsoft.** We'd ship a multi-tenant app registration (authority `common` or `organizations` instead of a tenant ID) and complete publisher verification, which needs a Microsoft partner program ID. The bigger obstacle is that many organizations, universities included, block users from consenting to third-party apps, so an IT admin would have to grant consent per tenant. That's a support and sales problem more than an engineering one, but it's the thing most likely to stop users. Graph's delta queries would replace full fetches, for the same reasons as Google.

**Apple.** Developer ID signing and notarization ($99/year) for direct download, plus an updater such as Sparkle, or the Mac App Store (the sandbox is already on). Either way the app needs a real bundle ID and team.

**Product.** Multiple accounts and calendars, a calendar picker instead of a typed calendar ID, onboarding, choosing the copy title format, and per-pair settings. The matching rules are tuned to one person's habits (the CalendarBridge `Copy:` prefix, the 4-character prefix rule) and would need to be configurable or smarter. All-day handling would need to use the mailbox time zone on read too.

**Obligations.** A privacy policy and a support channel. The good news is that the architecture already has no server: tokens and data stay on the user's Mac, which keeps both the privacy policy and the verification review simple.

**What it changes in the architecture now:** keep client IDs in settings rather than constants, keep providers behind a protocol and not hard-wired to "one Google, one Outlook", and keep the sandbox on. The plan above already does all three.
