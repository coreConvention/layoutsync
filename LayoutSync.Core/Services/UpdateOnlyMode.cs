using LayoutSync.Configuration;
using LayoutSync.Models;

namespace LayoutSync.Services;

/// <summary>
/// The rules behind <c>--update-only</c> (issue #77): a sync that updates documents already stored
/// and never creates one. A file with no stored document is skipped and named on its own log line.
/// </summary>
/// <remarks>
/// Built for a deploy that may refresh published seed records but must not publish new ones
/// (coreConvention/w31rd#6249). A caller could filter out the files a dry run reports as
/// <c>Would CREATE</c> and then sync the rest, but a document deleted between the two runs is then
/// created again. The decision has to be made at write time, against the lookup the write follows.
/// </remarks>
public static class UpdateOnlyMode
{
    /// <summary>
    /// Reason recorded on the result of a file a real <c>--update-only</c> run skipped, and the
    /// start of its log line (<c>Skipped (update-only, no document): &lt;path&gt;</c>). Callers parse
    /// that line, so keep its wording.
    /// </summary>
    public const string SkippedReason = "Skipped (update-only, no document)";

    /// <summary>
    /// The <c>--dry-run</c> form of <see cref="SkippedReason"/>. Deliberately not prefixed with
    /// <c>Dry run: </c>: that prefix marks a write the run would have made, and this file would get none.
    /// </summary>
    public const string WouldSkipReason = "Would skip (update-only, no document)";

    /// <summary>
    /// Returns why the parsed arguments may not use <c>--update-only</c>, or null when they may (or
    /// do not ask for it).
    /// </summary>
    public static string? ValidateArgs(CommandLineArgs args)
    {
        if (!args.UpdateOnly)
            return null;
        // --clean deletes documents with no local file. A run that has promised to change only
        // documents that already exist has no business deleting any.
        if (args.Clean)
            return "--update-only cannot be combined with --clean: --update-only only updates documents that already exist, and --clean deletes documents.";
        return null;
    }

    /// <summary>Whether a result is a file <c>--update-only</c> skipped (or, under <c>--dry-run</c>, would skip).</summary>
    public static bool IsSkip(SyncResult result) =>
        result.Action == SyncAction.Skipped
        && result.ErrorMessage is SkippedReason or WouldSkipReason;
}
