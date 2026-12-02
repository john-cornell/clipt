using Clipt.Models;

namespace Clipt.Services;

public interface IClipboardHistoryService : IDisposable
{
    IReadOnlyList<ClipboardHistoryEntry> Entries { get; }

    bool IsSuppressed { get; set; }

    /// <summary>
    /// True when a clipboard change was observed that did not produce a new history entry or a
    /// recorded Clipt write (e.g. the clipboard was emptied, or the content was filtered out).
    /// While true, the top history entry can no longer be trusted to match the live OS clipboard.
    /// </summary>
    bool IsClipboardStateStale { get; }

    Task LoadAsync();
    Task<HistoryAddResult> AddAsync(ClipboardSnapshot snapshot);
    Task RemoveAsync(string entryId);
    Task RemoveByOwnerProcessAsync(string ownerProcessName);
    Task RenameAsync(string entryId, string newName);

    /// <summary>
    /// Replaces a text entry's content with <paramref name="newText"/>, stored as plain text only (any
    /// HTML/RTF etc is dropped). Keeps its id, position and a user-given name; an auto name is rebuilt.
    /// Does not touch the live clipboard. Returns false when the entry is missing or not text.
    /// </summary>
    Task<bool> ReplaceTextAsync(string entryId, string newText);
    Task PromoteAsync(string entryId);
    /// <summary>
    /// Moves the entry one position in the given direction (-1 = toward index 0, +1 = toward end).
    /// No-op when the entry is already at the boundary or the id is not found.
    /// </summary>
    Task MoveAsync(string entryId, int direction);
    Task ClearAsync();
    /// <summary>
    /// Sets the history entry id whose snapshot was last written to the system clipboard from Clipt (restore, etc.).
    /// Pass null when the clipboard no longer corresponds to a specific history row (e.g. cleared or new external copy).
    /// </summary>
    void SetClipboardSourceHistoryEntryId(string? entryId);

    /// <summary>
    /// Removes entries whose <see cref="ClipboardHistoryEntry.ContentHash"/> does not match.
    /// When <paramref name="contentHashHex"/> is null or empty, removes all entries (same as <see cref="ClearAsync"/>).
    /// When a non-empty hash is used, the entry set via <see cref="SetClipboardSourceHistoryEntryId"/> is also kept if still present.
    /// </summary>
    Task ClearExceptMatchingContentHashAsync(string? contentHashHex);
    Task<ClipboardSnapshot?> RestoreAsync(string entryId);

    /// <summary>
    /// Reorders history from a saved group. Missing entries or blobs are skipped.
    /// </summary>
    Task RestoreGroupAsync(IReadOnlyList<string> entryIds, GroupRestoreMode mode);

    event EventHandler? EntriesChanged;
}
