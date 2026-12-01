namespace SteamworkUploader.Models;

public enum UploadMode
{
    Create,
    Update
}

public enum WorkshopVisibility
{
    Private,
    FriendsOnly,
    Public
}

public enum ModInfoStatus
{
    Found,
    MissingFile,
    MissingWorkshopNode
}

public sealed class ModMetadata
{
    public ModMetadata(
        string folderPath,
        string? previewPath,
        string title,
        IReadOnlyList<string> tags,
        string description,
        ModInfoStatus infoStatus,
        int fileCount,
        long totalBytes)
    {
        FolderPath = folderPath;
        PreviewPath = previewPath;
        Title = title;
        Tags = tags;
        Description = description;
        InfoStatus = infoStatus;
        FileCount = fileCount;
        TotalBytes = totalBytes;
    }

    public string FolderPath { get; }
    public string? PreviewPath { get; }
    public string Title { get; }
    public IReadOnlyList<string> Tags { get; }
    public string Description { get; }
    public ModInfoStatus InfoStatus { get; }
    public int FileCount { get; }
    public long TotalBytes { get; }
}

/// <summary>
/// A workshop submission. For updates, a <c>null</c> value means "keep the value that is already on Steam".
/// </summary>
public sealed class UploadRequest
{
    public UploadRequest(
        UploadMode mode,
        ulong workshopItemId,
        string folderPath,
        string? previewPath,
        string? title,
        IReadOnlyList<string>? tags,
        string? description,
        string changeLog,
        WorkshopVisibility? visibility)
    {
        Mode = mode;
        WorkshopItemId = workshopItemId;
        FolderPath = folderPath;
        PreviewPath = previewPath;
        Title = title;
        Tags = tags;
        Description = description;
        ChangeLog = changeLog;
        Visibility = visibility;
    }

    public string Language { get; set; } = "english";
    public UploadMode Mode { get; }
    public ulong WorkshopItemId { get; }
    public string FolderPath { get; }
    public string? PreviewPath { get; }
    public string? Title { get; }
    public IReadOnlyList<string>? Tags { get; }
    public string? Description { get; }
    public string ChangeLog { get; }
    public WorkshopVisibility? Visibility { get; }
}

public sealed class UploadOutcome
{
    public UploadOutcome(bool success, string result, ulong fileId, bool needsWorkshopAgreement)
    {
        Success = success;
        Result = result;
        FileId = fileId;
        NeedsWorkshopAgreement = needsWorkshopAgreement;
    }

    public bool Success { get; }
    public string Result { get; }
    public ulong FileId { get; }
    public bool NeedsWorkshopAgreement { get; }
}

public sealed class WorkshopItemMetadata
{
    public WorkshopItemMetadata(
        ulong itemId,
        string url,
        string title,
        IReadOnlyList<string> tags,
        string description,
        WorkshopVisibility visibility,
        string? previewImageUrl)
    {
        ItemId = itemId;
        Url = url;
        Title = title;
        Tags = tags;
        Description = description;
        Visibility = visibility;
        PreviewImageUrl = previewImageUrl;
    }

    public ulong ItemId { get; }
    public string Url { get; }
    public string Title { get; }
    public IReadOnlyList<string> Tags { get; }
    public string Description { get; }
    public WorkshopVisibility Visibility { get; }
    public string? PreviewImageUrl { get; }
}

public static class WorkshopLanguages
{
    public static readonly string[] All = ["schinese", "tchinese", "english", "japanese", "koreana"];

    public static string DisplayName(string code) => code switch
    {
        "schinese" => "简体中文",
        "tchinese" => "繁體中文",
        "english" => "English",
        "japanese" => "日本語",
        "koreana" => "한국어",
        _ => code
    };

    public static string NormalizeLineEndings(string? value) =>
        string.IsNullOrEmpty(value) ? string.Empty : value!.Replace("\r\n", "\n").Replace('\r', '\n');

    public static bool SameText(string? left, string? right) =>
        string.Equals(NormalizeLineEndings(left), NormalizeLineEndings(right), StringComparison.Ordinal);

    public static bool TagsEqual(IReadOnlyList<string> left, IReadOnlyList<string> right) =>
        new HashSet<string>(left, StringComparer.OrdinalIgnoreCase).SetEquals(right);

    // Compares a localized draft against its online baseline for Update mode.
    // Because Steam's localized UGC update clears the omitted field when only Title or only Description is sent,
    // SubmitTitle and SubmitBody always pair both fields whenever either changes.
    public static (bool TitleChanged, bool BodyChanged, string? SubmitTitle, string? SubmitBody) DiffLocalizedUpdate(
        string? draftTitle,
        string? draftBody,
        (string Title, string Body)? baseline,
        bool includeBody)
    {
        string trimmedTitle = (draftTitle ?? string.Empty).Trim();
        string body = draftBody ?? string.Empty;

        bool titleChanged = trimmedTitle.Length > 0
            && (!baseline.HasValue || !string.Equals(trimmedTitle, baseline.Value.Title.Trim(), StringComparison.Ordinal));
        bool bodyChanged = includeBody && (baseline.HasValue
            ? !SameText(body, baseline.Value.Body)
            : body.Length > 0);

        if (!titleChanged && !bodyChanged)
            return (false, false, null, null);

        string? submitTitle = titleChanged
            ? trimmedTitle
            : baseline.HasValue && !string.IsNullOrWhiteSpace(baseline.Value.Title)
                ? baseline.Value.Title.Trim()
                : trimmedTitle.Length > 0 ? trimmedTitle : null;
        string? submitBody = bodyChanged
            ? body
            : baseline.HasValue
                ? baseline.Value.Body
                : body.Length > 0 ? body : null;
        return (titleChanged, bodyChanged, submitTitle, submitBody);
    }

    // Folds legacy per-language notes into one shared note: a single note is kept verbatim,
    // several are joined in language order under display-name headings.
    public static string MergeNotes(IEnumerable<(string Language, string Note)> notes)
    {
        List<(string Language, string Note)> filled = notes
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Note))
            .OrderBy(entry => Array.IndexOf(All, entry.Language) is int index && index >= 0 ? index : int.MaxValue)
            .ToList();
        if (filled.Count == 0)
            return string.Empty;
        if (filled.Count == 1)
            return filled[0].Note.Trim();
        return string.Join("\n\n", filled.Select(entry => DisplayName(entry.Language) + "\n" + entry.Note.Trim()));
    }
}

public sealed class LocalizedCopy
{
    public string Language { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    // Legacy per-language release note. Steam keeps a single change note per update, so this is only read
    // to migrate older settings into RecentProject.ReleaseNote and is otherwise always empty.
    public string ChangeLog { get; set; } = string.Empty;
}

public sealed class RecentProject
{
    public string FolderPath { get; set; } = string.Empty;
    public ulong WorkshopId { get; set; }
    public string Title { get; set; } = string.Empty;

    // Release-wide change note shared by every language; empty means no change note is submitted.
    public string ReleaseNote { get; set; } = string.Empty;
    public string PreviewPath { get; set; } = string.Empty;
    public string PreviewImageUrl { get; set; } = string.Empty;
    public string LastContentLanguage { get; set; } = string.Empty;
    public bool PageOnly { get; set; }
    public bool IncludeDescription { get; set; }
    public WorkshopVisibility? Visibility { get; set; }
    public List<string> Tags { get; set; } = [];
    public List<LocalizedCopy> Copies { get; set; } = [];
    public bool MetadataMemorized { get; set; }
    public DateTime LastUsed { get; set; }
}

public sealed class AppSettings
{
    public string Language { get; set; } = "zh-CN";
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public bool IsMaximized { get; set; }
    public bool LogExpanded { get; set; }
    public List<RecentProject> RecentProjects { get; set; } = [];
}

public enum UploadPhase
{
    PreparingConfiguration,
    ProcessingAndUploading,
    Committing
}

public sealed class UploadProgressInfo
{
    public UploadProgressInfo(UploadPhase phase, float nativeProgress, TimeSpan elapsed)
    {
        Phase = phase;
        NativeProgress = nativeProgress;
        Elapsed = elapsed;
    }

    public UploadPhase Phase { get; }
    public float NativeProgress { get; }
    public TimeSpan Elapsed { get; }
}
