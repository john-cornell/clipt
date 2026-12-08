using System.Windows.Interop;
using Clipt.Models;
using Clipt.Native;

namespace Clipt.Services;

public sealed class ClipboardListenerService : IDisposable
{
    private readonly IAppLogger _logger;
    private HwndSource? _hwndSource;
    private uint _secondInstanceActivateMsg;
    private bool _disposed;

    public ClipboardListenerService(IAppLogger logger)
    {
        _logger = logger;
    }

    private const int PasteMenuHotkeyId = 0x434C; // "CL", any id unique within this window works
    private bool _pasteMenuHotkeyRegistered;

    public event EventHandler? ClipboardChanged;
    public event EventHandler<SecondInstanceActivateEventArgs>? SecondInstanceActivateRequested;
    public event EventHandler? PasteMenuHotkeyPressed;

    /// <summary>
    /// Registers <paramref name="hotkey"/> system-wide, replacing any earlier paste menu hotkey.
    /// Returns false when another app already owns that combo (no hotkey is left registered then).
    /// </summary>
    public bool RegisterPasteMenuHotkey(PasteMenuHotkey hotkey)
    {
        ArgumentNullException.ThrowIfNull(hotkey);
        UnregisterPasteMenuHotkey();

        if (_hwndSource is null || !hotkey.IsValid)
            return false;

        _pasteMenuHotkeyRegistered = NativeMethods.RegisterHotKey(
            _hwndSource.Handle,
            PasteMenuHotkeyId,
            hotkey.Modifiers | NativeMethods.MOD_NOREPEAT,
            hotkey.VirtualKey);
        return _pasteMenuHotkeyRegistered;
    }

    /// <summary>Drops the paste menu hotkey, e.g. while the user is picking a new one.</summary>
    public void UnregisterPasteMenuHotkey()
    {
        if (_hwndSource is null || !_pasteMenuHotkeyRegistered)
            return;

        NativeMethods.UnregisterHotKey(_hwndSource.Handle, PasteMenuHotkeyId);
        _pasteMenuHotkeyRegistered = false;
    }

    public nint Hwnd => _hwndSource?.Handle ?? 0;

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_hwndSource is not null)
            return;

        var parameters = new HwndSourceParameters("CliptHidden")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        _secondInstanceActivateMsg = NativeMethods.RegisterWindowMessage(SingleInstanceActivation.WindowMessageName);

        if (!NativeMethods.AddClipboardFormatListener(_hwndSource.Handle))
        {
            int error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            throw new InvalidOperationException(
                $"AddClipboardFormatListener failed with error code {error}.");
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (_secondInstanceActivateMsg != 0 && (uint)msg == _secondInstanceActivateMsg)
        {
            SecondInstanceActivateRequested?.Invoke(this, new SecondInstanceActivateEventArgs((int)wParam));
            handled = true;
            return 0;
        }

        if (msg == NativeMethods.WM_HOTKEY && (int)wParam == PasteMenuHotkeyId)
        {
            PasteMenuHotkeyPressed?.Invoke(this, EventArgs.Empty);
            handled = true;
            return 0;
        }

        if (msg == ClipboardConstants.WM_CLIPBOARDUPDATE)
        {
            if (_logger.Level >= AppLogLevel.Debug)
            {
                uint seq = NativeMethods.GetClipboardSequenceNumber();
                _logger.Debug(
                    $"WM_CLIPBOARDUPDATE nativeSeq={seq} managedThread={Environment.CurrentManagedThreadId}");
            }

            ClipboardChanged?.Invoke(this, EventArgs.Empty);
            handled = true;
        }

        return 0;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        if (_hwndSource is not null)
        {
            if (_pasteMenuHotkeyRegistered)
                NativeMethods.UnregisterHotKey(_hwndSource.Handle, PasteMenuHotkeyId);

            NativeMethods.RemoveClipboardFormatListener(_hwndSource.Handle);
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }
}
