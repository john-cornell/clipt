using System.Net.Http;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using Clipt.Models;

namespace Clipt.Services.Sync;

/// <summary>
/// Lists every group the sync server has history for, including deleted ones, and puts a chosen
/// version back. Nothing changes until Restore is confirmed, and the version being replaced stays in
/// history so a restore can itself be undone.
/// </summary>
public partial class GroupSyncRestoreWindow : Window
{
    private readonly IGroupSyncService _syncService;
    private int _previewRequest;

    public GroupSyncRestoreWindow(IGroupSyncService syncService)
    {
        _syncService = syncService ?? throw new ArgumentNullException(nameof(syncService));
        InitializeComponent();
        Loaded += async (_, _) => await LoadGroupsAsync(selectGroupId: null);
    }

    private async Task LoadGroupsAsync(string? selectGroupId)
    {
        StatusText.Text = "Loading from the sync server…";
        try
        {
            IReadOnlyList<GroupSyncRestorableGroup> groups = await _syncService.GetRestorableGroupsAsync();
            List<GroupRow> rows = groups.Select(static g => new GroupRow(g)).ToList();
            GroupsList.ItemsSource = rows;
            StatusText.Text = rows.Count == 0
                ? "The server has no saved versions yet."
                : "Pick a group, then a version. Deleted groups are listed first.";

            GroupRow? select = rows.FirstOrDefault(r => r.Group.Id == selectGroupId);
            if (select is not null)
                GroupsList.SelectedItem = select;
        }
        catch (Exception ex)
        {
            StatusText.Text = Describe(ex);
        }
    }

    private void GroupsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ClearPreview();
        VersionsList.ItemsSource = GroupsList.SelectedItem is GroupRow row
            ? row.Group.VersionsNewestFirst.Select((v, i) => new VersionRow(v, isNewest: i == 0)).ToList()
            : null;
    }

    private async void VersionsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ClearPreview();
        if (GroupsList.SelectedItem is not GroupRow group || VersionsList.SelectedItem is not VersionRow version)
            return;

        int request = ++_previewRequest;
        PreviewName.Text = "Loading…";
        try
        {
            GroupSyncVersionPreview preview = await _syncService.PreviewVersionAsync(group.Group.Id, version.Info.Version);
            if (request != _previewRequest)
                return;

            PreviewName.Text = preview.Name;
            PreviewClips.Text = preview.ClipNames.Count == 0
                ? "(no clips)"
                : $"{preview.ClipNames.Count} clip{(preview.ClipNames.Count == 1 ? "" : "s")}:\n" +
                  string.Join("\n", preview.ClipNames.Select(static n => "• " + n));

            // The live version is already what every device has, putting it back would change nothing
            RestoreButton.IsEnabled = !version.IsLiveCopy;
        }
        catch (Exception ex)
        {
            if (request != _previewRequest)
                return;

            PreviewName.Text = string.Empty;
            PreviewClips.Text = Describe(ex);
        }
    }

    private async void RestoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (GroupsList.SelectedItem is not GroupRow group || VersionsList.SelectedItem is not VersionRow version)
            return;

        string what = group.Group.IsOnThisPc
            ? $"Replace \"{PreviewName.Text}\" with the version from {version.When}?"
            : $"Bring back the deleted group \"{PreviewName.Text}\" as it was on {version.When}?";

        MessageBoxResult answer = MessageBox.Show(
            this,
            what + "\n\nThis changes it on this PC and on your other devices at their next sync. " +
            "The version it replaces stays in the history, so you can undo this here.",
            "Clipt — Restore group",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (answer != MessageBoxResult.Yes)
            return;

        RestoreButton.IsEnabled = false;
        StatusText.Text = "Restoring…";
        try
        {
            await _syncService.RestoreVersionAsync(group.Group.Id, version.Info.Version);
            await LoadGroupsAsync(group.Group.Id);
            StatusText.Text = $"Restored \"{PreviewName.Text}\".";
        }
        catch (Exception ex)
        {
            StatusText.Text = Describe(ex);
        }
    }

    private void ClearPreview()
    {
        _previewRequest++;
        PreviewName.Text = string.Empty;
        PreviewClips.Text = string.Empty;
        RestoreButton.IsEnabled = false;
    }

    private static string Describe(Exception ex) => ex switch
    {
        GroupSyncServerOutdatedException => ex.Message,
        GroupSyncConflictException => "Another device changed this group just now. Close and reopen this window, then try again.",
        CryptographicException => "This version can't be decrypted with your passphrase.",
        HttpRequestException => $"Couldn't reach the sync server ({ex.Message}).",
        InvalidOperationException => ex.Message,
        _ => $"Something went wrong: {ex.Message}",
    };

    private sealed class GroupRow(GroupSyncRestorableGroup group)
    {
        public GroupSyncRestorableGroup Group { get; } = group;
        public string Name => Group.Name;

        public string Detail
        {
            get
            {
                string state = Group.VersionsNewestFirst[0].Deleted
                    ? "deleted"
                    : Group.IsOnThisPc ? "on this PC" : "not on this PC yet";
                int count = Group.VersionsNewestFirst.Count;
                return $"{state} · {count} version{(count == 1 ? "" : "s")}";
            }
        }
    }

    private sealed class VersionRow(GroupSyncVersionInfo info, bool isNewest)
    {
        public GroupSyncVersionInfo Info { get; } = info;

        /// <summary>The newest version of a group that isn't deleted is the one every device already has.</summary>
        public bool IsLiveCopy { get; } = isNewest && !info.Deleted;

        public string When => Info.UpdatedUtc == DateTime.MinValue
            ? $"Version {Info.Version}"
            : Info.UpdatedUtc.ToLocalTime().ToString("d MMM yyyy, h:mm tt");

        public string Detail =>
            (Info.Deleted ? "deleted, restoring brings back what it held" : IsLiveCopy ? "current" : "earlier version")
            + " · " + Formatting.FormatDataSize(Info.SizeBytes);
    }
}
