using System.Diagnostics;
using System.IO;
using Clipt.Models;
using Microsoft.Win32;

namespace Clipt.Services;

public sealed class SettingsService : ISettingsService
{
    private const string RegistryKeyPath = @"SOFTWARE\Clipt";
    private const string StartupModeValueName = "StartupMode";
    private const string MaxHistoryEntriesValueName = "MaxHistoryEntries";
    private const string MaxHistorySizeBytesValueName = "MaxHistorySizeBytes";
    private const string HistorySizeOverflowModeValueName = "HistorySizeOverflowMode";
    private const string MaxClipboardFormatCaptureBytesValueName = "MaxClipboardFormatCaptureBytes";
    private const string ClipboardFormatOversizeModeValueName = "ClipboardFormatOversizeMode";
    private const string PurgeHistoryOnStartupValueName = "PurgeHistoryOnStartup";
    private const string ClearClipboardWhenClearingHistoryValueName = "ClearClipboardWhenClearingHistory";
    private const string ShowPluginsTrayTabValueName = "ShowPluginsTrayTab";
    private const string ShowBlockerTrayTabValueName = "ShowBlockerTrayTab";
    private const string HiddenPluginTrayTabIdsValueName = "HiddenPluginTrayTabIds";
    private const string LegacyShowDebugTrayTabValueName = "ShowDebugTrayTab";
    private const string DisabledPluginsValueName = "DisabledPlugins";
    private const string DisabledHistoryTypesValueName = "DisabledHistoryTypes";
    private const string RunRegistryKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedRunKeyPath =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string RunValueName = "Clipt";

    /// <summary>
    /// 12-byte "enabled" marker under StartupApproved\Run (same pattern Task Manager uses when enabling an item).
    /// </summary>
    private static readonly byte[] StartupApprovedEnabledBytes =
        [0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
    private const string LogLevelValueName = "LogLevel";
    private const string GroupSortModeValueName = "GroupSortMode";
    private const string GroupsUngroupedCollapsedValueName = "GroupsUngroupedCollapsed";
    private const string PasteMenuHistoryOnlyValueName = "PasteMenuHistoryOnly";
    private const string PasteMenuModeValueName = "PasteMenuMode";
    private const string PasteMenuLayoutValueName = "PasteMenuLayout";
    private const string PasteMenuHotkeyModifiersValueName = "PasteMenuHotkeyModifiers";
    private const string PasteMenuHotkeyKeyValueName = "PasteMenuHotkeyKey";
    private const string PasteOnlyGraceMsValueName = "PasteOnlyGraceMs";
    public const int DefaultPasteOnlyGraceMs = 400;
    public const int MinPasteOnlyGraceMs = 50;
    public const int MaxPasteOnlyGraceMs = 10_000;
    private const int DefaultMaxHistoryEntries = 10;
    private const long DefaultMaxHistorySizeBytes = 100L * 1024 * 1024;
    private const long DefaultMaxClipboardFormatCaptureBytes = int.MaxValue;

    public StartupMode LoadStartupMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(StartupModeValueName) is string value
                && Enum.TryParse<StartupMode>(value, ignoreCase: false, out var mode)
                && Enum.IsDefined(mode))
            {
                return mode;
            }
        }
        catch (System.Security.SecurityException)
        {
        }
        catch (IOException)
        {
        }

        return StartupMode.FullWindow;
    }

    public void SaveStartupMode(StartupMode mode)
    {
        if (!Enum.IsDefined(mode))
            mode = StartupMode.FullWindow;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(StartupModeValueName, mode.ToString(), RegistryValueKind.String);
        }
        catch (System.Security.SecurityException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public int LoadMaxHistoryEntries()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(MaxHistoryEntriesValueName) is int intVal && intVal > 0)
                return intVal;

            if (key?.GetValue(MaxHistoryEntriesValueName) is string strVal
                && int.TryParse(strVal, out int parsed) && parsed > 0)
                return parsed;
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return DefaultMaxHistoryEntries;
    }

    public void SaveMaxHistoryEntries(int count)
    {
        if (count < 1)
            count = DefaultMaxHistoryEntries;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(MaxHistoryEntriesValueName, count, RegistryValueKind.DWord);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    public long LoadMaxHistorySizeBytes()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            object? raw = key?.GetValue(MaxHistorySizeBytesValueName);

            if (raw is long longVal)
                return longVal >= 0 ? longVal : DefaultMaxHistorySizeBytes;

            if (raw is int intVal)
                return intVal >= 0 ? intVal : DefaultMaxHistorySizeBytes;

            if (raw is string strVal && long.TryParse(strVal, out long parsed))
                return parsed >= 0 ? parsed : DefaultMaxHistorySizeBytes;
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return DefaultMaxHistorySizeBytes;
    }

    public void SaveMaxHistorySizeBytes(long bytes)
    {
        if (bytes < 0)
            bytes = DefaultMaxHistorySizeBytes;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(MaxHistorySizeBytesValueName, bytes.ToString(), RegistryValueKind.String);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    public HistorySizeOverflowMode LoadHistorySizeOverflowMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(HistorySizeOverflowModeValueName) is string value
                && Enum.TryParse<HistorySizeOverflowMode>(value, ignoreCase: true, out var mode)
                && Enum.IsDefined(mode))
            {
                return mode;
            }
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return HistorySizeOverflowMode.TrimOldest;
    }

    public void SaveHistorySizeOverflowMode(HistorySizeOverflowMode mode)
    {
        if (!Enum.IsDefined(mode))
            mode = HistorySizeOverflowMode.TrimOldest;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(HistorySizeOverflowModeValueName, mode.ToString(), RegistryValueKind.String);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    public long LoadMaxClipboardFormatCaptureBytes()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            object? raw = key?.GetValue(MaxClipboardFormatCaptureBytesValueName);

            if (raw is long longVal && longVal > 0)
                return Math.Min(longVal, int.MaxValue);

            if (raw is int intVal && intVal > 0)
                return Math.Min(intVal, (long)int.MaxValue);

            if (raw is string strVal && long.TryParse(strVal, out long parsed) && parsed > 0)
                return Math.Min(parsed, int.MaxValue);
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return DefaultMaxClipboardFormatCaptureBytes;
    }

    public void SaveMaxClipboardFormatCaptureBytes(long bytes)
    {
        if (bytes <= 0)
            bytes = DefaultMaxClipboardFormatCaptureBytes;
        else
            bytes = Math.Clamp(bytes, 1024L, int.MaxValue);

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(MaxClipboardFormatCaptureBytesValueName, bytes.ToString(), RegistryValueKind.String);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    public ClipboardFormatOversizeMode LoadClipboardFormatOversizeMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(ClipboardFormatOversizeModeValueName) is string value
                && !string.IsNullOrWhiteSpace(value))
            {
                string trimmed = value.Trim();
                if (string.Equals(trimmed, "CaptureFull", StringComparison.OrdinalIgnoreCase))
                    return ClipboardFormatOversizeMode.TruncateToCap;

                if (Enum.TryParse<ClipboardFormatOversizeMode>(trimmed, ignoreCase: true, out var mode)
                    && Enum.IsDefined(mode))
                {
                    return mode;
                }
            }
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return ClipboardFormatOversizeMode.TruncateToCap;
    }

    public void SaveClipboardFormatOversizeMode(ClipboardFormatOversizeMode mode)
    {
        if (!Enum.IsDefined(mode))
            mode = ClipboardFormatOversizeMode.TruncateToCap;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(ClipboardFormatOversizeModeValueName, mode.ToString(), RegistryValueKind.String);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    public bool LoadPurgeHistoryOnStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(PurgeHistoryOnStartupValueName) is int intVal)
                return intVal != 0;
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return false;
    }

    public void SavePurgeHistoryOnStartup(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(PurgeHistoryOnStartupValueName, enabled ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    public bool LoadClearClipboardWhenClearingHistory()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(ClearClipboardWhenClearingHistoryValueName) is int intVal)
                return intVal != 0;
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return false;
    }

    public void SaveClearClipboardWhenClearingHistory(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(ClearClipboardWhenClearingHistoryValueName, enabled ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    public bool LoadShowPluginsTrayTab() => LoadBoolSetting(ShowPluginsTrayTabValueName, defaultValue: true);

    public void SaveShowPluginsTrayTab(bool show) => SaveBoolSetting(ShowPluginsTrayTabValueName, show);

    public bool LoadShowBlockerTrayTab() => IsPluginTrayTabVisible(PluginKnownIds.OwnerBlocker);

    public void SaveShowBlockerTrayTab(bool show) =>
        SetPluginTrayTabVisible(PluginKnownIds.OwnerBlocker, show);

    public bool IsPluginTrayTabVisible(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return true;

        if (LoadHiddenPluginTrayTabIds().Contains(pluginId))
            return false;

        if (!string.Equals(pluginId, PluginKnownIds.OwnerBlocker, StringComparison.OrdinalIgnoreCase))
            return true;

        bool? blocker = LoadOptionalBoolSetting(ShowBlockerTrayTabValueName);
        if (blocker.HasValue)
            return blocker.Value;

        bool? legacyDebug = LoadOptionalBoolSetting(LegacyShowDebugTrayTabValueName);
        return legacyDebug ?? true;
    }

    public void SetPluginTrayTabVisible(string pluginId, bool visible)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return;

        var hidden = new HashSet<string>(LoadHiddenPluginTrayTabIds(), StringComparer.OrdinalIgnoreCase);
        if (visible)
            hidden.Remove(pluginId);
        else
            hidden.Add(pluginId);

        SaveHiddenPluginTrayTabIds(hidden);

        if (string.Equals(pluginId, PluginKnownIds.OwnerBlocker, StringComparison.OrdinalIgnoreCase))
            SaveBoolSetting(ShowBlockerTrayTabValueName, visible);
    }

    public bool LoadPluginEnabled(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return true;
        return !LoadDisabledPluginIdsSet().Contains(pluginId);
    }

    public void SavePluginEnabled(string pluginId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return;
        var disabled = new HashSet<string>(LoadDisabledPluginIdsSet(), StringComparer.OrdinalIgnoreCase);
        if (enabled)
            disabled.Remove(pluginId);
        else
            disabled.Add(pluginId);
        SaveDisabledPluginIdsSet(disabled);
    }

    private HashSet<string> LoadDisabledPluginIdsSet()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(DisabledPluginsValueName) is string raw && !string.IsNullOrWhiteSpace(raw))
                return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }
        return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private void SaveDisabledPluginIdsSet(IReadOnlySet<string> disabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            if (disabled.Count == 0)
                key.DeleteValue(DisabledPluginsValueName, throwOnMissingValue: false);
            else
                key.SetValue(
                    DisabledPluginsValueName,
                    string.Join(",", disabled.OrderBy(id => id, StringComparer.OrdinalIgnoreCase)),
                    RegistryValueKind.String);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    private HashSet<string> LoadHiddenPluginTrayTabIds()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(HiddenPluginTrayTabIdsValueName) is string raw
                && !string.IsNullOrWhiteSpace(raw))
            {
                return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private void SaveHiddenPluginTrayTabIds(IReadOnlySet<string> hidden)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            if (hidden.Count == 0)
                key.DeleteValue(HiddenPluginTrayTabIdsValueName, throwOnMissingValue: false);
            else
            {
                key.SetValue(
                    HiddenPluginTrayTabIdsValueName,
                    string.Join(",", hidden.OrderBy(id => id, StringComparer.OrdinalIgnoreCase)),
                    RegistryValueKind.String);
            }
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    public IReadOnlySet<ContentType> LoadDisabledHistoryTypes()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(DisabledHistoryTypesValueName) is string raw
                && !string.IsNullOrWhiteSpace(raw))
            {
                var result = new HashSet<ContentType>();
                foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (Enum.TryParse<ContentType>(part, ignoreCase: false, out var ct)
                        && Enum.IsDefined(ct)
                        && ct != ContentType.Empty)
                    {
                        result.Add(ct);
                    }
                }

                return result;
            }
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return new HashSet<ContentType>();
    }

    public void SaveDisabledHistoryTypes(IReadOnlySet<ContentType> disabled)
    {
        ArgumentNullException.ThrowIfNull(disabled);

        string value = string.Join(",", disabled
            .Where(ct => ct != ContentType.Empty && Enum.IsDefined(ct))
            .OrderBy(ct => (int)ct)
            .Select(ct => ct.ToString()));

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(DisabledHistoryTypesValueName, value, RegistryValueKind.String);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    public bool LoadRunOnStartup()
    {
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath);
            if (runKey?.GetValue(RunValueName) is not string runCommand || string.IsNullOrWhiteSpace(runCommand))
                return false;

            using var approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath);
            if (approvedKey?.GetValue(RunValueName) is not byte[] bin || bin.Length == 0)
                return true;

            return IsStartupApprovedEnabled(bin[0]);
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return false;
    }

    public bool SaveRunOnStartup(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                using (var runKey = Registry.CurrentUser.CreateSubKey(RunRegistryKeyPath))
                    runKey.DeleteValue(RunValueName, throwOnMissingValue: false);

                using (var approvedKey = Registry.CurrentUser.CreateSubKey(StartupApprovedRunKeyPath))
                    approvedKey.DeleteValue(RunValueName, throwOnMissingValue: false);

                return true;
            }

            string? exePath = GetStartupExecutablePath();
            if (string.IsNullOrEmpty(exePath))
                return false;

            using (var runKey = Registry.CurrentUser.CreateSubKey(RunRegistryKeyPath))
                runKey.SetValue(RunValueName, $"\"{exePath}\"", RegistryValueKind.String);

            using (var approvedKey = Registry.CurrentUser.CreateSubKey(StartupApprovedRunKeyPath))
                approvedKey.SetValue(RunValueName, StartupApprovedEnabledBytes, RegistryValueKind.Binary);

            return true;
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }

        return false;
    }

    private static bool IsStartupApprovedEnabled(byte status) =>
        status is 0x02 or 0x06 or 0x08;

    /// <summary>
    /// Resolves the .exe to register for logon. Avoids registering dotnet.exe when developing with <c>dotnet run</c>.
    /// </summary>
    private static string? GetStartupExecutablePath()
    {
        if (IsUsableHostExecutable(Environment.ProcessPath))
            return Environment.ProcessPath;

        try
        {
            string? main = Process.GetCurrentProcess().MainModule?.FileName;
            if (IsUsableHostExecutable(main))
                return main;
        }
        catch (System.ComponentModel.Win32Exception) { }
        catch (InvalidOperationException) { }

        string[] argv = Environment.GetCommandLineArgs();
        if (argv.Length > 0 && !string.IsNullOrEmpty(argv[0]))
        {
            try
            {
                string expanded = Environment.ExpandEnvironmentVariables(argv[0]);
                string full = Path.GetFullPath(expanded);
                if (IsUsableHostExecutable(full))
                    return full;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (NotSupportedException) { }
        }

        return null;
    }

    private static bool IsUsableHostExecutable(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;

        try
        {
            if (!File.Exists(path))
                return false;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }

        if (string.Equals(Path.GetFileName(path), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return false;

        return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    public AppLogLevel LoadLogLevel()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(LogLevelValueName) is string value
                && Enum.TryParse<AppLogLevel>(value, ignoreCase: true, out var level)
                && Enum.IsDefined(level))
            {
                return level;
            }
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return AppLogLevel.Off;
    }

    public void SaveLogLevel(AppLogLevel level)
    {
        if (!Enum.IsDefined(level))
            level = AppLogLevel.Off;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(LogLevelValueName, level.ToString(), RegistryValueKind.String);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    public GroupSortMode LoadGroupSortMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(GroupSortModeValueName) is string value
                && Enum.TryParse<GroupSortMode>(value, ignoreCase: true, out var mode)
                && Enum.IsDefined(mode))
            {
                return mode;
            }
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return GroupSortMode.DateCreated;
    }

    public void SaveGroupSortMode(GroupSortMode mode)
    {
        if (!Enum.IsDefined(mode))
            mode = GroupSortMode.DateCreated;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(GroupSortModeValueName, mode.ToString(), RegistryValueKind.String);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    private const string TrayPopupWidthValueName = "TrayPopupWidth";
    private const string TrayPopupHeightValueName = "TrayPopupHeight";
    private const double DefaultTrayPopupWidth = 460;
    private const double DefaultTrayPopupHeight = 520;

    public bool LoadGroupsUngroupedCollapsed() => LoadBoolSetting(GroupsUngroupedCollapsedValueName, defaultValue: false);

    public void SaveGroupsUngroupedCollapsed(bool collapsed) => SaveBoolSetting(GroupsUngroupedCollapsedValueName, collapsed);

    public bool LoadPasteMenuHistoryOnly() => LoadBoolSetting(PasteMenuHistoryOnlyValueName, defaultValue: false);

    public void SavePasteMenuHistoryOnly(bool historyOnly) => SaveBoolSetting(PasteMenuHistoryOnlyValueName, historyOnly);

    public PasteMenuMode LoadPasteMenuMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(PasteMenuModeValueName) is string value
                && Enum.TryParse<PasteMenuMode>(value, ignoreCase: true, out var mode)
                && Enum.IsDefined(mode))
            {
                return mode;
            }
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return PasteMenuMode.PasteAndKeep;
    }

    public PasteMenuLayout LoadPasteMenuLayout()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(PasteMenuLayoutValueName) is string value
                && Enum.TryParse<PasteMenuLayout>(value, ignoreCase: true, out var layout)
                && Enum.IsDefined(layout))
            {
                return layout;
            }
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return PasteMenuLayout.AllSubmenus;
    }

    public void SavePasteMenuLayout(PasteMenuLayout layout)
    {
        if (!Enum.IsDefined(layout))
            layout = PasteMenuLayout.AllSubmenus;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(PasteMenuLayoutValueName, layout.ToString(), RegistryValueKind.String);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    public PasteMenuHotkey LoadPasteMenuHotkey()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(PasteMenuHotkeyModifiersValueName) is int modifiers
                && key.GetValue(PasteMenuHotkeyKeyValueName) is int virtualKey)
            {
                var hotkey = new PasteMenuHotkey((uint)modifiers, (uint)virtualKey);
                if (hotkey.IsValid)
                    return hotkey;
            }
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return PasteMenuHotkey.Default;
    }

    public void SavePasteMenuHotkey(PasteMenuHotkey hotkey)
    {
        ArgumentNullException.ThrowIfNull(hotkey);
        if (!hotkey.IsValid)
            hotkey = PasteMenuHotkey.Default;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(PasteMenuHotkeyModifiersValueName, (int)hotkey.Modifiers, RegistryValueKind.DWord);
            key.SetValue(PasteMenuHotkeyKeyValueName, (int)hotkey.VirtualKey, RegistryValueKind.DWord);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    public int LoadPasteOnlyGraceMs()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(PasteOnlyGraceMsValueName) is int ms
                && ms >= MinPasteOnlyGraceMs && ms <= MaxPasteOnlyGraceMs)
            {
                return ms;
            }
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return DefaultPasteOnlyGraceMs;
    }

    public void SavePasteOnlyGraceMs(int milliseconds)
    {
        int clamped = Math.Clamp(milliseconds, MinPasteOnlyGraceMs, MaxPasteOnlyGraceMs);
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(PasteOnlyGraceMsValueName, clamped, RegistryValueKind.DWord);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void SavePasteMenuMode(PasteMenuMode mode)
    {
        if (!Enum.IsDefined(mode))
            mode = PasteMenuMode.PasteAndKeep;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(PasteMenuModeValueName, mode.ToString(), RegistryValueKind.String);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    public (double Width, double Height) LoadTrayPopupSize()
    {
        double width = DefaultTrayPopupWidth;
        double height = DefaultTrayPopupHeight;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(TrayPopupWidthValueName) is int w && w >= 360 && w <= 1600)
                width = w;
            if (key?.GetValue(TrayPopupHeightValueName) is int h && h >= 360 && h <= 1400)
                height = h;
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return (width, height);
    }

    public void SaveTrayPopupSize(double width, double height)
    {
        if (width < 360 || height < 360)
            return;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(TrayPopupWidthValueName, (int)Math.Round(width), RegistryValueKind.DWord);
            key.SetValue(TrayPopupHeightValueName, (int)Math.Round(height), RegistryValueKind.DWord);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    private const string GroupSyncServerUrlValueName = "GroupSyncServerUrl";
    private const string GroupSyncTokenValueName = "GroupSyncToken";
    private const string GroupSyncEnabledValueName = "GroupSyncEnabled";

    public string? LoadGroupSyncServerUrl() => LoadStringSetting(GroupSyncServerUrlValueName);

    public void SaveGroupSyncServerUrl(string? url) => SaveStringSetting(GroupSyncServerUrlValueName, url);

    public string? LoadGroupSyncToken() => LoadStringSetting(GroupSyncTokenValueName);

    public void SaveGroupSyncToken(string? token) => SaveStringSetting(GroupSyncTokenValueName, token);

    public bool LoadGroupSyncEnabled() => LoadBoolSetting(GroupSyncEnabledValueName, defaultValue: false);

    public void SaveGroupSyncEnabled(bool enabled) => SaveBoolSetting(GroupSyncEnabledValueName, enabled);

    private static string? LoadStringSetting(string valueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            return key?.GetValue(valueName) as string;
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return null;
    }

    private static void SaveStringSetting(string valueName, string? value)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            if (string.IsNullOrEmpty(value))
                key.DeleteValue(valueName, throwOnMissingValue: false);
            else
                key.SetValue(valueName, value, RegistryValueKind.String);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool LoadBoolSetting(string valueName, bool defaultValue)
    {
        return LoadOptionalBoolSetting(valueName) ?? defaultValue;
    }

    private static bool? LoadOptionalBoolSetting(string valueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(valueName) is int intVal)
                return intVal != 0;
        }
        catch (System.Security.SecurityException) { }
        catch (IOException) { }

        return null;
    }

    private static void SaveBoolSetting(string valueName, bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue(valueName, enabled ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
    }
}
