# calsync

Smart-but-simple bidirectional Outlook <-> Google calendar syncing.

Two-way sync between your Google Calendar and Outlook calendar. Copies are attendee-less "busy" events with no reminders, tagged with a hidden property so the script only ever edits or deletes its own copies.

Each pass (every 90 s while the Mac is awake, and once on wake):

1. Fetch yesterday through +60 days from both calendars. Recurring events come back as individual occurrences, and occurrences are what get copied.
2. Ignore our own copies as sources, plus declined, cancelled, "free", and working-location events.
3. Two events are the same meeting if start and end are identical and one normalized title (lowercased, whitespace collapsed, leading `Copy:` stripped) is a prefix of the other, with the shorter at least 4 characters.
4. If the other calendar has a matching native event, don't copy, and delete our copy if one exists.
5. Otherwise create the copy (once the source hasn't changed for 60 s), or update it if the source moved or was renamed.
6. Delete copies whose source was deleted, declined, or marked free.

Private events are copied with the title "Busy". If any fetch fails, the run makes no changes.

The repository has three implementations of the same sync, sharing calendar markers but no code:

| Folder | What | Status |
| --- | --- | --- |
| `macos/` | Swift/SwiftUI menu bar app | In daily use |
| `windows/` | C#/.NET tray app | MVP, not yet run on a real PC |
| `python/` | The original script, run by launchd | Superseded by the Mac app |

## Mac app

`macos/Calsync.xcodeproj` builds a menu bar app that does the same thing as the script. It uses the same hidden marker on its copies, so it picks up copies the script already made. See `docs/swift-rewrite-plan.md` for the design. It needs macOS 26 and Xcode 26.

### One-time setup

1. **Google:** in the same Google Cloud project, under Google Auth Platform › Clients, create a client of type **iOS** with bundle ID `com.github.njvack.calsync`. Copy its client ID. (The Desktop client the script uses can't redirect back to an app; iOS clients can, and they have no secret.)
2. **Microsoft:** in the existing app registration, under Authentication › Mobile and desktop applications, add the redirect URI `msauth.com.github.njvack.calsync://auth`.
3. Set your signing team without touching the project file: `cp macos/Config/Local.xcconfig.example macos/Config/Local.xcconfig` and put your team ID in it (the file says how to find it; a free Personal Team works). Keep its `CODE_SIGN_ENTITLEMENTS` line: it lets the app keep tokens in the data protection keychain, so rebuilds don't bring up Keychain password prompts. `Local.xcconfig` is gitignored. Don't pick the team in Xcode's Signing & Capabilities tab, because that writes it into `project.pbxproj`.
4. To use a different bundle ID, set `PRODUCT_BUNDLE_IDENTIFIER` in `Config/Local.xcconfig` and use it in steps 1 and 2. Settings shows the exact redirect URIs to register.
5. Run `macos/scripts/install-app.sh`. It builds a Release copy into `build/` (gitignored), quits any running Calsync, installs it in `/Applications`, and opens it. You can also build in Xcode and copy `Calsync.app` yourself.

### Switching over from the script

1. Open Calsync from `/Applications`. It shows an icon in the menu bar, not the Dock.
2. In Settings, enter the Google client ID, the Microsoft client and tenant IDs (same as `config.toml`). Then sign in to both calendars from the Calsync menu. Leave "Sync automatically" off for now.
3. Choose Preview… from the menu. With the launchd job still running, it should say "Nothing to do", or list only what `~/bin/calsync.py run --dry-run` would also do.
4. Stop the script: `launchctl bootout gui/$(id -u)/local.calsync` and `rm ~/Library/LaunchAgents/local.calsync.plist`.
5. In Settings, turn on "Sync automatically" and "Launch at login".
6. Open Log from the menu to watch it. The file is `~/Library/Containers/com.github.njvack.calsync/Data/Library/Logs/calsync.log`, so `tail -f` works too.

Show Copies… is the app's `ours`, with a Remove All button for `ours --delete`.

The app can run on more than one computer at once. Only one syncs at a time, using a hidden "calsync lock" event on 1 January 2000 on your Google calendar; the others show who is syncing and take over when that computer sleeps. Don't delete that event (if you do, it's recreated). The Python script doesn't take part in this, so stop it before running the app on a second computer.

### Tests

`cd macos/Packages/CalsyncCore && swift test` runs the sync logic tests, including a port of `python/tests/test_plan.py`. CI runs them and builds the app on every pull request.

## Windows app

`windows/` has a Windows tray app in C# on .NET 10 that does the same thing as the Mac app. It uses the same markers, copy IDs and lease event, so a PC and a Mac can sync the same calendars. It's an MVP: it has been built and unit-tested in CI but not yet run on a real PC.

### Getting it

Every pull request that touches `windows/` builds the app on GitHub Actions. Open the run's **Summary** page and download **Calsync-win-x64** (or **Calsync-win-arm64** for an ARM PC or a Windows-on-ARM VM). It holds `Calsync.exe` (the tray app), `calsync-cli.exe` (the command line) and `Register-CalsyncTask.ps1`. Keep them in one folder. Each exe is self-contained; no .NET install is needed. It isn't signed yet, so Windows SmartScreen will warn on first run: choose **More info › Run anyway**.

### One-time setup

It signs in with loopback redirects, so it reuses the clients from the Python setup rather than the Mac app's:

1. **Google:** the **Desktop app** OAuth client. In Settings, choose **Import client JSON…** and pick the `client_secret_*.json` from Google Cloud Console, or paste the client ID and secret. (Google only allows loopback redirects for desktop apps, so the Mac app's iOS client won't work. The Desktop client's secret isn't confidential; Google says so for installed apps.)
2. **Microsoft:** the same client and tenant IDs. The app registration needs the redirect URI `http://localhost` under Authentication › Mobile and desktop applications, which the Python setup already added. Manage it at [entra.microsoft.com](https://entra.microsoft.com) › App registrations.

### Using it

1. Run `Calsync.exe`. It adds an icon to the notification area (you may need to drag it out of the overflow `^`) and opens Settings on first launch.
2. Fill in the IDs, then sign in to both calendars from the icon's menu. Each sign-in opens your browser. After the second one, Calsync offers to start with Windows.
3. Right-click (or left-click) the icon and choose **Preview…**. If the Mac app is running, it should say "Nothing to do".
4. In Settings, turn on **Sync automatically**.

The menu has the same items as the Mac app's, in Windows style: sign in or out of each calendar, Sync now, Preview…, Show copies…, Remove all copies…, Start with Windows, Open log, Settings… and Exit. The icon shows a warning badge when something's wrong or a calendar is signed out. It syncs every 90 seconds, once after waking, and hands the lease to another computer before sleeping.

Settings, tokens and the log live in `%LOCALAPPDATA%\Calsync`. Tokens are encrypted with DPAPI for your Windows account.

### Scheduled sync from the command line

Instead of (or as well as) keeping the tray app running, Task Scheduler can run one sync every few minutes, including on a terminal server while you're logged off.

1. Sign in to both calendars in the tray app, as above. The command line uses the same settings and sign-ins and never opens a browser.
2. In PowerShell, in the folder with the exes, run `.\Register-CalsyncTask.ps1` (add `-Minutes 10` to change the default of 15). It asks for your Windows password and registers a task named Calsync that runs `Calsync.exe -Once` as you, whether or not you're logged on. If PowerShell refuses to run the script, run `Unblock-File .\Register-CalsyncTask.ps1` first.
3. `Start-ScheduledTask Calsync` runs it now; `(Get-ScheduledTaskInfo Calsync).LastTaskResult` shows the exit code of the last run. `.\Register-CalsyncTask.ps1 -Unregister` removes it.

Your sign-ins keep working with no one at the keyboard because the task runs as your Windows account: DPAPI can decrypt the tokens, and the app renews access tokens on its own. It stops working if the task runs as another account (such as SYSTEM), if your Windows password changes (run the script again to store the new one), or if Google or Microsoft revoke the sign-in (sign in again from the tray app). If you sign in to Windows with only a PIN, or policy blocks stored passwords ("the user has not been granted the requested logon type"), use `-OnlyWhenLoggedOn`, which runs only while you're logged on and stores no password.

The tray app and the task can run at the same time: a lock file makes them take turns. A one-shot run hands the lease back when it's done, so a Mac or PC that syncs all the time takes over right away.

For your own scripts, use `calsync-cli.exe`. `Calsync.exe` is a GUI app, so shells don't wait for it or see its output; it writes only to the log and its exit code, which is what you want in Task Scheduler.

```powershell
.\calsync-cli.exe -Once            # sync once and print what changed
.\calsync-cli.exe -DryRun          # print what a sync would change
$r = .\calsync-cli.exe -Once -Json | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { Write-Warning $r.message }
```

Flags work in any style and case: `-Once`, `/once` and `--once` are the same, as are `-DryRun`, `/dryrun` and `--dry-run`. `-Help` lists them.

| Exit code | Meaning |
| --- | --- |
| 0 | Synced, or another computer (or the tray app) is syncing |
| 1 | The sync failed; the message and the log say why |
| 2 | Bad command line |
| 3 | A calendar isn't signed in, or its sign-in expired: sign in from the tray app |
| 4 | Not set up: fill in Settings in the tray app |
| 5 | Network trouble; the next run catches up |

`-Json` prints one object with `outcome` (`success`, `skipped`, `alreadyRunning`, `signInRequired`, `notConfigured`, `transientFailure` or `failure`), `exitCode`, `dryRun` and `message`; `holder` when skipped; `account` when a sign-in is needed; and on success, `googleEvents`, `outlookEvents` and `actions`, each with a `destination` and `description`.

### Building and testing

Install the .NET 10 SDK (`brew install --cask dotnet-sdk` on a Mac, `winget install Microsoft.DotNet.SDK.10` on Windows), then:

```sh
cd windows
dotnet test                                          # core tests; works on macOS and Linux
dotnet publish src/Calsync.Tray -c Release -r win-x64 -o publish   # Calsync.exe
dotnet publish src/Calsync.Cli -c Release -r win-x64 -o publish    # calsync-cli.exe
```

`Calsync.Core` targets plain `net10.0`. `Calsync.Tray` (WinForms) and `Calsync.Cli` build anywhere but only run on Windows.

## Python script

The script and its files are in `python/`. Run the commands below from that folder.

### Setup

1. **Microsoft app:** under Authentication, add a "Mobile and desktop applications" platform with redirect URI `http://localhost`. Copy the client ID and tenant ID from Overview.
2. **Google app:** under Google Auth Platform › Clients, create an OAuth client of type **Desktop app** and download its JSON.
3. Install uv if needed: `brew install uv`.
4. Set up the config:

   ```sh
   mkdir -p ~/.config/calsync ~/bin
   cp config.example.toml ~/.config/calsync/config.toml        # then fill in the IDs
   mv ~/Downloads/client_secret_*.json ~/.config/calsync/google_client_secret.json
   cp calsync.py ~/bin/ && chmod +x ~/bin/calsync.py
   ```

5. Sign in to both accounts (opens a browser twice): `~/bin/calsync.py auth`. Add `--device` for a device-code sign-in to Microsoft instead.
6. Preview what it would do: `~/bin/calsync.py run --dry-run`. Run that a few times and read the output before going live.
7. Turn off CalendarBridge.
8. Install the launchd job:

   ```sh
   sed -e "s|UV_PATH|$(which uv)|" -e "s|SCRIPT_PATH|$HOME/bin/calsync.py|" \
       -e "s|LOG_PATH|$HOME/Library/Logs/calsync.log|" \
       local.calsync.plist > ~/Library/LaunchAgents/local.calsync.plist
   launchctl bootstrap gui/$(id -u) ~/Library/LaunchAgents/local.calsync.plist
   tail -f ~/Library/Logs/calsync.log
   ```

For testing without launchd, `while ~/bin/calsync.py run; do sleep 90; done` keeps going through network failures (they exit 0), and stops on Ctrl-C or a real error.

To stop: `launchctl bootout gui/$(id -u)/local.calsync`.

To undo everything the script created: `~/bin/calsync.py ours` lists its copies, and `~/bin/calsync.py ours --delete` removes them.

### Notes

- Network failures (timeouts, connection errors, HTTP 429/5xx) are silent and the next run catches up. Add `-v` to log them as one line, or `--debug` for full tracebacks. Other errors, like an expired sign-in or a 403, always log one line.
- Tokens are stored in `~/.config/calsync/` with mode 600. If Microsoft sign-in expires (your university's policies may force this occasionally), the log says so; rerun `auth`.
- Old CalendarBridge "Copy" events look like native events to this script, so they suppress copies rather than causing new ones. Remove them when convenient.
- To catch title variations the prefix rule misses, run `--dry-run` and look for `create` lines that duplicate something already on the other calendar.

### Tests

`python3 python/tests/test_plan.py` checks the matching and reconcile logic against fake calendars. It needs no dependencies or network access.
