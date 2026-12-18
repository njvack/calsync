namespace Calsync.Core;

public enum Account { Google, Microsoft }

public static class AccountNames
{
    /// <summary>The name the tray menu uses.</summary>
    public static string ServiceName(this Account a) => a == Account.Google ? "Google Calendar" : "Office 365";
}

/// <summary>
/// App state and the sync actions behind the tray menu, with no UI. Mirrors
/// the Mac app's AppModel; the scheduling (timer, wake and sleep) lives in
/// the app because it's platform-specific.
/// </summary>
/// <remarks>
/// Methods don't use ConfigureAwait(false), so <see cref="Changed"/> is raised
/// on the caller's context (the UI thread in the app). With a
/// <c>lockPath</c>, passes also skip while another process holds that lock
/// file (see <see cref="ProcessLock"/>).
/// </remarks>
public sealed class SyncController(
    AppSettings settings, string settingsPath, ITokenStore tokens, IHttpTransport transport, FileLog log,
    string machineName, string? lockPath = null)
{
    /// <summary>Shared by every engine, so only one pass runs at a time.</summary>
    private readonly PassGate _gate = new();

    public AppSettings Settings { get; } = settings;
    public FileLog Log { get; } = log;

    public bool IsSyncing { get; private set; }
    public DateTimeOffset? LastSuccess { get; private set; }

    /// <summary>The last non-transient error, cleared by the next successful pass.</summary>
    public string? LastError { get; private set; }

    /// <summary>Set when another computer held the lease on the last pass.</summary>
    public string? OtherSyncer { get; private set; }

    /// <summary>Raised when any status property changes.</summary>
    public event Action? Changed;

    public static string StoreKey(Account a) => a == Account.Google ? "google" : "microsoft";

    /// <summary>The signed-in email (or "signed in"), or null.</summary>
    public string? AccountLabel(Account a) =>
        tokens.Load(StoreKey(a)) is { } t ? t.Account ?? "signed in" : null;

    public bool IsSignedIn => AccountLabel(Account.Google) is not null && AccountLabel(Account.Microsoft) is not null;

    public bool HasError => LastError is not null;

    /// <summary>Badge the tray icon: an error, or an account to sign in to.</summary>
    public bool NeedsAttention => HasError || !IsSignedIn;

    /// <summary>Whether the account's IDs are filled in, so signing in can start.</summary>
    public bool CanSignIn(Account a)
    {
        try { _ = Auth(a); return true; }
        catch (SyncException) { return false; }
    }

    /// <summary>Raised after a sign-in succeeds.</summary>
    public event Action<Account>? SignedIn;

    public string StatusLine =>
        IsSyncing ? "Syncing…"
        : LastError is { } e ? e
        : OtherSyncer is { } o ? $"{o} is syncing"
        : !IsSignedIn ? "Sign in to both calendars to sync"
        : LastSuccess is { } t ? $"Synced at {t.ToLocalTime():t}"
        : Settings.SyncAutomatically ? "Waiting for first sync"
        : "Automatic sync is off";

    public void SaveSettings() => Settings.Save(settingsPath);

    private AccountAuth Auth(Account a) =>
        new(a == Account.Google ? Settings.GoogleConfig() : Settings.MicrosoftConfig(), StoreKey(a), tokens, transport);

    private SyncEngine MakeEngine()
    {
        if (Settings.SyncSettingsProblem is { } problem) throw new NotConfiguredException(problem);
        var sync = Settings.SyncSettings;
        var google = new GoogleCalendar(Auth(Account.Google), transport, sync.GoogleCalendarId);
        var outlook = new GraphCalendar(Auth(Account.Microsoft), transport);
        var lease = new GoogleCalendarLease(Auth(Account.Google), transport, sync.GoogleCalendarId,
            new LeaseOwner(Settings.MachineId, machineName));
        return new SyncEngine(google, outlook, sync, Log.Write, lease, _gate, Settings.LogNetworkFailures);
    }

    /// <summary>A scheduled pass: runs only if automatic sync is on.</summary>
    public Task ScheduledPassAsync() => Settings.SyncAutomatically ? SyncNowAsync() : Task.CompletedTask;

    /// <summary>One pass. Skipped if one is already running or an account isn't signed in.</summary>
    public async Task SyncNowAsync()
    {
        if (IsSyncing || !IsSignedIn) return;
        IsSyncing = true;
        Changed?.Invoke();
        try
        {
            switch ((await RunPassAsync()).Outcome)
            {
                case PassOutcome.Success:
                    LastSuccess = DateTimeOffset.Now;
                    LastError = null;
                    OtherSyncer = null;
                    break;
                case PassOutcome.Skipped s:
                    OtherSyncer = s.Holder;
                    LastError = null;
                    break;
                case PassOutcome.SignInRequired s:
                    LastError = $"{s.Account} sign-in expired";
                    break;
                case PassOutcome.NotConfigured n:
                    Record(n.Message);
                    break;
                case PassOutcome.Failure f:
                    LastError = f.Message;
                    break;
                // Transient and AlreadyRunning: quiet; the next pass catches up.
            }
        }
        finally
        {
            IsSyncing = false;
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// One pass that leaves the status properties alone, for the command line.
    /// A dry run changes nothing and ignores the lock. With
    /// <paramref name="releaseLease"/>, a pass gives up the lease when done,
    /// so a computer that syncs all the time can take over right away.
    /// </summary>
    public async Task<PassResult> RunPassAsync(bool dryRun = false, bool releaseLease = false)
    {
        foreach (var a in Enum.GetValues<Account>())
            if (AccountLabel(a) is null) return Ended(new PassOutcome.SignInRequired(a.ToString()));
        SyncEngine engine;
        try
        {
            engine = MakeEngine();
        }
        catch (SyncException e)
        {
            return Ended(new PassOutcome.NotConfigured(e.Message));
        }
        if (dryRun) return await engine.RunPassAsync(dryRun: true);

        using var held = lockPath is null ? NoLock.Instance : ProcessLock.TryAcquire(lockPath);
        if (held is null) return Ended(new PassOutcome.AlreadyRunning());
        var result = await engine.RunPassAsync();
        if (releaseLease) await engine.ReleaseLeaseAsync();
        return result;
    }

    private static PassResult Ended(PassOutcome outcome) => new() { Outcome = outcome };

    private sealed class NoLock : IDisposable
    {
        public static readonly NoLock Instance = new();
        public void Dispose() { }
    }

    private void Record(string message)
    {
        if (LastError != message) Log.Write($"error: {message}");
        LastError = message;
    }

    /// <summary>Gives up the lease so another computer can take over, for example before sleep.</summary>
    public async Task ReleaseLeaseAsync()
    {
        try { await MakeEngine().ReleaseLeaseAsync(); }
        catch (SyncException) { /* Not configured: nothing to release. */ }
    }

    /// <summary>A dry run: the actions a pass would take right now. Throws on failure.</summary>
    public async Task<PassResult> PreviewAsync()
    {
        var result = await MakeEngine().RunPassAsync(dryRun: true);
        return result.Outcome switch
        {
            PassOutcome.TransientFailure t => throw new BadResponseException(t.Message),
            PassOutcome.Failure f => throw new BadResponseException(f.Message),
            PassOutcome.SignInRequired s => throw new SignInRequiredException(s.Account),
            _ => result,
        };
    }

    public Task<List<OurCopy>> ListCopiesAsync() => MakeEngine().ListCopiesAsync();

    public Task<int> DeleteCopiesAsync(IEnumerable<OurCopy> copies) => MakeEngine().DeleteCopiesAsync(copies);

    public async Task SignInAsync(Account account, IWebAuthenticator browser, CancellationToken ct = default)
    {
        await Auth(account).SignInAsync(browser, ct);
        var name = account.ToString();
        Log.Write($"{name}: signed in");
        if (LastError?.StartsWith(name, StringComparison.Ordinal) == true) LastError = null;
        Changed?.Invoke();
        SignedIn?.Invoke(account);
    }

    public void SignOut(Account account)
    {
        tokens.Delete(StoreKey(account));
        Changed?.Invoke();
    }
}
