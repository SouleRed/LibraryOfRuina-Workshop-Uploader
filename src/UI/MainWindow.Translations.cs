using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SteamworkUploader.Models;
using SteamworkUploader.Services;

namespace SteamworkUploader;

public partial class MainWindow
{
    private static readonly string[] ContentLanguages = WorkshopLanguages.All;
    private string _contentLanguage = "english";
    private readonly Dictionary<string, (string Title, string Body)> _drafts = new();
    private readonly Dictionary<(ulong Id, string Language), (string Title, string Body)> _baselines = new();

    private static string DefaultContentLanguage() => LocalizationService.CurrentLanguage switch
    {
        "zh-CN" => "schinese",
        "ja-JP" => "japanese",
        "ko-KR" => "koreana",
        _ => "english"
    };

    private void SelectContentLanguage(string? language)
    {
        string target = !string.IsNullOrWhiteSpace(language) && ContentLanguages.Contains(language)
            ? language!
            : DefaultContentLanguage();

        _contentLanguage = target;
        RadioButton? tab = ContentTabs.Children.OfType<RadioButton>().FirstOrDefault(b => Equals(b.Tag, target));
        if (tab is not null)
            tab.IsChecked = true;

        DisplayDraft();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => AnimateLanguage(animate: false)));
    }

    private void SaveCurrentDraft() => _drafts[_contentLanguage] = (TitleTextBox.Text.Trim(), DescriptionTextBox.Text);

    private (string Title, string Body)? Baseline(ulong id, string language) =>
        _baselines.TryGetValue((id, language), out var value) ? value : null;

    private void ResetTranslationContext()
    {
        _positions.Clear();
        _drafts.Clear();
        ChangeLogTextBox.Clear();
        _baselines.Clear();
        _onlineSnapshot = null;
        ClearReleaseResults();
    }

    private bool HasLanguageTextChanges(ulong itemId, string language)
    {
        if (!_drafts.TryGetValue(language, out var draft))
            return false;

        var diff = WorkshopLanguages.DiffLocalizedUpdate(
            draft.Title,
            draft.Body,
            Baseline(itemId, language),
            _mode == UploadMode.Create || IncludeDescription.IsChecked == true);
        return diff.TitleChanged || diff.BodyChanged;
    }

    private void ContentLanguage_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string language } || language == _contentLanguage || TitleTextBox == null) return;
        _positions[_contentLanguage] = (TitleTextBox.CaretIndex, DescriptionTextBox.CaretIndex, DescriptionTextBox.VerticalOffset);
        SaveCurrentDraft();
        _contentLanguage = language;
        DisplayDraft();
        _positions.TryGetValue(language, out var position);
        TitleTextBox.CaretIndex = Math.Min(position.Title, TitleTextBox.Text.Length);
        DescriptionTextBox.CaretIndex = Math.Min(position.Body, DescriptionTextBox.Text.Length);
        DescriptionTextBox.ScrollToVerticalOffset(position.BodyOffset);
        AnimateLanguage();
        QueuePlan();
    }

    private void DisplayDraft()
    {
        _drafts.TryGetValue(_contentLanguage, out var draft);
        TitleTextBox.Text = draft.Title ?? "";
        DescriptionTextBox.Text = draft.Body ?? "";
        RefreshCounters();
    }

    // The change note is release-wide (Steam keeps one per update); blank means none is submitted.
    private string BuildReleaseNote() => ChangeLogTextBox.Text.Trim();

    private void ClearPublishedNotes() => ChangeLogTextBox.Clear();

    private IEnumerable<UploadRequest> TranslationUpdates(UploadRequest primary)
    {
        bool includeBody = primary.Mode == UploadMode.Create || IncludeDescription.IsChecked == true;
        foreach (string language in ContentLanguages)
        {
            if (language == primary.Language || !_drafts.TryGetValue(language, out var draft)) continue;
            var diff = WorkshopLanguages.DiffLocalizedUpdate(draft.Title, draft.Body, Baseline(primary.WorkshopItemId, language), includeBody);
            if (!diff.TitleChanged && !diff.BodyChanged)
                continue;

            yield return new UploadRequest(UploadMode.Update, primary.WorkshopItemId, "", null, diff.SubmitTitle, null, diff.SubmitBody, "", null) { Language = language };
        }
    }

    private void BodyMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (BodyPreviewRadio.IsChecked == true)
        {
            RenderPreview();
            if (SystemParameters.ClientAreaAnimation)
                BodyPreviewBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(160)));
        }
        else if (SystemParameters.ClientAreaAnimation)
        {
            DescriptionTextBox.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(160)));
        }
    }

    private void RenderPreview()
    {
        if (BodySample == null || BodyPreviewRadio?.IsChecked != true) return;
        BodySample.Inlines.Clear();

        string source = DescriptionTextBox.Text;
        if (string.IsNullOrWhiteSpace(source))
        {
            BodySample.Inlines.Add(new Run(LocalizationService.Get("PreviewEmptyHint"))
            {
                Foreground = (Brush)FindResource("TextFaintBrush"),
                FontStyle = FontStyles.Italic
            });
            return;
        }

        string normalized = Regex.Replace(source, @"\[hr\]\[/hr\]|\[hr\]", "\n────────────────────────\n", RegexOptions.IgnoreCase);
        normalized = Regex.Replace(normalized, @"\[\*\]", "• ", RegexOptions.IgnoreCase);
        normalized = Regex.Replace(normalized, @"\[/?(?:list|olist|quote|spoiler|table|tr|th|td|noparse)\]", "", RegexOptions.IgnoreCase);

        var styles = new List<string>();
        foreach (string part in Regex.Split(normalized, @"(\[/?(?:b|i|u|strike|code|h1|h2|h3)\]|\[url=[^\]]+\]|\[/url\])", RegexOptions.IgnoreCase))
        {
            if (string.IsNullOrEmpty(part)) continue;
            string token = part.ToLowerInvariant();
            if (token is "[b]" or "[i]" or "[u]" or "[strike]" or "[code]" or "[h1]" or "[h2]" or "[h3]")
            {
                styles.Add(token);
                continue;
            }
            if (token.StartsWith("[url="))
            {
                styles.Add("[url]");
                continue;
            }
            if (token is "[/b]" or "[/i]" or "[/u]" or "[/strike]" or "[/code]" or "[/h1]" or "[/h2]" or "[/h3]" or "[/url]")
            {
                styles.Remove(token.Remove(1, 1));
                continue;
            }

            var run = new Run(part);
            if (styles.Contains("[b]")) run.FontWeight = FontWeights.Bold;
            if (styles.Contains("[i]")) run.FontStyle = FontStyles.Italic;
            if (styles.Contains("[u]")) run.TextDecorations = TextDecorations.Underline;
            if (styles.Contains("[strike]")) run.TextDecorations = TextDecorations.Strikethrough;
            if (styles.Contains("[url]"))
            {
                run.Foreground = (Brush)FindResource("GoldBrush");
                run.TextDecorations = TextDecorations.Underline;
            }
            if (styles.Contains("[code]"))
            {
                run.FontFamily = (FontFamily)FindResource("MonoFontFamily");
                run.Background = (Brush)FindResource("SurfaceBrush");
                run.Foreground = (Brush)FindResource("GoldLightBrush");
            }
            if (styles.Contains("[h1]"))
            {
                run.FontSize = 21;
                run.FontWeight = FontWeights.SemiBold;
                run.Foreground = (Brush)FindResource("GoldLightBrush");
            }
            else if (styles.Contains("[h2]"))
            {
                run.FontSize = 17.5;
                run.FontWeight = FontWeights.SemiBold;
                run.Foreground = (Brush)FindResource("GoldLightBrush");
            }
            else if (styles.Contains("[h3]"))
            {
                run.FontSize = 15;
                run.FontWeight = FontWeights.SemiBold;
                run.Foreground = (Brush)FindResource("TextGoldBrush");
            }

            BodySample.Inlines.Add(run);
        }
    }

    private static string LanguageName(string code) => WorkshopLanguages.DisplayName(code);

    private void PageOnly_Click(object sender, RoutedEventArgs e) => RefreshModeControls();
}
