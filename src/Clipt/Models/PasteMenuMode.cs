namespace Clipt.Models;

/// <summary>What the hotkey paste menu does with the clipboard when you pick a clip.</summary>
public enum PasteMenuMode
{
    /// <summary>Puts the clip on the clipboard (and top of history), then pastes it. Default.</summary>
    PasteAndKeep = 0,

    /// <summary>Pastes the clip, then puts back whatever was on the clipboard before. History is untouched.</summary>
    PasteOnly = 1,
}
