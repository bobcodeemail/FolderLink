using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace MklinkGui;

public sealed class CreatedLinkItem
{
    public required string LinkPath { get; init; }
    public required string TargetPath { get; init; }
    public required string Flag { get; init; }
    public required string ModeLabel { get; init; }
    public string TargetSummary => $"[{ModeLabel}] {Flag}  ->  {TargetPath}";
}

public partial class MainWindow : Window
{
    private readonly ObservableCollection<CreatedLinkItem> _history = [];
    private bool _linkNameEditedManually;
    private bool _updatingLinkNameProgrammatically;
    private bool _isBusy;
    private readonly bool _isAdmin;
    private CancellationTokenSource? _cts;

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public MainWindow()
    {
        InitializeComponent();

        HistoryList.ItemsSource = _history;
        _isAdmin = MklinkService.IsRunningAsAdministrator();

        if (_isAdmin)
        {
            AdminBadgeText.Text = "Administrator";
            AdminBadgeText.Foreground = (Brush)FindResource("SuccessGreen");
            AdminDot.Fill = (Brush)FindResource("SuccessGreen");
        }

        UpdateModeLabels();
        UpdateUiState();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        EnableDarkTitleBar();
    }

    private void EnableDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
                return;

            int useDarkMode = 1;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDarkMode, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref useDarkMode, sizeof(int));
            }
        }
        catch
        {
            // Ignore on older Windows versions that do not support DWM dark mode
        }
    }

    private LinkType SelectedLinkType =>
        SymlinkRadio.IsChecked == true ? LinkType.SymbolicLink : LinkType.Junction;

    private OperationMode SelectedMode =>
        LinkOnlyRadio.IsChecked == true ? OperationMode.LinkOnly : OperationMode.MoveAndLink;

    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;

        UpdateModeLabels();
        UpdateUiState();
    }

    private void UpdateModeLabels()
    {
        if (SelectedMode == OperationMode.MoveAndLink)
        {
            SourceTitleText.Text = "Source folder to move & replace with a link";
            SourceSubtitleText.Text = "Its contents will be moved to the destination, and a link will be created here in its place. Drag and drop supported.";
            DestTitleText.Text = "Destination parent folder (New home)";
            DestSubtitleText.Text = "Choose the parent folder where the moved folder will live (e.g. D:\\Games).";
            FolderNameTitleText.Text = "Folder name at destination";
            CreateLinkButton.Content = "Move & Create Link";
            CreateAdminButton.Content = "Move & Link as Admin";
        }
        else
        {
            SourceTitleText.Text = "Folder you want to link (Source / Target)";
            SourceSubtitleText.Text = "The existing folder whose contents you want to appear at the destination. Drag and drop supported.";
            DestTitleText.Text = "Destination folder (Where the link will be placed)";
            DestSubtitleText.Text = "Choose the parent folder where the new linked folder will be created.";
            FolderNameTitleText.Text = "Link folder name";
            CreateLinkButton.Content = "Create Link";
            CreateAdminButton.Content = "Create as Administrator";
        }
    }

    private void BrowseSource_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = SelectedMode == OperationMode.MoveAndLink
                ? "Choose the source folder to move and replace with a link"
                : "Choose the existing folder you want to link to",
            Multiselect = false
        };

        if (Directory.Exists(SourceFolderBox.Text))
            dialog.InitialDirectory = SourceFolderBox.Text;

        if (dialog.ShowDialog(this) == true)
        {
            SourceFolderBox.Text = dialog.FolderName;
            AutoFillLinkName(dialog.FolderName);
        }
    }

    private void BrowseDestination_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = SelectedMode == OperationMode.MoveAndLink
                ? "Choose the destination parent folder (new home)"
                : "Choose the destination folder where the link will be created",
            Multiselect = false
        };

        if (Directory.Exists(DestinationFolderBox.Text))
            dialog.InitialDirectory = DestinationFolderBox.Text;

        if (dialog.ShowDialog(this) == true)
        {
            DestinationFolderBox.Text = dialog.FolderName;
        }
    }

    private void FolderBox_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths is { Length: > 0 } && Directory.Exists(paths[0]))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
                return;
            }
        }

        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    private void SourceFolderBox_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths && Directory.Exists(paths[0]))
        {
            SourceFolderBox.Text = paths[0];
            AutoFillLinkName(paths[0]);
        }
    }

    private void DestinationFolderBox_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths && Directory.Exists(paths[0]))
        {
            DestinationFolderBox.Text = paths[0];
        }
    }

    private void AutoFillLinkName(string sourcePath)
    {
        if (_linkNameEditedManually && !string.IsNullOrWhiteSpace(LinkNameBox.Text))
            return;

        var suggested = MklinkService.SuggestFolderName(sourcePath);
        if (!string.IsNullOrWhiteSpace(suggested))
        {
            _updatingLinkNameProgrammatically = true;
            LinkNameBox.Text = suggested;
            _updatingLinkNameProgrammatically = false;
        }
    }

    private void Input_Changed(object sender, TextChangedEventArgs e)
    {
        if (sender == SourceFolderBox)
        {
            AutoFillLinkName(SourceFolderBox.Text);
        }

        UpdateUiState();
    }

    private void LinkNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_updatingLinkNameProgrammatically)
        {
            _linkNameEditedManually = !string.IsNullOrWhiteSpace(LinkNameBox.Text);
        }

        UpdateUiState();
    }

    private void LinkType_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
            UpdateUiState();
    }

    private void UpdateUiState()
    {
        if (!IsLoaded && CommandPreviewBox is null)
            return;

        var source = SourceFolderBox.Text;
        var dest = DestinationFolderBox.Text;
        var folderName = LinkNameBox.Text;
        var linkType = SelectedLinkType;
        var mode = SelectedMode;

        var validation = MklinkService.Validate(source, dest, folderName, linkType, mode);

        var previewLinkPath = validation.LinkPath;
        var previewTargetPath = validation.TargetPath;

        if (string.IsNullOrWhiteSpace(previewLinkPath) || string.IsNullOrWhiteSpace(previewTargetPath))
        {
            var cleanSource = MklinkService.NormalizeFolderPath(source);
            var cleanDest = MklinkService.NormalizeFolderPath(dest);
            var cleanName = folderName.Trim();
            var combinedDest = string.Empty;
            if (!string.IsNullOrWhiteSpace(cleanDest) && !string.IsNullOrWhiteSpace(cleanName))
            {
                try { combinedDest = Path.Combine(cleanDest, cleanName); } catch { combinedDest = string.Empty; }
            }

            if (mode == OperationMode.MoveAndLink)
            {
                previewLinkPath = cleanSource;
                previewTargetPath = combinedDest;
            }
            else
            {
                previewLinkPath = combinedDest;
                previewTargetPath = cleanSource;
            }
        }

        CommandPreviewBox.Text = MklinkService.BuildCommandDisplay(previewLinkPath ?? string.Empty, previewTargetPath ?? string.Empty, linkType);
        CreateLinkButton.IsEnabled = !_isBusy && validation.IsValid;
        OpenDestButton.IsEnabled = Directory.Exists(MklinkService.NormalizeFolderPath(dest));

        var showAdminButton = !_isAdmin && linkType == LinkType.SymbolicLink;
        CreateAdminButton.Visibility = showAdminButton ? Visibility.Visible : Visibility.Collapsed;
        CreateAdminButton.IsEnabled = !_isBusy && validation.IsValid;

        InputsCard.IsEnabled = !_isBusy;
        MoveAndLinkRadio.IsEnabled = !_isBusy;
        LinkOnlyRadio.IsEnabled = !_isBusy;
        JunctionRadio.IsEnabled = !_isBusy;
        SymlinkRadio.IsEnabled = !_isBusy;

        if (validation.IsValid)
        {
            ValidationText.Text = mode == OperationMode.MoveAndLink
                ? $"Ready: Contents of \"{validation.LinkPath}\" will move to \"{validation.TargetPath}\", and a link will be created at \"{validation.LinkPath}\"."
                : $"Ready to create link at: {validation.LinkPath}";
            ValidationText.Foreground = (Brush)FindResource("SuccessGreen");
        }
        else
        {
            ValidationText.Text = validation.ErrorMessage;
            ValidationText.Foreground = (Brush)FindResource("WarnAmber");
        }
    }

    private async void CreateLink_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteAsync(runAsAdmin: false);
    }

    private async void CreateAsAdmin_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteAsync(runAsAdmin: true);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        CancelButton.IsEnabled = false;
        ProgressLabel.Text = "Canceling...";
    }

    private async Task ExecuteAsync(bool runAsAdmin)
    {
        var source = MklinkService.NormalizeFolderPath(SourceFolderBox.Text);
        var dest = DestinationFolderBox.Text;
        var folderName = LinkNameBox.Text;
        var linkType = SelectedLinkType;
        var mode = SelectedMode;

        var validation = MklinkService.Validate(source, dest, folderName, linkType, mode);
        if (!validation.IsValid)
        {
            UpdateUiState();
            return;
        }

        if (mode == OperationMode.MoveAndLink)
        {
            var confirm = MessageBox.Show(
                this,
                $"Move folder contents and replace with a {MklinkService.GetFlag(linkType)} link?\n\n" +
                $"1. Move contents from:\n   {validation.LinkPath}\n\n" +
                $"2. To new home:\n   {validation.TargetPath}\n\n" +
                $"3. Create link at original path:\n   {validation.LinkPath}",
                "Confirm Move & Link",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes)
                return;
        }

        _isBusy = true;
        _cts = new CancellationTokenSource();
        ProgressPanel.Visibility = mode == OperationMode.MoveAndLink ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Visibility = mode == OperationMode.MoveAndLink ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = true;
        MoveProgressBar.IsIndeterminate = true;
        ProgressLabel.Text = mode == OperationMode.MoveAndLink ? "Preparing to move folder..." : "Running mklink...";
        SetStatus(mode == OperationMode.MoveAndLink ? "Moving folder and creating link..." : "Running mklink...", isError: false, isSuccess: false);
        UpdateUiState();

        var progress = new Progress<MoveProgress>(p =>
        {
            ProgressLabel.Text = p.Stage;
            if (p.TotalBytes > 0 || p.TotalFiles > 0)
            {
                MoveProgressBar.IsIndeterminate = false;
                MoveProgressBar.Value = p.Percent;
            }
            else
            {
                MoveProgressBar.IsIndeterminate = true;
            }
        });

        try
        {
            var result = await MklinkService.ExecuteAsync(
                source,
                dest,
                folderName,
                linkType,
                mode,
                runAsAdmin,
                progress,
                _cts.Token);

            if (result.Success && !string.IsNullOrWhiteSpace(result.LinkPath) && !string.IsNullOrWhiteSpace(result.TargetPath))
            {
                SetStatus(result.Message, isError: false, isSuccess: true);
                _history.Insert(0, new CreatedLinkItem
                {
                    LinkPath = result.LinkPath,
                    TargetPath = result.TargetPath,
                    Flag = MklinkService.GetFlag(linkType),
                    ModeLabel = mode == OperationMode.MoveAndLink ? "Moved" : "Linked"
                });
                EmptyHistoryText.Visibility = Visibility.Collapsed;
            }
            else
            {
                var msg = result.Message;
                if (result.RequiresElevation && !_isAdmin)
                {
                    msg += "\nTip: Click 'Move & Link as Admin' (or switch to Directory Junction /J for local folders).";
                    CreateAdminButton.Visibility = Visibility.Visible;
                }
                SetStatus(msg, isError: true, isSuccess: false);
            }
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            _isBusy = false;
            ProgressPanel.Visibility = Visibility.Collapsed;
            CancelButton.Visibility = Visibility.Collapsed;
            UpdateUiState();
        }
    }

    private void SetStatus(string message, bool isError, bool isSuccess)
    {
        StatusText.Text = message;
        if (isError)
        {
            StatusText.Foreground = (Brush)FindResource("ErrorRed");
            StatusBanner.BorderBrush = (Brush)FindResource("ErrorRed");
        }
        else if (isSuccess)
        {
            StatusText.Foreground = (Brush)FindResource("SuccessGreen");
            StatusBanner.BorderBrush = (Brush)FindResource("SuccessGreen");
        }
        else
        {
            StatusText.Foreground = (Brush)FindResource("TextSecondary");
            StatusBanner.BorderBrush = (Brush)FindResource("BorderSubtle");
        }
    }

    private void CopyCommand_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(CommandPreviewBox.Text))
        {
            Clipboard.SetText(CommandPreviewBox.Text);
            SetStatus("Copied mklink command to clipboard.", isError: false, isSuccess: false);
        }
    }

    private void OpenDestination_Click(object sender, RoutedEventArgs e)
    {
        var dest = MklinkService.NormalizeFolderPath(DestinationFolderBox.Text);
        if (Directory.Exists(dest))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dest}\"") { UseShellExecute = true });
        }
    }

    private void OpenHistoryItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path } && Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
    }

    private void UnlinkHistoryItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CreatedLinkItem item })
            return;

        var confirm = MessageBox.Show(
            this,
            $"Remove this link?\n\n{item.LinkPath}\n\nYour files at their home folder:\n{item.TargetPath}\nwill NOT be deleted.",
            "Confirm Unlink",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        var (success, message) = MklinkService.RemoveLinkSafely(item.LinkPath);
        SetStatus(message, isError: !success, isSuccess: success);

        if (success)
        {
            _history.Remove(item);
            EmptyHistoryText.Visibility = _history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateUiState();
        }
    }
}
