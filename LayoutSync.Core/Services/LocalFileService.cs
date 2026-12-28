using System.Text.Json;
using System.Text.Json.Nodes;
using coreConvention.Core.Validation;
using LayoutSync.Models;
using Microsoft.Extensions.Logging;

namespace LayoutSync.Services;

/// <summary>
/// Service for reading and writing local JSON files.
/// Handles file detection, parsing, and document type determination.
/// </summary>
public class LocalFileService(ILogger<LocalFileService> logger)
{
    private readonly ILogger<LocalFileService> _logger = logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // Characters stay literal (em dashes, apostrophes, emoji) instead of the default
        // encoder's HTML-safe escapes, so a write only changes the lines it means to (#38).
        Encoder = LiteralJsonEncoder.Instance
    };

    /// <summary>
    /// A repeated property is refused at parse time, like any other invalid JSON (#71).
    /// <see cref="JsonNode.Parse(string, JsonNodeOptions?, JsonDocumentOptions)"/> accepts one by
    /// default and <see cref="JsonObject"/> keeps both values until the first lookup into that
    /// object throws an <see cref="ArgumentException"/>, so the failure surfaced later, in
    /// whichever caller touched it first: a manifest operation crashed past its refusal
    /// envelope, and the sync failed the file as unreadable only when the repeat was in the
    /// root object (which this reader indexes), leaving a deeper one to whatever came next.
    /// </summary>
    private static readonly JsonDocumentOptions ReadOptions = new() { AllowDuplicateProperties = false };

    /// <summary>
    /// Reads a JSON file and parses it into a SyncDocument.
    /// </summary>
    public async Task<SyncDocument?> ReadDocumentAsync(string filePath, string layoutsBasePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                _logger.LogWarning("File not found: {Path}", filePath);
                return null;
            }

            string json = await File.ReadAllTextAsync(filePath);
            JsonObject? content = JsonNode.Parse(json, documentOptions: ReadOptions)?.AsObject();

            if (content == null)
            {
                _logger.LogWarning("Failed to parse JSON from: {Path}", filePath);
                return null;
            }

            string relativePath;
            DocumentType docType;
            string? layoutId;

            // Platform-scoped themes live in `<layoutsParent>/themes/*.json` — a
            // sibling directory to the layouts root. They are recognized by path
            // prefix, get DocumentType.Theme, and carry NO layoutId (the API
            // resolver treats them as the platform catalogue available to every
            // tenant). All other files use the layout-scoped relative path under
            // `layoutsBasePath`.
            string platformThemesPath = GetPlatformThemesDirectory(layoutsBasePath);
            bool isPlatformTheme = !string.IsNullOrEmpty(platformThemesPath)
                && filePath.StartsWith(platformThemesPath, StringComparison.OrdinalIgnoreCase);

            if (isPlatformTheme)
            {
                // Anchor the relative path on the layouts parent so it reads as
                // `themes/{themeId}.json` — keeping log lines and validator output
                // human-readable without any synthetic sentinel segments.
                string layoutsParent = Path.GetDirectoryName(platformThemesPath) ?? layoutsBasePath;
                relativePath = Path.GetRelativePath(layoutsParent, filePath).Replace('\\', '/');
                docType = DocumentType.Theme;
                layoutId = null;
            }
            else
            {
                relativePath = Path.GetRelativePath(layoutsBasePath, filePath).Replace('\\', '/');
                docType = DetermineDocumentType(relativePath);
                layoutId = ExtractLayoutId(relativePath);
            }

            // Extract id and identifier from content
            // Check for top-level "id" first, then fall back to "@metadata.@id" (RavenDB format).
            // Only the fallback is a pin: it names the document id itself, where a top-level "id"
            // is a content field (issue #46).
            string? topLevelId = content["id"]?.GetValue<string>();
            string? pinnedId = topLevelId == null
                ? content["@metadata"]?.AsObject()?["@id"]?.GetValue<string>()
                : null;
            string? id = topLevelId ?? pinnedId;
            string? identifier = content["identifier"]?.GetValue<string>();

            // Check if ID is human-readable
            bool hasHumanReadableId = !string.IsNullOrEmpty(id) && NanoIdValidator.IsHumanReadable(id);

            // All JSON files should have wrapper structure with identifier field
            // Fall back to filename if not present
            if (string.IsNullOrEmpty(identifier))
            {
                identifier = Path.GetFileNameWithoutExtension(filePath);
                _logger.LogDebug("Derived identifier '{Identifier}' from filename for {DocType}", identifier, docType);
            }

            SyncDocument doc = new()
            {
                Id = id,
                PinnedId = pinnedId,
                Identifier = identifier,
                DocumentType = docType,
                EntityType = content["type"]?.GetValue<string>(),
                LayoutId = layoutId,
                FilePath = filePath,
                RelativePath = relativePath,
                Content = content,
                LastModified = File.GetLastWriteTimeUtc(filePath),
                HasHumanReadableId = hasHumanReadableId
            };

            return doc;
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Invalid JSON in file: {Path}", filePath);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reading file: {Path}", filePath);
            return null;
        }
    }

    /// <summary>
    /// Writes a JSON document back to file: indented, with characters written literally
    /// (see <see cref="LiteralJsonEncoder"/>), and ending with exactly one newline.
    /// </summary>
    public async Task WriteDocumentAsync(string filePath, JsonObject content)
    {
        // Always end with one newline (#38). Text files end with a newline (POSIX, and
        // consuming repos set EditorConfig insert_final_newline), and appending it
        // unconditionally, rather than keeping whatever the file had, makes the bytes depend
        // only on the document: a tool write no longer removes the newline an editor save
        // just added. It is the serializer's own NewLine (Environment.NewLine by default),
        // so a file never mixes CRLF and LF.
        string json = content.ToJsonString(JsonOptions) + JsonOptions.NewLine;
        await File.WriteAllTextAsync(filePath, json);
        _logger.LogDebug("Wrote file: {Path}", filePath);
    }

    /// <summary>
    /// Changes an existing file to hold <paramref name="content"/>, rewriting only the values
    /// that differ from what the file holds now and keeping every other byte, so a block the
    /// author wrote compactly stays compact (issue #70; see
    /// <see cref="FormatPreservingJsonWriter"/>). Used for the layout manifest, which only the
    /// manifest tools write; synced documents still go through <see cref="WriteDocumentAsync"/>.
    /// </summary>
    /// <param name="filePath">The manifest file.</param>
    /// <param name="content">The manifest as it should be after the change.</param>
    /// <param name="asRead">
    /// The manifest as the caller read it, before changing it. The write is refused when the
    /// file no longer holds this document: the rewrite diffs the file's current bytes against
    /// <paramref name="content"/>, so without this check an edit made by someone else between
    /// the read and the write would be undone silently (issue #74).
    /// </param>
    /// <param name="ct">Cancellation.</param>
    /// <exception cref="IOException">
    /// The file could not be read or written, it no longer holds <paramref name="asRead"/>, or
    /// the change could not be made without altering anything else (the result would not parse
    /// to <paramref name="content"/>). In that case nothing is written.
    /// </exception>
    public async Task WriteManifestAsync(
        string filePath,
        JsonObject content,
        JsonObject asRead,
        CancellationToken ct = default)
    {
        byte[] original = await ReadAllBytesAsync(filePath, ct);
        if (!HoldsDocument(original, asRead))
        {
            throw new IOException(
                "the file no longer holds the manifest this change was made to "
                + "(it may have changed on disk since it was read). Nothing was written.");
        }

        byte[] updated = FormatPreservingJsonWriter.Rewrite(original, content)
            ?? throw new IOException(
                "the change could not be made without reformatting the rest of the file "
                + "(it may have changed on disk since it was read). Nothing was written.");

        if (!updated.AsSpan().SequenceEqual(original))
            await WriteAllBytesAsync(filePath, updated, ct);
        _logger.LogDebug("Wrote file: {Path}", filePath);
    }

    /// <summary>
    /// Whether <paramref name="bytes"/> parse to <paramref name="document"/>. Compared as JSON,
    /// not as bytes, because the caller read the file through a parse and kept no bytes: a
    /// whitespace-only save in between changes nothing a rewrite would undo. A leading UTF-8
    /// BOM is skipped, as <see cref="FormatPreservingJsonWriter"/> skips it.
    /// </summary>
    private static bool HoldsDocument(byte[] bytes, JsonObject document)
    {
        ReadOnlySpan<byte> json = bytes;
        if (json.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            json = json[3..];

        try
        {
            return JsonNode.DeepEquals(JsonNode.Parse(json), document);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads a file's raw bytes, for byte-exact edits where a parse/serialize round-trip
    /// would reformat the file (see <see cref="ManifestSectionRegistryService"/>). Virtual so
    /// tests can simulate I/O failures deterministically; file permissions cannot, because
    /// they do not stop root.
    /// </summary>
    public virtual Task<byte[]> ReadAllBytesAsync(string filePath, CancellationToken ct = default)
        => File.ReadAllBytesAsync(filePath, ct);

    /// <summary>
    /// Replaces a file with <paramref name="content"/>. Counterpart of <see cref="ReadAllBytesAsync"/>.
    /// </summary>
    public virtual Task WriteAllBytesAsync(string filePath, byte[] content, CancellationToken ct = default)
        => File.WriteAllBytesAsync(filePath, content, ct);

    /// <summary>
    /// Discovers all JSON files in a layouts directory, plus platform-scoped
    /// theme files from a sibling <c>themes/</c> directory (the platform
    /// catalogue, available to every tenant). Platform-scoped discovery is
    /// SKIPPED when <paramref name="specificLayout"/> is set — a tenant-scoped
    /// sync should not touch the platform catalogue.
    /// Collection folders are enumerated from <see cref="CollectionFolders.Ordered"/>
    /// (single source of truth; see issue #9).
    /// </summary>
    /// <param name="layoutsPath">Path to the layouts root.</param>
    /// <param name="specificLayout">Optional single layout to scan (<c>--layout</c>).</param>
    /// <param name="excludeCollections">Collection folder names to skip (<c>--exclude-collection</c>,
    /// case-insensitive). <c>themes</c> also skips the platform sibling catalogue.</param>
    /// <param name="excludeLayouts">Layout directory names to skip entirely
    /// (<c>--exclude-layout</c>, case-sensitive — Linux CI filesystems are).</param>
    public IEnumerable<string> DiscoverFiles(
        string layoutsPath,
        string? specificLayout = null,
        IReadOnlyCollection<string>? excludeCollections = null,
        IReadOnlyCollection<string>? excludeLayouts = null)
    {
        if (!Directory.Exists(layoutsPath))
        {
            _logger.LogWarning("Layouts directory not found: {Path}", layoutsPath);
            yield break;
        }

        HashSet<string> excludedCollections = new(excludeCollections ?? [], StringComparer.OrdinalIgnoreCase);
        HashSet<string> excludedLayouts = new(excludeLayouts ?? [], StringComparer.Ordinal);

        // If a specific layout is requested, only scan that directory
        IEnumerable<string> layoutDirs;
        if (!string.IsNullOrEmpty(specificLayout))
        {
            string layoutDir = Path.Combine(layoutsPath, specificLayout);
            if (!Directory.Exists(layoutDir))
            {
                _logger.LogWarning("Layout directory not found: {Path}", layoutDir);
                yield break;
            }
            layoutDirs = [layoutDir];
        }
        else
        {
            layoutDirs = Directory.GetDirectories(layoutsPath);
        }

        foreach (string layoutDir in layoutDirs)
        {
            if (excludedLayouts.Contains(Path.GetFileName(layoutDir)))
            {
                _logger.LogDebug("Skipping excluded layout: {Layout}", Path.GetFileName(layoutDir));
                continue;
            }

            foreach ((string folder, _) in CollectionFolders.Ordered)
            {
                if (excludedCollections.Contains(folder))
                    continue;

                foreach (string file in GetJsonFiles(Path.Combine(layoutDir, folder)))
                    yield return file;
            }
        }

        // Platform theme catalogue — `<layoutsParent>/themes/*.json` (sibling to
        // the layouts root). These are platform-scoped: no layoutId, available
        // to every tenant. Skipped under `--layout` because a tenant-scoped run
        // should not redundantly re-sync the catalogue on every iteration, and
        // under `--exclude-collection themes` because excluding the collection
        // means excluding it in BOTH of its scopes (layout-keyed + platform).
        if (string.IsNullOrEmpty(specificLayout) && !excludedCollections.Contains("themes"))
        {
            string platformThemesPath = GetPlatformThemesDirectory(layoutsPath);
            foreach (string file in GetJsonFiles(platformThemesPath))
                yield return file;
        }
    }

    /// <summary>
    /// Resolves the canonical platform-themes directory: a <c>themes/</c> folder
    /// sibling to the layouts root. Returns an empty string if the parent path
    /// cannot be derived (defensive: prevents matching against an empty prefix
    /// in <c>ReadDocumentAsync</c>).
    /// </summary>
    public static string GetPlatformThemesDirectory(string layoutsBasePath)
    {
        if (string.IsNullOrEmpty(layoutsBasePath))
        {
            return string.Empty;
        }

        string trimmed = layoutsBasePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? parent = Path.GetDirectoryName(trimmed);
        return string.IsNullOrEmpty(parent)
            ? string.Empty
            : Path.Combine(parent, "themes");
    }

    private static IEnumerable<string> GetJsonFiles(string directory)
    {
        if (!Directory.Exists(directory))
            return [];
        return Directory.GetFiles(directory, "*.json", SearchOption.TopDirectoryOnly);
    }

    /// <summary>
    /// Determines the document type based on the file path.
    /// Files are organized in collection-based folders: layouts/, menus/, manifests/, sections/, etc.
    /// Folder→type mapping lives in <see cref="CollectionFolders.ByFolder"/> (case-insensitive);
    /// unknown folders default to <see cref="DocumentType.Entity"/> (historical behavior).
    /// </summary>
    public static DocumentType DetermineDocumentType(string relativePath)
    {
        string[] parts = relativePath.Replace('\\', '/').Split('/');

        // Check folder-based types (collection-based structure)
        if (parts.Length >= 2 && CollectionFolders.ByFolder.TryGetValue(parts[1], out DocumentType type))
        {
            return type;
        }

        return DocumentType.Entity;
    }

    /// <summary>
    /// Extracts the layout ID from a relative path.
    /// </summary>
    private static string? ExtractLayoutId(string relativePath)
    {
        string[] parts = relativePath.Split('/');
        return parts.Length > 0 ? parts[0] : null;
    }
}
