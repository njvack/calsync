using System.Text.Json;
using System.Text.Json.Nodes;

namespace Calsync.Core;

public enum CliCommand { Once, DryRun, Help }

public sealed record CliOptions(CliCommand Command, bool Json = false);

public sealed class CliUsageException(string message) : Exception(message);

/// <summary>Exit codes for <c>-Once</c> and <c>-DryRun</c>, for Task Scheduler and <c>$LASTEXITCODE</c>.</summary>
public static class ExitCodes
{
    /// <summary>The pass ran, or another computer or process is syncing.</summary>
    public const int Ok = 0;
    public const int Failed = 1;
    public const int Usage = 2;
    /// <summary>An account was never signed in, or its sign-in expired: run the tray app and sign in.</summary>
    public const int SignInRequired = 3;
    public const int NotConfigured = 4;
    /// <summary>Network trouble; the next run should catch up.</summary>
    public const int Transient = 5;

    public static int For(PassOutcome outcome) => outcome switch
    {
        PassOutcome.Success or PassOutcome.Skipped or PassOutcome.AlreadyRunning => Ok,
        PassOutcome.SignInRequired => SignInRequired,
        PassOutcome.NotConfigured => NotConfigured,
        PassOutcome.TransientFailure => Transient,
        _ => Failed,
    };
}

/// <summary>
/// The command line shared by Calsync.exe and calsync-cli.exe. Every flag
/// works in Windows (<c>/once</c>), PowerShell (<c>-Once</c>) and GNU
/// (<c>--once</c>) style, in any case.
/// </summary>
public static class CommandLine
{
    public const string Usage = """
        Usage: calsync-cli -Once [-Json]
               calsync-cli -DryRun [-Json]

          -Once     Sync once and exit.
          -DryRun   Show what a sync would change, without changing anything.
          -Json     Print the result as one JSON object.
          -Help     Show this help.

        Flags also work as /once or --once, in any case. With no flags,
        Calsync.exe starts the tray app.

        Exit codes: 0 synced, or another computer is syncing; 1 failed;
        2 bad command line; 3 sign-in needed (run Calsync.exe and sign in);
        4 not set up (open Settings in Calsync.exe); 5 network trouble.
        """;

    /// <summary>Parses the flags. Throws <see cref="CliUsageException"/> on a bad command line.</summary>
    public static CliOptions Parse(IReadOnlyList<string> args)
    {
        CliCommand? command = null;
        var json = false;
        foreach (var arg in args)
        {
            switch (Normalize(arg))
            {
                case "once":
                    command = Pick(command, CliCommand.Once);
                    break;
                case "dryrun":
                    command = Pick(command, CliCommand.DryRun);
                    break;
                case "json":
                    json = true;
                    break;
                case "help" or "h" or "?":
                    return new CliOptions(CliCommand.Help, json);
                default:
                    throw new CliUsageException($"Unknown option: {arg}");
            }
        }
        return command is { } c ? new CliOptions(c, json) : throw new CliUsageException("Choose -Once or -DryRun.");
    }

    private static CliCommand Pick(CliCommand? current, CliCommand next) =>
        current is null || current == next ? next : throw new CliUsageException("Use -Once or -DryRun, not both.");

    /// <summary><c>--dry-run</c>, <c>-DryRun</c> and <c>/dryrun</c> all become <c>dryrun</c>. Null if it isn't a flag.</summary>
    internal static string? Normalize(string arg)
    {
        var name = arg.StartsWith("--", StringComparison.Ordinal) ? arg[2..]
            : arg.StartsWith('-') || arg.StartsWith('/') ? arg[1..]
            : null;
        return name?.Replace("-", "").Replace("_", "").ToLowerInvariant();
    }

    /// <summary>
    /// Runs the command, writes the result to <paramref name="output"/> (and
    /// errors to <paramref name="error"/> unless it's JSON), and returns the
    /// exit code.
    /// </summary>
    public static async Task<int> RunAsync(SyncController controller, CliOptions options, TextWriter output,
        TextWriter error)
    {
        if (options.Command == CliCommand.Help)
        {
            await output.WriteLineAsync(Usage);
            return ExitCodes.Ok;
        }
        var dryRun = options.Command == CliCommand.DryRun;
        var result = await controller.RunPassAsync(dryRun, releaseLease: true);
        if (result.Outcome is PassOutcome.NotConfigured or PassOutcome.SignInRequired)
            controller.Log.Write($"command line: {Describe(result.Outcome)}");

        var code = ExitCodes.For(result.Outcome);
        if (options.Json)
        {
            await output.WriteLineAsync(ToJson(result, dryRun, code).ToJsonString(JsonOptions));
        }
        else
        {
            var writer = result.Outcome.IsError || result.Outcome is PassOutcome.TransientFailure ? error : output;
            await writer.WriteLineAsync(Describe(result.Outcome, result, dryRun));
            if (result.Outcome is PassOutcome.Success)
                foreach (var a in result.Actions) await output.WriteLineAsync($"  {a.Line}");
        }
        return code;
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    internal static string Describe(PassOutcome outcome, PassResult? result = null, bool dryRun = false) =>
        outcome switch
        {
            PassOutcome.Success when result is { } r => (dryRun ? "Would make " : "Synced: ")
                + Changes(r.Actions.Count) + $" (Google {r.GoogleCount} events, Outlook {r.OutlookCount} events)",
            PassOutcome.Success => "Synced",
            PassOutcome.Skipped s => $"Skipped: {s.Holder} is syncing these calendars",
            PassOutcome.AlreadyRunning => "Skipped: a sync is already running on this computer",
            PassOutcome.SignInRequired s => $"{s.Account} sign-in needed: run Calsync.exe and sign in from its menu",
            PassOutcome.NotConfigured n => $"Not set up: {n.Message}",
            PassOutcome.TransientFailure t => $"Network trouble: {t.Message}",
            PassOutcome.Failure f => $"Failed: {f.Message}",
            _ => outcome.ToString(),
        };

    private static string Changes(int n) => n == 1 ? "1 change" : $"{n} changes";

    internal static JsonObject ToJson(PassResult result, bool dryRun, int exitCode)
    {
        var obj = new JsonObject
        {
            ["outcome"] = result.Outcome switch
            {
                PassOutcome.Success => "success",
                PassOutcome.Skipped => "skipped",
                PassOutcome.AlreadyRunning => "alreadyRunning",
                PassOutcome.SignInRequired => "signInRequired",
                PassOutcome.NotConfigured => "notConfigured",
                PassOutcome.TransientFailure => "transientFailure",
                _ => "failure",
            },
            ["exitCode"] = exitCode,
            ["dryRun"] = dryRun,
            ["message"] = result.Outcome is PassOutcome.Success ? null : Describe(result.Outcome),
        };
        if (result.Outcome is PassOutcome.Skipped s) obj["holder"] = s.Holder;
        if (result.Outcome is PassOutcome.SignInRequired r) obj["account"] = r.Account;
        if (result.Outcome is PassOutcome.Success)
        {
            obj["googleEvents"] = result.GoogleCount;
            obj["outlookEvents"] = result.OutlookCount;
            obj["actions"] = new JsonArray([
                .. result.Actions.Select(a => (JsonNode)new JsonObject
                {
                    ["destination"] = a.Destination.ToString(),
                    ["description"] = a.Line,
                }),
            ]);
        }
        return obj;
    }
}
