using System.Drawing;
using Clipt.Models;
using Clipt.Native;
using WinForms = System.Windows.Forms;

namespace Clipt.Views;

/// <summary>Small dialog that records the next key combo pressed, for the paste menu hotkey.</summary>
public sealed class HotkeyCaptureForm : WinForms.Form
{
    private readonly WinForms.TextBox _comboBox;
    private readonly WinForms.Button _okButton;

    public PasteMenuHotkey Hotkey { get; private set; }

    public HotkeyCaptureForm(PasteMenuHotkey current)
    {
        Hotkey = current;

        Text = "Paste menu hotkey";
        FormBorderStyle = WinForms.FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = WinForms.FormStartPosition.CenterScreen;
        ClientSize = new Size(380, 130);

        var label = new WinForms.Label
        {
            Text = "Press the new key combo (needs Ctrl, Alt, Shift or Win):",
            Location = new Point(12, 14),
            AutoSize = true,
        };

        _comboBox = new WinForms.TextBox
        {
            Location = new Point(12, 40),
            Width = 356,
            ReadOnly = true,
            TabStop = false,
            Text = current.Label,
        };

        var defaultButton = new WinForms.Button
        {
            Text = $"Default ({PasteMenuHotkey.Default.Label})",
            Location = new Point(12, 88),
            Width = 150,
        };
        defaultButton.Click += (_, _) => SetHotkey(PasteMenuHotkey.Default);

        var cancelButton = new WinForms.Button
        {
            Text = "Cancel",
            DialogResult = WinForms.DialogResult.Cancel,
            Location = new Point(182, 88),
            Width = 90,
        };

        _okButton = new WinForms.Button
        {
            Text = "OK",
            DialogResult = WinForms.DialogResult.OK,
            Location = new Point(278, 88),
            Width = 90,
        };

        Controls.Add(label);
        Controls.Add(_comboBox);
        Controls.Add(defaultButton);
        Controls.Add(cancelButton);
        Controls.Add(_okButton);
        AcceptButton = _okButton;
        CancelButton = cancelButton;
    }

    // Grab combos here, before the dialog turns Alt+letter into a button click or Enter into OK
    protected override bool ProcessCmdKey(ref WinForms.Message msg, WinForms.Keys keyData)
    {
        WinForms.Keys key = keyData & WinForms.Keys.KeyCode;
        uint modifiers = 0;
        if ((keyData & WinForms.Keys.Control) != 0) modifiers |= PasteMenuHotkey.ModControl;
        if ((keyData & WinForms.Keys.Alt) != 0) modifiers |= PasteMenuHotkey.ModAlt;
        if ((keyData & WinForms.Keys.Shift) != 0) modifiers |= PasteMenuHotkey.ModShift;
        if (NativeMethods.IsKeyDown(NativeMethods.VK_LWIN) || NativeMethods.IsKeyDown(NativeMethods.VK_RWIN))
            modifiers |= PasteMenuHotkey.ModWin;

        // Plain keys (Enter, Escape, Tab) keep their normal dialog meaning
        if (modifiers == 0 || PasteMenuHotkey.IsModifierKey(key))
            return base.ProcessCmdKey(ref msg, keyData);

        var candidate = new PasteMenuHotkey(modifiers, (uint)key);
        if (candidate.IsValid)
            SetHotkey(candidate);

        return true;
    }

    private void SetHotkey(PasteMenuHotkey hotkey)
    {
        Hotkey = hotkey;
        _comboBox.Text = hotkey.Label;
        _okButton.Focus();
    }
}
