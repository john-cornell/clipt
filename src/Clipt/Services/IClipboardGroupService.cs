using System.Collections.Immutable;
using Clipt.Models;

namespace Clipt.Services;

public interface IClipboardGroupService
{
    IReadOnlyList<ClipboardGroup> Groups { get; }

    /// <summary>Folders, in display order. Order is changed only via <see cref="MoveFolderAsync"/>.</summary>
    IReadOnlyList<ClipboardGroupFolder> Folders { get; }

    Task LoadAsync();

    /// <summary>
    /// <paramref name="entryNameOverrides"/> optionally maps a source history entry id to the name the
    /// archived clip should get, instead of inheriting the history entry's own name (e.g. raw clipboard text).
    /// </summary>
    Task SaveGroupAsync(
        string name,
        IReadOnlyList<string> entryIds,
        IReadOnlyDictionary<string, string>? entryNameOverrides = null);

    Task RenameGroupAsync(string groupId, string newName);

    Task DeleteGroupAsync(string groupId);

    /// <summary>Writes a portable .cliptgroup zip (manifest + blobs) for the given saved group.</summary>
    Task<GroupPackageOperationResult> ExportGroupToPackageAsync(
        string groupId,
        string packageFilePath,
        CancellationToken cancellationToken = default);

    /// <summary>Imports a group from a .cliptgroup file; assigns new group and entry IDs on this machine.</summary>
    Task<GroupPackageOperationResult> ImportGroupFromPackageAsync(
        string packageFilePath,
        CancellationToken cancellationToken = default);

    Task AddEntriesToGroupAsync(string groupId, IReadOnlyList<string> entryIds);

    Task CreateFolderAsync(string name);
    Task RenameFolderAsync(string folderId, string newName);

    /// <summary>Moves every group in the folder to Ungrouped (FolderId = null), then removes the folder. Never deletes group data.</summary>
    Task DeleteFolderAsync(string folderId);

    Task SetFolderCollapsedAsync(string folderId, bool collapsed);

    /// <summary>Reorders a folder among all folders. direction: -1 toward index 0, +1 toward the end. No-op at a boundary or unknown id.</summary>
    Task MoveFolderAsync(string folderId, int direction);

    /// <summary>Files a group under a folder, or moves it to Ungrouped when <paramref name="folderId"/> is null.</summary>
    Task MoveGroupToFolderAsync(string groupId, string? folderId);

    /// <summary>Reorders a group among its current folder/Ungrouped siblings only. direction: -1/+1. No-op at a boundary or unknown id.</summary>
    Task MoveGroupAsync(string groupId, int direction);

    /// <summary>Renames one archived clip within a group (metadata only — does not touch its blob).</summary>
    Task RenameGroupEntryAsync(string groupId, string entryId, string newName);

    /// <summary>
    /// Removes one archived clip from a group and deletes its blob file. If this empties the group,
    /// deletes the whole group (and its archive folder) instead of leaving a 0-item group behind.
    /// </summary>
    Task DeleteGroupEntryAsync(string groupId, string entryId);

    /// <summary>Reads the clipboard formats stored for one archived clip, or null when the clip or its blob is missing.</summary>
    Task<ImmutableArray<ClipboardFormatInfo>?> ReadGroupEntryFormatsAsync(string groupId, string entryId);

    /// <summary>
    /// Replaces one archived text clip's content with <paramref name="newText"/>, stored as plain text only.
    /// Keeps its id, position and a user-given name; an auto name is rebuilt. Returns false when the clip
    /// is missing or not text.
    /// </summary>
    Task<bool> ReplaceGroupEntryTextAsync(string groupId, string entryId, string newText);

    /// <summary>
    /// Reorders a clip within its group. direction: -1 toward index 0, +1 toward the end. No-op at a
    /// boundary or unknown id. Changes restore order/content, since restore uses <see cref="ClipboardGroup.EntryIds"/> order.
    /// </summary>
    Task MoveGroupEntryAsync(string groupId, string entryId, int direction);

    /// <summary>
    /// Upserts a group by id from externally-provided content (name, folder, entries, blob bytes) rather
    /// than resolving entries from the live history index — used only by group sync to materialize a group
    /// pulled from the server. Overwrites any existing local group with the same id. If <paramref name="folderId"/>
    /// doesn't match a folder that exists locally, the group is filed under Ungrouped instead (folders
    /// themselves are not synced — only a group's own content and its folder assignment, when that folder
    /// happens to already exist on this device).
    /// </summary>
    Task ApplyRemoteGroupAsync(
        string groupId,
        string name,
        string? folderId,
        DateTime createdUtc,
        IReadOnlyList<ArchivedGroupEntryInfo> entries,
        IReadOnlyDictionary<string, byte[]> entryBlobs);

    event EventHandler? GroupsChanged;
}
