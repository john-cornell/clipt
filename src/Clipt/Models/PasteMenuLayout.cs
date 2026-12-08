namespace Clipt.Models;

/// <summary>How the hotkey paste menu arranges History and the saved groups.</summary>
public enum PasteMenuLayout
{
    /// <summary>History ▸ and one ▸ per group. Default.</summary>
    AllSubmenus = 0,

    /// <summary>History clips listed straight in the menu, each group still in its own ▸.</summary>
    HistoryAtTop = 1,

    /// <summary>Everything on one level, each section under a bold heading.</summary>
    OneLevel = 2,
}
