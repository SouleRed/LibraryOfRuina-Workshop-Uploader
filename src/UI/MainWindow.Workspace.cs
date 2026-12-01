using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Ellipse = System.Windows.Shapes.Ellipse;
using System.Windows.Threading;
using SteamworkUploader.Models;
using SteamworkUploader.Services;

namespace SteamworkUploader;

public partial class MainWindow
{
    private readonly Dictionary<string, (int Title, int Body, double BodyOffset)> _positions = new();
    private readonly List<UploadRequest> _failedRetries = [];
    private (ulong Id, string Path) _publishedCover;
    private bool _planQueued;
    private bool? _compact;
    private int _lastEditorTab = 1;
    private RadioButton? _reviewReturnTab;

    private void RememberPublishedCover(UploadRequest request)
    {
        if (request.PreviewPath != null && WorkshopItemIdParser.TryParse(WorkshopIdTextBox.Text, out ulong id))
            _publishedCover = (id, request.PreviewPath);
    }

    private void SaveActiveProjectIfNeeded()
    {
        if (string.IsNullOrWhiteSpace(_selectedFolder))
            return;

        SaveCurrentDraft();
        WorkshopItemIdParser.TryParse(WorkshopIdTextBox.Text, out ulong currentId);
        RecordRecentProject(_selectedFolder, currentId, _onlineSnapshot?.Title ?? TitleTextBox.Text);
    }

    private void ResetWorkspace(UploadMode mode, bool pageOnly = false)
    {
        _onlinePreviewLoadVersion++;
        _publishedCover = default;
        _selectedFolder = string.Empty;
        _selectedFolderFileCount = 0;
        _selectedFolderBytes = 0;
        _selectedFolderInfoStatus = null;

        SetFolderPathText(string.Empty);
        RefreshFolderInfoBanner();
        ResetTranslationContext();

        _suppressUiEvents = true;
        WorkshopIdTextBox.Clear();
        SetTags([]);
        PageOnly.IsChecked = pageOnly;
        IncludeDescription.IsChecked = true;
        _visibility = mode == UploadMode.Create ? WorkshopVisibility.Private : null;
        SelectContentLanguage(DefaultContentLanguage());
        _suppressUiEvents = false;

        ClearLocalPreview(writeLog: false);
        ClearPreviewImageVisual();
        SetMode(mode);
        RefreshCounters();
        RefreshRecentList();
        QueuePlan();
    }

    private void StartFreshSession(UploadMode mode, bool pageOnly = false)
    {
        if (IsBusy)
            return;

        ProjectMenu.IsOpen = false;
        SaveActiveProjectIfNeeded();
        ResetWorkspace(mode, pageOnly);
        EnterWorkspace();
        Nav0.IsChecked = true;
        if (mode == UploadMode.Update)
            WorkshopIdTextBox.Focus();
        AddLog(LocalizationService.Get(mode == UploadMode.Create ? "ModeCreateSelected" : "ModeUpdateSelected"));
    }

    private void OpenLink_Click(object sender, RoutedEventArgs e) => StartFreshSession(UploadMode.Update, pageOnly: true);

    private void BackToWelcome_Click(object sender, RoutedEventArgs e)
    {
        ProjectMenu.IsOpen = false;
        if (IsBusy || IsDialogOpen) return;
        SaveActiveProjectIfNeeded();
        ResetWorkspace(UploadMode.Create);
        Welcome.Visibility = Visibility.Visible;
        ActionButton.Visibility = Visibility.Collapsed;
    }

    private void EnterWorkspace()
    {
        bool wasWelcome = Welcome.Visibility == Visibility.Visible;
        Welcome.Visibility = Visibility.Collapsed;
        ActionButton.Visibility = Visibility.Visible;
        if (wasWelcome)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => AnimateLanguage(animate: false)));
    }

    private void QueuePlan()
    {
        if (!IsLoaded || _planQueued) return;
        _planQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _planQueued = false;
            RefreshReleasePlan();
        }));
    }

    private void RefreshReleasePlan()
    {
        ActionButton.Visibility = Welcome.IsVisible ? Visibility.Collapsed : Visibility.Visible;
        var request = BuildRequest();
        string L(string key) => LocalizationService.Get(key);

        string activeTitle = TitleTextBox.Text.Trim();
        string? title = activeTitle.Length > 0 ? activeTitle : _onlineSnapshot?.Title;
        ProjectTitle.Text = !string.IsNullOrWhiteSpace(title)
            ? title
            : _selectedFolder.Length > 0
                ? Path.GetFileName(_selectedFolder)
                : !string.IsNullOrWhiteSpace(request.Title)
                    ? request.Title
                    : L("ChooseProject");
        ProjectSub.Text = request.WorkshopItemId > 0
            ? "#" + request.WorkshopItemId
            : _selectedFolder.Length > 0
                ? Path.GetFileName(_selectedFolder)
                : L(request.Mode == UploadMode.Create ? "NewWorkshopItem" : "WorkshopIdLabelUpdate");
        bool create = request.Mode == UploadMode.Create;
        ModeChipText.Text = L(create ? "ContractCreate" : "ContractUpdate");
        ModeChipIcon.Text = Glyph(create ? 0xE710 : 0xE895);

        PlanRowsPanel.Children.Clear();
        int changeCount = 0;

        // One row per release aspect: what it is, what will happen to it (state pill), and the concrete detail.
        void AddPlanRow(int glyph, string label, string state, PlanTone tone, string? detail = null, string detailBrushKey = "TextMutedBrush")
        {
            if (tone == PlanTone.Change)
                changeCount++;

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            (string accentKey, Brush pillBackground, string pillForegroundKey, string labelKey) = tone switch
            {
                PlanTone.Change => ("GoldBrush", PlanPillChangeBrush, "GoldLightBrush", "TextBrush"),
                PlanTone.Warning => ("WarningBrush", PlanPillWarningBrush, "WarningBrush", "TextBrush"),
                PlanTone.Error => ("DangerBrush", PlanPillErrorBrush, "DangerBrush", "TextBrush"),
                _ => ("TextFaintBrush", Brushes.Transparent, "TextFaintBrush", "TextMutedBrush")
            };

            var icon = new TextBlock
            {
                Text = Glyph(glyph),
                FontFamily = IconFont,
                FontSize = 11.5,
                Foreground = (Brush)FindResource(accentKey),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 9, 0)
            };
            var labelText = new TextBlock
            {
                Text = label,
                Foreground = (Brush)FindResource(labelKey),
                FontSize = 12.5,
                FontWeight = tone == PlanTone.Keep ? FontWeights.Normal : FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var pill = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(7, 1, 7, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                Background = pillBackground,
                Child = new TextBlock
                {
                    Text = state,
                    FontSize = 11,
                    FontWeight = tone == PlanTone.Keep ? FontWeights.Normal : FontWeights.SemiBold,
                    Foreground = (Brush)FindResource(pillForegroundKey)
                }
            };
            Grid.SetColumn(labelText, 1);
            Grid.SetColumn(pill, 2);
            grid.Children.Add(icon);
            grid.Children.Add(labelText);
            grid.Children.Add(pill);

            if (!string.IsNullOrWhiteSpace(detail))
            {
                var detailText = new TextBlock
                {
                    Text = detail,
                    Foreground = (Brush)FindResource(detailBrushKey),
                    FontSize = 11.5,
                    Margin = new Thickness(0, 2, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetRow(detailText, 1);
                Grid.SetColumn(detailText, 1);
                Grid.SetColumnSpan(detailText, 2);
                grid.Children.Add(detailText);
            }

            PlanRowsPanel.Children.Add(new Border
            {
                Child = grid,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7, 8, 7),
                Margin = new Thickness(0, 2, 0, 2),
                BorderThickness = new Thickness(2, 0, 0, 0),
                BorderBrush = tone == PlanTone.Keep ? Brushes.Transparent : (Brush)FindResource(accentKey),
                Background = tone switch
                {
                    PlanTone.Change => (Brush)FindResource("GoldDimBrush"),
                    PlanTone.Warning => PlanRowWarningBrush,
                    PlanTone.Error => PlanRowErrorBrush,
                    _ => Brushes.Transparent
                }
            });
        }

        // MOD files
        bool pageOnly = !create && PageOnly.IsChecked == true;
        if (pageOnly)
        {
            AddPlanRow(0xE8B7, L("SummaryRowFolder"), L("PlanStateSkip"), PlanTone.Keep);
        }
        else if (request.FolderPath.Length > 0)
        {
            string folderName = Path.GetFileName(request.FolderPath);
            string folderDetail = string.Equals(request.FolderPath, _selectedFolder, StringComparison.OrdinalIgnoreCase) && _selectedFolderFileCount > 0
                ? LocalizationService.Format("PlanFolderDetailFormat", folderName, _selectedFolderFileCount, FormatBytes(_selectedFolderBytes))
                : folderName;
            AddPlanRow(0xE8B7, L("SummaryRowFolder"), L("PlanStateUpload"), PlanTone.Change, folderDetail, "GoldLightBrush");
        }
        else
        {
            AddPlanRow(0xE8B7, L("SummaryRowFolder"), L("PlanStateMissing"), PlanTone.Error, L("ValidationFolder"), "DangerBrush");
        }

        // Cover image
        if (request.PreviewPath != null)
        {
            string previewDetail = _previewOversized
                ? L("ValidationPreviewTooLarge")
                : LocalizationService.Format("PlanPreviewDetailFormat", Path.GetFileName(request.PreviewPath), _previewWidth, _previewHeight, FormatBytes(_previewBytes));
            AddPlanRow(0xEB9F, L("SummaryRowPreview"), L(create ? "PlanStateSet" : "PlanStateReplace"),
                _previewOversized ? PlanTone.Error : PlanTone.Change, previewDetail, _previewOversized ? "DangerBrush" : "GoldLightBrush");
        }
        else if (create)
        {
            AddPlanRow(0xEB9F, L("SummaryRowPreview"), L("PlanStateMissing"), PlanTone.Warning, L("ValidationPreview"), "WarningBrush");
        }
        else
        {
            AddPlanRow(0xEB9F, L("SummaryRowPreview"), L("PlanStateKeep"), PlanTone.Keep);
        }

        // Tags
        if (request.Tags != null)
        {
            AddPlanRow(0xE8EC, L("SummaryRowTags"), L(create ? "PlanStateSet" : "PlanStateReplace"), PlanTone.Change,
                request.Tags.Count == 0 ? L("SummaryEmpty") : string.Join(" · ", request.Tags), "GoldLightBrush");
        }
        else
        {
            AddPlanRow(0xE8EC, L("SummaryRowTags"), L("PlanStateKeep"), PlanTone.Keep);
        }

        // Visibility
        bool visChanged = request.Visibility.HasValue;
        if (visChanged)
        {
            AddPlanRow(0xE890, L("SummaryRowVisibility"), L(create ? "PlanStateSet" : "PlanStateChange"), PlanTone.Change,
                GetVisibilityDisplayName(request.Visibility), request.Visibility == WorkshopVisibility.Public ? "WarningBrush" : "GoldLightBrush");
        }
        else
        {
            AddPlanRow(0xE890, L("SummaryRowVisibility"), L("PlanStateKeep"), PlanTone.Keep);
        }

        // Release-wide change note (blank = not submitted)
        string note = request.ChangeLog.Trim();
        NavNotesDot.Visibility = note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Evaluate actual per-language title/description edits against the online baseline (independent of Steam fallback pairing)
        bool includeBody = create || IncludeDescription.IsChecked == true;
        var titleChangedLanguages = new List<string>();
        var bodyWillSubmitLanguages = new List<string>();
        bool anyTabContentChanged = false;
        int filledLanguages = 0;

        foreach (RadioButton tab in ContentTabs.Children)
        {
            string lang = (string)tab.Tag;
            _drafts.TryGetValue(lang, out var draft);
            string draftTitle = (lang == _contentLanguage ? TitleTextBox.Text : draft.Title ?? string.Empty).Trim();
            string draftBody = lang == _contentLanguage ? DescriptionTextBox.Text : draft.Body ?? string.Empty;
            var diff = create
                ? (TitleChanged: draftTitle.Length > 0, BodyChanged: draftBody.Length > 0)
                : WorkshopLanguages.DiffLocalizedUpdate(draftTitle, draftBody, Baseline(request.WorkshopItemId, lang), includeBody) is var d
                    ? (d.TitleChanged, d.BodyChanged)
                    : default;

            if (diff.TitleChanged)
                titleChangedLanguages.Add(LanguageName(lang));
            if (diff.BodyChanged)
                bodyWillSubmitLanguages.Add(LanguageName(lang));

            bool filled = draftTitle.Length > 0 || draftBody.Length > 0;
            if (filled)
                filledLanguages++;

            LanguageTabState state = (diff.TitleChanged || diff.BodyChanged)
                ? LanguageTabState.Changed
                : filled ? LanguageTabState.Filled : LanguageTabState.Empty;
            anyTabContentChanged |= ApplyLanguageTabState(tab, LanguageName(lang), state);
        }
        LanguageFillText.Text = LocalizationService.Format("LanguagesFilledFormat", filledLanguages);

        // Title row
        if (titleChangedLanguages.Count > 0)
        {
            AddPlanRow(0xE8D2, L("SummaryRowTitle"), L(create ? "PlanStateSet" : "PlanStateUpdate"), PlanTone.Change,
                string.Join(" · ", titleChangedLanguages), "GoldLightBrush");
        }
        else if (create)
        {
            AddPlanRow(0xE8D2, L("SummaryRowTitle"), L("PlanStateMissing"), PlanTone.Error, L("ValidationTitle"), "DangerBrush");
        }
        else
        {
            AddPlanRow(0xE8D2, L("SummaryRowTitle"), L("PlanStateKeep"), PlanTone.Keep);
        }

        // Description row
        if (bodyWillSubmitLanguages.Count > 0)
        {
            AddPlanRow(0xE8A5, L("SummaryRowDescription"), L(create ? "PlanStateSet" : "PlanStateUpdate"), PlanTone.Change,
                string.Join(" · ", bodyWillSubmitLanguages), "GoldLightBrush");
        }
        else if (!includeBody)
        {
            AddPlanRow(0xE8A5, L("SummaryRowDescription"), L("PlanStateSkip"), PlanTone.Keep);
        }
        else
        {
            AddPlanRow(0xE8A5, L("SummaryRowDescription"), L("PlanStateKeep"), PlanTone.Keep);
        }

        // Release note row
        if (note.Length > 0)
        {
            AddPlanRow(0xE70B, L("SummaryRowChangeLog"), L("PlanStateAttach"), PlanTone.Change);
        }
        else
        {
            AddPlanRow(0xE70B, L("SummaryRowChangeLog"), L("PlanStateNone"), PlanTone.Keep);
        }

        PlanSummaryText.Text = changeCount > 0 ? LocalizationService.Format("PlanChangesFormat", changeCount) : L("PlanNoChanges");
        PlanSummaryText.Foreground = (Brush)FindResource(changeCount > 0 ? "GoldBrush" : "TextFaintBrush");

        if (anyTabContentChanged)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => AnimateLanguage(animate: false)));

        bool hasPendingChanges = changeCount > 0 || ReleaseResultPanel.IsVisible;
        Nav2Dot.Visibility = hasPendingChanges ? Visibility.Visible : Visibility.Collapsed;

        ProjectMenu.IsEnabled = ProjectButton.IsEnabled = !IsBusy && !IsDialogOpen;
    }

    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly Brush PlanPillChangeBrush = FreezeBrush(0x2E, 0xD8, 0xB8, 0x78);
    private static readonly Brush PlanPillWarningBrush = FreezeBrush(0x24, 0xE5, 0xA9, 0x4C);
    private static readonly Brush PlanPillErrorBrush = FreezeBrush(0x26, 0xE2, 0x65, 0x65);
    private static readonly Brush PlanRowWarningBrush = FreezeBrush(0x10, 0xE5, 0xA9, 0x4C);
    private static readonly Brush PlanRowErrorBrush = FreezeBrush(0x14, 0xE2, 0x65, 0x65);

    private static Brush FreezeBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private enum PlanTone
    {
        Keep,
        Change,
        Warning,
        Error
    }

    private static string Glyph(int codePoint) => ((char)codePoint).ToString();

    private enum LanguageTabState
    {
        Empty,
        Filled,
        Changed
    }

    private readonly Dictionary<RadioButton, (TextBlock Label, Ellipse Dot)> _languageTabParts = new();

    // Returns true when the tab's measured width may have changed, so the sliding underline must be re-measured.
    private bool ApplyLanguageTabState(RadioButton tab, string label, LanguageTabState state)
    {
        bool layoutChanged = false;
        if (!_languageTabParts.TryGetValue(tab, out var parts))
        {
            var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            // The dot always reserves its slot so toggling state never shifts neighbouring tabs.
            var dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(7, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(text);
            panel.Children.Add(dot);
            tab.Content = panel;
            parts = (text, dot);
            _languageTabParts[tab] = parts;
            layoutChanged = true;
        }

        if (!string.Equals(parts.Label.Text, label, StringComparison.Ordinal))
        {
            parts.Label.Text = label;
            layoutChanged = true;
        }

        switch (state)
        {
            case LanguageTabState.Changed:
                parts.Dot.Visibility = Visibility.Visible;
                parts.Dot.Fill = (Brush)FindResource("GoldBrush");
                parts.Dot.Stroke = null;
                tab.ToolTip = LocalizationService.Get("LangStateChanged");
                break;
            case LanguageTabState.Filled:
                parts.Dot.Visibility = Visibility.Visible;
                parts.Dot.Fill = Brushes.Transparent;
                parts.Dot.Stroke = (Brush)FindResource("TextMutedBrush");
                parts.Dot.StrokeThickness = 1;
                tab.ToolTip = LocalizationService.Get("LangStateFilled");
                break;
            default:
                parts.Dot.Visibility = Visibility.Hidden;
                tab.ToolTip = LocalizationService.Get("LangStateEmpty");
                break;
        }

        return layoutChanged;
    }

    private void BbTool_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || sender is not Button { Tag: string tag })
            return;

        TextBox box = DescriptionTextBox;
        string selected = box.SelectedText;
        int start = box.SelectionStart;
        string newLine = Environment.NewLine;

        string open;
        string close;
        string inner = selected;
        int selectOffset = -1;
        int selectLength = 0;

        switch (tag)
        {
            case "url":
                open = "[url=https://]";
                close = "[/url]";
                // Select the placeholder address so it can be typed over directly.
                selectOffset = "[url=".Length;
                selectLength = "https://".Length;
                break;
            case "list":
                open = "[list]" + newLine + "[*]";
                close = newLine + "[/list]";
                inner = selected.Replace("\r\n", "\n").Replace("\n", newLine + "[*]");
                break;
            case "hr":
                open = (start > 0 && box.Text[start - 1] != '\n' ? newLine : string.Empty) + "[hr][/hr]" + newLine;
                close = string.Empty;
                inner = selected;
                break;
            default:
                open = $"[{tag}]";
                close = $"[/{tag}]";
                break;
        }

        box.Focus();
        box.SelectedText = open + inner + close;
        if (selectOffset >= 0)
            box.Select(start + selectOffset, selectLength);
        else if (selected.Length == 0 && close.Length > 0)
            box.Select(start + open.Length, 0);
        else
            box.Select(start + open.Length + inner.Length + close.Length, 0);
    }

    private void ResizeWorkspace()
    {
        bool compact = ActualWidth < 1020;
        if (_compact == compact) return;
        _compact = compact;

        InspectorWidth.Width = new GridLength(compact ? 0 : 332);
        Nav2.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        InspectorHeader.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;

        if (compact)
        {
            if (WorkspaceGrid.Children.Contains(InspectorCard))
                WorkspaceGrid.Children.Remove(InspectorCard);
            if (!CompactInspectorHost.Children.Contains(InspectorCard))
                CompactInspectorHost.Children.Add(InspectorCard);

            InspectorCard.Background = (Brush)FindResource("CardBrush");
            InspectorCard.Padding = new Thickness(24, 20, 24, 22);
            InspectorCard.Margin = new Thickness(0);
            InspectorCard.VerticalAlignment = VerticalAlignment.Stretch;

            if (ReviewPanel.IsVisible || ReleaseResultPanel.IsVisible)
                Nav2.IsChecked = true;
        }
        else
        {
            if (CompactInspectorHost.Children.Contains(InspectorCard))
                CompactInspectorHost.Children.Remove(InspectorCard);
            if (!WorkspaceGrid.Children.Contains(InspectorCard))
                WorkspaceGrid.Children.Add(InspectorCard);

            Grid.SetColumn(InspectorCard, 1);
            Grid.SetRow(InspectorCard, 1);
            Grid.SetRowSpan(InspectorCard, 2);
            InspectorCard.Background = (Brush)FindResource("SurfaceBrush");
            InspectorCard.Padding = new Thickness(16, 14, 14, 14);
            InspectorCard.Margin = new Thickness(16, 0, 0, 14);
            InspectorCard.VerticalAlignment = VerticalAlignment.Stretch;

            if (Nav2.IsChecked == true)
                (_lastEditorTab == 0 ? Nav0 : _lastEditorTab == 3 ? NavNotes : Nav1).IsChecked = true;
        }

        UpdateCompactPanelVisibility();
    }

    private void UpdateCompactPanelVisibility()
    {
        if (_compact == true)
        {
            bool showInspector = Nav2.IsChecked == true;
            CompactInspectorHost.Visibility = showInspector ? Visibility.Visible : Visibility.Collapsed;
            InspectorCard.Visibility = showInspector ? Visibility.Visible : Visibility.Collapsed;
            FormPanel.Visibility = showInspector ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            CompactInspectorHost.Visibility = Visibility.Collapsed;
            InspectorCard.Visibility = Visibility.Visible;
            FormPanel.Visibility = Visibility.Visible;
        }
    }

    private void ProjectMenu_Click(object sender, RoutedEventArgs e) => ProjectMenu.IsOpen = !ProjectMenu.IsOpen;
    private void Scope_Click(object sender, RoutedEventArgs e) => QueuePlan();

    private void WorkspaceTab_Checked(object sender, RoutedEventArgs e)
    {
        if (Nav1.IsChecked == true) _lastEditorTab = 1;
        else if (Nav0.IsChecked == true) _lastEditorTab = 0;
        else if (NavNotes.IsChecked == true) _lastEditorTab = 3;

        if (!IsLoaded) return;
        UpdateCompactPanelVisibility();

        if (Nav2.IsChecked == true)
        {
            PlanRowsScroll.ScrollToTop();
            if (SystemParameters.ClientAreaAnimation)
                InspectorCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0.78, 1, TimeSpan.FromMilliseconds(140)));
            return;
        }

        if (SystemParameters.ClientAreaAnimation)
            FormPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0.78, 1, TimeSpan.FromMilliseconds(140)));
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => AnimateLanguage(animate: false)));
    }

    private void ContentTabs_SizeChanged(object sender, SizeChangedEventArgs e) => AnimateLanguage(animate: false);

    private void AnimateLanguage(bool animate = true)
    {
        if (!ContentTabs.IsVisible) return;
        var tab = ContentTabs.Children.OfType<RadioButton>().FirstOrDefault(b => Equals(b.Tag, _contentLanguage));
        if (tab is null || tab.ActualWidth <= 0) return;

        double x = tab.TranslatePoint(new Point(), ContentTabs).X;
        double previous = TabShift.X;
        TabShift.BeginAnimation(TranslateTransform.XProperty, null);
        TabShift.X = x;
        TabLine.Width = Math.Max(1, tab.ActualWidth);
        if (animate && SystemParameters.ClientAreaAnimation && Math.Abs(previous - x) > 0.5)
        {
            TabShift.BeginAnimation(
                TranslateTransform.XProperty,
                new DoubleAnimation(previous, x, TimeSpan.FromMilliseconds(140))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop
                });
        }
    }

    private Task<bool> ReviewInInspectorAsync(string title, IReadOnlyList<(string Label, string Value, bool Emphasize)> rows)
    {
        _dialogCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ReviewTitle.Text = title;
        ReviewRowsPanel.Children.Clear();

        for (int index = 0; index < rows.Count; index++)
        {
            var (label, value, emphasize) = rows[index];
            if (index > 0)
            {
                ReviewRowsPanel.Children.Add(new Border
                {
                    Height = 1,
                    Background = (Brush)FindResource("HairlineBrush"),
                    Margin = new Thickness(0, 7, 0, 7)
                });
            }

            var block = new StackPanel();
            block.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                FontSize = 11.5
            });
            string displayValue = value.Length > 260 ? value.Substring(0, 260) + "…" : value;
            block.Children.Add(new TextBlock
            {
                Text = displayValue,
                Foreground = (Brush)FindResource(emphasize ? "GoldLightBrush" : "TextBrush"),
                FontWeight = emphasize ? FontWeights.SemiBold : FontWeights.Normal,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            });
            ReviewRowsPanel.Children.Add(block);
        }

        _reviewReturnTab = Nav2.IsChecked == true ? null : (Nav0.IsChecked == true ? Nav0 : NavNotes.IsChecked == true ? NavNotes : Nav1);
        if (_compact == true)
        {
            Nav2.IsChecked = true;
            UpdateCompactPanelVisibility();
        }
        InspectorEdit.Visibility = Visibility.Collapsed;
        ReleaseResultPanel.Visibility = Visibility.Collapsed;
        ReviewPanel.Visibility = Visibility.Visible;
        FormPanel.IsEnabled = ProjectActions.IsEnabled = ProjectButton.IsEnabled = ActionButton.IsEnabled = Nav0.IsEnabled = Nav1.IsEnabled = NavNotes.IsEnabled = Nav2.IsEnabled = LanguageButton.IsEnabled = AccountChip.IsEnabled = false;
        return _dialogCompletion.Task;
    }

    private void EndInspectorReview(bool accepted = false)
    {
        if (ReviewPanel.Visibility != Visibility.Visible) return;
        ReviewPanel.Visibility = Visibility.Collapsed;
        InspectorEdit.Visibility = Visibility.Visible;
        FormPanel.IsEnabled = ProjectActions.IsEnabled = ProjectButton.IsEnabled = ActionButton.IsEnabled = Nav0.IsEnabled = Nav1.IsEnabled = NavNotes.IsEnabled = Nav2.IsEnabled = true;
        if (!accepted && _compact == true && _reviewReturnTab != null)
            _reviewReturnTab.IsChecked = true;
        _reviewReturnTab = null;
        RefreshInteractiveState();
    }

    private void ClearReleaseResults()
    {
        _failedRetries.Clear();
        ReleaseResultsList.Children.Clear();
        ResultOpenWorkshopButton.Visibility = Visibility.Collapsed;
        RetryFailedButton.Visibility = Visibility.Collapsed;
        ReleaseResultPanel.Visibility = Visibility.Collapsed;
    }

    private void AddReleaseResultRow(string label, bool success, string? detail = null)
    {
        ReleaseResultPanel.Visibility = Visibility.Visible;
        if (_compact == true)
        {
            Nav2.IsChecked = true;
            UpdateCompactPanelVisibility();
        }

        var row = new Grid { Margin = new Thickness(0, 2.5, 0, 2.5) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new TextBlock
        {
            Text = success ? "\uE73E" : "\uE711",
            FontFamily = IconFont,
            FontSize = 11,
            Foreground = (Brush)FindResource(success ? "SuccessBrush" : "DangerBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 8, 0)
        };

        var textStack = new StackPanel();
        textStack.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = (Brush)FindResource(success ? "TextBrush" : "DangerBrush"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrWhiteSpace(detail))
        {
            textStack.Children.Add(new TextBlock
            {
                Text = detail,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 1, 0, 0)
            });
        }

        Grid.SetColumn(textStack, 1);
        row.Children.Add(icon);
        row.Children.Add(textStack);
        ReleaseResultsList.Children.Add(row);
    }

    private void UpdateReleaseResultButtons(bool canOpenWorkshop)
    {
        ResultOpenWorkshopButton.Visibility = canOpenWorkshop ? Visibility.Visible : Visibility.Collapsed;
        RetryFailedButton.Visibility = _failedRetries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
