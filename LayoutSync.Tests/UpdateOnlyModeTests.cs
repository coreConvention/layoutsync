using System.Text.Json.Nodes;
using LayoutSync.Configuration;
using LayoutSync.Models;
using LayoutSync.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LayoutSync.Tests;

/// <summary>
/// Issue #77: <c>--update-only</c> updates documents that already exist and never creates one.
/// Real seed files in a scratch layouts tree, synced by the real <see cref="DocumentSyncService"/>
/// against <see cref="InMemoryRavenDbService"/>.
/// </summary>
public sealed class UpdateOnlyModeTests : IDisposable
{
    private const string StoredId = "Vq3xT8mKp2LrN9wZ5yHcB";
    private const string StoredPath = "dirt-life/sections/stored-section.json";
    private const string NewPath = "dirt-life/sections/new-section.json";

    private readonly string _root;
    private readonly string _layoutsPath;
    private readonly InMemoryRavenDbService _store = new();
    private readonly CapturingLogger _log = new();

    public UpdateOnlyModeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "layoutsync-tests-" + Guid.NewGuid().ToString("N"));
        _layoutsPath = Path.Combine(_root, "layouts");
        Directory.CreateDirectory(Path.Combine(_layoutsPath, "dirt-life", "sections"));
    }

    public void Dispose()
    {
        _store.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    // ── Harness ────────────────────────────────────────────────────────────────

    private DocumentSyncService CreateSync(bool updateOnly = true) => new(
        _log,
        new LocalFileService(NullLogger<LocalFileService>.Instance),
        _store,
        new RelativeDateResolver(NullLogger<RelativeDateResolver>.Instance),
        [],
        new SyncOptions(),
        new CommandLineArgs { PreserveIds = true, UpdateOnly = updateOnly },
        WritePolicyChecks.WithoutApi());

    private static JsonObject Section(string identifier, string variant) => new()
    {
        ["layoutId"] = "dirt-life",
        ["identifier"] = identifier,
        ["type"] = "ui-schema-section",
        ["active"] = true,
        ["data"] = new JsonObject { ["props"] = new JsonObject { ["variant"] = variant } },
    };

    private string WriteSection(string identifier, string variant)
    {
        string path = Path.Combine(_layoutsPath, "dirt-life", "sections", identifier + ".json");
        File.WriteAllText(path, Section(identifier, variant).ToJsonString());
        return path;
    }

    /// <summary>One section stored and changed on disk, one section only on disk.</summary>
    private void ArrangeStoredAndNew()
    {
        _store.Seed("sections", StoredId, Section("stored-section", "old"));
        WriteSection("stored-section", "new");
        WriteSection("new-section", "new");
    }

    private static string Variant(JsonObject document) => document["data"]!["props"]!["variant"]!.GetValue<string>();

    // ── The behaviors issue #77 asks for ───────────────────────────────────────

    [Fact]
    public async Task FileWithNoStoredDocument_IsSkipped_NotCreated()
    {
        ArrangeStoredAndNew();

        SyncBatchResult batch = await CreateSync().SyncAllAsync(_layoutsPath);

        // Only the stored section is in the database: the new one was not created.
        (string documentId, JsonObject document) = Assert.Single(_store.DocumentsIn("sections"));
        Assert.Equal(StoredId, documentId);
        Assert.Equal("new", Variant(document));

        SyncResult skipped = Assert.Single(batch.Results, UpdateOnlyMode.IsSkip);
        Assert.Equal(NewPath, skipped.Document.RelativePath);
        Assert.True(skipped.Success);
        Assert.Equal(0, batch.FailedCount);
        Assert.Equal(0, batch.CreatedCount);

        Assert.Contains($"Skipped (update-only, no document): {NewPath}", _log.Infos);
        Assert.DoesNotContain(_log.Infos, line => line.StartsWith("Created"));
        Assert.Contains(_log.Infos, line => line.StartsWith("Update-only: 1 file(s) skipped"));
    }

    [Fact]
    public async Task StoredDocument_IsStillReplaced()
    {
        ArrangeStoredAndNew();

        SyncBatchResult batch = await CreateSync().SyncAllAsync(_layoutsPath);

        SyncResult replaced = Assert.Single(batch.Results, r => r.Action == SyncAction.Replaced);
        Assert.Equal(StoredPath, replaced.Document.RelativePath);
        Assert.Equal(StoredId, replaced.RavenDocumentId);
        Assert.Equal("new", Variant(_store.DocumentsIn("sections")[StoredId]));
    }

    [Fact]
    public async Task DryRun_ReportsTheSkip_NeverWouldCreate()
    {
        ArrangeStoredAndNew();

        SyncBatchResult batch = await CreateSync().SyncAllAsync(_layoutsPath, dryRun: true);

        Assert.Contains($"Would skip (update-only, no document): {NewPath}", _log.Infos);
        Assert.Contains($"Would UPDATE: {StoredPath}", _log.Infos);
        Assert.DoesNotContain(_log.Infos, line => line.Contains("Would CREATE"));
        Assert.Contains(_log.Infos, line => line.StartsWith("Update-only: 1 file(s) would be skipped"));
        Assert.Single(batch.Results, UpdateOnlyMode.IsSkip);

        // Nothing written: the stored section keeps its old content.
        Assert.Equal("old", Variant(Assert.Single(_store.DocumentsIn("sections")).Value));
    }

    [Fact]
    public async Task SkippedFile_DoesNotCountAsSynced_InTheCheckLine()
    {
        ArrangeStoredAndNew();

        await CreateSync().SyncAllAsync(_layoutsPath);

        // The [check] line keeps its wording and counts only the written section.
        Assert.Contains(_log.Infos, line => line.StartsWith("[check] 1 sections synced in"));
    }

    [Fact]
    public async Task SingleFileSync_SkipsAFileWithNoStoredDocument()
    {
        string path = WriteSection("new-section", "new");

        SyncResult result = await CreateSync().SyncFileAsync(path, _layoutsPath);

        Assert.True(UpdateOnlyMode.IsSkip(result));
        Assert.Empty(_store.DocumentsIn("sections"));
    }

    [Fact]
    public async Task WithoutTheFlag_TheFileIsCreated()
    {
        ArrangeStoredAndNew();

        SyncBatchResult batch = await CreateSync(updateOnly: false).SyncAllAsync(_layoutsPath);

        Assert.Equal(2, _store.DocumentsIn("sections").Count);
        Assert.Equal(1, batch.CreatedCount);
        Assert.DoesNotContain(batch.Results, UpdateOnlyMode.IsSkip);
        Assert.DoesNotContain(_log.Infos, line => line.StartsWith("Update-only:"));
    }

    // ── Argument rules ─────────────────────────────────────────────────────────

    [Fact]
    public void UpdateOnlyWithClean_IsRefused()
    {
        string? error = UpdateOnlyMode.ValidateArgs(new CommandLineArgs { UpdateOnly = true, Clean = true, SyncOnce = true });

        Assert.NotNull(error);
        Assert.Contains("--clean", error);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void OtherCombinations_AreAllowed(bool updateOnly, bool clean) =>
        Assert.Null(UpdateOnlyMode.ValidateArgs(new CommandLineArgs { UpdateOnly = updateOnly, Clean = clean }));

    // ── Test plumbing ──────────────────────────────────────────────────────────

    private sealed class CapturingLogger : ILogger<DocumentSyncService>
    {
        public List<string> Infos { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            => NullLogger.Instance.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Information)
                Infos.Add(formatter(state, exception));
        }
    }
}
