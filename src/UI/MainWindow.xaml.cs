using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SteamworkUploader.Models;
using SteamworkUploader.Services;
using Forms = System.Windows.Forms;

namespace SteamworkUploader;

public partial class MainWindow : Window
{
    private const uint SteamAppId = 1256670;
    private const double DefaultWindowWidth = 1180;
    private const double DefaultWindowHeight = 840;
    private const int MaxRecentProjects = 12;

    private static readonly Dictionary<string, string> LanguageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh-CN"] = "简体中文",
        ["en-US"] = "English",
        ["ja-JP"] = "日本語",
        ["ko-KR"] = "한국어"
    };

    private readonly SteamSession _steamSession = new();
    private readonly WorkshopUploadService _uploadService = new();
    private readonly WorkshopMetadataService _workshopMetadataService = new();
    private readonly ModMetadataReader _metadataReader = new();
    private readonly SettingsService _settingsService = new();
    private readonly AppSettings _settings;
    private readonly ObservableCollection<string> _tags = [];
    private readonly ObservableCollection<RecentProjectView> _recentItems = [];

    private UploadMode _mode = UploadMode.Update;
    private WorkshopVisibility? _visibility;
    private string _selectedFolder = string.Empty;
    private int _selectedFolderFileCount;
    private long _selectedFolderBytes;
    private ModInfoStatus? _selectedFolderInfoStatus;
    private string _previewPath = string.Empty;
    private bool _previewOversized;
    private int _previewWidth;
    private int _previewHeight;
    private long _previewBytes;
    private WorkshopItemMetadata? _onlineSnapshot;
    private int _onlinePreviewLoadVersion;

    private bool _isConnectingSteam;
    private bool _isUploading;
    private bool _isFetchingWorkshop;
    private bool _isUpdatingFolderText;
    private bool _suppressUiEvents;
    private bool _logExpanded;
    private string? _statusResourceKey = "Ready";
    private StatusTone _statusTone = StatusTone.Neutral;
    private int _avatarLoadVersion;
    private UploadPhase? _lastLoggedUploadPhase;
    private DateTime _lastUploadProgressLog;
    private int _lastLoggedTransferBucket = -1;
    private double _uploadContentProgress;
    private TaskCompletionSource<bool>? _dialogCompletion;
    private readonly string? _initialProjectFolder;
    private readonly bool _skipInitialOnlineSync;

    public MainWindow(string? initialProjectFolder = null, bool skipInitialOnlineSync = false)
    {
        _initialProjectFolder = initialProjectFolder;
        _skipInitialOnlineSync = skipInitialOnlineSync;
        InitializeComponent();
        _settings = _settingsService.Load();

        TagsItemsControl.ItemsSource = _tags;
        RecentItemsControl.ItemsSource = _recentItems;

        LocalizationService.LanguageChanged += LocalizationService_LanguageChanged;
        LocalizationService.SetLanguage(_settings.Language);
        _settings.Language = LocalizationService.CurrentLanguage;
        UpdateLanguageChip(_settings.Language);

        ApplySavedWindowBounds();
        SetLogExpanded(_settings.LogExpanded, save: false);

        _suppressUiEvents = true;
        _mode = UploadMode.Update;
        _visibility = null;
        ModeUpdateRadio.IsChecked = true;
        VisibilityKeepRadio.IsChecked = true;
        _suppressUiEvents = false;

        RefreshModeControls();
        RefreshVisibilityControls();
        RefreshCounters();
        RefreshPreviewInfo();
        RefreshRecentList();
        SetStatus("Ready", StatusTone.Neutral);

        if (_settingsService.RecoveredBackupPath is { } settingsBackup)
        {
            string message = LocalizationService.Format("SettingsRecovered", settingsBackup);
            SetStatusText(message, StatusTone.Warning);
            AddLog(message);
        }

        SourceInitialized += MainWindow_SourceInitialized;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        StateChanged += MainWindow_StateChanged;
        Deactivated += (_, _) => HideDropOverlay();
        _steamSession.DiagnosticReceived += SteamSession_DiagnosticReceived;
    }

    private bool IsBusy => _isUploading || _isFetchingWorkshop;

    private bool IsDialogOpen => _dialogCompletion is not null;

    private enum StatusTone
    {
        Neutral,
        Accent,
        Success,
        Warning,
        Error
    }

    private sealed class RecentProjectView : INotifyPropertyChanged
    {
        private ImageSource? _thumbnail;

        public RecentProjectView(RecentProject model, string title, string subtitle, string folderPath, bool isPublished, bool exists, bool isCurrent)
        {
            Model = model;
            Title = title;
            Subtitle = subtitle;
            FolderPath = folderPath;
            IsPublished = isPublished;
            Exists = exists;
            IsCurrent = isCurrent;
            FolderName = Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            LastUsedText = model.LastUsed > DateTime.MinValue ? model.LastUsed.ToLocalTime().ToString("yyyy-MM-dd") : string.Empty;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public RecentProject Model { get; }
        public string Title { get; }
        public string Subtitle { get; }
        public string FolderPath { get; }
        public string FolderName { get; }
        public string LastUsedText { get; }
        public bool IsPublished { get; }
        public bool Exists { get; }
        public bool IsCurrent { get; }

        public ImageSource? Thumbnail
        {
            get => _thumbnail;
            set
            {
                if (ReferenceEquals(_thumbnail, value))
                    return;
                _thumbnail = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
            }
        }
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateMaximizeVisual();
        ResizeWorkspace();
        SizeChanged += (_, _) => ResizeWorkspace();
        QueuePlan();
        InitializeSteam();

        if (_initialProjectFolder is { Length: > 0 } folder && Directory.Exists(folder))
            _ = LoadFolderAsync(folder, fromHistory: true, syncOnline: !_skipInitialOnlineSync);
    }

    private void ApplySavedWindowBounds()
    {
        Forms.Screen screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double workingWidth = screen.WorkingArea.Width / dpi.DpiScaleX;
        double workingHeight = screen.WorkingArea.Height / dpi.DpiScaleY;
        double workingLeft = screen.WorkingArea.Left / dpi.DpiScaleX;
        double workingTop = screen.WorkingArea.Top / dpi.DpiScaleY;

        double targetWidth = _settings.WindowWidth >= MinWidth ? _settings.WindowWidth : DefaultWindowWidth;
        double targetHeight = _settings.WindowHeight >= MinHeight ? _settings.WindowHeight : DefaultWindowHeight;

        targetWidth = Math.Min(targetWidth, Math.Max(MinWidth, workingWidth - 24));
        targetHeight = Math.Min(targetHeight, Math.Max(MinHeight, workingHeight - 24));

        // On smaller displays ensure MinWidth/MinHeight never exceed the work area.
        if (workingWidth < MinWidth)
            MinWidth = Math.Max(760, workingWidth - 16);
        if (workingHeight < MinHeight)
            MinHeight = Math.Max(540, workingHeight - 16);

        Width = Math.Min(targetWidth, workingWidth);
        Height = Math.Min(targetHeight, workingHeight);
        Left = workingLeft + Math.Max(0, (workingWidth - Width) / 2);
        Top = workingTop + Math.Max(0, (workingHeight - Height) / 2);

        if (_settings.IsMaximized)
            WindowState = WindowState.Maximized;
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        if (PresentationSource.FromVisual(this) is HwndSource source)
            source.AddHook(WindowProc);
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e) => UpdateMaximizeVisual();

    private void UpdateMaximizeVisual()
    {
        bool maximized = WindowState == WindowState.Maximized;
        RootBorder.Margin = new Thickness(0);
        RootBorder.Padding = maximized ? new Thickness(0) : new Thickness(1);
        MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
    }

    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmGetMinMaxInfo = 0x0024;
        if (msg == WmGetMinMaxInfo)
            HandleGetMinMaxInfo(hwnd, lParam);
        return IntPtr.Zero;
    }

    private void HandleGetMinMaxInfo(IntPtr hwnd, IntPtr lParam)
    {
        const uint MonitorDefaultToNearest = 0x00000002;
        IntPtr monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
            return;

        MONITORINFO monitorInfo = new() { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
            return;

        MINMAXINFO mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        RECT work = monitorInfo.rcWork;
        RECT bounds = monitorInfo.rcMonitor;

        mmi.ptMaxPosition.X = Math.Abs(work.Left - bounds.Left);
        mmi.ptMaxPosition.Y = Math.Abs(work.Top - bounds.Top);
        mmi.ptMaxSize.X = Math.Abs(work.Right - work.Left);
        mmi.ptMaxSize.Y = Math.Abs(work.Bottom - work.Top);

        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        mmi.ptMinTrackSize.X = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX);
        mmi.ptMinTrackSize.Y = (int)Math.Ceiling(MinHeight * dpi.DpiScaleY);

        Marshal.StructureToPtr(mmi, lParam, true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (IsBusy)
        {
            e.Cancel = true;
            _ = ShowDialogAsync(
                "\uE7BA",
                LocalizationService.Get("NoticeTitle"),
                LocalizationService.Get("CloseDuringUpload"),
                null,
                LocalizationService.Get("OkButton"),
                null);
            return;
        }

        if (WindowState == WindowState.Normal)
        {
            _settings.WindowWidth = Width;
            _settings.WindowHeight = Height;
        }
        else if (!RestoreBounds.IsEmpty)
        {
            _settings.WindowWidth = RestoreBounds.Width;
            _settings.WindowHeight = RestoreBounds.Height;
        }

        _settings.IsMaximized = WindowState == WindowState.Maximized;
        _settings.LogExpanded = _logExpanded;
        SaveActiveProjectIfNeeded();

        LocalizationService.LanguageChanged -= LocalizationService_LanguageChanged;
        _steamSession.DiagnosticReceived -= SteamSession_DiagnosticReceived;
        _avatarLoadVersion++;
        _onlinePreviewLoadVersion++;
        SaveSettings();
        _steamSession.Dispose();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (IsDialogOpen)
            {
                ResolveDialog(false);
                e.Handled = true;
                return;
            }

            if (LanguagePopup.IsOpen)
            {
                LanguagePopup.IsOpen = false;
                e.Handled = true;
            }
            return;
        }

        if (IsDialogOpen || IsBusy || (Welcome.IsVisible && e.Key != Key.O))
            return;

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && e.Key == Key.Tab)
        {
            Nav1.IsChecked = true;
            int offset = (Keyboard.Modifiers & ModifierKeys.Shift) == 0 ? 1 : -1;
            int index = (Array.IndexOf(ContentLanguages, _contentLanguage) + offset + ContentLanguages.Length) % ContentLanguages.Length;
            ContentTabs.Children.OfType<RadioButton>().Single(tab => Equals(tab.Tag, ContentLanguages[index])).IsChecked = true;
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.O)
        {
            BrowseButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Enter)
        {
            ActionButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private static void OpenUrl(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private static void OpenWorkshopInSteam(ulong itemId) =>
        Process.Start(new ProcessStartInfo($"steam://url/CommunityFilePage/{itemId}") { UseShellExecute = true });

    // ================================================================ Status, progress & log

    private void AddLog(string message)
    {
        string entry = $"[{DateTime.Now:HH:mm:ss}] {message}";
        LogTextBox.AppendText((LogTextBox.Text.Length == 0 ? string.Empty : Environment.NewLine) + entry);
        LogTextBox.ScrollToEnd();
    }

    private void SetStatus(string resourceKey, StatusTone tone)
    {
        _statusResourceKey = resourceKey;
        _statusTone = tone;
        ApplyStatusVisual(LocalizationService.Get(resourceKey), tone);
    }

    private void SetStatusText(string text, StatusTone tone)
    {
        _statusResourceKey = null;
        _statusTone = tone;
        ApplyStatusVisual(text, tone);
    }

    private void ApplyStatusVisual(string text, StatusTone tone)
    {
        StatusText.Text = text;
        (string dotKey, string textKey) = tone switch
        {
            StatusTone.Accent => ("GoldBrush", "GoldLightBrush"),
            StatusTone.Success => ("SuccessBrush", "TextBrush"),
            StatusTone.Warning => ("WarningBrush", "WarningBrush"),
            StatusTone.Error => ("DangerBrush", "DangerBrush"),
            _ => ("TextFaintBrush", "TextBrush")
        };
        StatusDot.Fill = (Brush)FindResource(dotKey);
        StatusText.Foreground = (Brush)FindResource(textKey);
    }

    private void SetLogExpanded(bool expanded, bool save = true)
    {
        _logExpanded = expanded;
        LogDrawer.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        LogToggleChevron.Text = expanded ? "\uE70D" : "\uE70E";
        if (expanded)
            LogTextBox.ScrollToEnd();
        if (save)
        {
            _settings.LogExpanded = expanded;
            SaveSettings();
        }
    }

    private void LogToggleButton_Click(object sender, RoutedEventArgs e) => SetLogExpanded(!_logExpanded);

    private void CopyLogButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(LogTextBox.Text))
            return;

        try
        {
            Clipboard.SetText(LogTextBox.Text);
            SetStatus("LogCopied", StatusTone.Success);
        }
        catch (Exception ex)
        {
            AddLog(ex.Message);
        }
    }

    private void ClearLogButton_Click(object sender, RoutedEventArgs e) => LogTextBox.Clear();

    private void ResetUploadProgress()
    {
        QueuePlan();
        _uploadContentProgress = 0;
        UploadProgressBar.Value = 0;
        ProgressPanel.Visibility = Visibility.Collapsed;
        ProgressText.Text = string.Empty;
    }

    private void BeginUploadProgress()
    {
        _uploadContentProgress = 0.05;
        ProgressPanel.Visibility = Visibility.Visible;
        UploadProgressBar.Value = 0.05;
        ProgressText.Text = LocalizationService.Get("UploadLogPreparingConfiguration");
    }

    private void UpdateUploadProgress(double progress, UploadPhase phase)
    {
        _uploadContentProgress = Math.Max(_uploadContentProgress, Math.Max(0.05, Math.Min(1, progress)));
        ProgressPanel.Visibility = Visibility.Visible;
        UploadProgressBar.Value = _uploadContentProgress;
        ProgressText.Text = phase == UploadPhase.ProcessingAndUploading
            ? LocalizationService.Format("ProgressFormat", LocalizationService.Get("ProgressTransfer"), _uploadContentProgress)
            : GetUploadLogPhaseText(phase);
    }

    private void CompleteUploadProgress()
    {
        _uploadContentProgress = 1;
        ProgressPanel.Visibility = Visibility.Visible;
        UploadProgressBar.Value = 1;
        ProgressText.Text = LocalizationService.Get("ProgressComplete");
    }

    private static string GetUploadLogPhaseText(UploadPhase phase) => LocalizationService.Get(phase switch
    {
        UploadPhase.PreparingConfiguration => "UploadLogPreparingConfiguration",
        UploadPhase.ProcessingAndUploading => "ProgressTransfer",
        _ => "UploadLogCommitting"
    });

    private void SteamSession_DiagnosticReceived(string message)
    {
        if (Dispatcher.CheckAccess())
            AddLog(message);
        else
            Dispatcher.BeginInvoke(new Action(() => AddLog(message)));
    }

    private void SaveSettings()
    {
        try
        {
            _settingsService.Save(_settings);
        }
        catch (Exception ex)
        {
            AddLog(ex.Message);
        }
    }

    // ================================================================ Mode, visibility & language

    private void SetMode(UploadMode mode)
    {
        bool changed = _mode != mode;
        _mode = mode;

        _suppressUiEvents = true;
        ModeCreateRadio.IsChecked = mode == UploadMode.Create;
        ModeUpdateRadio.IsChecked = mode == UploadMode.Update;

        if (mode == UploadMode.Create)
        {
            // Keep-unchanged does not apply when creating a brand new Workshop item.
            if (!_visibility.HasValue)
                _visibility = WorkshopVisibility.Private;
        }
        else if (changed)
        {
            // Default to keeping the existing visibility on Steam so updates never leak private mods.
            _visibility = null;
        }

        SyncVisibilityRadios();
        _suppressUiEvents = false;

        RefreshModeControls();
        RefreshVisibilityControls();
        RefreshPreviewInfo();
        ResetUploadProgress();
    }

    private void SyncVisibilityRadios()
    {
        VisibilityKeepRadio.IsChecked = !_visibility.HasValue;
        VisibilityPublicRadio.IsChecked = _visibility == WorkshopVisibility.Public;
        VisibilityFriendsRadio.IsChecked = _visibility == WorkshopVisibility.FriendsOnly;
        VisibilityPrivateRadio.IsChecked = _visibility == WorkshopVisibility.Private;
    }

    private void RefreshModeControls()
    {
        bool create = _mode == UploadMode.Create;
        WorkshopItemPanel.Visibility = create ? Visibility.Collapsed : Visibility.Visible;
        VisibilityKeepRadio.Visibility = create ? Visibility.Collapsed : Visibility.Visible;

        bool hasValidId = !create && WorkshopItemIdParser.TryParse(WorkshopIdTextBox.Text, out _);
        FetchWorkshopButton.IsEnabled = !IsBusy && hasValidId;
        FetchWorkshopButtonText.Text = LocalizationService.Get(_isFetchingWorkshop ? "FetchingWorkshopInfoButton" : "FetchWorkshopInfo");
        OpenWorkshopButton.IsEnabled = !IsBusy && hasValidId;

        if (_isUploading)
        {
            ActionButtonText.Text = LocalizationService.Get("UploadingShort");
            ActionButtonIcon.Text = "\uE895";
        }
        else
        {
            ActionButtonText.Text = LocalizationService.Get("ReviewPublish");
            ActionButtonIcon.Text = create ? "\uE898" : "\uE895";
        }

        QueuePlan();
        RefreshOnlineInfoBanner();
    }

    private void RefreshVisibilityControls()
    {
        string hintKey = _visibility switch
        {
            null => "VisibilityHintKeep",
            WorkshopVisibility.Public => "VisibilityHintPublic",
            WorkshopVisibility.FriendsOnly => "VisibilityHintFriends",
            _ => "VisibilityHintPrivate"
        };
        VisibilityHintText.Text = LocalizationService.Get(hintKey);
    }

    private void RefreshInteractiveState()
    {
        bool enabled = !IsBusy;
        ContentTabs.IsEnabled = IncludeDescription.IsEnabled = PageOnly.IsEnabled = enabled;
        ActionButton.IsEnabled = enabled;
        ModeCreateRadio.IsEnabled = enabled;
        ModeUpdateRadio.IsEnabled = enabled;
        RecentItemsControl.IsEnabled = enabled;
        BrowseButton.IsEnabled = enabled;
        FolderPathTextBox.IsEnabled = enabled;
        WorkshopIdTextBox.IsEnabled = enabled;
        AccountChip.IsEnabled = enabled && !_isConnectingSteam;
        LanguageButton.IsEnabled = enabled;
        TitleTextBox.IsEnabled = enabled;
        TagEditorBorder.IsEnabled = enabled;
        BbToolbar.IsEnabled = enabled;
        DescriptionTextBox.IsEnabled = enabled;
        ChangeLogTextBox.IsEnabled = enabled;
        PreviewDropZone.IsEnabled = enabled;
        VisibilityPanel.IsEnabled = enabled;
        RefreshModeControls();
    }

    private void RefreshCounters()
    {
        UpdateCounter(TitleCounterText, TitleTextBox.Text.Trim().Length, UploadRequestValidator.TitleMaxLength);
        RenderPreview();
        UpdateCounter(DescriptionCounterText, DescriptionTextBox.Text.Length, UploadRequestValidator.DescriptionMaxLength);
        UpdateCounter(ChangeLogCounterText, ChangeLogTextBox.Text.Length, UploadRequestValidator.ChangeLogMaxLength);
    }

    private void UpdateCounter(TextBlock target, int current, int max)
    {
        target.Text = $"{current} / {max}";
        string brushKey = current > max
            ? "DangerBrush"
            : current > max * 0.9
                ? "WarningBrush"
                : "TextFaintBrush";
        target.Foreground = (Brush)FindResource(brushKey);
    }

    private void ModeCreateRadio_Click(object sender, RoutedEventArgs e)
    {
        if (!_suppressUiEvents)
            StartFreshSession(UploadMode.Create);
    }

    private void ModeUpdateRadio_Click(object sender, RoutedEventArgs e)
    {
        if (!_suppressUiEvents)
            StartFreshSession(UploadMode.Update);
    }

    private void VisibilityRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
            return;

        WorkshopVisibility? selected = VisibilityPublicRadio.IsChecked == true
            ? WorkshopVisibility.Public
            : VisibilityFriendsRadio.IsChecked == true
                ? WorkshopVisibility.FriendsOnly
                : VisibilityPrivateRadio.IsChecked == true
                    ? WorkshopVisibility.Private
                    : null;

        bool changed = _visibility != selected;
        _visibility = selected;
        RefreshVisibilityControls();
        if (changed)
        {
            ResetUploadProgress();
            AddLog(LocalizationService.Format("VisibilityChanged", GetVisibilityDisplayName(_visibility)));
        }
    }

    private static string GetVisibilityDisplayName(WorkshopVisibility? visibility) => LocalizationService.Get(visibility switch
    {
        null => "VisibilityKeep",
        WorkshopVisibility.Public => "VisibilityPublic",
        WorkshopVisibility.FriendsOnly => "VisibilityFriends",
        _ => "VisibilityPrivate"
    });

    private void LanguageButton_Click(object sender, RoutedEventArgs e)
    {
        if (!IsBusy)
            LanguagePopup.IsOpen = !LanguagePopup.IsOpen;
    }

    private void LanguageOption_Click(object sender, RoutedEventArgs e)
    {
        LanguagePopup.IsOpen = false;
        if (IsBusy || sender is not Button button || button.Tag is not string language)
            return;

        LocalizationService.SetLanguage(language);
        _settings.Language = LocalizationService.CurrentLanguage;
        UpdateLanguageChip(_settings.Language);
        SaveSettings();
    }

    private void UpdateLanguageChip(string language)
    {
        CurrentLanguageText.Text = LanguageNames.TryGetValue(language, out string? name) ? name : language;
        foreach (Button option in LanguageOptionsPanel.Children.OfType<Button>())
        {
            bool selected = string.Equals(option.Tag as string, language, StringComparison.OrdinalIgnoreCase);
            option.Foreground = (Brush)FindResource(selected ? "GoldLightBrush" : "TextBrush");
            option.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void LocalizationService_LanguageChanged(object? sender, EventArgs e)
    {
        UpdateLanguageChip(LocalizationService.CurrentLanguage);
        RefreshModeControls();
        RefreshVisibilityControls();
        UpdateSteamStatus();
        RefreshFolderInfoBanner();
        RefreshPreviewInfo();
        RefreshRecentList();
        if (_statusResourceKey is not null)
            SetStatus(_statusResourceKey, _statusTone);
    }

    private void UploadInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshCounters();
        if (!IsBusy && !_suppressUiEvents)
            ResetUploadProgress();
    }

    private void WorkshopIdTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUiEvents)
            return;

        if (_onlineSnapshot is not null &&
            (!WorkshopItemIdParser.TryParse(WorkshopIdTextBox.Text, out ulong id) || id != _onlineSnapshot.ItemId))
        {
            _baselines.Clear();
            _onlineSnapshot = null;
            ClearReleaseResults();
            if (string.IsNullOrWhiteSpace(_previewPath))
                ClearPreviewImageVisual();
        }

        RefreshModeControls();
        RefreshPreviewInfo();
        if (!IsBusy)
            ResetUploadProgress();
    }

    // ================================================================ Tag chips

    private void SetTags(IEnumerable<string> tags)
    {
        _tags.Clear();
        foreach (string tag in tags)
        {
            string trimmed = tag.Trim();
            if (trimmed.Length > 0 && !_tags.Any(existing => existing.Equals(trimmed, StringComparison.OrdinalIgnoreCase)))
                _tags.Add(trimmed);
        }
        TagInputTextBox.Clear();
    }

    private void CommitTagInput()
    {
        string raw = TagInputTextBox.Text;
        if (string.IsNullOrWhiteSpace(raw))
        {
            TagInputTextBox.Clear();
            return;
        }

        bool added = false;
        foreach (string tag in TagParser.Parse(raw))
        {
            if (!_tags.Any(existing => existing.Equals(tag, StringComparison.OrdinalIgnoreCase)))
            {
                _tags.Add(tag);
                added = true;
            }
        }

        TagInputTextBox.Clear();
        if (added && !IsBusy)
            ResetUploadProgress();
    }

    private void TagEditor_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => TagInputTextBox.Focus();

    private void TagInputTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter || (e.Key == Key.Tab && !string.IsNullOrWhiteSpace(TagInputTextBox.Text)))
        {
            CommitTagInput();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Back && string.IsNullOrEmpty(TagInputTextBox.Text) && _tags.Count > 0)
        {
            _tags.RemoveAt(_tags.Count - 1);
            if (!IsBusy)
                ResetUploadProgress();
            e.Handled = true;
        }
    }

    private void TagInputTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string text = TagInputTextBox.Text;
        if (text.IndexOfAny(TagParser.Separators) < 0)
            return;

        // If the user typed or pasted separators, commit every finished segment and keep any trailing fragment.
        bool endsWithSeparator = TagParser.Separators.Contains(text[text.Length - 1]);
        string[] parts = text.Split(TagParser.Separators);
        int commitCount = endsWithSeparator ? parts.Length : parts.Length - 1;

        for (int index = 0; index < commitCount; index++)
        {
            string trimmed = parts[index].Trim();
            if (trimmed.Length > 0 && !_tags.Any(existing => existing.Equals(trimmed, StringComparison.OrdinalIgnoreCase)))
                _tags.Add(trimmed);
        }

        string remainder = endsWithSeparator ? string.Empty : parts[parts.Length - 1].TrimStart();
        TagInputTextBox.Text = remainder;
        TagInputTextBox.CaretIndex = remainder.Length;
    }

    private void TagInputTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitTagInput();

    private void RemoveTag_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (IsBusy || sender is not Button button || button.Tag is not string tag)
            return;

        _tags.Remove(tag);
        ResetUploadProgress();
    }

    // ================================================================ Recent projects

    private void RecordRecentProject(string folderPath, ulong workshopId, string title)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            return;

        string fullPath = Path.GetFullPath(folderPath);
        RecentProject? existing = _settings.RecentProjects
            .FirstOrDefault(project => string.Equals(project.FolderPath, fullPath, StringComparison.OrdinalIgnoreCase));

        ulong effectiveId = workshopId != 0 ? workshopId : existing?.WorkshopId ?? 0;
        string effectiveTitle = !string.IsNullOrWhiteSpace(title)
            ? title.Trim()
            : !string.IsNullOrWhiteSpace(existing?.Title)
                ? existing!.Title
                : Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        List<LocalizedCopy> copies = ContentLanguages
            .Where(lang => _drafts.TryGetValue(lang, out var d)
                && (!string.IsNullOrEmpty(d.Title) || !string.IsNullOrEmpty(d.Body)))
            .Select(lang =>
            {
                var d = _drafts[lang];
                return new LocalizedCopy { Language = lang, Title = d.Title, Description = d.Body };
            })
            .ToList();

        if (existing is not null)
            _settings.RecentProjects.Remove(existing);

        _settings.RecentProjects.Insert(0, new RecentProject
        {
            FolderPath = fullPath,
            WorkshopId = effectiveId,
            Title = effectiveTitle,
            ReleaseNote = ChangeLogTextBox.Text,
            PreviewPath = effectiveId == 0 ? _previewPath : string.Empty,
            PreviewImageUrl = _onlineSnapshot?.PreviewImageUrl ?? existing?.PreviewImageUrl ?? string.Empty,
            LastContentLanguage = _contentLanguage,
            PageOnly = PageOnly.IsChecked == true,
            IncludeDescription = IncludeDescription.IsChecked == true,
            Visibility = _visibility,
            Tags = _tags.ToList(),
            Copies = copies,
            MetadataMemorized = true,
            LastUsed = DateTime.UtcNow
        });

        if (_settings.RecentProjects.Count > MaxRecentProjects)
            _settings.RecentProjects.RemoveRange(MaxRecentProjects, _settings.RecentProjects.Count - MaxRecentProjects);

        SaveSettings();
        RefreshRecentList();
    }

    private RecentProject? FindRecentProject(string folderPath)
    {
        string fullPath = Path.GetFullPath(folderPath);
        return _settings.RecentProjects
            .FirstOrDefault(project => string.Equals(project.FolderPath, fullPath, StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshRecentList()
    {
        _recentItems.Clear();
        foreach (RecentProject project in _settings.RecentProjects)
        {
            bool exists = Directory.Exists(project.FolderPath);
            bool published = project.WorkshopId != 0;
            string subtitle = !exists
                ? LocalizationService.Get("RecentSubtitleMissing")
                : published
                    ? LocalizationService.Format("RecentSubtitleId", project.WorkshopId)
                    : LocalizationService.Get("RecentSubtitleUnpublished");

            string title = string.IsNullOrWhiteSpace(project.Title)
                ? Path.GetFileName(project.FolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                : project.Title;

            RecentProjectView view = new(
                project,
                title,
                subtitle,
                project.FolderPath,
                published,
                exists,
                !string.IsNullOrWhiteSpace(_selectedFolder)
                    && string.Equals(_selectedFolder, project.FolderPath, StringComparison.OrdinalIgnoreCase));
            _recentItems.Add(view);
            LoadRecentThumbnail(view);
        }

        RecentEmptyPanel.Visibility = _recentItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Decoded cover thumbnails keyed by source (and mtime for local files), with in-flight deduplication.
    private static readonly Dictionary<string, ImageSource> RecentThumbnailCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Task<ImageSource>> RecentThumbnailInFlight = new(StringComparer.OrdinalIgnoreCase);

    private async void LoadRecentThumbnail(RecentProjectView view)
    {
        RecentProject project = view.Model;
        try
        {
            string? localCover = await Task.Run(() => FindLocalCover(project));
            string? key = localCover is not null
                ? $"{localCover}|{File.GetLastWriteTimeUtc(localCover).Ticks}"
                : (string.IsNullOrWhiteSpace(project.PreviewImageUrl) ? null : project.PreviewImageUrl);
            if (key is null)
                return;

            if (RecentThumbnailCache.TryGetValue(key, out ImageSource? cached))
            {
                view.Thumbnail = cached;
                return;
            }

            if (!RecentThumbnailInFlight.TryGetValue(key, out Task<ImageSource>? loadTask))
            {
                loadTask = LoadThumbnailCoreAsync(localCover, project.PreviewImageUrl);
                RecentThumbnailInFlight[key] = loadTask;
            }

            ImageSource image;
            try
            {
                image = await loadTask;
            }
            finally
            {
                RecentThumbnailInFlight.Remove(key);
            }

            RecentThumbnailCache[key] = image;
            view.Thumbnail = image;
        }
        catch
        {
            // Thumbnails are decorative; a missing or unreachable cover simply keeps the placeholder.
        }
    }

    private static async Task<ImageSource> LoadThumbnailCoreAsync(string? localCover, string previewUrl)
    {
        byte[] data = localCover is not null
            ? await Task.Run(() => File.ReadAllBytes(localCover))
            : await PreviewHttpClient.GetByteArrayAsync(previewUrl);
        return await Task.Run(() => DecodeThumbnail(data, 420));
    }

    private static string? FindLocalCover(RecentProject project)
    {
        if (!string.IsNullOrWhiteSpace(project.PreviewPath) && File.Exists(project.PreviewPath))
            return project.PreviewPath;
        return ModMetadataReader.FindCoverImage(project.FolderPath);
    }

    private static ImageSource DecodeThumbnail(byte[] data, int decodeWidth)
    {
        using MemoryStream stream = new(data);
        System.Windows.Media.Imaging.BitmapImage bitmap = new();
        bitmap.BeginInit();
        bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = decodeWidth;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private async void RecentItem_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || sender is not Button button || button.Tag is not RecentProjectView view)
            return;

        if (!Directory.Exists(view.FolderPath))
        {
            SetStatusText(LocalizationService.Format("RecentFolderMissingStatus", view.FolderPath), StatusTone.Error);
            RefreshRecentList();
            return;
        }

        ProjectMenu.IsOpen = false;
        await LoadFolderAsync(view.FolderPath, fromHistory: true);
    }

    private void RecentRemove_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (IsBusy || sender is not Button button || button.Tag is not RecentProjectView view)
            return;

        _settings.RecentProjects.Remove(view.Model);
        SaveSettings();
        RefreshRecentList();
    }

    // ================================================================ In-window modal dialog

    private Task<bool> ShowDialogAsync(
        string iconGlyph,
        string title,
        string message,
        IReadOnlyList<(string Label, string Value, bool Emphasize)>? rows,
        string primaryText,
        string? secondaryText)
    {
        _dialogCompletion?.TrySetResult(false);
        _dialogCompletion = new TaskCompletionSource<bool>();

        DialogIcon.Text = iconGlyph;
        DialogTitleText.Text = title;
        DialogMessageText.Text = message;
        DialogMessageText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;

        DialogRowsPanel.Children.Clear();
        if (rows is not null && rows.Count > 0)
        {
            Border container = new()
            {
                Background = (Brush)FindResource("InputBrush"),
                BorderBrush = (Brush)FindResource("BorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(14, 10, 14, 10)
            };
            StackPanel stack = new();
            for (int index = 0; index < rows.Count; index++)
            {
                (string label, string value, bool emphasize) = rows[index];
                if (index > 0)
                {
                    stack.Children.Add(new Border
                    {
                        Height = 1,
                        Background = (Brush)FindResource("HairlineBrush"),
                        Margin = new Thickness(0, 7, 0, 7)
                    });
                }

                Grid rowGrid = new();
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                TextBlock labelBlock = new()
                {
                    Text = label,
                    Foreground = (Brush)FindResource("TextMutedBrush"),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Top
                };
                TextBlock valueBlock = new()
                {
                    Text = value,
                    Foreground = (Brush)FindResource(emphasize ? "GoldLightBrush" : "TextBrush"),
                    FontWeight = emphasize ? FontWeights.SemiBold : FontWeights.Normal,
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap
                };
                Grid.SetColumn(valueBlock, 1);
                rowGrid.Children.Add(labelBlock);
                rowGrid.Children.Add(valueBlock);
                stack.Children.Add(rowGrid);
            }

            container.Child = stack;
            DialogRowsPanel.Children.Add(container);
        }

        DialogPrimaryButton.Content = primaryText;
        if (string.IsNullOrWhiteSpace(secondaryText))
        {
            DialogSecondaryButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            DialogSecondaryButton.Content = secondaryText;
            DialogSecondaryButton.Visibility = Visibility.Visible;
        }

        DialogOverlay.Visibility = Visibility.Visible;
        if (SystemParameters.ClientAreaAnimation)
        {
        DialogOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
        DialogCardTransform.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(170)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

        }
        return _dialogCompletion.Task;
    }

    private void ResolveDialog(bool accepted)
    {
        EndInspectorReview(accepted);
        DialogOverlay.Visibility = Visibility.Collapsed;
        TaskCompletionSource<bool>? pending = _dialogCompletion;
        _dialogCompletion = null;
        pending?.TrySetResult(accepted);
    }

    private void DialogPrimaryButton_Click(object sender, RoutedEventArgs e) => ResolveDialog(true);

    private void DialogSecondaryButton_Click(object sender, RoutedEventArgs e) => ResolveDialog(false);
}
