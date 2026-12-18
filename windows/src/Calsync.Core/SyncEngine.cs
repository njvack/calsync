namespace Calsync.Core;

/// <summary>How a pass ended.</summary>
public abstract record PassOutcome
{
    private PassOutcome() { }

    public sealed record Success : PassOutcome;

    /// <summary>Network trouble; the next pass catches up. Not shown as an error.</summary>
    public sealed record TransientFailure(string Message) : PassOutcome;

    public sealed record SignInRequired(string Account) : PassOutcome;
    public sealed record Failure(string Message) : PassOutcome;

    /// <summary>Another computer holds the lease and is syncing instead.</summary>
    public sealed record Skipped(string Holder) : PassOutcome;

    /// <summary>A pass was already running here, so this one didn't run.</summary>
    public sealed record AlreadyRunning : PassOutcome;

    /// <summary>Settings are missing or invalid, so no pass ran.</summary>
    public sealed record NotConfigured(string Message) : PassOutcome;

    public bool IsError => this is SignInRequired or Failure or NotConfigured;
}

public sealed record PlannedAction(Side Destination, SyncAction Action)
{
    public string Line => Planner.Describe(Action, Destination);
}

public sealed record PassResult
{
    public int GoogleCount { get; init; }
    public int OutlookCount { get; init; }
    public IReadOnlyList<PlannedAction> Actions { get; init; } = [];
    public PassOutcome Outcome { get; init; } = new PassOutcome.Success();
}

public sealed record OurCopy(Event Event)
{
    public string Line => $"{Planner.Describe(Event)} <- {Event.Mark}";
}

/// <summary>
/// Lets one pass run at a time. Share one gate between every engine that
/// writes to the same calendars.
/// </summary>
public sealed class PassGate
{
    private int _running;

    /// <summary>True if the caller may start a pass; it must call <see cref="Leave"/> after.</summary>
    internal bool TryEnter() => Interlocked.CompareExchange(ref _running, 1, 0) == 0;

    internal void Leave() => Volatile.Write(ref _running, 0);
}

/// <summary>
/// Runs sync passes between a Google and an Outlook calendar, the way
/// calsync.py's <c>cmd_run</c> and <c>cmd_ours</c> do.
/// </summary>
/// <remarks>
/// With a <c>lease</c>, a pass that changes anything first makes sure no
/// other computer is syncing the same calendars. Engines that share a
/// <c>gate</c> never run two passes at once.
/// </remarks>
public sealed class SyncEngine(
    ICalendarProvider google, ICalendarProvider outlook, SyncSettings settings, Action<string> log,
    ISyncLease? lease = null, PassGate? gate = null, bool verbose = false, Func<DateTimeOffset>? now = null)
{
    private readonly PassGate _gate = gate ?? new PassGate();
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);

    /// <summary>
    /// One pass. Fetches both calendars before changing anything; any fetch
    /// error ends the pass with no writes. A dry run returns the planned
    /// actions without applying or logging them. A pass that would change
    /// anything returns <see cref="PassOutcome.AlreadyRunning"/> right away if
    /// another is running; a dry run doesn't wait for or block other passes.
    /// </summary>
    public async Task<PassResult> RunPassAsync(bool dryRun = false, CancellationToken ct = default)
    {
        if (dryRun) return await PassAsync(dryRun: true, ct).ConfigureAwait(false);
        if (!_gate.TryEnter()) return new PassResult { Outcome = new PassOutcome.AlreadyRunning() };
        try
        {
            return await PassAsync(dryRun: false, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Leave();
        }
    }

    private async Task<PassResult> PassAsync(bool dryRun, CancellationToken ct)
    {
        var result = new PassResult();
        try
        {
            var now = _now();
            if (!dryRun && lease is not null
                && await lease.AcquireAsync(now, ct).ConfigureAwait(false) is LeaseStatus.HeldByOther other)
                return result with { Outcome = new PassOutcome.Skipped(other.Name) };

            var (t0, t1) = Timestamps.SyncWindow(settings, now);
            var ge = await google.ListAsync(t0, t1, ct).ConfigureAwait(false);
            var oe = await outlook.ListAsync(t0, t1, ct).ConfigureAwait(false);
            var toOutlook = Planner.Plan(Side.Google, ge, oe, settings, now);
            var toGoogle = Planner.Plan(Side.Outlook, oe, ge, settings, now);
            result = result with
            {
                GoogleCount = ge.Count,
                OutlookCount = oe.Count,
                Actions = [
                    .. toOutlook.Select(a => new PlannedAction(Side.Outlook, a)),
                    .. toGoogle.Select(a => new PlannedAction(Side.Google, a)),
                ],
            };
            if (!dryRun)
            {
                foreach (var a in result.Actions)
                {
                    log(a.Line);
                    await ApplyAsync(a, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || Errors.IsTransient(e))
        {
            result = result with { Outcome = Classify(e) };
            Report(result.Outcome);
        }
        return result;
    }

    private ICalendarProvider Provider(Side side) => side == Side.Google ? google : outlook;

    private Task ApplyAsync(PlannedAction a, CancellationToken ct)
    {
        var dst = Provider(a.Destination);
        return a.Action switch
        {
            SyncAction.Create c => dst.CreateAsync(c.Source, settings, ct),
            SyncAction.Update u => dst.UpdateAsync(u.Copy, u.Source, settings, ct),
            SyncAction.Delete d => dst.DeleteAsync(d.Copy, ct),
            _ => throw new InvalidOperationException(),
        };
    }

    /// <summary>Every copy this app (or calsync.py) made, on both calendars.</summary>
    public async Task<List<OurCopy>> ListCopiesAsync(CancellationToken ct = default)
    {
        var (t0, t1) = Timestamps.SyncWindow(settings, _now());
        var copies = new List<OurCopy>();
        foreach (var p in new[] { google, outlook })
            foreach (var e in await p.ListAsync(t0, t1, ct).ConfigureAwait(false))
                if (!string.IsNullOrEmpty(e.Mark)) copies.Add(new OurCopy(e));
        return copies;
    }

    /// <summary>Gives up the lease so another computer can take over right away.</summary>
    public async Task ReleaseLeaseAsync(CancellationToken ct = default)
    {
        if (lease is null) return;
        try { await lease.ReleaseAsync(ct).ConfigureAwait(false); }
        catch (Exception) { /* Best effort, like the Mac app. */ }
    }

    /// <summary>Deletes the given copies. Returns how many were deleted before any error.</summary>
    public async Task<int> DeleteCopiesAsync(IEnumerable<OurCopy> copies, CancellationToken ct = default)
    {
        var n = 0;
        foreach (var c in copies)
        {
            log($"deleting: {c.Line}");
            await Provider(c.Event.Side).DeleteAsync(c.Event, ct).ConfigureAwait(false);
            n++;
        }
        return n;
    }

    public static PassOutcome Classify(Exception error) => error switch
    {
        SignInRequiredException e => new PassOutcome.SignInRequired(e.Account),
        _ when Errors.IsTransient(error) => new PassOutcome.TransientFailure(Errors.Summary(error)),
        _ => new PassOutcome.Failure(Errors.Summary(error)),
    };

    private void Report(PassOutcome outcome)
    {
        switch (outcome)
        {
            case PassOutcome.TransientFailure t:
                if (verbose) log($"skipped: {t.Message}");
                break;
            case PassOutcome.SignInRequired s:
                log($"error: {s.Account} sign-in expired or missing; sign in again in Settings.");
                break;
            case PassOutcome.Failure f:
                log($"error: {f.Message}");
                break;
        }
    }
}
