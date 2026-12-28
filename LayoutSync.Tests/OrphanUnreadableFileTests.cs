using System.Text.Json.Nodes;
using LayoutSync.Configuration;
using LayoutSync.Models;
using LayoutSync.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LayoutSync.Tests;

/// <summary>
/// A file that cannot be read says nothing about which document it declares, so <c>--clean</c> cannot
/// tell that document from an orphan. A typo in one file must not delete what that file had stored.
/// </summary>
public sealed class OrphanUnreadableFileTests : IDisposable
{
    private const string Layout = "tenant-a";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "layoutsync-tests-" + Guid.NewGuid().ToString("N"));
    private readonly InMemoryRavenDbService _store = new();

    public void Dispose()
    {
        _store.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Clean_DeletesNothingFromACollectionWithAnUnreadableFile_AndStillCleansTheOthers()
    {
        string layouts = Path.Combine(_root, "layouts");
        string sections = Path.Combine(layouts, Layout, "sections");
        Directory.CreateDirectory(sections);
        await File.WriteAllTextAsync(Path.Combine(sections, "hero.json"), """{ "identifier": "hero", """);
        Seed(DocumentType.Section, "hero");
        Seed(DocumentType.Menu, "gone");

        DocumentSyncService sync = new(
            NullLogger<DocumentSyncService>.Instance,
            new LocalFileService(NullLogger<LocalFileService>.Instance),
            _store,
            new RelativeDateResolver(NullLogger<RelativeDateResolver>.Instance),
            [],
            new SyncOptions(),
            new CommandLineArgs(),
            WritePolicyChecks.WithoutApi());
        SyncBatchResult batch = await sync.SyncAllAsync(layouts, cleanOrphans: true);

        Assert.Equal(1, batch.FailedCount);
        Assert.Single(_store.DocumentsIn(DocumentType.Section.GetCollection()));
        Assert.Empty(_store.DocumentsIn(DocumentType.Menu.GetCollection()));
    }

    private void Seed(DocumentType type, string identifier) =>
        _store.Seed(type.GetCollection(), $"doc-of-{identifier}", new JsonObject { ["identifier"] = identifier, ["layoutId"] = Layout });
}
