using System.Text.Json.Nodes;
using Calsync.Core;

namespace Calsync.Core.Tests;

public class CommandLineTests
{
    [Theory]
    [InlineData("-Once")]
    [InlineData("/once")]
    [InlineData("--once")]
    [InlineData("/ONCE")]
    [InlineData("-once")]
    public void AcceptsEveryFlagStyle(string flag) =>
        Assert.Equal(new CliOptions(CliCommand.Once), CommandLine.Parse([flag]));

    [Theory]
    [InlineData("-DryRun", "-Json")]
    [InlineData("--dry-run", "--json")]
    [InlineData("/dryrun", "/JSON")]
    [InlineData("-dry_run", "-json")]
    public void ParsesDryRunAndJson(string a, string b)
    {
        Assert.Equal(new CliOptions(CliCommand.DryRun, Json: true), CommandLine.Parse([a, b]));
        Assert.Equal(new CliOptions(CliCommand.DryRun, Json: true), CommandLine.Parse([b, a]));
    }

    [Theory]
    [InlineData("/?")]
    [InlineData("-?")]
    [InlineData("-h")]
    [InlineData("--help")]
    [InlineData("-Help")]
    public void Help(string flag) => Assert.Equal(CliCommand.Help, CommandLine.Parse([flag]).Command);

    [Theory]
    [InlineData("-Twice")]
    [InlineData("once")]
    [InlineData("-Json")]
    [InlineData("-Once", "-DryRun")]
    public void RejectsBadCommandLines(params string[] args) =>
        Assert.Throws<CliUsageException>(() => CommandLine.Parse(args));

    [Fact]
    public void RepeatedFlagIsFine() =>
        Assert.Equal(CliCommand.Once, CommandLine.Parse(["-Once", "/once"]).Command);

    private static readonly DateTimeOffset Later = DateTimeOffset.MaxValue;

    private static Dictionary<string, TokenSet> SignedIn() => new()
    {
        ["google"] = new() { RefreshToken = "rt", AccessToken = "at", ExpiresAt = Later, Account = "me@gmail" },
        ["microsoft"] = new() { RefreshToken = "rt", AccessToken = "at", ExpiresAt = Later },
    };

    private static SyncController Controller(TempDir dir, ITokenStore tokens, IHttpTransport transport,
        string googleClientId = "123-abc.apps.googleusercontent.com") =>
        new(new AppSettings
            {
                GoogleClientId = googleClientId,
                MicrosoftClientId = "00000000-0000-0000-0000-000000000001",
                MicrosoftTenantId = "t",
            },
            Path.Combine(dir.Path, "settings.json"), tokens, transport,
            new FileLog(Path.Combine(dir.Path, "calsync.log")), "Test PC", Path.Combine(dir.Path, "sync.lock"));

    /// <summary>Empty calendars and no lease event yet.</summary>
    private static FakeTransport EmptyCalendars(Func<bool>? fail = null) => new(req =>
        req.Url.AbsolutePath.EndsWith("/events/calsnclease0") && req.Method == HttpMethod.Get ? (404, "{}")
        : req.Url.AbsolutePath.EndsWith("/events") && req.Method == HttpMethod.Post ? (200, """{"id": "calsnclease0"}""")
        : fail?.Invoke() == true ? (403, "forbidden")
        : req.Url.Host == "graph.microsoft.com" ? (200, """{"value": []}""")
        : (200, """{"items": []}"""));

    private static async Task<(int Code, string Out, string Err)> Run(SyncController c, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await CommandLine.RunAsync(c, CommandLine.Parse(args), output, error);
        return (code, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task SyncsOnceAndReleasesTheLease()
    {
        using var dir = new TempDir();
        var transport = EmptyCalendars();
        var c = Controller(dir, new InMemoryTokenStore(SignedIn()), transport);
        var (code, output, error) = await Run(c, "-Once");
        Assert.Equal(ExitCodes.Ok, code);
        Assert.StartsWith("Synced: 0 changes (Google 0 events, Outlook 0 events)", output);
        Assert.Empty(error);
        // The last request looks up the lease to give it up.
        var last = transport.Requests[^1];
        Assert.Equal(HttpMethod.Get, last.Method);
        Assert.EndsWith("/events/calsnclease0", last.Url.AbsolutePath);
        // Status properties are the tray's, and stay as they were.
        Assert.Null(c.LastSuccess);
    }

    [Fact]
    public async Task JsonOutput()
    {
        using var dir = new TempDir();
        var c = Controller(dir, new InMemoryTokenStore(SignedIn()), EmptyCalendars());
        var (code, output, _) = await Run(c, "-Once", "-Json");
        Assert.Equal(ExitCodes.Ok, code);
        var json = (JsonObject)JsonNode.Parse(output)!;
        Assert.Equal("success", (string?)json["outcome"]);
        Assert.Equal(0, (int?)json["exitCode"]);
        Assert.False((bool?)json["dryRun"]);
        Assert.Equal(0, (int?)json["googleEvents"]);
        Assert.Empty(json["actions"]!.AsArray());
    }

    [Fact]
    public async Task FailureExitsNonZero()
    {
        using var dir = new TempDir();
        var c = Controller(dir, new InMemoryTokenStore(SignedIn()), EmptyCalendars(fail: () => true));
        var (code, output, error) = await Run(c, "--once");
        Assert.Equal(ExitCodes.Failed, code);
        Assert.Empty(output);
        Assert.StartsWith("Failed:", error);

        (code, output, _) = await Run(c, "--once", "--json");
        Assert.Equal(ExitCodes.Failed, code);
        Assert.Equal("failure", (string?)JsonNode.Parse(output)!["outcome"]);
    }

    [Fact]
    public async Task NotSignedIn()
    {
        using var dir = new TempDir();
        var tokens = SignedIn();
        tokens.Remove("microsoft");
        var transport = EmptyCalendars();
        var c = Controller(dir, new InMemoryTokenStore(tokens), transport);
        var (code, output, _) = await Run(c, "/once", "/json");
        Assert.Equal(ExitCodes.SignInRequired, code);
        var json = JsonNode.Parse(output)!;
        Assert.Equal("signInRequired", (string?)json["outcome"]);
        Assert.Equal("Microsoft", (string?)json["account"]);
        Assert.Empty(transport.Requests);
        Assert.Contains("command line: Microsoft sign-in needed", File.ReadAllText(c.Log.Path));
    }

    [Fact]
    public async Task NotConfigured()
    {
        using var dir = new TempDir();
        var c = Controller(dir, new InMemoryTokenStore(SignedIn()), EmptyCalendars(), googleClientId: "nope");
        var (code, _, error) = await Run(c, "-Once");
        Assert.Equal(ExitCodes.NotConfigured, code);
        Assert.StartsWith("Not set up: Google client ID", error);
    }

    [Fact]
    public async Task SkipsWhileAnotherProcessSyncs()
    {
        using var dir = new TempDir();
        var transport = EmptyCalendars();
        var c = Controller(dir, new InMemoryTokenStore(SignedIn()), transport);
        using (ProcessLock.TryAcquire(Path.Combine(dir.Path, "sync.lock")))
        {
            var (code, output, _) = await Run(c, "-Once", "-Json");
            Assert.Equal(ExitCodes.Ok, code);
            Assert.Equal("alreadyRunning", (string?)JsonNode.Parse(output)!["outcome"]);
            Assert.Empty(transport.Requests);

            // The tray's passes skip quietly too.
            await c.SyncNowAsync();
            Assert.Empty(transport.Requests);
            Assert.False(c.HasError);

            // A dry run doesn't need the lock.
            (code, output, _) = await Run(c, "-DryRun");
            Assert.Equal(ExitCodes.Ok, code);
            Assert.StartsWith("Would make 0 changes", output);
        }
        Assert.Equal(ExitCodes.Ok, (await Run(c, "-Once")).Code);
        // The run let go of the lock.
        using var after = ProcessLock.TryAcquire(Path.Combine(dir.Path, "sync.lock"));
        Assert.NotNull(after);
    }

    [Fact]
    public void ExitCodesForOutcomes()
    {
        Assert.Equal(ExitCodes.Ok, ExitCodes.For(new PassOutcome.Skipped("Mac")));
        Assert.Equal(ExitCodes.Transient, ExitCodes.For(new PassOutcome.TransientFailure("timeout")));
        Assert.Equal(ExitCodes.Failed, ExitCodes.For(new PassOutcome.Failure("bad")));
    }
}
