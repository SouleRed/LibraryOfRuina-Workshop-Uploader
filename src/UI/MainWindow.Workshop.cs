using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SteamworkUploader.Models;
using SteamworkUploader.Services;

namespace SteamworkUploader;

public partial class MainWindow
{
    private static readonly HttpClient PreviewHttpClient = new() { Timeout = TimeSpan.FromSeconds(15) };

    private void InitializeSteam()
    {
        if (_isConnectingSteam)
            return;

        _isConnectingSteam = true;
        RefreshInteractiveState();
        SteamStatusDot.Fill = (Brush)FindResource("GoldBrush");
        SteamStatusText.Text = LocalizationService.Get("ConnectingSteam");
        AvatarEllipse.Fill = (Brush)FindResource("GoldDimBrush");
        AvatarFallbackGlyph.Visibility = Visibility.Visible;

        try
        {
            _steamSession.Initialize(SteamAppId);
            _isConnectingSteam = false;
            UpdateSteamStatus();
            _ = LoadSteamAvatarAsync();
            AddLog(LocalizationService.Format("SteamInitSuccess", SteamAppId));
        }
        catch (Exception ex)
        {
            _isConnectingSteam = false;
            _avatarLoadVersion++;
            UpdateSteamStatus();
            string message = LocalizationService.Format("SteamInitFailed", ex.Message);
            SetStatusText(message, StatusTone.Warning);
            AddLog(message);
        }
        finally
        {
            _isConnectingSteam = false;
            UpdateSteamStatus();
            RefreshInteractiveState();
        }
    }

    private void UpdateSteamStatus()
    {
        if (_isConnectingSteam)
        {
            SteamStatusDot.Fill = (Brush)FindResource("GoldBrush");
            SteamStatusText.Text = LocalizationService.Get("ConnectingSteam");
            return;
        }

        bool connected = _steamSession.IsInitialized && _steamSession.IsLoggedOn;
        SteamStatusDot.Fill = (Brush)FindResource(connected ? "SuccessBrush" : "DangerBrush");
        SteamStatusText.Text = connected
            ? _steamSession.UserName
            : LocalizationService.Get("Disconnected");
    }

    private async Task LoadSteamAvatarAsync()
    {
        int version = ++_avatarLoadVersion;
        AvatarEllipse.Fill = (Brush)FindResource("GoldDimBrush");
        AvatarFallbackGlyph.Visibility = Visibility.Visible;
        try
        {
            Steamworks.Data.Image? avatar = await _steamSession.GetAvatarAsync();
            if (version == _avatarLoadVersion && avatar is not null)
            {
                AvatarEllipse.Fill = new ImageBrush(CreateAvatarBitmap(avatar.Value)) { Stretch = Stretch.UniformToFill };
                AvatarFallbackGlyph.Visibility = Visibility.Collapsed;
            }
        }
        catch
        {
            if (version == _avatarLoadVersion)
            {
                AvatarEllipse.Fill = (Brush)FindResource("GoldDimBrush");
                AvatarFallbackGlyph.Visibility = Visibility.Visible;
            }
        }
    }

    private static BitmapSource CreateAvatarBitmap(Steamworks.Data.Image image)
    {
        int width = checked((int)image.Width);
        int height = checked((int)image.Height);
        int stride = checked(width * 4);
        int requiredLength = checked(stride * height);
        if (width == 0 || height == 0 || image.Data is null || image.Data.Length < requiredLength)
            throw new InvalidDataException("Steam returned invalid avatar data.");

        byte[] pixels = new byte[requiredLength];
        Buffer.BlockCopy(image.Data, 0, pixels, 0, requiredLength);
        for (int index = 0; index < pixels.Length; index += 4)
            (pixels[index], pixels[index + 2]) = (pixels[index + 2], pixels[index]);

        BitmapSource bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bitmap.Freeze();
        return bitmap;
    }

    private bool EnsureSteamConnected()
    {
        if (_steamSession.IsInitialized && _steamSession.IsLoggedOn)
            return true;
        SetStatus("SteamLoginRequired", StatusTone.Error);
        return false;
    }

    private void ReconnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || _isConnectingSteam)
            return;

        InitializeSteam();
    }

    // ================================================================ Request construction & submission

    private UploadRequest BuildRequest()
    {
        ulong itemId = 0;
        if (_mode == UploadMode.Update)
            WorkshopItemIdParser.TryParse(WorkshopIdTextBox.Text, out itemId);

        SaveCurrentDraft();

        // Pick a primary language that actually has edits (preferring the active tab) so single-language updates need only one API call.
        string primaryLanguage;
        if (_mode == UploadMode.Create)
        {
            primaryLanguage = _drafts.TryGetValue(_contentLanguage, out var active) && active.Title.Length > 0
                ? _contentLanguage
                : ContentLanguages.FirstOrDefault(lang => _drafts.TryGetValue(lang, out var d) && d.Title.Length > 0) ?? _contentLanguage;
        }
        else
        {
            primaryLanguage = HasLanguageTextChanges(itemId, _contentLanguage)
                ? _contentLanguage
                : ContentLanguages.FirstOrDefault(lang => HasLanguageTextChanges(itemId, lang))
                    ?? ContentLanguages.FirstOrDefault(lang => _drafts.TryGetValue(lang, out var d) && !string.IsNullOrWhiteSpace(d.Note))
                    ?? _contentLanguage;
        }

        _drafts.TryGetValue(primaryLanguage, out var primaryDraft);
        var baseline = Baseline(itemId, primaryLanguage);
        string trimmedTitle = primaryDraft.Title ?? string.Empty;
        string description = primaryDraft.Body ?? string.Empty;
        string[] tags = _tags.ToArray();

        string? requestTitle;
        string? requestDescription;
        IReadOnlyList<string>? requestTags;
        string? requestPreview;
        WorkshopVisibility? requestVisibility;

        if (_mode == UploadMode.Create)
        {
            requestTitle = trimmedTitle;
            requestDescription = description;
            requestTags = tags;
            requestPreview = _previewPath;
            requestVisibility = _visibility ?? WorkshopVisibility.Private;
        }
        else
        {
            bool titleChanged = !string.IsNullOrWhiteSpace(trimmedTitle)
                && (!baseline.HasValue || !string.Equals(trimmedTitle, baseline.Value.Title.Trim(), StringComparison.Ordinal));
            bool includeBody = IncludeDescription.IsChecked == true;
            bool bodyChanged = includeBody
                && ((baseline.HasValue && !string.Equals(description, baseline.Value.Body, StringComparison.Ordinal))
                    || (!baseline.HasValue && !string.IsNullOrEmpty(description)));

            if (titleChanged || bodyChanged)
            {
                // Steam's localized UGC update wipes the omitted half when only Title or only Description is sent.
                // Always pair both fields from the draft / online baseline whenever either text field changes.
                string? fallbackTitle = baseline.HasValue && !string.IsNullOrWhiteSpace(baseline.Value.Title)
                    ? baseline.Value.Title.Trim()
                    : !string.IsNullOrWhiteSpace(trimmedTitle) ? trimmedTitle : null;
                string? fallbackBody = baseline.HasValue
                    ? baseline.Value.Body
                    : !string.IsNullOrEmpty(description) ? description : null;

                requestTitle = titleChanged ? trimmedTitle : fallbackTitle;
                requestDescription = bodyChanged ? description : fallbackBody;
            }
            else
            {
                requestTitle = null;
                requestDescription = null;
            }

            requestTags = (_onlineSnapshot is not null && TagsEqual(tags, _onlineSnapshot.Tags))
                || (_onlineSnapshot is null && tags.Length == 0)
                    ? null
                    : tags;

            requestPreview = string.IsNullOrWhiteSpace(_previewPath) || _publishedCover == (itemId, _previewPath) ? null : _previewPath;
            requestVisibility = _visibility;
        }

        return new UploadRequest(
            _mode,
            itemId,
            _mode == UploadMode.Update && PageOnly.IsChecked == true ? string.Empty : _selectedFolder,
            requestPreview,
            requestTitle,
            requestTags,
            requestDescription,
            BuildReleaseNote(),
            requestVisibility)
        { Language = primaryLanguage };
    }

    private bool ValidateRequest(UploadRequest request)
    {
        IReadOnlyList<string> failures = UploadRequestValidator.Validate(request);
        if (request.FolderPath.Length == 0 && (request.Mode == UploadMode.Create || PageOnly.IsChecked != true))
        {
            SetStatus("ValidationFolder", StatusTone.Error);
            return false;
        }
        if (failures.Count == 0)
            return true;

        SetStatusText(string.Join("  ·  ", failures.Select(LocalizationService.Get)), StatusTone.Error);
        return false;
    }

    private List<(string Label, string Value, bool Emphasize)> BuildConfirmationRows(UploadRequest request)
    {
        string keepText = LocalizationService.Get("SummaryKeepUnchanged");
        string emptyText = LocalizationService.Get("SummaryEmpty");
        string folderName = Path.GetFileName(request.FolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        List<(string Label, string Value, bool Emphasize)> rows =
        [
            (
                LocalizationService.Get("SummaryRowTarget"),
                request.Mode == UploadMode.Create
                    ? LocalizationService.Get("NewWorkshopItem")
                    : $"#{request.WorkshopItemId}",
                true
            ),
            (
                LocalizationService.Get("SummaryRowFolder"),
                request.FolderPath.Length == 0 ? keepText : LocalizationService.Format("SummaryFolderValue", folderName, _selectedFolderFileCount, FormatBytes(_selectedFolderBytes)),
                request.FolderPath.Length > 0
            ),
            (
                LanguageName(request.Language) + " · " + LocalizationService.Get("SummaryRowTitle"),
                request.Title ?? keepText,
                request.Title is not null
            ),
            (
                LocalizationService.Get("SummaryRowTags"),
                request.Tags is null
                    ? keepText
                    : request.Tags.Count == 0
                        ? emptyText
                        : string.Join(" · ", request.Tags),
                request.Tags is not null
            ),
            (
                LanguageName(request.Language) + " · " + LocalizationService.Get("SummaryRowDescription"),
                request.Description is null
                    ? (request.Mode == UploadMode.Create ? emptyText : keepText)
                    : request.Description.Length == 0
                        ? emptyText
                        : request.Description,
                request.Description is not null
            ),
            (
                LocalizationService.Get("SummaryRowPreview"),
                string.IsNullOrWhiteSpace(request.PreviewPath)
                    ? keepText
                    : $"{Path.GetFileName(request.PreviewPath)} ({FormatBytes(_previewBytes)})",
                !string.IsNullOrWhiteSpace(request.PreviewPath)
            ),
            (
                LocalizationService.Get("SummaryRowVisibility"),
                GetVisibilityDisplayName(request.Visibility),
                request.Visibility == WorkshopVisibility.Public
            )
        ];

        if (!string.IsNullOrWhiteSpace(request.ChangeLog))
            rows.Add((LocalizationService.Get("SummaryRowChangeLog"), request.ChangeLog.Trim(), false));

        return rows;
    }

    private async void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || IsDialogOpen)
            return;

        ResetUploadProgress();
        CommitTagInput();
        var request = BuildRequest();
        if (!ValidateRequest(request))
            return;

        var translations = TranslationUpdates(request).ToList();
        bool submitPrimary = request.Mode == UploadMode.Create
            || request.FolderPath.Length > 0
            || request.Title != null
            || request.Description != null
            || request.Tags != null
            || request.PreviewPath != null
            || request.Visibility.HasValue
            || request.ChangeLog.Length > 0;

        if (!submitPrimary && translations.Count == 0)
        {
            SetStatus("NoChanges", StatusTone.Warning);
            return;
        }

        var rows = BuildConfirmationRows(request);
        rows.Add((
            LocalizationService.Get("ContentLanguage"),
            string.Join(" · ", (submitPrimary ? new[] { request.Language } : Array.Empty<string>()).Concat(translations.Select(t => t.Language)).Select(LanguageName)),
            true));

        foreach (var translation in translations)
        {
            if (translation.Title != null)
                rows.Add((LanguageName(translation.Language) + " · " + LocalizationService.Get("TitleLabel"), translation.Title, true));
            if (translation.Description != null)
                rows.Add((LanguageName(translation.Language) + " · " + LocalizationService.Get("DescriptionLabel"), translation.Description.Length == 0 ? LocalizationService.Get("SummaryEmpty") : translation.Description, false));
            var issues = UploadRequestValidator.Validate(translation, validateTarget: false);
            if (issues.Count > 0)
            {
                SetStatusText(LanguageName(translation.Language) + " · " + LocalizationService.Get(issues[0]), StatusTone.Error);
                return;
            }
        }

        bool confirmed = await ReviewInInspectorAsync(
            LocalizationService.Get(request.Mode == UploadMode.Create ? "ConfirmCreateTitle" : "ConfirmUpdateTitle"),
            rows);

        if (!confirmed || !EnsureSteamConnected())
            return;

        await ExecuteSubmissionAsync(request, submitPrimary, translations);
    }

    private async void RetryFailedButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || IsDialogOpen || _failedRetries.Count == 0)
            return;

        if (!EnsureSteamConnected())
            return;

        var retries = _failedRetries.ToList();
        var first = retries[0];
        var rest = retries.Skip(1).ToList();
        await ExecuteSubmissionAsync(first, submitPrimary: true, translations: rest);
    }

    private async Task ExecuteSubmissionAsync(UploadRequest request, bool submitPrimary, List<UploadRequest> translations)
    {
        LogUploadSummary(request);
        ClearReleaseResults();

        _isUploading = true;
        RefreshInteractiveState();
        _lastLoggedUploadPhase = null;
        _lastUploadProgressLog = DateTime.MinValue;
        _lastLoggedTransferBucket = -1;
        BeginUploadProgress();
        UploadProgressBar.IsIndeterminate = request.FolderPath.Length == 0;
        SetStatus("Uploading", StatusTone.Accent);
        AddLog(LocalizationService.Get("Uploading"));

        Progress<UploadProgressInfo> progress = new(HandleUploadProgress);
        ulong fileId = request.WorkshopItemId;
        bool needsAgreement = false;

        try
        {
            if (submitPrimary)
            {
                UploadOutcome outcome = await _uploadService.SubmitAsync(request, request.FolderPath.Length == 0 ? null : progress);
                fileId = outcome.FileId != 0 ? outcome.FileId : request.WorkshopItemId;
                needsAgreement = outcome.NeedsWorkshopAgreement;

                if (!outcome.Success)
                {
                    _failedRetries.Add(request);
                    _failedRetries.AddRange(translations);
                    string failed = LocalizationService.Format("UploadFailed", outcome.Result);
                    AddReleaseResultRow(LanguageName(request.Language), success: false, detail: outcome.Result);
                    ProgressPanel.Visibility = Visibility.Collapsed;
                    SetStatusText(failed, StatusTone.Error);
                    AddLog(failed);
                    SetLogExpanded(true);
                    UpdateReleaseResultButtons(canOpenWorkshop: fileId != 0);
                    return;
                }

                string successKey = request.Mode == UploadMode.Create ? "UploadSucceeded" : "UpdateSucceeded";
                string succeeded = LocalizationService.Format(successKey, fileId);
                AddLog(LanguageName(request.Language) + " · " + succeeded);
                AddReleaseResultRow(LanguageName(request.Language) + $"  ·  #{fileId}", success: true);

                if (fileId != 0)
                {
                    if (request.FolderPath.Length > 0)
                        RecordRecentProject(request.FolderPath, fileId, request.Title ?? _onlineSnapshot?.Title ?? TitleTextBox.Text);

                    _drafts.TryGetValue(request.Language, out var savedDraft);
                    var prevBaseline = Baseline(fileId, request.Language);
                    _baselines[(fileId, request.Language)] = (
                        request.Title ?? prevBaseline?.Title ?? savedDraft.Title ?? string.Empty,
                        request.Description ?? prevBaseline?.Body ?? string.Empty);

                    if (request.Mode == UploadMode.Create)
                    {
                        _suppressUiEvents = true;
                        _mode = UploadMode.Update;
                        _visibility = null;
                        ModeUpdateRadio.IsChecked = true;
                        SyncVisibilityRadios();
                        WorkshopIdTextBox.Text = WorkshopItemIdParser.BuildUrl(fileId);
                        _suppressUiEvents = false;
                        RefreshModeControls();
                        RefreshVisibilityControls();
                        RefreshPreviewInfo();
                    }

                    _onlineSnapshot = new WorkshopItemMetadata(
                        fileId,
                        WorkshopItemIdParser.BuildUrl(fileId),
                        _baselines[(fileId, request.Language)].Title,
                        _tags.ToArray(),
                        _baselines[(fileId, request.Language)].Body,
                        request.Visibility ?? _onlineSnapshot?.Visibility ?? WorkshopVisibility.Private,
                        _onlineSnapshot?.PreviewImageUrl);
                    _suppressUiEvents = true;
                    _visibility = null;
                    SyncVisibilityRadios();
                    _suppressUiEvents = false;
                    ClearPublishedNotes();
                    PageOnly.IsChecked = true;
                    RememberPublishedCover(request);
                }
            }

            if (fileId != 0 && translations.Count > 0)
            {
                foreach (var translation in translations)
                {
                    string step = LanguageName(translation.Language) + " · " + LocalizationService.Get("UploadingShort");
                    ProgressText.Text = step;
                    UploadProgressBar.IsIndeterminate = true;
                    AddLog(step);

                    var update = new UploadRequest(UploadMode.Update, fileId, "", null, translation.Title, null, translation.Description, "", null)
                    { Language = translation.Language };

                    try
                    {
                        var result = await _uploadService.SubmitAsync(update);
                        if (!result.Success)
                        {
                            _failedRetries.Add(update);
                            AddReleaseResultRow(LanguageName(translation.Language), success: false, detail: result.Result);
                            AddLog(LanguageName(translation.Language) + " · " + LocalizationService.Format("UploadFailed", result.Result));
                            continue;
                        }

                        _drafts.TryGetValue(translation.Language, out var tDraft);
                        _baselines[(fileId, translation.Language)] = (tDraft.Title ?? string.Empty, translation.Description ?? Baseline(fileId, translation.Language)?.Body ?? "");
                        AddReleaseResultRow(LanguageName(translation.Language), success: true);
                        AddLog(LanguageName(translation.Language) + " · " + LocalizationService.Get("ProgressComplete"));
                        if (result.NeedsWorkshopAgreement) needsAgreement = true;
                    }
                    catch (Exception ex)
                    {
                        _failedRetries.Add(update);
                        AddReleaseResultRow(LanguageName(translation.Language), success: false, detail: ex.Message);
                        AddLog(LanguageName(translation.Language) + " · " + LocalizationService.Format("UploadFailed", ex.Message));
                    }
                }
            }

            UploadProgressBar.IsIndeterminate = false;
            UpdateReleaseResultButtons(canOpenWorkshop: fileId != 0);

            if (fileId != 0 && !string.IsNullOrWhiteSpace(_selectedFolder))
                RecordRecentProject(_selectedFolder, fileId, _onlineSnapshot?.Title ?? TitleTextBox.Text);

            if (_failedRetries.Count > 0)
            {
                SetStatusText(LocalizationService.Format("UploadFailed", $"{_failedRetries.Count}"), StatusTone.Warning);
                SetLogExpanded(true);
            }
            else
            {
                CompleteUploadProgress();
                string doneText = LocalizationService.Format(request.Mode == UploadMode.Create ? "UploadSucceeded" : "UpdateSucceeded", fileId);
                SetStatusText(doneText, StatusTone.Success);
            }

            if (needsAgreement)
            {
                bool openAgreement = await ShowDialogAsync(
                    "\uE7BA",
                    LocalizationService.Get("AgreementDialogTitle"),
                    LocalizationService.Get("AgreementRequired"),
                    null,
                    LocalizationService.Get("OpenAgreementButton"),
                    LocalizationService.Get("DoneButton"));
                if (openAgreement)
                    OpenUrl("https://steamcommunity.com/sharedfiles/workshoplegalagreement");
            }
        }
        catch (Exception ex)
        {
            _failedRetries.Add(request);
            _failedRetries.AddRange(translations);
            string message = LocalizationService.Format("UploadFailed", ex.Message);
            AddReleaseResultRow(LanguageName(request.Language), success: false, detail: ex.Message);
            UpdateReleaseResultButtons(canOpenWorkshop: fileId != 0);
            ProgressPanel.Visibility = Visibility.Collapsed;
            SetStatusText(message, StatusTone.Error);
            AddLog(message);
            SetLogExpanded(true);
        }
        finally
        {
            UploadProgressBar.IsIndeterminate = false;
            _isUploading = false;
            RefreshInteractiveState();
            QueuePlan();
        }
    }

    private void HandleUploadProgress(UploadProgressInfo progress)
    {
        double? transferProgress = progress.Phase == UploadPhase.ProcessingAndUploading && progress.NativeProgress > 0.2f
            ? Math.Max(0, Math.Min(1, (progress.NativeProgress - 0.2f) / 0.7f))
            : null;
        if (progress.Phase == UploadPhase.Committing)
            UpdateUploadProgress(0.98, progress.Phase);
        else if (transferProgress.HasValue)
            UpdateUploadProgress(0.08 + transferProgress.Value * 0.88, progress.Phase);
        else
            UpdateUploadProgress(0.06, progress.Phase);

        int transferBucket = transferProgress.HasValue ? (int)(transferProgress.Value * 10) : -1;
        bool phaseChanged = _lastLoggedUploadPhase != progress.Phase;
        bool transferAdvanced = transferBucket > _lastLoggedTransferBucket;
        bool heartbeatDue = DateTime.Now - _lastUploadProgressLog >= TimeSpan.FromSeconds(15);
        if (!phaseChanged && !transferAdvanced && !heartbeatDue)
            return;

        _lastLoggedUploadPhase = progress.Phase;
        _lastLoggedTransferBucket = Math.Max(_lastLoggedTransferBucket, transferBucket);
        _lastUploadProgressLog = DateTime.Now;
        string log = transferProgress.HasValue
            ? LocalizationService.Format("UploadTransferLog", GetUploadLogPhaseText(progress.Phase), progress.Elapsed.TotalSeconds, transferProgress.Value)
            : LocalizationService.Format("UploadStageLog", GetUploadLogPhaseText(progress.Phase), progress.Elapsed.TotalSeconds);
        AddLog(log);
    }

    private void LogUploadSummary(UploadRequest request)
    {
        try
        {
            string target = request.Mode == UploadMode.Update ? request.WorkshopItemId.ToString() : LocalizationService.Get("NewWorkshopItem");
            int files = request.FolderPath.Length > 0 ? _selectedFolderFileCount : 0;
            long bytes = request.FolderPath.Length > 0 ? _selectedFolderBytes : 0;
            string previewSize = !string.IsNullOrWhiteSpace(request.PreviewPath) && File.Exists(request.PreviewPath)
                ? FormatBytes(new FileInfo(request.PreviewPath).Length)
                : LocalizationService.Get("SummaryKeepUnchanged");
            AddLog(LocalizationService.Format("UploadSummary", target, files, FormatBytes(bytes), previewSize));
        }
        catch (Exception ex)
        {
            AddLog(LocalizationService.Format("UploadSummaryFailed", ex.Message));
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.##} {units[unit]}";
    }

    // ================================================================ Fetching existing Workshop metadata

    private async void FetchWorkshopButton_Click(object sender, RoutedEventArgs e)
    {
        if (IsBusy || IsDialogOpen)
            return;

        if (!WorkshopItemIdParser.TryParse(WorkshopIdTextBox.Text, out ulong itemId))
        {
            SetStatus("ValidationWorkshopId", StatusTone.Error);
            return;
        }

        await FetchWorkshopItemAsync(itemId, autoTriggered: false);
    }

    private async Task FetchWorkshopItemAsync(ulong itemId, bool autoTriggered)
    {
        if (IsBusy)
            return;

        if (!(_steamSession.IsInitialized && _steamSession.IsLoggedOn))
        {
            SetStatus("SteamLoginRequired", autoTriggered ? StatusTone.Warning : StatusTone.Error);
            return;
        }

        _isFetchingWorkshop = true;
        RefreshInteractiveState();
        SetStatus("FetchingWorkshopInfo", StatusTone.Accent);
        AddLog(LocalizationService.Get("FetchingWorkshopInfo"));

        try
        {
            var results = await Task.WhenAll(ContentLanguages.Select(async language =>
                (Language: language, Item: await _workshopMetadataService.GetAsync(itemId, language))));
            var metadata = results.First(entry => entry.Language == _contentLanguage).Item;
            SaveCurrentDraft();

            // Directly sync all 5 languages from Steam Workshop while keeping any unsaved release notes.
            foreach (var (language, item) in results)
            {
                _drafts.TryGetValue(language, out var draft);
                _drafts[language] = (item.Title, item.Description, draft.Note ?? string.Empty);
                _baselines[(itemId, language)] = (item.Title, item.Description);
            }

            _onlineSnapshot = metadata;
            _suppressUiEvents = true;
            WorkshopIdTextBox.Text = metadata.Url;
            SetTags(metadata.Tags);
            DisplayDraft();
            _suppressUiEvents = false;

            // Sync cover image directly from Steam Workshop as well, clearing any stale local preview override.
            ClearLocalPreview(writeLog: false);

            if (!string.IsNullOrWhiteSpace(_selectedFolder))
                RecordRecentProject(_selectedFolder, metadata.ItemId, metadata.Title);

            EnterWorkspace();
            if (_selectedFolder.Length == 0) PageOnly.IsChecked = true;
            Nav1.IsChecked = true;
            RefreshOnlineInfoBanner();
            RefreshPreviewInfo();
            ResetUploadProgress();
            SetStatus("WorkshopInfoFetchedStatus", StatusTone.Success);
            AddLog(LocalizationService.Format("WorkshopInfoFetched", metadata.Title));
        }
        catch (Exception ex)
        {
            string message = LocalizationService.Format("WorkshopInfoFetchFailed", ex.Message);
            SetStatusText(message, autoTriggered ? StatusTone.Warning : StatusTone.Error);
            AddLog(message);
        }
        finally
        {
            _isFetchingWorkshop = false;
            RefreshInteractiveState();
        }
    }

    private void OpenWorkshopButton_Click(object sender, RoutedEventArgs e)
    {
        if (WorkshopItemIdParser.TryParse(WorkshopIdTextBox.Text, out ulong itemId))
            OpenWorkshopInSteam(itemId);
    }

    private void RefreshOnlineInfoBanner()
    {
        if (_mode != UploadMode.Update || _onlineSnapshot is null)
        {
            OnlineInfoText.Visibility = Visibility.Collapsed;
            return;
        }

        OnlineInfoText.Text = LocalizationService.Format(
            "OnlineSummaryFormat",
            _onlineSnapshot.Title,
            GetVisibilityDisplayName(_onlineSnapshot.Visibility),
            _onlineSnapshot.Tags.Count);
        OnlineInfoText.Visibility = Visibility.Visible;
    }

    private async Task LoadOnlinePreviewAsync(string url)
    {
        int version = ++_onlinePreviewLoadVersion;
        try
        {
            byte[] data = await PreviewHttpClient.GetByteArrayAsync(url);
            if (version != _onlinePreviewLoadVersion || !string.IsNullOrWhiteSpace(_previewPath))
                return;

            using MemoryStream stream = new(data);
            BitmapImage bitmap = new();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();

            PreviewImage.Source = bitmap;
            PreviewPlaceholder.Visibility = Visibility.Collapsed;
            OnlinePreviewBadge.Visibility = Visibility.Visible;
            ClearPreviewButton.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // Online preview is purely informational; ignore network errors silently.
        }
    }
}
