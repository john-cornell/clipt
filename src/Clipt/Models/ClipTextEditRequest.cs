namespace Clipt.Models;

/// <summary>What the edit dialog needs to show for one text clip, from history or a saved group.</summary>
public sealed record ClipTextEditRequest(
    string ClipName,
    string Location,
    string Text,
    IReadOnlyList<string> LostFormatNames,
    bool IsLiveClipboard);
