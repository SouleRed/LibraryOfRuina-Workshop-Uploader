using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Windows;
using SteamworkUploader.Models;

namespace SteamworkUploader.Services;

public static class AppDataPaths
{
    private static readonly Guid LocalAppDataLowId = new("A520A1A4-1780-4FF6-BD18-167343C5AF16");

    public static string DataDirectory { get; } = Path.Combine(
        GetLocalLowDirectory(),
        "Project Moon",
        "LibraryOfRuina",
        "SteamworkUploader");

    public static string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    public static string StartupLogPath => Path.Combine(DataDirectory, "startup-error.log");

    private static string GetLocalLowDirectory()
    {
        if (SHGetKnownFolderPath(LocalAppDataLowId, 0, IntPtr.Zero, out IntPtr pathPtr) == 0 && pathPtr != IntPtr.Zero)
        {
            try
            {
                string? path = Marshal.PtrToStringUni(pathPtr);
                if (!string.IsNullOrWhiteSpace(path))
                    return path;
            }
            finally
            {
                Marshal.FreeCoTaskMem(pathPtr);
            }
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow");
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
}

public static class LocalizationService
{
    private static readonly HashSet<string> SupportedLanguages = new(StringComparer.OrdinalIgnoreCase) { "zh-CN", "en-US", "ja-JP", "ko-KR" };

    public static string CurrentLanguage { get; private set; } = "zh-CN";

    public static event EventHandler? LanguageChanged;

    public static void SetLanguage(string? language)
    {
        string selected = language is not null && SupportedLanguages.Contains(language) ? language : "zh-CN";
        ResourceDictionary resources = Application.Current.Resources;
        ResourceDictionary? existing = resources.MergedDictionaries.FirstOrDefault(dictionary => dictionary.Contains("LanguageCode"));
        ResourceDictionary replacement = new() { Source = new Uri($"Localization/Strings.{selected}.xaml", UriKind.Relative) };

        if (existing is null)
            resources.MergedDictionaries.Insert(0, replacement);
        else
            resources.MergedDictionaries[resources.MergedDictionaries.IndexOf(existing)] = replacement;

        CurrentLanguage = selected;
        CultureInfo culture = CultureInfo.GetCultureInfo(selected);
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    public static string Get(string key) => Application.Current.TryFindResource(key) as string ?? key;

    public static string Format(string key, params object[] arguments) => string.Format(CultureInfo.CurrentCulture, Get(key), arguments);
}

public sealed class SettingsService
{
    private readonly string _settingsPath = AppDataPaths.SettingsPath;

    // Set when the last Load() found an unreadable settings file and moved it aside before starting empty.
    public string? RecoveredBackupPath { get; private set; }

    // True when an unreadable settings file could not be backed up; saving would destroy it, so Save() refuses.
    private bool _blockSaveUnreadable;

    public AppSettings Load()
    {
        RecoveredBackupPath = null;
        _blockSaveUnreadable = false;
        if (!File.Exists(_settingsPath))
            return new AppSettings();

        try
        {
            using FileStream stream = File.OpenRead(_settingsPath);
            return Normalize(CreateSerializer().ReadObject(stream) as AppSettings);
        }
        catch
        {
            // Never let a later Save() silently overwrite history that merely failed to parse:
            // preserve the original bytes next to it, then continue with empty settings.
            RecoveredBackupPath = BackUpUnreadableSettings();
            _blockSaveUnreadable = RecoveredBackupPath is null;
            return new AppSettings();
        }
    }

    private string? BackUpUnreadableSettings()
    {
        try
        {
            string backupPath = $"{_settingsPath}.{DateTime.Now:yyyyMMdd-HHmmss}.bak";
            for (int suffix = 1; File.Exists(backupPath); suffix++)
                backupPath = $"{_settingsPath}.{DateTime.Now:yyyyMMdd-HHmmss}-{suffix}.bak";
            File.Copy(_settingsPath, backupPath);
            return backupPath;
        }
        catch
        {
            return null;
        }
    }

    // DataContractJsonSerializer bypasses constructors and property initializers when deserializing.
    private static AppSettings Normalize(AppSettings? settings)
    {
        settings ??= new AppSettings();
        settings.Language ??= "zh-CN";
        settings.RecentProjects ??= [];
        settings.RecentProjects.RemoveAll(project => project is null || string.IsNullOrWhiteSpace(project.FolderPath));
        foreach (RecentProject project in settings.RecentProjects)
        {
            project.Title ??= string.Empty;
            project.PreviewPath ??= string.Empty;
            project.PreviewImageUrl ??= string.Empty;
            project.LastContentLanguage ??= string.Empty;
            project.Tags ??= [];
            project.Copies ??= [];
            project.Copies.RemoveAll(copy => copy is null || string.IsNullOrWhiteSpace(copy.Language));
            foreach (LocalizedCopy copy in project.Copies)
            {
                copy.Title ??= string.Empty;
                copy.Description ??= string.Empty;
                copy.ChangeLog ??= string.Empty;
            }

            // Migrate settings written before the change note became release-wide.
            project.ReleaseNote ??= string.Empty;
            if (string.IsNullOrWhiteSpace(project.ReleaseNote))
                project.ReleaseNote = WorkshopLanguages.MergeNotes(project.Copies.Select(copy => (copy.Language, copy.ChangeLog)));
            foreach (LocalizedCopy copy in project.Copies)
                copy.ChangeLog = string.Empty;
        }
        return settings;
    }

    public void Save(AppSettings settings)
    {
        if (_blockSaveUnreadable && File.Exists(_settingsPath))
            throw new InvalidOperationException($"Settings were not saved: '{_settingsPath}' could not be read or backed up, so it was left untouched.");

        string? directory = Path.GetDirectoryName(_settingsPath);
        if (directory is null)
            return;

        Directory.CreateDirectory(directory);
        string temporaryPath = _settingsPath + ".tmp";
        using (FileStream stream = File.Create(temporaryPath))
            CreateSerializer().WriteObject(stream, settings);

        if (File.Exists(_settingsPath))
            File.Replace(temporaryPath, _settingsPath, null);
        else
            File.Move(temporaryPath, _settingsPath);
    }

    private static DataContractJsonSerializer CreateSerializer() =>
        new(typeof(AppSettings), new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true });
}
