using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using SteamworkUploader.Models;
using SteamworkUploader.Services;
using Forms = System.Windows.Forms;

namespace SteamworkUploader;

public partial class MainWindow
{
    private DispatcherTimer? _dragWatchTimer;
    private DateTime _lastDragOverUtc;

    private async Task LoadFolderAsync(string folderPath, bool fromHistory = false, bool syncOnline = true)
    {
        try
        {
            ModMetadata metadata = await Task.Run(() => _metadataReader.Read(folderPath));
            ResetUploadProgress();

            // When already inside the workspace in Update mode and the user manually picks/drops/pastes a folder,
            // fill the local folder path for the current Update session without switching to Create mode or wiping drafts.
            if (!fromHistory && !Welcome.IsVisible && _mode == UploadMode.Update)
            {
                ApplySelectedFolder(metadata);
                PageOnly.IsChecked = false;
                RefreshModeControls();
                QueuePlan();
                if (WorkshopItemIdParser.TryParse(WorkshopIdTextBox.Text, out ulong updateId))
                {
                    SaveCurrentDraft();
                    RecordRecentProject(_selectedFolder, updateId, _onlineSnapshot?.Title ?? TitleTextBox.Text);
                    AddLog(LocalizationService.Format("FolderLinkedWorkshop", updateId));
                }
                else
                {
                    AddLog(LocalizationService.Get("MetadataLoaded"));
                }
                SetStatus("MetadataLoaded", StatusTone.Success);
                return;
            }

            bool switchingFolder = !string.Equals(_selectedFolder, metadata.FolderPath, StringComparison.OrdinalIgnoreCase);
            if (switchingFolder || !fromHistory)
            {
                if (switchingFolder)
                    SaveActiveProjectIfNeeded();
                ResetWorkspace(UploadMode.Create);
            }

            ApplySelectedFolder(metadata);
            RefreshRecentList();

            if (fromHistory)
            {
                RecentProject? remembered = FindRecentProject(metadata.FolderPath);
                if (remembered is not null)
                {
                    if (remembered.WorkshopId != 0)
                    {
                        // Uploaded mod from history: restore memorized copy & last language tab, then sync live 5-language data from Workshop.
                        _onlineSnapshot = null;
                        SetMode(UploadMode.Update);
                        _suppressUiEvents = true;
                        WorkshopIdTextBox.Text = WorkshopItemIdParser.BuildUrl(remembered.WorkshopId);
                        RestoreMemorizedProject(remembered);
                        _suppressUiEvents = false;
                        RefreshCounters();

                        ClearLocalPreview(writeLog: false);
                        if (!string.IsNullOrWhiteSpace(remembered.PreviewImageUrl))
                            _ = LoadOnlinePreviewAsync(remembered.PreviewImageUrl);

                        EnterWorkspace();
                        Nav1.IsChecked = true;
                        RefreshModeControls();
                        QueuePlan();
                        AddLog(LocalizationService.Format("FolderLinkedWorkshop", remembered.WorkshopId));

                        if (syncOnline)
                            await FetchWorkshopItemAsync(remembered.WorkshopId, autoTriggered: true);
                        return;
                    }

                    if (remembered.MetadataMemorized)
                    {
                        // Unpublished mod from history: restore memorized copy, cover, options & last language tab.
                        SetMode(UploadMode.Create);
                        _suppressUiEvents = true;
                        RestoreMemorizedProject(remembered);
                        _suppressUiEvents = false;
                        RefreshCounters();

                        if (!string.IsNullOrWhiteSpace(remembered.PreviewPath) && File.Exists(remembered.PreviewPath))
                            SetPreviewPath(remembered.PreviewPath, writeLog: false);
                        else
                            ClearLocalPreview(writeLog: false);

                        EnterWorkspace();
                        Nav1.IsChecked = true;
                        RefreshModeControls();
                        QueuePlan();
                        RecordRecentProject(metadata.FolderPath, 0, TitleTextBox.Text);
                        SetStatus("MetadataLoaded", StatusTone.Success);
                        return;
                    }
                }
            }

            // Fresh import (not from history, or history entry not yet memorized): read StageModInfo.xml & cover cleanly.
            SetMode(UploadMode.Create);
            _suppressUiEvents = true;
            TitleTextBox.Text = metadata.Title;
            SetTags(metadata.Tags);
            DescriptionTextBox.Text = metadata.Description;
            SaveCurrentDraft();
            _suppressUiEvents = false;
            RefreshCounters();

            if (metadata.PreviewPath is { Length: > 0 } localPreview && !string.IsNullOrWhiteSpace(localPreview))
                SetPreviewPath(localPreview, writeLog: false);
            else
                ClearLocalPreview(writeLog: false);

            EnterWorkspace();
            PageOnly.IsChecked = false;
            Nav1.IsChecked = true;
            QueuePlan();
            RecordRecentProject(metadata.FolderPath, 0, TitleTextBox.Text);

            StatusTone tone = metadata.InfoStatus == ModInfoStatus.Found ? StatusTone.Success : StatusTone.Warning;
            string statusKey = metadata.InfoStatus switch
            {
                ModInfoStatus.Found => "MetadataLoaded",
                ModInfoStatus.MissingFile => "MetadataMissingFile",
                _ => "MetadataMissingWorkshopNode"
            };
            SetStatus(statusKey, tone);
            AddLog(LocalizationService.Get(statusKey));
        }
        catch (Exception ex)
        {
            string message = LocalizationService.Format("FolderLoadFailed", ex.Message);
            SetStatusText(message, StatusTone.Error);
            AddLog(message);
        }
    }

    private void ApplySelectedFolder(ModMetadata metadata)
    {
        _selectedFolder = metadata.FolderPath;
        _selectedFolderFileCount = metadata.FileCount;
        _selectedFolderBytes = metadata.TotalBytes;
        _selectedFolderInfoStatus = metadata.InfoStatus;
        SetFolderPathText(metadata.FolderPath);
        RefreshFolderInfoBanner();
    }

    private void RestoreMemorizedProject(RecentProject project)
    {
        _drafts.Clear();
        foreach (LocalizedCopy copy in project.Copies)
            _drafts[copy.Language] = (copy.Title, copy.Description, copy.ChangeLog);

        SetTags(project.Tags);
        PageOnly.IsChecked = project.PageOnly;
        IncludeDescription.IsChecked = project.IncludeDescription;
        _visibility = project.WorkshopId == 0
            ? project.Visibility ?? WorkshopVisibility.Private
            : project.Visibility;
        SyncVisibilityRadios();
        RefreshVisibilityControls();
        SelectContentLanguage(project.LastContentLanguage);
    }

    private static bool TagsEqual(IReadOnlyList<string> first, IReadOnlyList<string> second)
    {
        HashSet<string> left = new(first, StringComparer.OrdinalIgnoreCase);
        HashSet<string> right = new(second, StringComparer.OrdinalIgnoreCase);
        return left.SetEquals(right);
    }

    private void RefreshFolderInfoBanner()
    {
        if (string.IsNullOrWhiteSpace(_selectedFolder) || !_selectedFolderInfoStatus.HasValue)
        {
            FolderInfoIcon.Text = "\uE946";
            FolderInfoIcon.Foreground = (Brush)FindResource("TextFaintBrush");
            FolderInfoText.Text = LocalizationService.Get("FolderDropAnywhereHint");
            FolderInfoText.Foreground = (Brush)FindResource("TextMutedBrush");
            return;
        }

        string formattedBytes = FormatBytes(_selectedFolderBytes);
        switch (_selectedFolderInfoStatus.Value)
        {
            case ModInfoStatus.Found:
                FolderInfoIcon.Text = "\uE73E";
                FolderInfoIcon.Foreground = (Brush)FindResource("SuccessBrush");
                FolderInfoText.Text = LocalizationService.Format("FolderSummaryFound", _selectedFolderFileCount, formattedBytes);
                FolderInfoText.Foreground = (Brush)FindResource("TextBrush");
                break;
            case ModInfoStatus.MissingFile:
                FolderInfoIcon.Text = "\uE7BA";
                FolderInfoIcon.Foreground = (Brush)FindResource("WarningBrush");
                FolderInfoText.Text = LocalizationService.Format("FolderSummaryMissingXml", _selectedFolderFileCount, formattedBytes);
                FolderInfoText.Foreground = (Brush)FindResource("WarningBrush");
                break;
            default:
                FolderInfoIcon.Text = "\uE7BA";
                FolderInfoIcon.Foreground = (Brush)FindResource("WarningBrush");
                FolderInfoText.Text = LocalizationService.Format("FolderSummaryMissingNode", _selectedFolderFileCount, formattedBytes);
                FolderInfoText.Foreground = (Brush)FindResource("WarningBrush");
                break;
        }
    }

    private void SetPreviewPath(string path, bool writeLog = true)
    {
        if (!File.Exists(path))
            return;

        _onlinePreviewLoadVersion++;
        _publishedCover = default;
        _previewPath = Path.GetFullPath(path);
        _previewBytes = new FileInfo(_previewPath).Length;
        _previewOversized = _previewBytes >= UploadRequestValidator.PreviewMaxBytes;
        OnlinePreviewBadge.Visibility = Visibility.Collapsed;

        LoadLocalPreview(_previewPath);
        RefreshPreviewInfo();

        if (!IsBusy)
            ResetUploadProgress();

        if (writeLog)
        {
            SetStatus(_previewOversized ? "ValidationPreviewTooLarge" : "PreviewSelectedStatus", _previewOversized ? StatusTone.Error : StatusTone.Success);
            AddLog(LocalizationService.Format("PreviewSelected", Path.GetFileName(_previewPath)));
        }
    }

    private void ClearLocalPreview(bool writeLog = true)
    {
        _previewPath = string.Empty;
        _previewOversized = false;
        _previewWidth = 0;
        _previewHeight = 0;
        _previewBytes = 0;
        ClearPreviewButton.Visibility = Visibility.Collapsed;

        if (_onlineSnapshot?.PreviewImageUrl is { Length: > 0 } previewUrl && !string.IsNullOrWhiteSpace(previewUrl))
            _ = LoadOnlinePreviewAsync(previewUrl);
        else
            ClearPreviewImageVisual();

        RefreshPreviewInfo();
        if (writeLog)
        {
            ResetUploadProgress();
            SetStatus("PreviewClearedStatus", StatusTone.Neutral);
        }
    }

    private void ClearPreviewImageVisual()
    {
        PreviewImage.Source = null;
        PreviewPlaceholder.Visibility = Visibility.Visible;
        OnlinePreviewBadge.Visibility = Visibility.Collapsed;
    }

    private void LoadLocalPreview(string path)
    {
        ClearPreviewImageVisual();
        _previewWidth = 0;
        _previewHeight = 0;
        ClearPreviewButton.Visibility = Visibility.Collapsed;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;

        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            BitmapImage bitmap = new();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();

            _previewWidth = bitmap.PixelWidth;
            _previewHeight = bitmap.PixelHeight;
            PreviewImage.Source = bitmap;
            PreviewPlaceholder.Visibility = Visibility.Collapsed;
            ClearPreviewButton.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            AddLog(LocalizationService.Format("PreviewLoadFailed", ex.Message));
        }
    }

    private void RefreshPreviewInfo()
    {
        if (!string.IsNullOrWhiteSpace(_previewPath))
        {
            string size = FormatBytes(_previewBytes);
            PreviewInfoText.Text = _previewOversized
                ? LocalizationService.Format("PreviewTooLargeInfoFormat", _previewWidth, _previewHeight, size)
                : LocalizationService.Format("PreviewInfoFormat", _previewWidth, _previewHeight, size);
            PreviewInfoText.Foreground = (Brush)FindResource(_previewOversized ? "DangerBrush" : "SuccessBrush");
            PreviewDropZone.BorderBrush = (Brush)FindResource(_previewOversized ? "DangerBrush" : "BorderStrongBrush");
            return;
        }

        PreviewDropZone.BorderBrush = (Brush)FindResource("BorderBrush");
        if (_mode == UploadMode.Update)
        {
            PreviewInfoText.Text = _onlineSnapshot is not null
                ? LocalizationService.Get("PreviewOnlineInfo")
                : LocalizationService.Get("PreviewOptionalHint");
            PreviewInfoText.Foreground = (Brush)FindResource("TextMutedBrush");
        }
        else
        {
            PreviewInfoText.Text = LocalizationService.Get("PreviewCreateHint");
            PreviewInfoText.Foreground = (Brush)FindResource("TextFaintBrush");
        }
    }

    private async void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy)
            return;

        string? initialDir = Directory.Exists(_selectedFolder) ? _selectedFolder : null;
        string? selected = null;
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            selected = NativeFolderPicker.Show(hwnd, LocalizationService.Get("FolderLabel"), initialDir);
        }
        catch
        {
            using Forms.FolderBrowserDialog fallback = new()
            {
                Description = LocalizationService.Get("FolderLabel"),
                SelectedPath = initialDir ?? string.Empty,
                ShowNewFolderButton = false
            };
            if (fallback.ShowDialog() == Forms.DialogResult.OK)
                selected = fallback.SelectedPath;
        }

        if (!string.IsNullOrWhiteSpace(selected))
            await LoadFolderAsync(selected!);
    }

    private async void FolderPathTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_isUpdatingFolderText)
            return;

        if (!IsBusy)
            ResetUploadProgress();

        string raw = FolderPathTextBox.Text.Trim();
        string normalized = NormalizeFolderPathInput(raw);
        if (!string.Equals(normalized, _selectedFolder, StringComparison.OrdinalIgnoreCase))
        {
            _selectedFolder = string.Empty;
            _selectedFolderInfoStatus = null;
            RefreshFolderInfoBanner();
            RefreshRecentList();
        }

        if (HasWrappingQuotes(raw))
            await TryLoadFolderFromTextAsync(reportInvalidPath: true);
    }

    private async void FolderPathTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        await TryLoadFolderFromTextAsync(reportInvalidPath: true);
    }

    private async void FolderPathTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        await TryLoadFolderFromTextAsync(reportInvalidPath: false);

    private async Task TryLoadFolderFromTextAsync(bool reportInvalidPath)
    {
        if (IsBusy)
            return;

        string normalized = NormalizeFolderPathInput(FolderPathTextBox.Text);
        if (!string.Equals(normalized, FolderPathTextBox.Text, StringComparison.Ordinal))
            SetFolderPathText(normalized);

        if (Directory.Exists(normalized))
        {
            if (!string.Equals(Path.GetFullPath(normalized), _selectedFolder, StringComparison.OrdinalIgnoreCase))
                await LoadFolderAsync(normalized);
        }
        else if (reportInvalidPath && normalized.Length > 0)
        {
            SetStatus("ValidationFolder", StatusTone.Error);
        }
    }

    private void SetFolderPathText(string value)
    {
        _isUpdatingFolderText = true;
        try
        {
            FolderPathTextBox.Text = value;
            FolderPathTextBox.CaretIndex = value.Length;
        }
        finally
        {
            _isUpdatingFolderText = false;
        }
    }

    private static string NormalizeFolderPathInput(string? value)
    {
        string normalized = (value ?? string.Empty).Trim();
        while (HasWrappingQuotes(normalized))
            normalized = normalized.Substring(1, normalized.Length - 2).Trim();
        return normalized;
    }

    private static bool HasWrappingQuotes(string value) => value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"';

    // ================================================================ Preview picker & clear

    private void PreviewDropZone_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (IsBusy)
            return;

        if (e.OriginalSource is DependencyObject source && IsDescendantOf(source, ClearPreviewButton))
            return;

        OpenFileDialog dialog = new()
        {
            Title = LocalizationService.Get("ChoosePreview"),
            Filter = LocalizationService.Get("PreviewFileFilter"),
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
            SetPreviewPath(dialog.FileName);
    }

    private void ClearPreviewButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!IsBusy)
            ClearLocalPreview();
    }

    private static bool IsDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        DependencyObject? current = node;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
                return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    // ================================================================ Whole-window drag & drop

    private void ShowDropOverlay()
    {
        _lastDragOverUtc = DateTime.UtcNow;
        DropOverlay.Visibility = Visibility.Visible;

        if (_dragWatchTimer is null)
        {
            _dragWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _dragWatchTimer.Tick += (_, _) =>
            {
                if ((DateTime.UtcNow - _lastDragOverUtc).TotalMilliseconds > 180)
                    HideDropOverlay();
            };
        }

        if (!_dragWatchTimer.IsEnabled)
            _dragWatchTimer.Start();
    }

    private void HideDropOverlay()
    {
        _dragWatchTimer?.Stop();
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (IsBusy || IsDialogOpen || e.Data.GetData(DataFormats.FileDrop) is not string[] paths)
        {
            HideDropOverlay();
            return;
        }

        string? folder = paths.FirstOrDefault(Directory.Exists);
        string? preview = folder is null ? paths.FirstOrDefault(path => File.Exists(path) && IsPreviewFile(path)) : null;

        if (folder is null && preview is null)
        {
            HideDropOverlay();
            return;
        }

        e.Effects = DragDropEffects.Copy;
        e.Handled = true;

        if (folder is not null)
        {
            DropOverlayIcon.Text = "\uE8B7";
            DropOverlayText.Text = LocalizationService.Get("FolderDropHint");
            DropOverlaySubText.Text = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
        else
        {
            DropOverlayIcon.Text = "\uEB9F";
            DropOverlayText.Text = LocalizationService.Get("PreviewDropHint");
            DropOverlaySubText.Text = Path.GetFileName(preview!);
        }

        ShowDropOverlay();
    }

    private void Window_PreviewDragLeave(object sender, DragEventArgs e)
    {
        Point point = e.GetPosition(this);
        if (point.X <= 4 || point.Y <= 4 || point.X >= ActualWidth - 4 || point.Y >= ActualHeight - 4)
            HideDropOverlay();
    }

    private async void Window_PreviewDrop(object sender, DragEventArgs e)
    {
        HideDropOverlay();
        if (IsBusy || IsDialogOpen || e.Data.GetData(DataFormats.FileDrop) is not string[] paths)
            return;

        string? folder = paths.FirstOrDefault(Directory.Exists);
        if (folder is not null)
        {
            e.Handled = true;
            await LoadFolderAsync(folder);
            return;
        }

        string? preview = paths.FirstOrDefault(path => File.Exists(path) && IsPreviewFile(path));
        if (preview is not null)
        {
            e.Handled = true;
            SetPreviewPath(preview);
        }
    }

    private static bool IsPreviewFile(string path)
    {
        string extension = Path.GetExtension(path);
        return extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".png", StringComparison.OrdinalIgnoreCase);
    }
}
