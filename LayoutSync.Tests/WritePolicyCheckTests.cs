using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using LayoutSync.Configuration;
using LayoutSync.Models;
using LayoutSync.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LayoutSync.Tests;

/// <summary>
/// The write-policy check: before a sync stores a <c>write-policies/*.json</c> file it asks the API
/// whether it would accept the file, and never claims a check that did not happen. Real files, the
/// real <see cref="DocumentSyncService"/> and the real <see cref="WritePolicyChecker"/>; only the
/// HTTP handler and the database primitives are replaced.
/// </summary>
public sealed class WritePolicyCheckTests : IDisposable
{
    private const string Layout = "tenant-a";
    private const string Valid = """{"valid":true}""";

    private const string Refused = """
        {"title":"Validation Failed","status":422,"errors":{"rules[0].viaWorkflows":["viaWorkflows cannot be combined with valueFrom."],"entityType":["EntityType is required."]}}
        """;

    private readonly string _root;
    private readonly string _layoutsPath;
    private readonly InMemoryRavenDbService _store = new();
    private readonly RecordingLogger _log = new();
    private readonly FakeApi _api = new();
    private readonly List<TimeSpan> _waits = [];

    public WritePolicyCheckTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "layoutsync-tests-" + Guid.NewGuid().ToString("N"));
        _layoutsPath = Path.Combine(_root, "layouts");
        Directory.CreateDirectory(Path.Combine(_layoutsPath, Layout));
    }

    public void Dispose()
    {
        _store.Dispose();
        _api.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    // ── Harness ────────────────────────────────────────────────────────────────

    private DocumentSyncService CreateSync(string? apiUrl = "http://localhost:7071") => new(
        _log,
        new LocalFileService(NullLogger<LocalFileService>.Instance),
        _store,
        new RelativeDateResolver(NullLogger<RelativeDateResolver>.Instance),
        [],
        new SyncOptions(),
        new CommandLineArgs { PreserveIds = true },
        new WritePolicyChecker(
            new HttpClient(_api),
            WritePolicyCheckTarget.Resolve(apiUrl, new RavenDbOptions { Url = "https://db.example.test" }),
            (wait, _) =>
            {
                _waits.Add(wait);
                return Task.CompletedTask;
            }));

    private string Write(string folder, string identifier)
    {
        string directory = Path.Combine(_layoutsPath, Layout, folder);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, identifier + ".json");
        File.WriteAllText(path, new JsonObject
        {
            ["identifier"] = identifier,
            ["type"] = "any",
            ["entityType"] = "trail-report",
        }.ToJsonString());
        return path;
    }

    private string WritePolicy(string identifier) => Write("write-policies", identifier);

    private IEnumerable<string> StoredPolicies() =>
        _store.DocumentsIn("WritePolicies").Values.Select(doc => doc["identifier"]!.GetValue<string>()).Order();

    // ── What is asked ──────────────────────────────────────────────────────────

    [Fact]
    public async Task OnlyWritePolicyFilesAreSent_AsTheyWouldBeStored()
    {
        _api.Answer = _ => FakeApi.Json(HttpStatusCode.OK, Valid);
        WritePolicy("owner-edits");
        Write("sections", "hero");

        await CreateSync("https://api.example.test/").SyncAllAsync(_layoutsPath);

        (HttpMethod method, Uri uri, string body) = Assert.Single(_api.Requests);
        Assert.Equal(HttpMethod.Post, method);
        Assert.Equal("https://api.example.test/api/write-policy-check", uri.ToString());
        JsonNode sent = JsonNode.Parse(body)!;
        Assert.Equal("owner-edits", sent["identifier"]!.GetValue<string>());
        // The file names no layout. The sync stores it with its folder's, so that is what is checked.
        Assert.Equal(Layout, sent["layoutId"]!.GetValue<string>());
        JsonObject stored = Assert.Single(_store.DocumentsIn("WritePolicies")).Value;
        Assert.True(JsonNode.DeepEquals(stored, sent), $"Sent {sent.ToJsonString()}, stored {stored.ToJsonString()}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptedFile_IsSynced_AndCountedAsChecked(bool dryRun)
    {
        _api.Answer = _ => FakeApi.Json(HttpStatusCode.OK, Valid);
        WritePolicy("owner-edits");

        DocumentSyncService sync = CreateSync();
        SyncBatchResult batch = await sync.SyncAllAsync(_layoutsPath, dryRun: dryRun);

        Assert.Equal(0, batch.FailedCount);
        Assert.Equal(0, sync.UncheckedWritePolicyCount);
        Assert.Equal(dryRun ? 0 : 1, _store.DocumentsIn("WritePolicies").Count);
        Assert.Contains(_log.At(LogLevel.Information), line => line.StartsWith("Write policies: 1 checked by http://localhost:7071"));
        Assert.DoesNotContain(_log.At(LogLevel.Warning), line => line.Contains("NOT checked"));
    }

    // ── Refused ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedFile_IsNotWritten_IsNamedWithTheApiMessages_AndFailsTheRun(bool dryRun)
    {
        _api.Answer = body => body.Contains("broken")
            ? FakeApi.Json(HttpStatusCode.UnprocessableEntity, Refused)
            : FakeApi.Json(HttpStatusCode.OK, Valid);
        WritePolicy("broken");
        WritePolicy("sound");

        SyncBatchResult batch = await CreateSync().SyncAllAsync(_layoutsPath, dryRun: dryRun);

        SyncResult failed = Assert.Single(batch.Results, r => !r.Success);
        Assert.Equal("tenant-a/write-policies/broken.json", failed.Document.RelativePath);
        Assert.Equal(SyncFailureGate.ExitCode, SyncFailureGate.ExitCodeFor(batch.FailedCount, strictExitCode: 0));
        Assert.Equal(dryRun ? [] : ["sound"], StoredPolicies());

        string error = Assert.Single(_log.At(LogLevel.Error));
        Assert.Contains("tenant-a/write-policies/broken.json", error);
        Assert.Contains("rules[0].viaWorkflows: viaWorkflows cannot be combined with valueFrom.", error);
        Assert.Contains("entityType: EntityType is required.", error);
    }

    [Fact]
    public async Task RefusedFile_IsReported_EvenWhenItsDocumentIsAlreadyStoredUnchanged()
    {
        _api.Answer = _ => FakeApi.Json(HttpStatusCode.UnprocessableEntity, Refused);
        WritePolicy("broken");
        JsonObject stored = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(_layoutsPath, Layout, "write-policies", "broken.json")))!.AsObject();
        stored["layoutId"] = Layout;
        _store.Seed("WritePolicies", "Vq3xT8mKp2LrN9wZ5yHcB12", stored);

        SyncBatchResult batch = await CreateSync().SyncAllAsync(_layoutsPath, cleanOrphans: true);

        Assert.Equal(1, batch.FailedCount);
        // It still has a local file, so --clean must not take the stored document for an orphan.
        Assert.Single(_store.DocumentsIn("WritePolicies"));
        Assert.Equal(0, batch.OrphanDeletedCount);
    }

    /// <summary>
    /// A refused file is never written, so its stored document can differ from it in ways a write
    /// would have settled: the identifier's case, or an identifier changed under the same pinned id.
    /// </summary>
    [Theory]
    [InlineData("Owner-Edits")]
    [InlineData("name-before-the-change")]
    public async Task Clean_DeletesNoStoredPolicy_WhileAFileIsRefused(string storedIdentifier)
    {
        const string id = "Vq3xT8mKp2LrN9wZ5yHcB12";
        _api.Answer = _ => FakeApi.Json(HttpStatusCode.UnprocessableEntity, Refused);
        string path = WritePolicy("owner-edits");
        JsonObject file = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        file["@metadata"] = new JsonObject { ["@id"] = id };
        await File.WriteAllTextAsync(path, file.ToJsonString());
        _store.Seed("WritePolicies", id, new JsonObject { ["identifier"] = storedIdentifier, ["layoutId"] = Layout });

        SyncBatchResult batch = await CreateSync().SyncAllAsync(_layoutsPath, cleanOrphans: true);

        Assert.Equal([storedIdentifier], StoredPolicies());
        Assert.Equal(0, batch.OrphanDeletedCount);
        Assert.Contains(_log.At(LogLevel.Warning), line => line.Contains("no stored write policy is deleted"));
    }

    [Fact]
    public async Task Clean_StillDeletesAnOrphanedPolicy_WhenNoFileIsRefused()
    {
        _api.Answer = _ => FakeApi.Json(HttpStatusCode.OK, Valid);
        WritePolicy("owner-edits");
        _store.Seed("WritePolicies", "Vq3xT8mKp2LrN9wZ5yHcB12", new JsonObject { ["identifier"] = "gone", ["layoutId"] = Layout });

        await CreateSync().SyncAllAsync(_layoutsPath, cleanOrphans: true);

        Assert.Equal(["owner-edits"], StoredPolicies());
    }

    /// <summary>The API's answer to text it cannot read as a policy: a 400 with no field map.</summary>
    [Theory]
    [InlineData("""{"title":"Malformed JSON","status":400,"detail":"The body is malformed."}""", "Malformed JSON: The body is malformed.")]
    [InlineData("""{"status":400,"detail":"The body is malformed."}""", "The body is malformed.")]
    [InlineData("""{"title":"Malformed JSON","status":400}""", "Malformed JSON")]
    public async Task FileTheApiCannotRead_IsRefused_WithTheApiMessage(string answer, string expected)
    {
        _api.Answer = _ => FakeApi.Json(HttpStatusCode.BadRequest, answer);
        WritePolicy("broken");

        SyncBatchResult batch = await CreateSync().SyncAllAsync(_layoutsPath);

        Assert.Equal(1, batch.FailedCount);
        Assert.Empty(StoredPolicies());
        Assert.EndsWith($": {expected}", Assert.Single(_log.At(LogLevel.Error)));
    }

    /// <summary>Whatever else is odd about it, a 422 with an errors object is the API's refusal.</summary>
    [Theory]
    [InlineData("\uFEFF{\"errors\":{\"entityType\":[\"Unknown.\"]}}", "entityType: Unknown.")]
    [InlineData("""{"errors":{}}""", "no reason given")]
    public async Task OddlyWrittenRefusal_IsStillARefusal(string answer, string expected)
    {
        _api.Answer = _ => FakeApi.Json(HttpStatusCode.UnprocessableEntity, answer);
        WritePolicy("broken");

        SyncBatchResult batch = await CreateSync().SyncAllAsync(_layoutsPath);

        Assert.Equal(1, batch.FailedCount);
        Assert.Empty(StoredPolicies());
        Assert.EndsWith(expected, Assert.Single(_log.At(LogLevel.Error)));
    }

    [Fact]
    public async Task RefusalText_CannotStartALineOfItsOwn_InTheLog()
    {
        // The validator quotes key names from the file, and CI runners act on some log lines.
        _api.Answer = _ => FakeApi.Json(
            HttpStatusCode.UnprocessableEntity, """{"errors":{"rules[0].a\n::error::x":["bad\r\nkey"]}}""");
        WritePolicy("broken");

        await CreateSync().SyncAllAsync(_layoutsPath);

        Assert.DoesNotContain('\n', Assert.Single(_log.At(LogLevel.Error)));
    }

    [Fact]
    public async Task WatchMode_AlsoWithholdsARefusedFile()
    {
        _api.Answer = _ => FakeApi.Json(HttpStatusCode.UnprocessableEntity, Refused);

        SyncResult result = await CreateSync().SyncFileAsync(WritePolicy("broken"), _layoutsPath);

        Assert.False(result.Success);
        Assert.Empty(StoredPolicies());
    }

    // ── Not checked: never reported as checked ─────────────────────────────────

    public static TheoryData<string, HttpStatusCode, string, string> AnswersThatAreNotACheck => new()
    {
        // An API that does not have the call yet.
        { "older API", HttpStatusCode.NotFound, "", "does not have the check" },
        { "sign-in wall", HttpStatusCode.Unauthorized, "", "401" },
        // Anything can answer 200 at an address, a web page included.
        { "web page", HttpStatusCode.OK, "<html></html>", "not a write-policy check answer" },
        { "other JSON", HttpStatusCode.OK, """{"status":"healthy"}""", "not a write-policy check answer" },
        { "valid and refused at once", HttpStatusCode.OK, """{"valid":true,"errors":{"a":["b"]}}""", "not a write-policy check answer" },
        { "a key given twice", HttpStatusCode.OK, """{"valid":false,"valid":true}""", "not a write-policy check answer" },
        { "redirect", HttpStatusCode.Redirect, "", "302" },
        { "bare 400", HttpStatusCode.BadRequest, "Bad Request", "400" },
        { "a gateway's 400", HttpStatusCode.BadRequest, """{"error":"invalid_request","detail":"Missing key"}""", "400" },
        { "text that cannot be decoded", HttpStatusCode.NotFound, """{"detail":"\uD800"}""", "does not have the check" },
        { "bare 422", HttpStatusCode.UnprocessableEntity, "{}", "422" },
        { "too large", HttpStatusCode.RequestEntityTooLarge, "", "413" },
        { "server error", HttpStatusCode.InternalServerError, "", "500" },
    };

    [Theory]
    [MemberData(nameof(AnswersThatAreNotACheck))]
    public async Task AnswerThatIsNotACheck_LeavesTheFileSynced_AndSaysItWasNotChecked(
        string name, HttpStatusCode status, string body, string expectedReason)
    {
        Assert.NotEmpty(name);
        _api.Answer = _ => FakeApi.Json(status, body);
        WritePolicy("owner-edits");

        await AssertSyncedUncheckedAsync(CreateSync(), expectedReason);
    }

    [Fact]
    public async Task AnswerInAnUnknownCharset_IsNotACheck_AndDoesNotStopTheRun()
    {
        _api.Answer = _ =>
        {
            HttpResponseMessage response = FakeApi.Json(HttpStatusCode.NotFound, "gone");
            response.Content.Headers.ContentType!.CharSet = "no-such-charset";
            return response;
        };
        WritePolicy("owner-edits");

        await AssertSyncedUncheckedAsync(CreateSync(), "does not have the check");
    }

    /// <summary>--update-only and a dry run write nothing, so the warning must not say the file was synced.</summary>
    [Fact]
    public async Task NotCheckedWarning_DoesNotClaimTheFileWasSynced()
    {
        WritePolicy("owner-edits");

        await CreateSync(apiUrl: null).SyncAllAsync(_layoutsPath, dryRun: true);

        Assert.DoesNotContain("synced", Assert.Single(_log.At(LogLevel.Warning)));
    }

    [Theory]
    [InlineData(HttpRequestError.ConnectionError)]
    [InlineData(HttpRequestError.NameResolutionError)]
    [InlineData(HttpRequestError.SecureConnectionError)]
    public async Task UnreachableApi_LeavesTheFilesSynced_AndIsAskedOnlyOnce(HttpRequestError error)
    {
        _api.Answer = _ => throw new HttpRequestException(error, "No connection");
        WritePolicy("one");
        WritePolicy("two");
        WritePolicy("three");

        DocumentSyncService sync = CreateSync();
        await sync.SyncAllAsync(_layoutsPath);

        Assert.Equal(["one", "three", "two"], StoredPolicies());
        Assert.Equal(3, sync.UncheckedWritePolicyCount);
        Assert.Single(_api.Requests);
        Assert.Empty(_waits);
        Assert.Contains("3 write-policy file(s) were NOT checked", Assert.Single(_log.At(LogLevel.Warning)));
    }

    [Fact]
    public async Task ConnectionDroppedMidAnswer_IsTriedAgain()
    {
        int calls = 0;
        _api.Answer = _ => ++calls == 1
            ? throw new HttpRequestException(HttpRequestError.ResponseEnded, "Dropped")
            : FakeApi.Json(HttpStatusCode.OK, """{"valid":true}""");
        WritePolicy("one");

        DocumentSyncService sync = CreateSync();
        await sync.SyncAllAsync(_layoutsPath);

        Assert.Equal(0, sync.UncheckedWritePolicyCount);
        Assert.Equal(2, _api.Requests.Count);
        Assert.Single(_waits);
    }

    [Fact]
    public async Task ApiThatDoesNotAnswerInTime_IsNotACheck()
    {
        // What HttpClient throws when its own timeout passes.
        _api.Answer = _ => throw new TaskCanceledException("timed out", new TimeoutException());
        WritePolicy("owner-edits");

        await AssertSyncedUncheckedAsync(CreateSync(), "did not answer in time");
    }

    [Fact]
    public async Task NoApiAddress_IsNotACheck_AndSaysHowToGiveOne()
    {
        WritePolicy("owner-edits");

        await AssertSyncedUncheckedAsync(CreateSync(apiUrl: null), "--api-url");
        Assert.Empty(_api.Requests);
    }

    private async Task AssertSyncedUncheckedAsync(DocumentSyncService sync, string expectedReason)
    {
        SyncBatchResult batch = await sync.SyncAllAsync(_layoutsPath);

        Assert.Equal(0, batch.FailedCount);
        Assert.Equal(["owner-edits"], StoredPolicies());
        Assert.Equal(1, sync.UncheckedWritePolicyCount);
        string warning = Assert.Single(_log.At(LogLevel.Warning));
        Assert.Contains("1 write-policy file(s) were NOT checked", warning);
        Assert.Contains(expectedReason, warning);
        Assert.Contains("tenant-a/write-policies/owner-edits.json", warning);
        Assert.DoesNotContain(_log.At(LogLevel.Information), line => line.StartsWith("Write policies:"));
    }

    [Fact]
    public async Task WatchMode_AsksAgainOnTheNextSave_AfterTheApiWasDown()
    {
        string path = WritePolicy("owner-edits");
        DocumentSyncService sync = CreateSync();

        _api.Answer = _ => FakeApi.Json(HttpStatusCode.NotFound, "");
        await sync.SyncFileAsync(path, _layoutsPath);
        Assert.Contains("NOT checked", Assert.Single(_log.At(LogLevel.Warning)));

        _api.Answer = _ => FakeApi.Json(HttpStatusCode.UnprocessableEntity, Refused);
        Assert.False((await sync.SyncFileAsync(path, _layoutsPath)).Success);
    }

    [Fact]
    public async Task WatchMode_KeepsCountingAnUncheckedFile_UntilThatFileIsChecked()
    {
        string policy = WritePolicy("owner-edits");
        DocumentSyncService sync = CreateSync();
        _api.Answer = _ => FakeApi.Json(HttpStatusCode.NotFound, "");
        await sync.SyncAllAsync(_layoutsPath);

        await sync.SyncFileAsync(Write("sections", "hero"), _layoutsPath);
        Assert.Equal(1, sync.UncheckedWritePolicyCount);
        // Saving another file does not repeat the warning.
        Assert.Single(_log.At(LogLevel.Warning));

        _api.Answer = _ => FakeApi.Json(HttpStatusCode.OK, Valid);
        await sync.SyncFileAsync(policy, _layoutsPath);
        Assert.Equal(0, sync.UncheckedWritePolicyCount);
    }

    // ── Busy or starting API: wait, then ask again ─────────────────────────────

    [Fact]
    public async Task RequestLimit_IsWaitedOut_ForAsLongAsTheApiSays()
    {
        int calls = 0;
        _api.Answer = _ =>
        {
            if (++calls > 1)
                return FakeApi.Json(HttpStatusCode.OK, Valid);
            HttpResponseMessage busy = FakeApi.Json(HttpStatusCode.TooManyRequests, "");
            busy.Headers.RetryAfter = new(TimeSpan.FromSeconds(7));
            return busy;
        };
        WritePolicy("owner-edits");

        DocumentSyncService sync = CreateSync();
        await sync.SyncAllAsync(_layoutsPath);

        Assert.Equal([TimeSpan.FromSeconds(7)], _waits);
        Assert.Equal(0, sync.UncheckedWritePolicyCount);
    }

    /// <summary>
    /// A busy answer says nothing about the next file. Each later one is asked once, without the
    /// waits, so a run against an API that stays busy does not take minutes per file.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task BusyApi_IsStillAskedAboutTheNextFile_WithoutWaitingAgain(HttpStatusCode status)
    {
        // The second file asked about gets a verdict, whichever it is: discovery order differs by platform.
        List<string> asked = [];
        _api.Answer = body =>
        {
            if (!asked.Contains(body))
                asked.Add(body);
            return asked.Count != 2 ? FakeApi.Json(status, "") : FakeApi.Json(HttpStatusCode.UnprocessableEntity, Refused);
        };
        WritePolicy("one");
        WritePolicy("two");
        WritePolicy("three");

        DocumentSyncService sync = CreateSync();
        SyncBatchResult batch = await sync.SyncAllAsync(_layoutsPath);

        Assert.Equal(5, _api.Requests.Count);
        Assert.Equal(2, _waits.Count);
        Assert.Equal(2, sync.UncheckedWritePolicyCount);
        Assert.Equal(1, batch.FailedCount);
        Assert.Equal(2, StoredPolicies().Count());
    }

    [Fact]
    public async Task GatewayTimeoutAfterABusySpell_EndsTheChecks_WithoutWaitingAgain()
    {
        List<string> asked = [];
        _api.Answer = body =>
        {
            if (!asked.Contains(body))
                asked.Add(body);
            return FakeApi.Json(asked.Count == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.GatewayTimeout, "");
        };
        WritePolicy("one");
        WritePolicy("two");
        WritePolicy("three");

        await CreateSync().SyncAllAsync(_layoutsPath);

        Assert.Equal(4, _api.Requests.Count);
        Assert.Equal(2, _waits.Count);
    }

    /// <summary>A gateway takes up to minutes to give up, so asking it about every file would stall the run.</summary>
    [Fact]
    public async Task ApiBehindAGatewayThatTimesOut_IsGivenUpOn_ForTheRestOfTheRun()
    {
        _api.Answer = _ => FakeApi.Json(HttpStatusCode.GatewayTimeout, "");
        WritePolicy("one");
        WritePolicy("two");

        DocumentSyncService sync = CreateSync();
        await sync.SyncAllAsync(_layoutsPath);

        Assert.Equal(3, _api.Requests.Count);
        Assert.Equal(2, sync.UncheckedWritePolicyCount);
        Assert.Equal(["one", "two"], StoredPolicies());
    }

    // ── --strict ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Strict_FailsARunThatCheckedNothing_AndOnlyWhenThereWasSomethingToCheck()
    {
        Write("sections", "hero");
        DocumentSyncService sync = CreateSync(apiUrl: null);

        await sync.SyncAllAsync(_layoutsPath);
        Assert.Empty(StrictModeGate.Offenses(0, 0, 0, sync.UncheckedWritePolicyCount, []));

        WritePolicy("owner-edits");
        await sync.SyncAllAsync(_layoutsPath);
        string offense = Assert.Single(StrictModeGate.Offenses(0, 0, 0, sync.UncheckedWritePolicyCount, []));
        Assert.Contains("1 write-policy file(s) not checked", offense);
    }

    // ── Which API is asked ─────────────────────────────────────────────────────

    [Theory]
    // The default local database is the one the default local API serves.
    [InlineData(null, "http://localhost:8080", "coreConvention", "http://localhost:7071/api/write-policy-check")]
    // Another database is served by some other API, whose rules may differ, so it is not guessed.
    [InlineData(null, "http://localhost:8080", "my-test-db", null)]
    [InlineData(null, "https://db.example.test", "coreConvention", null)]
    // The same name on another machine or another port is another database.
    [InlineData(null, "http://10.2.3.4:8080", "coreConvention", null)]
    [InlineData(null, "http://localhost:8081", "coreConvention", null)]
    [InlineData(null, "http://127.0.0.1:8080", "coreConvention", "http://localhost:7071/api/write-policy-check")]
    [InlineData("https://api.example.test", "https://db.example.test", "coreConvention", "https://api.example.test/api/write-policy-check")]
    [InlineData("http://localhost:7099/", "http://localhost:8080", "my-test-db", "http://localhost:7099/api/write-policy-check")]
    public void Target_IsTheGivenApi_OrTheLocalDefault_OrNone(string? apiUrl, string ravenUrl, string database, string? expected)
    {
        WritePolicyCheckTarget target = WritePolicyCheckTarget.Resolve(
            apiUrl, new RavenDbOptions { Url = ravenUrl, Database = database });

        Assert.Equal(expected, target.Endpoint?.ToString());
    }

    /// <summary>The API in the settings file serves the database in the settings file, not whatever the command line names.</summary>
    [Theory]
    [InlineData(null, null, null, "https://api-a.example.test")]
    [InlineData(null, "https://db-a.example.test/", "TENANT-A", "https://api-a.example.test")]
    [InlineData(null, "https://db-b.example.test", null, null)]
    [InlineData(null, null, "tenant-b", null)]
    [InlineData(null, "https://DB-A.example.test", null, "https://api-a.example.test")]
    [InlineData("https://api-b.example.test", "https://db-b.example.test", null, "https://api-b.example.test")]
    public void ConfiguredApi_IsUsedOnlyForTheConfiguredDatabase(
        string? cliApiUrl, string? cliRavenUrl, string? cliDatabase, string? expected)
    {
        RavenDbOptions configured = new() { Url = "https://db-a.example.test", Database = "tenant-a" };
        RavenDbOptions target = new()
        {
            Url = cliRavenUrl ?? configured.Url,
            Database = cliDatabase ?? configured.Database,
        };

        Assert.Equal(expected, WritePolicyCheckTarget.ChooseApiUrl(cliApiUrl, "https://api-a.example.test", configured, target));
    }

    /// <summary>A proxy can serve different database servers under paths that differ only in case.</summary>
    [Fact]
    public void ConfiguredApi_IsNotUsedForAnotherPathOnTheSameHost() =>
        Assert.Null(WritePolicyCheckTarget.ChooseApiUrl(
            null,
            "https://api-a.example.test",
            configured: new RavenDbOptions { Url = "https://db.example.test/Blue" },
            target: new RavenDbOptions { Url = "https://db.example.test/blue" }));

    /// <summary>The real client over a real connection: it keeps no cookie and follows no redirect.</summary>
    [Fact]
    public async Task ProductionClient_SendsBackNoCookie_AndFollowsNoRedirect()
    {
        using TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using HttpListener server = new();
        server.Prefixes.Add($"http://localhost:{port}/");
        server.Start();
        List<string?> cookies = [];
        Task serving = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                HttpListenerContext context = await server.GetContextAsync();
                cookies.Add(context.Request.Headers["Cookie"]);
                context.Response.StatusCode = 302;
                context.Response.Headers["Location"] = "/sign-in";
                context.Response.Headers["Set-Cookie"] = "session=abc; Path=/";
                context.Response.Close();
            }
        });

        using HttpClient client = WritePolicyChecker.CreateClient();
        for (int i = 0; i < 2; i++)
        {
            using HttpResponseMessage response = await client.PostAsync($"http://localhost:{port}/x", new StringContent("{}"));
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        }

        await serving;
        Assert.Equal([null, null], cookies);
    }

    [Theory]
    [InlineData("localhost:7071")]
    [InlineData("not a url")]
    [InlineData("ftp://api.example.test")]
    [InlineData("https://api.example.test/api")]
    [InlineData("https://user:pw@api.example.test")]
    public void ApiUrl_ThatIsNotAPlainWebAddress_IsAnError(string apiUrl) =>
        Assert.Contains("--api-url", WritePolicyCheckTarget.ValidateUrl(apiUrl));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://api.example.test")]
    [InlineData("http://localhost:7071/")]
    public void ApiUrl_ThatIsAbsentOrAPlainWebAddress_IsAccepted(string? apiUrl) =>
        Assert.Null(WritePolicyCheckTarget.ValidateUrl(apiUrl));

    // ── Doubles ────────────────────────────────────────────────────────────────

    private sealed class FakeApi : HttpMessageHandler
    {
        public Func<string, HttpResponseMessage> Answer { get; set; } =
            _ => throw new InvalidOperationException("The API was not expected to be asked.");

        public List<(HttpMethod Method, Uri Uri, string Body)> Requests { get; } = [];

        public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = await request.Content!.ReadAsStringAsync(ct);
            Requests.Add((request.Method, request.RequestUri!, body));
            return Answer(body);
        }
    }

    private sealed class RecordingLogger : ILogger<DocumentSyncService>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<string> At(LogLevel level) =>
            [.. _entries.Where(entry => entry.Level == level).Select(entry => entry.Message)];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // The run's own "N sync operations failed" total is not what these tests are about.
            string message = formatter(state, exception);
            if (!message.EndsWith("sync operations failed", StringComparison.Ordinal))
                _entries.Add((logLevel, message));
        }
    }
}
