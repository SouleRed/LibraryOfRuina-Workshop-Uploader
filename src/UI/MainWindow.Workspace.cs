using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SteamworkUploader.Models;
using SteamworkUploader.Services;

namespace SteamworkUploader;

public partial class MainWindow
{
    private readonly Dictionary<string, (int Title, int Body, double BodyOffset, int Note, double NoteOffset)> _positions = new();
    private readonly List<UploadRequest> _failedRetries = [];
    private (ulong Id, string Path) _publishedCover;
    private bool _planQueued;
    private bool? _compact;
    private bool _denseInspector;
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
        IncludeDescription.IsChecked = false;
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
        string keep = L("SummaryKeepUnchanged");
        var planned = new[] { request }.Concat(TranslationUpdates(request)).ToList();

        string? title = _onlineSnapshot?.Title;
        ProjectTitle.Text = !string.IsNullOrWhiteSpace(title)
            ? title
            : _selectedFolder.Length > 0
                ? Path.GetFileName(_selectedFolder)
                : !string.IsNullOrWhiteSpace(request.Title)
                    ? request.Title
                    : L("ChooseProject");
        ProjectSub.Text = request.WorkshopItemId > 0
            ? "#" + request.WorkshopItemId
            : L(request.Mode == UploadMode.Create ? "NewWorkshopItem" : "WorkshopIdLabelUpdate");

        PlanRowsPanel.Children.Clear();
        bool dense = _denseInspector;

        void AddPlanRow(string label, string value, string valueBrushKey, bool bold = false)
        {
            var grid = new Grid { Margin = dense ? new Thickness(0, 1.5, 0, 1.5) : new Thickness(0, 3.5, 0, 3.5) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var labelText = new TextBlock
            {
                Text = label,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                FontSize = dense ? 11.5 : 12,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 0, 12, 0)
            };
            var valueText = new TextBlock
            {
                Text = value,
                Foreground = (Brush)FindResource(valueBrushKey),
                FontSize = dense ? 11.5 : 12,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                HorizontalAlignment = HorizontalAlignment.Right,
                TextAlignment = TextAlignment.Right,
                TextWrapping = dense ? TextWrapping.NoWrap : TextWrapping.Wrap,
                TextTrimming = dense ? TextTrimming.CharacterEllipsis : TextTrimming.None
            };
            Grid.SetColumn(valueText, 1);
            grid.Children.Add(labelText);
            grid.Children.Add(valueText);
            PlanRowsPanel.Children.Add(grid);
        }

        // Folder row
        if (request.FolderPath.Length > 0)
        {
            AddPlanRow(L("SummaryRowFolder"), Path.GetFileName(request.FolderPath), "GoldLightBrush", bold: true);
        }
        else if (request.Mode == UploadMode.Create || PageOnly.IsChecked != true)
        {
            AddPlanRow(L("SummaryRowFolder"), L("ValidationFolder"), "DangerBrush");
        }
        else if (!dense)
        {
            AddPlanRow(L("SummaryRowFolder"), keep, "TextFaintBrush");
        }

        // Cover row
        if (request.PreviewPath != null)
        {
            AddPlanRow(L("SummaryRowPreview"), Path.GetFileName(request.PreviewPath), _previewOversized ? "DangerBrush" : "GoldLightBrush", bold: true);
        }
        else if (!dense || request.Mode == UploadMode.Create)
        {
            AddPlanRow(L("SummaryRowPreview"), request.Mode == UploadMode.Create ? L("SummaryEmpty") : keep, request.Mode == UploadMode.Create ? "WarningBrush" : "TextFaintBrush");
        }

        // Tags row
        if (request.Tags != null)
        {
            AddPlanRow(L("SummaryRowTags"), request.Tags.Count == 0 ? L("SummaryEmpty") : string.Join(" · ", request.Tags), "GoldLightBrush");
        }
        else if (!dense)
        {
            AddPlanRow(L("SummaryRowTags"), keep, "TextFaintBrush");
        }

        // Visibility row
        bool visChanged = request.Visibility.HasValue;
        if (!dense || visChanged)
        {
            AddPlanRow(
                L("SummaryRowVisibility"),
                GetVisibilityDisplayName(request.Visibility),
                visChanged ? (request.Visibility == WorkshopVisibility.Public ? "WarningBrush" : "GoldLightBrush") : "TextFaintBrush",
                bold: visChanged);
        }

        // Per-language rows
        var languageChanges = new List<(string Language, List<string> Fields)>();
        bool anyTabContentChanged = false;
        foreach (RadioButton tab in ContentTabs.Children)
        {
            string lang = (string)tab.Tag;
            var text = planned.Find(x => x.Language == lang);
            var fields = new List<string>();
            if (text?.Title is { Length: > 0 }) fields.Add(L("TitleLabel"));
            if (text?.Description != null) fields.Add(L("DescriptionLabel"));
            if (_drafts.TryGetValue(lang, out var draft) && !string.IsNullOrWhiteSpace(draft.Note)) fields.Add(L("ChangeLogLabel"));

            string label = LanguageName(lang) + (fields.Count == 0 ? "" : " •");
            if (!Equals(tab.Content, label))
            {
                tab.Content = label;
                anyTabContentChanged = true;
            }
            if (fields.Count != 0)
                languageChanges.Add((lang, fields));
        }

        if (languageChanges.Count > 0)
        {
            if (dense)
            {
                AddPlanRow(L("CopyTab"), string.Join(" · ", languageChanges.Select(item => LanguageName(item.Language))), "GoldLightBrush", bold: true);
            }
            else
            {
                PlanRowsPanel.Children.Add(new Border
                {
                    Height = 1,
                    Background = (Brush)FindResource("BorderBrush"),
                    Margin = new Thickness(0, 8, 0, 6)
                });

                foreach (var (lang, fields) in languageChanges)
                    AddPlanRow(LanguageName(lang), string.Join(" · ", fields), "GoldLightBrush", bold: true);
            }
        }
        else if (dense && PlanRowsPanel.Children.Count == 0)
        {
            AddPlanRow(L("SummaryRowVisibility"), keep, "TextFaintBrush");
        }

        if (anyTabContentChanged)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => AnimateLanguage(animate: false)));

        bool hasPendingChanges = languageChanges.Count > 0
            || request.PreviewPath != null
            || request.Tags != null
            || visChanged
            || (request.FolderPath.Length > 0 && PageOnly.IsChecked != true)
            || ReleaseResultPanel.IsVisible;
        Nav2Dot.Visibility = hasPendingChanges ? Visibility.Visible : Visibility.Collapsed;

        CompareButton.IsEnabled = !IsBusy && Baseline(request.WorkshopItemId, _contentLanguage).HasValue;
        ProjectMenu.IsEnabled = ProjectButton.IsEnabled = !IsBusy && !IsDialogOpen;
    }

    private void ResizeWorkspace()
    {
        bool compact = ActualWidth < 1020;
        bool dense = !compact && ActualHeight < 760;

        bool compactChanged = _compact != compact;
        bool denseChanged = _denseInspector != dense;
        if (!compactChanged && !denseChanged) return;

        _compact = compact;
        _denseInspector = dense;

        if (compactChanged)
        {
            InspectorWidth.Width = new GridLength(compact ? 0 : 332);
            Nav2.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            InspectorHeader.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;

            if (compact)
            {
                if (WorkspaceGrid.Children.Contains(InspectorCard))
                    WorkspaceGrid.Children.Remove(InspectorCard);
                CompactInspectorScroll.Content = InspectorCard;

                InspectorCard.Background = (Brush)FindResource("CardBrush");
                InspectorCard.Padding = new Thickness(24, 20, 24, 22);
                InspectorCard.Margin = new Thickness(0, 14, 0, 16);
                InspectorCard.VerticalAlignment = VerticalAlignment.Top;
                InspectorEditScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;

                if (ReviewPanel.IsVisible || ReleaseResultPanel.IsVisible)
                    Nav2.IsChecked = true;
            }
            else
            {
                if (ReferenceEquals(CompactInspectorScroll.Content, InspectorCard))
                    CompactInspectorScroll.Content = null;
                if (!WorkspaceGrid.Children.Contains(InspectorCard))
                    WorkspaceGrid.Children.Add(InspectorCard);

                Grid.SetColumn(InspectorCard, 1);
                Grid.SetRow(InspectorCard, 1);
                Grid.SetRowSpan(InspectorCard, 2);
                InspectorCard.Background = (Brush)FindResource("SurfaceBrush");
                InspectorCard.Margin = new Thickness(16, 0, 0, 14);
                InspectorCard.VerticalAlignment = VerticalAlignment.Stretch;
                InspectorEditScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;

                if (Nav2.IsChecked == true)
                    (_lastEditorTab == 0 ? Nav0 : Nav1).IsChecked = true;
            }
        }

        // In wide mode with shorter window height, compress vertical spacing and hide the visibility hint
        // so the sidebar stays scrollbar-free down to MinHeight (640px).
        if (!compact)
        {
            InspectorCard.Padding = dense ? new Thickness(14, 10, 14, 10) : new Thickness(16, 14, 14, 14);
            InspectorHeader.Padding = dense ? new Thickness(2, 0, 2, 7) : new Thickness(2, 0, 2, 10);
            InspectorHeader.Margin = dense ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 0, 12);
        }

        ScopeBorder.Padding = dense ? new Thickness(10, 7, 10, 7) : new Thickness(12, 10, 12, 10);
        ScopeBorder.Margin = dense ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 0, 14);
        PageOnly.Margin = dense ? new Thickness(0, 0, 0, 6) : new Thickness(0, 0, 0, 10);
        PlanRowsPanel.Margin = dense ? new Thickness(2, 0, 2, 6) : new Thickness(2, 0, 2, 10);
        CompareButton.MinHeight = dense ? 30 : 34;
        CompareButton.Margin = dense ? new Thickness(0, 0, 0, 8) : new Thickness(0, 2, 0, 14);
        InspectorDivider.Margin = dense ? new Thickness(0, 0, 0, 8) : new Thickness(0, 0, 0, 12);
        VisibilityHintText.Visibility = dense ? Visibility.Collapsed : Visibility.Visible;

        if (denseChanged)
            QueuePlan();

        UpdateCompactPanelVisibility();
    }

    private void InspectorEditScroll_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (_compact != true || e.Handled)
            return;

        e.Handled = true;
        var forwarded = new System.Windows.Input.MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender
        };
        CompactInspectorScroll.RaiseEvent(forwarded);
    }

    private void UpdateCompactPanelVisibility()
    {
        if (_compact == true)
        {
            bool showInspector = Nav2.IsChecked == true;
            CompactInspectorScroll.Visibility = showInspector ? Visibility.Visible : Visibility.Collapsed;
            InspectorCard.Visibility = showInspector ? Visibility.Visible : Visibility.Collapsed;
            FormScrollViewer.Visibility = showInspector ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            CompactInspectorScroll.Visibility = Visibility.Collapsed;
            InspectorCard.Visibility = Visibility.Visible;
            FormScrollViewer.Visibility = Visibility.Visible;
        }
    }

    private void ProjectMenu_Click(object sender, RoutedEventArgs e) => ProjectMenu.IsOpen = !ProjectMenu.IsOpen;
    private void Scope_Click(object sender, RoutedEventArgs e) => QueuePlan();

    private void WorkspaceTab_Checked(object sender, RoutedEventArgs e)
    {
        if (Nav1.IsChecked == true) _lastEditorTab = 1;
        else if (Nav0.IsChecked == true) _lastEditorTab = 0;

        if (!IsLoaded) return;
        UpdateCompactPanelVisibility();

        if (Nav2.IsChecked == true)
        {
            CompactInspectorScroll.ScrollToTop();
            InspectorEditScroll.ScrollToTop();
            if (SystemParameters.ClientAreaAnimation)
                InspectorCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0.78, 1, TimeSpan.FromMilliseconds(140)));
            return;
        }

        FormScrollViewer.ScrollToTop();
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

        _reviewReturnTab = Nav2.IsChecked == true ? null : (Nav0.IsChecked == true ? Nav0 : Nav1);
        if (_compact == true)
        {
            Nav2.IsChecked = true;
            UpdateCompactPanelVisibility();
        }
        InspectorEditScroll.Visibility = Visibility.Collapsed;
        ReleaseResultPanel.Visibility = Visibility.Collapsed;
        ReviewPanel.Visibility = Visibility.Visible;
        FormPanel.IsEnabled = ProjectActions.IsEnabled = ProjectButton.IsEnabled = ActionButton.IsEnabled = Nav0.IsEnabled = Nav1.IsEnabled = Nav2.IsEnabled = LanguageButton.IsEnabled = AccountChip.IsEnabled = false;
        return _dialogCompletion.Task;
    }

    private void EndInspectorReview(bool accepted = false)
    {
        if (ReviewPanel.Visibility != Visibility.Visible) return;
        ReviewPanel.Visibility = Visibility.Collapsed;
        InspectorEditScroll.Visibility = Visibility.Visible;
        FormPanel.IsEnabled = ProjectActions.IsEnabled = ProjectButton.IsEnabled = ActionButton.IsEnabled = Nav0.IsEnabled = Nav1.IsEnabled = Nav2.IsEnabled = true;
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
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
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

    private System.Windows.Controls.Primitives.UniformGrid ComparisonColumns(string online, string local)
    {
        var columns = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        foreach (var (key, text, accent) in new[] { ("RemoteDraft", online, "TextGoldBrush"), ("LocalDraft", local, "GoldLightBrush") })
        {
            var card = new Border
            {
                Background = (Brush)FindResource("InputBrush"),
                BorderBrush = (Brush)FindResource("BorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(4)
            };
            var column = new StackPanel();
            column.Children.Add(new TextBlock
            {
                Text = LocalizationService.Get(key),
                FontWeight = FontWeights.SemiBold,
                FontSize = 12,
                Foreground = (Brush)FindResource(accent),
                Margin = new Thickness(0, 0, 0, 6)
            });
            column.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(text) ? LocalizationService.Get("SummaryEmpty") : text,
                Foreground = (Brush)FindResource(string.IsNullOrWhiteSpace(text) ? "TextFaintBrush" : "TextBrush"),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19,
                FontSize = 12.5
            });
            card.Child = column;
            columns.Children.Add(card);
        }
        return columns;
    }

    private async void Compare_Click(object sender, RoutedEventArgs e)
    {
        WorkshopItemIdParser.TryParse(WorkshopIdTextBox.Text, out ulong id);
        if (Baseline(id, _contentLanguage) is not { } remote) return;
        var dialog = ShowDialogAsync("\uE8AB", LanguageName(_contentLanguage) + " · " + LocalizationService.Get("CompareText"), "", null, LocalizationService.Get("DoneButton"), null);
        DialogRowsPanel.Children.Add(ComparisonColumns(remote.Title + "\n\n" + remote.Body, TitleTextBox.Text + "\n\n" + DescriptionTextBox.Text));
        await dialog;
    }
}
