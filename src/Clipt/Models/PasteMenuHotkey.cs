using WinForms = System.Windows.Forms;

namespace Clipt.Models;

/// <summary>A system-wide key combo for the paste menu. Modifiers use the RegisterHotKey MOD_* bits.</summary>
public sealed record PasteMenuHotkey(uint Modifiers, uint VirtualKey)
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    public const uint AllModifiers = ModAlt | ModControl | ModShift | ModWin;

    public static PasteMenuHotkey Default { get; } = new(ModWin | ModAlt, (uint)WinForms.Keys.V);

    /// <summary>Needs at least one modifier, otherwise it would swallow a plain key everywhere.</summary>
    public bool IsValid =>
        (Modifiers & AllModifiers) != 0
        && (Modifiers & ~AllModifiers) == 0
        && VirtualKey is > 0 and < 255
        && !IsModifierKey((WinForms.Keys)VirtualKey);

    public string Label
    {
        get
        {
            var parts = new List<string>();
            if ((Modifiers & ModWin) != 0) parts.Add("Win");
            if ((Modifiers & ModControl) != 0) parts.Add("Ctrl");
            if ((Modifiers & ModAlt) != 0) parts.Add("Alt");
            if ((Modifiers & ModShift) != 0) parts.Add("Shift");
            parts.Add(KeyName((WinForms.Keys)VirtualKey));
            return string.Join('+', parts);
        }
    }

    public override string ToString() => Label;

    public static bool IsModifierKey(WinForms.Keys key) => key is
        WinForms.Keys.ShiftKey or WinForms.Keys.LShiftKey or WinForms.Keys.RShiftKey
        or WinForms.Keys.ControlKey or WinForms.Keys.LControlKey or WinForms.Keys.RControlKey
        or WinForms.Keys.Menu or WinForms.Keys.LMenu or WinForms.Keys.RMenu
        or WinForms.Keys.LWin or WinForms.Keys.RWin;

    private static string KeyName(WinForms.Keys key) => key switch
    {
        >= WinForms.Keys.D0 and <= WinForms.Keys.D9 => ((char)('0' + (key - WinForms.Keys.D0))).ToString(),
        _ => key.ToString(),
    };
}
