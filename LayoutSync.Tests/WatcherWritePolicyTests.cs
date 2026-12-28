using System.Net;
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
/// Watch mode sees a rename, and the way some editors save, as a deleted file plus a new one. When
/// the API refuses the new file, deleting the stored policy for the old one would leave the tenant
/// with no policy at all. Driven through the real <see cref="FileWatcherService"/> over a temp
/// directory; only the API and the database are replaced.
/// </summary>
public sealed class WatcherWritePolicyTests : IDisposable
{
    private const string Layout = "tenant-a";
    private const string DocumentId = "Vq3xT8mKp2LrN9wZ5yHcB12";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    private readonly string _root;
    private readonly string _layoutsPath;
    private readonly string _policies;
    private readonly InMemoryRavenDbService _store = new();
    private readonly LogLines _log = new();
    private readonly RefusingApi _api = new();

    public WatcherWritePolicyTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "layoutsync-tests-" + Guid.NewGuid().ToString("N"));
        _layoutsPath = Path.Combine(_root, "layouts");
        _policies = Path.Combine(_layoutsPath, Layout, "write-policies");
        Directory.CreateDirectory(_policies);
    }

    public void Dispose()
    {
        _store.Dispose();
        _api.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string PathOf(string name) => Path.Combine(_policies, name + ".json");

    private static string Policy(string identifier, string entityType, bool pinned = true)
    {
        JsonObject policy = new() { ["identifier"] = identifier, ["entityType"] = entityType };
        if (pinned)
            policy["@metadata"] = new JsonObject { ["@id"] = DocumentId };
        return policy.ToJsonString();
    }

    /// <summary>
    /// Syncs one good policy, starts watching, makes <paramref name="change"/>, and waits until every
    /// line in <paramref name="awaited"/> was logged.
    /// </summary>
    private Task WatchAsync(Action change, params string[] awaited) => WatchAsync([(change, awaited)]);

    /// <summary>The same for several changes, each made once the lines of the one before it were logged.</summary>
    private async Task WatchAsync(params (Action Change, string[] Awaited)[] steps)
    {
        LocalFileService files = new(NullLogger<LocalFileService>.Instance);
        CommandLineArgs args = new() { PreserveIds = true };
        DocumentSyncService sync = new(
            _log.For<DocumentSyncService>(), files, _store,
            new RelativeDateResolver(NullLogger<RelativeDateResolver>.Instance), [], new SyncOptions(), args,
            new WritePolicyChecker(new HttpClient(_api), WritePolicyCheckTarget.Resolve("http://localhost:7071", new RavenDbOptions())));
        // Longer than the default, so a delete and the write after it always fall in one batch.
        FileWatcherService watcher = new(_log.For<FileWatcherService>(), sync, files, new SyncOptions { DebounceMs = 400 }, args);

        File.WriteAllText(PathOf("one"), Policy("owner-edits", "trail-report"));
        SyncBatchResult initial = await sync.SyncAllAsync(_layoutsPath);
        Assert.Single(_store.DocumentsIn("WritePolicies"));

        using CancellationTokenSource cts = new();
        Task watching = watcher.WatchAsync(_layoutsPath, initialSyncResult: initial, ct: cts.Token);
        try
        {
            foreach ((Action change, string[] awaited) in steps)
            {
                int before = _log.Snapshot().Count;
                change();
                DateTime deadline = DateTime.UtcNow + Timeout;
                while (!awaited.All(line => _log.Snapshot().Skip(before).Any(logged => logged.StartsWith(line))))
                {
                    Assert.True(DateTime.UtcNow < deadline, "Log:" + Environment.NewLine + string.Join(Environment.NewLine, _log.Snapshot()));
                    await Task.Delay(25);
                }
            }
        }
        finally
        {
            cts.Cancel();
            await watching;
        }
    }

    private void AssertStoredPolicyIsUntouched()
    {
        JsonObject stored = Assert.Single(_store.DocumentsIn("WritePolicies")).Value;
        Assert.Equal("trail-report", stored["entityType"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("owner-edits", false)]
    // The identifier changed as well, but the file still pins the stored document's id.
    [InlineData("owner-changes", true)]
    public async Task RenamedAndRefused_KeepsTheStoredPolicy(string newIdentifier, bool pinned)
    {
        File.WriteAllText(Path.Combine(_root, "new.json"), Policy(newIdentifier, "broken", pinned));

        await WatchAsync(
            () =>
            {
                File.Move(PathOf("one"), PathOf("renamed"));
                File.Copy(Path.Combine(_root, "new.json"), PathOf("renamed"), overwrite: true);
            },
            "Kept in DB: ", "-> Sync failed: ");

        AssertStoredPolicyIsUntouched();
    }

    [Fact]
    public async Task SavedAsDeletePlusCreateAndRefused_KeepsTheStoredPolicy()
    {
        await WatchAsync(
            () =>
            {
                File.Delete(PathOf("one"));
                File.WriteAllText(PathOf("one"), Policy("owner-edits", "broken"));
            },
            "Kept in DB: ", "-> Sync failed: ");

        AssertStoredPolicyIsUntouched();
    }

    /// <summary>The watcher syncs files in subfolders, so a policy moved into one is still declared.</summary>
    [Theory]
    [InlineData("one.json")]
    // The watcher takes any case of the extension, on a case-sensitive file system too.
    [InlineData("one.JSON")]
    public async Task MovedIntoASubfolder_KeepsTheStoredPolicy(string newName)
    {
        Directory.CreateDirectory(Path.Combine(_policies, "sub"));

        await WatchAsync(() => File.Move(PathOf("one"), Path.Combine(_policies, "sub", newName)), "Kept in DB: ");

        AssertStoredPolicyIsUntouched();
    }

    [Fact]
    public async Task KeptThenDeleted_AtTheSamePath_DeletesTheStoredPolicy()
    {
        await WatchAsync(
            (() =>
            {
                File.Delete(PathOf("one"));
                File.WriteAllText(PathOf("one"), Policy("owner-edits", "broken"));
            }, ["Kept in DB: ", "-> Sync failed: "]),
            (() => File.Delete(PathOf("one")), ["Deletion batch: "]));

        Assert.Empty(_store.DocumentsIn("WritePolicies"));
    }

    [Fact]
    public async Task KeptThenDeleted_AfterARefusedRename_DeletesTheStoredPolicy()
    {
        File.WriteAllText(Path.Combine(_root, "new.json"), Policy("owner-edits", "broken"));

        await WatchAsync(
            (() =>
            {
                File.Move(PathOf("one"), PathOf("renamed"));
                File.Copy(Path.Combine(_root, "new.json"), PathOf("renamed"), overwrite: true);
            }, ["Kept in DB: ", "-> Sync failed: "]),
            (() => File.Delete(PathOf("renamed")), ["Deletion batch: "]));

        Assert.Empty(_store.DocumentsIn("WritePolicies"));
    }

    /// <summary>While another policy file is unreadable it may be the deleted one, renamed. Once it is fixed, that is known.</summary>
    [Fact]
    public async Task DeletedWhileAnotherFileIsUnreadable_IsDeletedOnceThatFileIsFixed()
    {
        await WatchAsync(
            (() =>
            {
                File.WriteAllText(PathOf("other"), "{ ");
                File.Delete(PathOf("one"));
            }, ["Kept in DB: ", "-> Sync failed: "]),
            (() => File.WriteAllText(PathOf("other"), Policy("other", "trail-report", pinned: false)), ["-> Created ", "Deletion batch: "]));

        JsonObject left = Assert.Single(_store.DocumentsIn("WritePolicies")).Value;
        Assert.Equal("other", left["identifier"]!.GetValue<string>());
    }

    [Fact]
    public async Task DeletedRecreatedAndDeletedAgainAtOnce_DeletesTheStoredPolicy()
    {
        await WatchAsync(
            () =>
            {
                File.Delete(PathOf("one"));
                File.WriteAllText(PathOf("one"), Policy("owner-edits", "trail-report"));
                File.Delete(PathOf("one"));
            },
            "Deleting from DB: ", "-> ");

        Assert.Empty(_store.DocumentsIn("WritePolicies"));
    }

    /// <summary>
    /// A file the watcher never tracked (the API refused it) is identified by its path. On Windows
    /// that path was read as an entity's, so an entity with the file's name was deleted instead.
    /// </summary>
    [Fact]
    public async Task DeletedUntrackedPolicyFile_DeletesNoEntityOfThatName()
    {
        string entities = DocumentType.Entity.GetCollection();
        _store.Seed(entities, "K7mQ2xN9vR4tY8wP3zL6sA", new JsonObject { ["identifier"] = "refused" });
        File.WriteAllText(PathOf("refused"), Policy("refused", "broken"));

        await WatchAsync(() => File.Delete(PathOf("refused")), "-> Skipped: ");

        Assert.Single(_store.DocumentsIn(entities));
    }

    [Fact]
    public async Task DeletedPolicyFile_StillDeletesTheStoredPolicy()
    {
        await WatchAsync(() => File.Delete(PathOf("one")), "Deletion batch: ");

        Assert.Empty(_store.DocumentsIn("WritePolicies"));
    }

    /// <summary>Accepts every policy except one that says it is broken.</summary>
    private sealed class RefusingApi : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            bool broken = (await request.Content!.ReadAsStringAsync(ct)).Contains("broken");
            return new HttpResponseMessage(broken ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK)
            {
                Content = new StringContent(
                    broken ? """{"errors":{"entityType":["Unknown."]}}""" : """{"valid":true}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>The messages of the watcher and the sync, in order. Locked: the watcher logs from a timer thread.</summary>
    private sealed class LogLines
    {
        private readonly List<string> _lines = [];

        public ILogger<T> For<T>() => new Logger<T>(this);

        public List<string> Snapshot()
        {
            lock (_lines)
                return [.. _lines];
        }

        private sealed class Logger<T>(LogLines owner) : ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner._lines)
                    owner._lines.Add(formatter(state, exception));
            }
        }
    }
}
