using System.Collections.Immutable;
using System.Drawing;
using System.Runtime.InteropServices;
using Clipt.Models;
using Clipt.Native;
using WinForms = System.Windows.Forms;

namespace Clipt.Services;

/// <summary>
/// The hotkey paste menu: History clips first, then each saved group's clips under the group name.
/// Picking a clip pastes it into whatever window had focus when the hotkey was pressed.
/// What happens to the clipboard is set by <see cref="PasteMenuMode"/>.
/// </summary>
public sealed class PasteMenuService
{
    private const int MaxTitleLength = 60;

    // Let the target window take focus back before Ctrl+V lands
    private static readonly TimeSpan FocusSettle = TimeSpan.FromMilliseconds(60);
    private const int FocusAttempts = 5;

    // Same tail the normal restore uses so our own clipboard writes don't land in history
    private static readonly TimeSpan SuppressTail = TimeSpan.FromMilliseconds(500);

    private readonly IClipboardHistoryService _historyService;
    private readonly IClipboardGroupService _groupService;
    private readonly IClipboardService _clipboardService;
    private readonly ISettingsService _settingsService;
    private readonly IAppLogger _logger;
    private readonly Func<nint> _hwndProvider;

    private WinForms.ContextMenuStrip? _openMenu;
    private bool _pasting;

    public PasteMenuService(
        IClipboardHistoryService historyService,
        IClipboardGroupService groupService,
        IClipboardService clipboardService,
        ISettingsService settingsService,
        IAppLogger logger,
        Func<nint> hwndProvider)
    {
        _historyService = historyService ?? throw new ArgumentNullException(nameof(historyService));
        _groupService = groupService ?? throw new ArgumentNullException(nameof(groupService));
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _hwndProvider = hwndProvider ?? throw new ArgumentNullException(nameof(hwndProvider));
    }

    /// <summary>Shows the menu at the mouse. Call on the UI thread.</summary>
    public void Show()
    {
        // A paste is mid-flight and owns the clipboard, a second one would trample it
        if (_pasting)
            return;

        _openMenu?.Close();

        nint target = NativeMethods.GetForegroundWindow();
        _logger.Info($"Paste menu: opened over {DescribeWindow(target)}.");

        WinForms.ContextMenuStrip menu = BuildMenu(target);
        _openMenu = menu;
        menu.Closed += (_, e) =>
        {
            _logger.Info($"Paste menu: closed ({e.CloseReason}), foreground now {DescribeWindow(NativeMethods.GetForegroundWindow())}.");
            if (ReferenceEquals(_openMenu, menu))
                _openMenu = null;

            // Click handlers run before Closed, so it's safe to bin the menu once this event unwinds
            menu.BeginInvoke(menu.Dispose);
        };

        // Same trick NotifyIcon uses, without it the menu gets no keyboard and won't close on an outside click
        bool tookForeground = NativeMethods.SetForegroundWindow(_hwndProvider());
        menu.Show(WinForms.Cursor.Position);
        _logger.Info($"Paste menu: shown, took foreground={tookForeground}, foreground now {DescribeWindow(NativeMethods.GetForegroundWindow())}.");
    }

    private static string DescribeWindow(nint hwnd)
    {
        if (hwnd == 0)
            return "(none)";

        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        string process;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            process = p.ProcessName;
        }
        catch (ArgumentException)
        {
            process = $"pid {pid}";
        }

        return $"0x{hwnd:X} {process} [{NativeMethods.GetClassNameSafe(hwnd)}]";
    }

    /// <summary>
    /// Puts the target window back in front. Plain SetForegroundWindow can be refused by Windows'
    /// foreground lock, so we also join the current foreground thread's input queue, which lifts it.
    /// </summary>
    private static void BringToFront(nint target)
    {
        nint foreground = NativeMethods.GetForegroundWindow();
        uint ourThread = NativeMethods.GetCurrentThreadId();
        uint foregroundThread = foreground == 0 ? 0 : NativeMethods.GetWindowThreadProcessId(foreground, out _);
        uint targetThread = NativeMethods.GetWindowThreadProcessId(target, out _);

        bool attachedForeground = foregroundThread != 0 && foregroundThread != ourThread
            && NativeMethods.AttachThreadInput(ourThread, foregroundThread, true);
        bool attachedTarget = targetThread != 0 && targetThread != ourThread && targetThread != foregroundThread
            && NativeMethods.AttachThreadInput(ourThread, targetThread, true);
        try
        {
            NativeMethods.BringWindowToTop(target);
            NativeMethods.SetForegroundWindow(target);
        }
        finally
        {
            if (attachedTarget)
                NativeMethods.AttachThreadInput(ourThread, targetThread, false);
            if (attachedForeground)
                NativeMethods.AttachThreadInput(ourThread, foregroundThread, false);
        }
    }

    private WinForms.ContextMenuStrip BuildMenu(nint target)
    {
        var menu = new WinForms.ContextMenuStrip { ShowImageMargin = false };
        PasteMenuLayout layout = _settingsService.LoadPasteMenuLayout();

        // Legacy groups have no per-clip metadata to show, they still work from the Groups tab
        List<ClipboardGroup> groups = _settingsService.LoadPasteMenuHistoryOnly()
            ? []
            : GroupsInDisplayOrder().Where(static g => g.Entries.Count > 0).ToList();

        // A lone History submenu is just an extra click, so with no groups showing it sits at the top
        bool historyInSubmenu = layout == PasteMenuLayout.AllSubmenus && groups.Count > 0;
        List<WinForms.ToolStripItem> historyItems = MakeHistoryItems(target);

        if (historyInSubmenu)
        {
            menu.Items.Add(MakeSubmenu("History", historyItems));
        }
        else
        {
            if (layout == PasteMenuLayout.OneLevel && groups.Count > 0)
                AddHeading(menu, "History");
            menu.Items.AddRange(historyItems.ToArray());
        }

        if (groups.Count == 0)
            return menu;

        // Submenus line up as one block after History, flat groups each get their own divider + heading
        if (layout != PasteMenuLayout.OneLevel)
            menu.Items.Add(new WinForms.ToolStripSeparator());

        foreach (ClipboardGroup group in groups)
        {
            List<WinForms.ToolStripItem> clipItems = MakeGroupItems(group, target);
            if (layout == PasteMenuLayout.OneLevel)
            {
                menu.Items.Add(new WinForms.ToolStripSeparator());
                AddHeading(menu, group.Name);
                menu.Items.AddRange(clipItems.ToArray());
            }
            else
            {
                menu.Items.Add(MakeSubmenu(group.Name, clipItems));
            }
        }

        return menu;
    }

    private List<WinForms.ToolStripItem> MakeHistoryItems(nint target)
    {
        IReadOnlyList<ClipboardHistoryEntry> history = _historyService.Entries;
        if (history.Count == 0)
            return [new WinForms.ToolStripMenuItem("No clips yet") { Enabled = false }];

        var items = new List<WinForms.ToolStripItem>(history.Count);
        foreach (ClipboardHistoryEntry entry in history)
        {
            string entryId = entry.Id;
            items.Add(MakeClipItem(entry.Name, entry.Summary, () => PasteHistoryEntryAsync(entryId, target)));
        }

        return items;
    }

    private List<WinForms.ToolStripItem> MakeGroupItems(ClipboardGroup group, nint target)
    {
        string groupId = group.Id;
        var items = new List<WinForms.ToolStripItem>(group.Entries.Count);
        foreach (ArchivedGroupEntryInfo entry in group.Entries)
        {
            ArchivedGroupEntryInfo clip = entry;
            items.Add(MakeClipItem(clip.Name, clip.Summary, () => PasteGroupEntryAsync(groupId, clip, target)));
        }

        return items;
    }

    private static WinForms.ToolStripMenuItem MakeSubmenu(string title, List<WinForms.ToolStripItem> items)
    {
        var submenu = new WinForms.ToolStripMenuItem(EscapeMnemonic(Shorten(title)));
        submenu.DropDownItems.AddRange(items.ToArray());
        if (submenu.DropDown is WinForms.ToolStripDropDownMenu dropDown)
            dropDown.ShowImageMargin = false;
        return submenu;
    }

    /// <summary>Ungrouped first, then each folder in order, sorted the way the Groups tab sorts them.</summary>
    private List<ClipboardGroup> GroupsInDisplayOrder()
    {
        IReadOnlyList<ClipboardGroup> groups = _groupService.Groups;
        GroupSortMode sortMode = _settingsService.LoadGroupSortMode();

        var ordered = Sort(groups.Where(static g => g.FolderId is null).ToList(), sortMode);
        foreach (ClipboardGroupFolder folder in _groupService.Folders)
            ordered.AddRange(Sort(groups.Where(g => g.FolderId == folder.Id).ToList(), sortMode));

        return ordered;
    }

    private static List<ClipboardGroup> Sort(List<ClipboardGroup> groups, GroupSortMode sortMode) => sortMode switch
    {
        GroupSortMode.Alphabetical => groups.OrderBy(static g => g.Name, StringComparer.OrdinalIgnoreCase).ToList(),
        GroupSortMode.ItemCount => groups.OrderByDescending(static g => g.EntryIds.Count).ToList(),
        GroupSortMode.DateCreated => groups.OrderByDescending(static g => g.CreatedUtc).ToList(),
        _ => groups,
    };

    private static void AddHeading(WinForms.ContextMenuStrip menu, string text)
    {
        var heading = new WinForms.ToolStripLabel(EscapeMnemonic(Shorten(text)))
        {
            Font = new Font(menu.Font, FontStyle.Bold),
        };
        menu.Items.Add(heading);
    }

    private WinForms.ToolStripMenuItem MakeClipItem(string name, string summary, Func<Task> paste)
    {
        string label = string.IsNullOrWhiteSpace(name) ? summary : name;
        var item = new WinForms.ToolStripMenuItem(EscapeMnemonic(Shorten(label)))
        {
            ToolTipText = summary,
        };
        item.Click += (_, _) => RunPaste(paste);
        return item;
    }

    private async void RunPaste(Func<Task> paste)
    {
        _pasting = true;
        try
        {
            await paste();
        }
        catch (Exception ex)
        {
            _logger.Error("Paste menu: paste failed.", ex);
        }
        finally
        {
            _pasting = false;
        }
    }

    private async Task PasteHistoryEntryAsync(string entryId, nint target)
    {
        ClipboardSnapshot? snapshot = await _historyService.RestoreAsync(entryId);
        if (snapshot is null)
        {
            _logger.Warn($"Paste menu: history entry {entryId} could not be read.");
            return;
        }

        if (_settingsService.LoadPasteMenuMode() == PasteMenuMode.PasteOnly)
        {
            await PasteOnlyAsync(snapshot.Formats, target);
            return;
        }

        await PasteAndKeepAsync(snapshot, entryId, target);
        await _historyService.PromoteAsync(entryId);
    }

    private async Task PasteGroupEntryAsync(string groupId, ArchivedGroupEntryInfo clip, nint target)
    {
        if (_settingsService.LoadPasteMenuMode() == PasteMenuMode.PasteOnly)
        {
            ImmutableArray<ClipboardFormatInfo>? formats = await _groupService.ReadGroupEntryFormatsAsync(groupId, clip.Id);
            if (formats is null)
            {
                _logger.Warn($"Paste menu: group clip {clip.Id} in group {groupId} could not be read.");
                return;
            }

            await PasteOnlyAsync(formats.Value, target);
            return;
        }

        // Same as the Groups tab's per-clip restore: the clip goes to the top of history, then onto the clipboard
        var idsBefore = _historyService.Entries.Select(static e => e.Id).ToHashSet(StringComparer.Ordinal);
        await _historyService.RestoreGroupAsync([clip.Id], GroupRestoreMode.AddToTop);

        // A good restore always adds a brand new history entry at the top. A missing blob makes it a no-op,
        // so a top we've already seen means paste nothing rather than whatever was there.
        // (Can't compare hashes, the restored copy gets a freshly worked out one that needn't match the group's)
        ClipboardHistoryEntry? top = _historyService.Entries.Count > 0 ? _historyService.Entries[0] : null;
        if (top is null || idsBefore.Contains(top.Id))
        {
            _logger.Warn($"Paste menu: group clip {clip.Id} in group {groupId} could not be restored to history.");
            return;
        }

        ClipboardSnapshot? snapshot = await _historyService.RestoreAsync(top.Id);
        if (snapshot is null)
            return;

        await PasteAndKeepAsync(snapshot, top.Id, target);
    }

    private async Task PasteAndKeepAsync(ClipboardSnapshot snapshot, string historyEntryId, nint target)
    {
        _historyService.IsSuppressed = true;
        try
        {
            ClipboardSnapshotWriter.WriteSnapshotToClipboard(_clipboardService, snapshot, _hwndProvider());
            _historyService.SetClipboardSourceHistoryEntryId(historyEntryId);
            await SendPasteAsync(target);
        }
        finally
        {
            await Task.Delay(SuppressTail);
            _historyService.IsSuppressed = false;
        }
    }

    private async Task PasteOnlyAsync(ImmutableArray<ClipboardFormatInfo> formats, nint target)
    {
        nint hwnd = _hwndProvider();
        ClipboardSnapshot previous = _clipboardService.CaptureSnapshot(hwnd);
        var clip = new ClipboardSnapshot
        {
            Timestamp = DateTime.UtcNow,
            SequenceNumber = 0,
            OwnerProcessName = "Clipt",
            OwnerProcessId = Environment.ProcessId,
            Formats = formats,
        };

        _historyService.IsSuppressed = true;
        try
        {
            ClipboardSnapshotWriter.WriteSnapshotToClipboard(_clipboardService, clip, hwnd);
            await SendPasteAsync(target);

            // Apps read the clipboard after they get Ctrl+V, not during, so wait (user-set) before putting the old clipboard back
            await Task.Delay(_settingsService.LoadPasteOnlyGraceMs());
            PutClipboardBack(previous, hwnd);
        }
        finally
        {
            await Task.Delay(SuppressTail);
            _historyService.IsSuppressed = false;
        }
    }

    /// <summary>Writes back every format of the earlier clipboard, not just text, so it really is left as it was.</summary>
    private void PutClipboardBack(ClipboardSnapshot previous, nint hwnd)
    {
        // Skip GDI handles (can't be rebuilt from bytes) and anything the capture cap truncated
        var formats = previous.Formats
            .Where(f => f.RawData.Length > 0
                && f.RawData.Length >= f.DataSize
                && !ClipboardConstants.IsGdiHandleFormat(f.FormatId))
            .Select(f => (f.FormatId, f.RawData))
            .ToList();

        if (formats.Count > 0)
            _clipboardService.SetMultipleClipboardData(formats, hwnd);
        else
            _clipboardService.ClearClipboard(hwnd);
    }

    private async Task SendPasteAsync(nint target)
    {
        if (target == 0 || !NativeMethods.IsWindow(target))
        {
            _logger.Warn("Paste menu: the window to paste into has gone, not pasting.");
            return;
        }

        // Retry a few times, focus changes land asynchronously and some apps take a moment
        bool focused = false;
        for (int attempt = 1; attempt <= FocusAttempts && !focused; attempt++)
        {
            BringToFront(target);
            await Task.Delay(FocusSettle);
            focused = NativeMethods.GetForegroundWindow() == target;
            _logger.Info($"Paste menu: focus attempt {attempt} on {DescribeWindow(target)}, foreground now {DescribeWindow(NativeMethods.GetForegroundWindow())}.");
        }

        // Sending Ctrl+V to whatever else has focus could paste somewhere you didn't mean
        if (!focused)
        {
            _logger.Warn($"Paste menu: couldn't get {DescribeWindow(target)} back in front, not pasting.");
            return;
        }

        NativeMethods.INPUT[] inputs =
        [
            Key(NativeMethods.VK_CONTROL, keyUp: false),
            Key(NativeMethods.VK_V, keyUp: false),
            Key(NativeMethods.VK_V, keyUp: true),
            Key(NativeMethods.VK_CONTROL, keyUp: true),
        ];

        uint sent = NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
        if (sent != inputs.Length)
            _logger.Warn($"Paste menu: SendInput sent {sent} of {inputs.Length} key events (error {Marshal.GetLastPInvokeError()}).");
        else
            _logger.Info("Paste menu: Ctrl+V sent.");
    }

    private static NativeMethods.INPUT Key(ushort virtualKey, bool keyUp) => new()
    {
        Type = NativeMethods.INPUT_KEYBOARD,
        U = new NativeMethods.InputUnion
        {
            Ki = new NativeMethods.KEYBDINPUT
            {
                WVk = virtualKey,

                // Apps like WezTerm match keys by hardware scan code, so a key event without one doesn't count as Ctrl+V
                WScan = (ushort)NativeMethods.MapVirtualKey(virtualKey, NativeMethods.MAPVK_VK_TO_VSC),
                DwFlags = keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0,
            },
        },
    };

    private static string Shorten(string text)
    {
        string oneLine = string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return oneLine.Length <= MaxTitleLength ? oneLine : oneLine[..(MaxTitleLength - 1)] + "…";
    }

    // A lone & in a WinForms menu turns the next letter into an underlined shortcut
    private static string EscapeMnemonic(string text) => text.Replace("&", "&&");
}
