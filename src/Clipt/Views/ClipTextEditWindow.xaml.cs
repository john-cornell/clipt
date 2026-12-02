using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using Clipt.Models;

namespace Clipt.Views;

/// <summary>
/// Edits the text of one clip. Nothing changes until Save, and Save asks first. Closing with unsaved
/// edits asks too, so a stray Escape can't lose work. DialogResult true means <see cref="EditedText"/>
/// should be written back.
/// </summary>
public partial class ClipTextEditWindow : Window
{
    private readonly ClipTextEditRequest _request;
    private bool _isConfirmedClose;

    public string EditedText => EditorBox.Text;

    private bool HasChanges => !string.Equals(EditorBox.Text, _request.Text, StringComparison.Ordinal);

    public ClipTextEditWindow(ClipTextEditRequest request)
    {
        _request = request ?? throw new ArgumentNullException(nameof(request));
        InitializeComponent();

        Title = $"Clipt — Edit \"{request.ClipName}\"";
        ClipNameText.Text = request.ClipName;
        LocationText.Text = request.Location;
        LiveBanner.Visibility = request.IsLiveClipboard ? Visibility.Visible : Visibility.Collapsed;

        if (request.LostFormatNames.Count > 0)
        {
            LostFormatsText.Text =
                $"This clip also has {string.Join(", ", request.LostFormatNames)}. " +
                "Saving keeps only the plain text, so pasting into Word, Outlook etc loses any formatting.";
            LostFormatsBanner.Visibility = Visibility.Visible;
        }

        EditorBox.Text = request.Text;
        UpdateStatus();

        Loaded += (_, _) =>
        {
            EditorBox.Focus();
            EditorBox.CaretIndex = 0;
        };
    }

    private void EditorBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdateStatus();

    private void UpdateStatus()
    {
        string text = EditorBox.Text;
        int lines = text.Length == 0 ? 0 : text.Split('\n').Length;
        string counts = $"{text.Length:N0} chars · {lines:N0} line{(lines == 1 ? "" : "s")}";
        StatusText.Text = HasChanges ? counts + " · edited" : counts;
        RevertButton.IsEnabled = HasChanges;
        CommandManager.InvalidateRequerySuggested();
    }

    private void WrapCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (EditorBox is null)
            return;

        EditorBox.TextWrapping = WrapCheckBox.IsChecked == true ? TextWrapping.Wrap : TextWrapping.NoWrap;
    }

    private void RevertButton_Click(object sender, RoutedEventArgs e)
    {
        EditorBox.Text = _request.Text;
        EditorBox.Focus();
    }

    private void SaveCommand_CanExecute(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = HasChanges;

    private void SaveCommand_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        string message = $"Replace the contents of \"{_request.ClipName}\" with your edited text?";
        if (_request.IsLiveClipboard)
            message += "\n\nYour clipboard will be updated too.";
        if (_request.LostFormatNames.Count > 0)
            message += "\n\nIts formatting will be dropped, only the plain text is kept.";
        message += "\n\nThe original text can't be got back afterwards.";

        MessageBoxResult answer = MessageBox.Show(
            this,
            message,
            "Clipt — Save edit",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (answer != MessageBoxResult.Yes)
            return;

        _isConfirmedClose = true;
        DialogResult = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_isConfirmedClose || !HasChanges)
            return;

        MessageBoxResult answer = MessageBox.Show(
            this,
            "Throw away your edits? The clip stays as it was.",
            "Clipt — Discard edit",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);

        if (answer != MessageBoxResult.Yes)
            e.Cancel = true;
    }
}
