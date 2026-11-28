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

public sealed class LocalizedCopy
{
    public string Language { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string ChangeLog { get; set; } = string.Empty;
}

public sealed class RecentProject
{
    public string FolderPath { get; set; } = string.Empty;
    public ulong WorkshopId { get; set; }
    public string Title { get; set; } = string.Empty;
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
