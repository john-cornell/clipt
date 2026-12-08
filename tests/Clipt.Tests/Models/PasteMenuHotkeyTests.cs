using Clipt.Models;
using Xunit;
using WinForms = System.Windows.Forms;

namespace Clipt.Tests.Models;

public class PasteMenuHotkeyTests
{
    [Fact]
    public void Default_IsWinAltV()
    {
        Assert.Equal("Win+Alt+V", PasteMenuHotkey.Default.Label);
        Assert.True(PasteMenuHotkey.Default.IsValid);
    }

    [Fact]
    public void Label_ListsModifiersInFixedOrder()
    {
        var hotkey = new PasteMenuHotkey(
            PasteMenuHotkey.ModWin | PasteMenuHotkey.ModShift | PasteMenuHotkey.ModAlt | PasteMenuHotkey.ModControl,
            (uint)WinForms.Keys.F5);

        Assert.Equal("Win+Ctrl+Alt+Shift+F5", hotkey.Label);
    }

    [Fact]
    public void Label_ShowsDigitKeysAsDigits()
    {
        var hotkey = new PasteMenuHotkey(PasteMenuHotkey.ModControl, (uint)WinForms.Keys.D7);

        Assert.Equal("Ctrl+7", hotkey.Label);
    }

    [Fact]
    public void IsValid_FalseWithoutModifier()
    {
        Assert.False(new PasteMenuHotkey(0, (uint)WinForms.Keys.V).IsValid);
    }

    [Fact]
    public void IsValid_FalseForUnknownModifierBits()
    {
        Assert.False(new PasteMenuHotkey(PasteMenuHotkey.ModAlt | 0x4000, (uint)WinForms.Keys.V).IsValid);
    }

    [Fact]
    public void IsValid_FalseWhenKeyIsItselfAModifier()
    {
        Assert.False(new PasteMenuHotkey(PasteMenuHotkey.ModControl, (uint)WinForms.Keys.ShiftKey).IsValid);
        Assert.False(new PasteMenuHotkey(PasteMenuHotkey.ModAlt, (uint)WinForms.Keys.LWin).IsValid);
    }

    [Fact]
    public void IsValid_FalseForOutOfRangeKey()
    {
        Assert.False(new PasteMenuHotkey(PasteMenuHotkey.ModAlt, 0).IsValid);
        Assert.False(new PasteMenuHotkey(PasteMenuHotkey.ModAlt, 255).IsValid);
    }

    [Fact]
    public void Equality_IsByValue()
    {
        Assert.Equal(
            new PasteMenuHotkey(PasteMenuHotkey.ModAlt, (uint)WinForms.Keys.V),
            new PasteMenuHotkey(PasteMenuHotkey.ModAlt, (uint)WinForms.Keys.V));
    }
}
