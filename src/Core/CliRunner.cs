using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using Microsoft.Win32.SafeHandles;
using SteamworkUploader.Models;

namespace SteamworkUploader.Services;

public sealed class CliOutcome
{
    public CliOutcome(int exitCode, string? openFolder = null, bool skipInitialOnlineSync = false)
    {
        ExitCode = exitCode;
        OpenFolder = openFolder;
        SkipInitialOnlineSync = skipInitialOnlineSync;
    }

    public int ExitCode { get; }
    public string? OpenFolder { get; }
    public bool SkipInitialOnlineSync { get; }
}

public static class CliRunner
{
    private const uint AttachParentProcess = 0xFFFFFFFF;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const uint DuplicateSameAccess = 0x00000002;
    private const uint LibraryOfRuinaAppId = 1256670u;
    private static readonly string[] ContentLanguages = WorkshopLanguages.All;
    private static string? _outFilePath;
    private static TextWriter? _cleanOut;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetStdHandle(int nStdHandle, IntPtr hHandle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(
        IntPtr hSourceProcessHandle,
        IntPtr hSourceHandle,
        IntPtr hTargetProcessHandle,
        out IntPtr lpTargetHandle,
        uint dwDesiredAccess,
        bool bInheritHandle,
        uint dwOptions);

    [DllImport("ucrtbase.dll", EntryPoint = "_dup2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int UcrtDup2(int fd1, int fd2);

    [DllImport("msvcrt.dll", EntryPoint = "_dup2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int MsvcrtDup2(int fd1, int fd2);

    public static async Task<CliOutcome> RunAsync(string[] args)
    {
        EnsureConsole();
        if (args.Length == 0)
            return new CliOutcome(0);

        string command = args[0].Trim().ToLowerInvariant();
        string[] rest = args.Skip(1).ToArray();
        _outFilePath = GetOption(rest, "--out");

        try
        {
            return command switch
            {
                "help" or "-h" or "--help" or "-?" or "/?" or "guide" => HandleHelp(rest),
                "schema" => HandleSchema(),
                "list" => HandleList(rest),
                "inspect" => HandleInspect(rest),
                "fetch" => await HandleFetchAsync(rest),
                "configure" => HandleConfigure(rest),
                "open" => HandleOpen(rest),
                "publish" => await HandlePublishAsync(rest),
                "--open" when rest.Length > 0 => HandleOpen(["--folder", rest[0]]),
                _ => Fail($"Unknown command '{args[0]}'. Run 'SteamworkUploader.exe guide' for usage.")
            };
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
        finally
        {
            try { _cleanOut?.Flush(); } catch { }
        }
    }

    private static void EnsureConsole()
    {
        if (!Console.IsOutputRedirected && !Console.IsErrorRedirected)
            AttachConsole(AttachParentProcess);

        UTF8Encoding utf8 = new(false);
        try
        {
            // Duplicate the real stdout handle for clean CLI output, then route native/CRT stdout to stderr
            // so native steam_api64.dll breakpad/minidump logs never pollute JSON stdout.
            IntPtr origOut = GetStdHandle(StdOutputHandle);
            IntPtr origErr = GetStdHandle(StdErrorHandle);
            IntPtr invalid = new(-1);

            if (origOut != IntPtr.Zero && origOut != invalid &&
                DuplicateHandle(GetCurrentProcess(), origOut, GetCurrentProcess(), out IntPtr dupOut, 0, false, DuplicateSameAccess))
            {
                SafeFileHandle safeOut = new(dupOut, ownsHandle: true);
                _cleanOut = new StreamWriter(new FileStream(safeOut, FileAccess.Write), utf8) { AutoFlush = true };

                if (origErr != IntPtr.Zero && origErr != invalid)
                {
                    SetStdHandle(StdOutputHandle, origErr);
                    try { UcrtDup2(2, 1); } catch { }
                    try { MsvcrtDup2(2, 1); } catch { }
                }
            }

            if (Console.IsErrorRedirected)
                Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
            Console.SetOut(Console.Error);

            if (Console.IsInputRedirected)
                Console.SetIn(new StreamReader(Console.OpenStandardInput(), utf8));
            else
                Console.InputEncoding = utf8;
        }
        catch
        {
            // Ignore when no console handle is attached.
        }
    }

    private static void WriteStdout(string text) => (_cleanOut ?? Console.Out).WriteLine(text);

    private static CliOutcome HandleHelp(string[] args)
    {
        if (HasFlag(args, "--json"))
            return HandleSchema();

        WriteStdout(BuildGuideMarkdown());
        return new CliOutcome(0);
    }

    private static CliOutcome HandleSchema()
    {
        WriteJson(new CliSchemaDto
        {
            Ok = true,
            AppId = LibraryOfRuinaAppId,
            SettingsPath = AppDataPaths.SettingsPath,
            SupportedLanguages = ContentLanguages,
            SupportedVisibilities = ["Keep", "Private", "FriendsOnly", "Public"],
            Limits = new CliLimitsDto
            {
                TitleMaxLength = UploadRequestValidator.TitleMaxLength,
                DescriptionMaxLength = UploadRequestValidator.DescriptionMaxLength,
                ChangeLogMaxLength = UploadRequestValidator.ChangeLogMaxLength,
                PreviewMaxBytes = UploadRequestValidator.PreviewMaxBytes
            },
            Commands =
            [
                "guide | help [--json]",
                "schema",
                "list [--brief]",
                "inspect --folder <path>",
                "fetch (--id <workshopId|url> | --folder <path>) [--save]",
                "configure --folder <path> (--json <file|-> | --json-inline <json>) [--open]",
                "open (--folder <path> | --id <workshopId|url>)",
                "publish --folder <path> [--dry-run] [--confirm] [--page-only | --no-page-only] [--include-description | --no-include-description] [--visibility <Keep|Private|FriendsOnly|Public>] [--change-log <text> | --no-change-log]"
            ],
            ConfigurePayloadExample = new ConfigurePayloadDto
            {
                WorkshopId = 3826187488,
                Title = "My Ruina Mod",
                PreviewPath = @"C:\Path\To\preview.png",
                LastContentLanguage = "schinese",
                PageOnly = false,
                IncludeDescription = true,
                Visibility = "Keep",
                Tags = ["invitation", "reception"],
                ChangeLog = "修复了若干问题 / Bug fixes",
                Copies =
                [
                    new CopyDto { Language = "schinese", Title = "模组标题", Description = "[h1]简介[/h1]\n内容..." },
                    new CopyDto { Language = "english", Title = "Mod Title", Description = "[h1]Overview[/h1]\nDetails..." }
                ]
            }
        });
        return new CliOutcome(0);
    }

    private static CliOutcome HandleList(string[] args)
    {
        bool brief = HasFlag(args, "--brief");
        SettingsService settingsService = new();
        AppSettings settings = LoadSettings(settingsService);
        List<ProjectSummaryDto> items = settings.RecentProjects.Select(p => ToProjectSummary(p, includeCopies: !brief)).ToList();
        WriteJson(new ListResultDto
        {
            Ok = true,
            SettingsPath = AppDataPaths.SettingsPath,
            Count = items.Count,
            Projects = items
        });
        return new CliOutcome(0);
    }

    private static CliOutcome HandleInspect(string[] args)
    {
        string? folder = GetOption(args, "--folder");
        if (string.IsNullOrWhiteSpace(folder))
            return Fail("Missing required option: --folder <path>");

        ModMetadataReader reader = new();
        ModMetadata metadata = reader.Read(folder!);

        SettingsService settingsService = new();
        AppSettings settings = LoadSettings(settingsService);
        RecentProject? remembered = settings.RecentProjects.FirstOrDefault(p =>
            string.Equals(p.FolderPath, metadata.FolderPath, StringComparison.OrdinalIgnoreCase));

        WriteJson(new InspectResultDto
        {
            Ok = true,
            FolderPath = metadata.FolderPath,
            InfoStatus = metadata.InfoStatus.ToString(),
            Title = metadata.Title,
            Description = metadata.Description,
            Tags = metadata.Tags.ToList(),
            PreviewPath = metadata.PreviewPath ?? string.Empty,
            FileCount = metadata.FileCount,
            TotalBytes = metadata.TotalBytes,
            Remembered = remembered is null ? null : ToProjectSummary(remembered)
        });
        return new CliOutcome(0);
    }

    private static async Task<CliOutcome> HandleFetchAsync(string[] args)
    {
        string? idArg = GetOption(args, "--id");
        string? folderArg = GetOption(args, "--folder");
        bool save = HasFlag(args, "--save");

        SettingsService settingsService = new();
        AppSettings settings = LoadSettings(settingsService);
        RecentProject? matchedProject = null;
        if (!string.IsNullOrWhiteSpace(folderArg))
        {
            string fullFolder = Path.GetFullPath(folderArg!);
            matchedProject = settings.RecentProjects.FirstOrDefault(p =>
                string.Equals(p.FolderPath, fullFolder, StringComparison.OrdinalIgnoreCase));
        }

        ulong itemId = 0;
        if (!string.IsNullOrWhiteSpace(idArg))
        {
            if (!WorkshopItemIdParser.TryParse(idArg, out itemId))
                return Fail($"Invalid Workshop ID or URL: '{idArg}'");
        }
        else if (matchedProject is { WorkshopId: > 0 })
        {
            itemId = matchedProject.WorkshopId;
        }
        else
        {
            return Fail("Provide --id <workshopId|url> or --folder <path> linked to a Workshop ID.");
        }

        using SteamSession session = new();
        try
        {
            session.Initialize(LibraryOfRuinaAppId);
        }
        catch (Exception ex)
        {
            return Fail($"Failed to initialize Steam client. Ensure Steam is running and logged in. ({ex.Message})");
        }

        WorkshopMetadataService metadataService = new();
        var fetched = await Task.WhenAll(ContentLanguages.Select(async lang =>
            (Language: lang, Item: await metadataService.GetAsync(itemId, lang))));

        var primary = fetched.First(entry => entry.Language == "english").Item;
        List<CopyDto> copies = fetched.Select(entry => new CopyDto
        {
            Language = entry.Language,
            Title = entry.Item.Title,
            Description = entry.Item.Description
        }).ToList();

        if (save && !string.IsNullOrWhiteSpace(folderArg))
        {
            string fullFolder = Path.GetFullPath(folderArg!);
            RecentProject target = UpsertProject(settings, fullFolder);
            target.WorkshopId = itemId;
            target.Title = primary.Title;
            target.PreviewPath = string.Empty;
            target.PreviewImageUrl = primary.PreviewImageUrl ?? string.Empty;
            target.Tags = primary.Tags.ToList();
            target.IncludeDescription = true;
            // Steam does not return change notes, so the pending shared release note is kept as-is.
            target.Copies = copies.Select(c => new LocalizedCopy
            {
                Language = c.Language,
                Title = c.Title ?? string.Empty,
                Description = c.Description ?? string.Empty
            }).ToList();
            target.MetadataMemorized = true;
            target.LastUsed = DateTime.UtcNow;
            settingsService.Save(settings);
        }

        WriteJson(new FetchResultDto
        {
            Ok = true,
            ItemId = itemId,
            Url = primary.Url,
            Visibility = primary.Visibility.ToString(),
            Tags = primary.Tags.ToList(),
            PreviewImageUrl = primary.PreviewImageUrl ?? string.Empty,
            Saved = save && !string.IsNullOrWhiteSpace(folderArg),
            Copies = copies
        });
        return new CliOutcome(0);
    }

    private static CliOutcome HandleConfigure(string[] args)
    {
        string? folderArg = GetOption(args, "--folder");
        string? jsonFile = GetOption(args, "--json");
        string? jsonInline = GetOption(args, "--json-inline");
        bool openAfter = HasFlag(args, "--open");

        if (string.IsNullOrWhiteSpace(folderArg))
            return Fail("Missing required option: --folder <path>");
        if (string.IsNullOrWhiteSpace(jsonFile) && string.IsNullOrWhiteSpace(jsonInline))
            return Fail("Missing required option: --json <file|-> or --json-inline <json>");

        string fullFolder = Path.GetFullPath(folderArg!);
        if (!Directory.Exists(fullFolder))
            return Fail($"MOD folder does not exist: '{fullFolder}'");

        string rawJson;
        if (!string.IsNullOrWhiteSpace(jsonInline))
        {
            rawJson = jsonInline!;
        }
        else if (jsonFile == "-")
        {
            rawJson = Console.In.ReadToEnd();
        }
        else
        {
            if (!File.Exists(jsonFile))
                return Fail($"JSON file not found: '{jsonFile}'");
            rawJson = File.ReadAllText(jsonFile, Encoding.UTF8);
        }

        ConfigurePayloadDto payload = ReadJson<ConfigurePayloadDto>(rawJson)
            ?? throw new InvalidOperationException("Unable to parse JSON payload.");

        SettingsService settingsService = new();
        AppSettings settings = LoadSettings(settingsService);
        bool isNewRecord = !settings.RecentProjects.Any(p =>
            string.Equals(p.FolderPath, fullFolder, StringComparison.OrdinalIgnoreCase));

        RecentProject project = UpsertProject(settings, fullFolder);
        if (isNewRecord)
        {
            ModMetadata metadata = new ModMetadataReader().Read(fullFolder);
            project.Title = metadata.Title;
            project.Tags = metadata.Tags.ToList();
            project.PreviewPath = metadata.PreviewPath ?? string.Empty;
        }

        if (payload.WorkshopId.HasValue)
            project.WorkshopId = payload.WorkshopId.Value;
        else if (!string.IsNullOrWhiteSpace(payload.WorkshopUrl) && WorkshopItemIdParser.TryParse(payload.WorkshopUrl, out ulong parsedId))
            project.WorkshopId = parsedId;

        if (payload.Title is not null)
            project.Title = payload.Title.Trim();
        if (payload.PreviewPath is not null)
        {
            if (string.IsNullOrWhiteSpace(payload.PreviewPath))
            {
                project.PreviewPath = string.Empty;
            }
            else
            {
                string fullPreview = Path.GetFullPath(payload.PreviewPath);
                if (!File.Exists(fullPreview))
                    return Fail($"Preview image file not found: '{fullPreview}'");
                if (new FileInfo(fullPreview).Length >= UploadRequestValidator.PreviewMaxBytes)
                    return Fail($"Preview image must be smaller than {UploadRequestValidator.PreviewMaxBytes} bytes (1 MB): '{fullPreview}'");
                project.PreviewPath = fullPreview;
            }
        }
        if (payload.PreviewImageUrl is not null)
            project.PreviewImageUrl = payload.PreviewImageUrl.Trim();
        if (payload.Tags is not null)
            project.Tags = payload.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (payload.PageOnly.HasValue)
            project.PageOnly = payload.PageOnly.Value;
        if (payload.IncludeDescription.HasValue)
            project.IncludeDescription = payload.IncludeDescription.Value;

        if (!string.IsNullOrWhiteSpace(payload.Visibility))
        {
            if (!TryParseVisibility(payload.Visibility!, out WorkshopVisibility? vis))
                return Fail($"Invalid visibility '{payload.Visibility}'. Use Keep, Private, FriendsOnly, or Public.");
            project.Visibility = vis;
        }

        if (!string.IsNullOrWhiteSpace(payload.LastContentLanguage))
        {
            string lang = payload.LastContentLanguage!.Trim().ToLowerInvariant();
            if (!ContentLanguages.Contains(lang))
                return Fail($"Unsupported language '{lang}'. Supported: {string.Join(", ", ContentLanguages)}");
            project.LastContentLanguage = lang;
        }

        List<string> updatedLanguages = [];
        List<(string Language, string Note)> legacyNotes = [];
        if (payload.Copies is not null)
        {
            Dictionary<string, LocalizedCopy> map = project.Copies.ToDictionary(c => c.Language, StringComparer.OrdinalIgnoreCase);
            foreach (CopyDto incoming in payload.Copies)
            {
                if (string.IsNullOrWhiteSpace(incoming.Language))
                    continue;
                string lang = incoming.Language.Trim().ToLowerInvariant();
                if (!ContentLanguages.Contains(lang))
                    return Fail($"Unsupported language '{lang}' in copies. Supported: {string.Join(", ", ContentLanguages)}");

                if (!map.TryGetValue(lang, out LocalizedCopy? existing))
                {
                    existing = new LocalizedCopy { Language = lang };
                    map[lang] = existing;
                }

                if (incoming.Title is not null) existing.Title = incoming.Title.Trim();
                if (incoming.Description is not null) existing.Description = incoming.Description;
                if (incoming.ChangeLog is not null) legacyNotes.Add((lang, incoming.ChangeLog));
                updatedLanguages.Add(lang);
            }

            project.Copies = ContentLanguages
                .Where(map.ContainsKey)
                .Select(lang => map[lang])
                .ToList();

            if (string.IsNullOrWhiteSpace(project.Title))
            {
                LocalizedCopy? firstWithTitle = project.Copies.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Title));
                if (firstWithTitle is not null)
                    project.Title = firstWithTitle.Title;
            }
            if (string.IsNullOrWhiteSpace(project.LastContentLanguage) && updatedLanguages.Count > 0)
                project.LastContentLanguage = updatedLanguages[0];
        }

        // The change note is release-wide. Top-level "changeLog" wins; deprecated per-copy notes are merged
        // in language order only when the top-level field is absent. An empty string clears the note.
        if (payload.ChangeLog is not null)
            project.ReleaseNote = payload.ChangeLog;
        else if (legacyNotes.Count > 0)
            project.ReleaseNote = WorkshopLanguages.MergeNotes(legacyNotes);

        if (project.ReleaseNote.Length > UploadRequestValidator.ChangeLogMaxLength)
            return Fail($"changeLog exceeds {UploadRequestValidator.ChangeLogMaxLength} characters.");

        project.MetadataMemorized = true;
        project.LastUsed = DateTime.UtcNow;
        settingsService.Save(settings);

        WriteJson(new ConfigureResultDto
        {
            Ok = true,
            Action = openAfter ? "configured_and_opening_gui" : "configured",
            SettingsPath = AppDataPaths.SettingsPath,
            UpdatedLanguages = updatedLanguages.Distinct().ToList(),
            Project = ToProjectSummary(project)
        });

        return new CliOutcome(0, openFolder: openAfter ? fullFolder : null, skipInitialOnlineSync: openAfter);
    }

    private static CliOutcome HandleOpen(string[] args)
    {
        string? folderArg = GetOption(args, "--folder");
        string? idArg = GetOption(args, "--id");

        SettingsService settingsService = new();
        AppSettings settings = LoadSettings(settingsService);
        string? targetFolder = null;

        if (!string.IsNullOrWhiteSpace(folderArg))
        {
            targetFolder = Path.GetFullPath(folderArg!);
        }
        else if (!string.IsNullOrWhiteSpace(idArg) && WorkshopItemIdParser.TryParse(idArg, out ulong id))
        {
            targetFolder = settings.RecentProjects.FirstOrDefault(p => p.WorkshopId == id)?.FolderPath;
        }

        if (string.IsNullOrWhiteSpace(targetFolder) || !Directory.Exists(targetFolder))
            return Fail("Target MOD folder was not found. Provide --folder <existing-path> or a known --id.");

        return new CliOutcome(0, openFolder: targetFolder, skipInitialOnlineSync: false);
    }

    private static async Task<CliOutcome> HandlePublishAsync(string[] args)
    {
        string? folderArg = GetOption(args, "--folder");
        if (string.IsNullOrWhiteSpace(folderArg))
            return Fail("Missing required option: --folder <path>");

        bool confirm = HasFlag(args, "--confirm") && !HasFlag(args, "--dry-run");
        string fullFolder = Path.GetFullPath(folderArg!);

        SettingsService settingsService = new();
        AppSettings settings = LoadSettings(settingsService);
        RecentProject? project = settings.RecentProjects.FirstOrDefault(p =>
            string.Equals(p.FolderPath, fullFolder, StringComparison.OrdinalIgnoreCase));
        if (project is null)
            return Fail($"Project not found in history: '{fullFolder}'. Run 'configure' first.");

        if (HasFlag(args, "--page-only") && HasFlag(args, "--no-page-only"))
            return Fail("Cannot combine --page-only and --no-page-only.");
        if (HasFlag(args, "--include-description") && HasFlag(args, "--no-include-description"))
            return Fail("Cannot combine --include-description and --no-include-description.");
        if (HasFlag(args, "--change-log") && HasFlag(args, "--no-change-log"))
            return Fail("Cannot combine --change-log and --no-change-log.");

        bool pageOnly = HasFlag(args, "--page-only") || (project.PageOnly && !HasFlag(args, "--no-page-only"));
        bool includeDescription = HasFlag(args, "--include-description") || (project.IncludeDescription && !HasFlag(args, "--no-include-description"));

        // Release-wide change note: stored draft by default, overridable for this run; blank means none is sent.
        string? noteOverride = HasFlag(args, "--no-change-log") ? string.Empty : GetOption(args, "--change-log");
        string releaseNote = (noteOverride ?? project.ReleaseNote).Trim();

        WorkshopVisibility? visibility = project.Visibility;
        string? visArg = GetOption(args, "--visibility");
        if (!string.IsNullOrWhiteSpace(visArg))
        {
            if (!TryParseVisibility(visArg!, out visibility))
                return Fail($"Invalid visibility '{visArg}'. Use Keep, Private, FriendsOnly, or Public.");
        }

        UploadMode mode = project.WorkshopId > 0 ? UploadMode.Update : UploadMode.Create;
        if (mode == UploadMode.Create)
        {
            pageOnly = false;
            includeDescription = true;
            visibility ??= WorkshopVisibility.Private;
        }

        using SteamSession session = new();
        try
        {
            session.Initialize(LibraryOfRuinaAppId);
        }
        catch (Exception ex)
        {
            return Fail($"Failed to initialize Steam client. Ensure Steam is running and logged in. ({ex.Message})");
        }

        Dictionary<string, WorkshopItemMetadata> baselines = new(StringComparer.OrdinalIgnoreCase);
        if (mode == UploadMode.Update)
        {
            WorkshopMetadataService metadataService = new();
            var fetched = await Task.WhenAll(ContentLanguages.Select(async lang =>
                (Language: lang, Item: await metadataService.GetAsync(project.WorkshopId, lang))));
            foreach (var (lang, item) in fetched)
                baselines[lang] = item;
        }

        List<UploadRequest> requests = BuildPlannedRequests(project, mode, pageOnly, includeDescription, visibility, releaseNote, baselines);
        List<string> errors = [];
        if (requests.Count == 0)
        {
            errors.Add("No pending changes detected.");
        }
        else
        {
            for (int i = 0; i < requests.Count; i++)
                errors.AddRange(UploadRequestValidator.Validate(requests[i], validateTarget: mode == UploadMode.Update || i == 0));
        }

        List<PlannedRequestDto> plannedDtos = requests.Select(r => new PlannedRequestDto
        {
            Language = r.Language,
            Mode = r.Mode.ToString(),
            WorkshopItemId = r.WorkshopItemId,
            IncludesFolder = !string.IsNullOrWhiteSpace(r.FolderPath),
            IncludesPreview = !string.IsNullOrWhiteSpace(r.PreviewPath),
            Title = r.Title,
            IncludesDescription = r.Description is not null,
            Tags = r.Tags?.ToList(),
            Visibility = r.Visibility?.ToString() ?? "Keep",
            ChangeLog = r.ChangeLog
        }).ToList();

        if (!confirm || errors.Count > 0)
        {
            WriteJson(new PublishResultDto
            {
                Ok = errors.Count == 0,
                DryRun = !confirm,
                WorkshopItemId = project.WorkshopId,
                ChangeLog = releaseNote,
                Errors = errors,
                Planned = plannedDtos,
                Results = []
            });
            return new CliOutcome(errors.Count == 0 ? 0 : 1);
        }

        WorkshopUploadService uploadService = new();
        List<LanguagePublishOutcomeDto> outcomes = [];
        ulong resultingId = project.WorkshopId;

        foreach (UploadRequest req in requests)
        {
            UploadRequest effectiveReq = req.Mode == UploadMode.Update && req.WorkshopItemId == 0 && resultingId > 0
                ? new UploadRequest(UploadMode.Update, resultingId, req.FolderPath, req.PreviewPath, req.Title, req.Tags, req.Description, req.ChangeLog, req.Visibility) { Language = req.Language }
                : req;

            UploadOutcome outcome = await uploadService.SubmitAsync(effectiveReq);
            if (outcome.Success && outcome.FileId > 0)
                resultingId = outcome.FileId;

            outcomes.Add(new LanguagePublishOutcomeDto
            {
                Language = effectiveReq.Language,
                Success = outcome.Success,
                Result = outcome.Result,
                FileId = outcome.FileId,
                NeedsWorkshopAgreement = outcome.NeedsWorkshopAgreement
            });

            if (effectiveReq.Mode == UploadMode.Create && !outcome.Success)
                break;
        }

        bool allSucceeded = outcomes.Count > 0 && outcomes.All(o => o.Success);
        if (resultingId > 0)
            project.WorkshopId = resultingId;
        // Clear the stored draft note once the request carrying it succeeded, so a retry of failed translations
        // never posts the same change note twice. A one-off --change-log override leaves the draft untouched.
        string? noteLanguage = requests.FirstOrDefault(r => r.ChangeLog.Length > 0)?.Language;
        bool noteDelivered = noteLanguage is not null && outcomes.Any(o => o.Success && o.Language == noteLanguage);
        if (noteDelivered && noteOverride is null)
            project.ReleaseNote = string.Empty;
        project.LastUsed = DateTime.UtcNow;
        settingsService.Save(settings);

        WriteJson(new PublishResultDto
        {
            Ok = allSucceeded,
            DryRun = false,
            WorkshopItemId = resultingId,
            ChangeLog = releaseNote,
            Errors = allSucceeded ? [] : outcomes.Where(o => !o.Success).Select(o => $"{o.Language}: {o.Result}").ToList(),
            Planned = plannedDtos,
            Results = outcomes
        });
        return new CliOutcome(allSucceeded ? 0 : 1);
    }

    private static List<UploadRequest> BuildPlannedRequests(
        RecentProject project,
        UploadMode mode,
        bool pageOnly,
        bool includeDescription,
        WorkshopVisibility? visibility,
        string releaseNote,
        Dictionary<string, WorkshopItemMetadata> baselines)
    {
        Dictionary<string, LocalizedCopy> copyMap = project.Copies.ToDictionary(c => c.Language, StringComparer.OrdinalIgnoreCase);

        string? preview = !string.IsNullOrWhiteSpace(project.PreviewPath) && File.Exists(project.PreviewPath) ? project.PreviewPath : null;
        string folder = mode == UploadMode.Update && pageOnly ? string.Empty : project.FolderPath;

        List<UploadRequest> requests = [];

        (string? title, string? body) DiffLanguage(string lang, bool isPrimary)
        {
            copyMap.TryGetValue(lang, out LocalizedCopy? copy);
            string draftTitle = copy?.Title?.Trim() ?? string.Empty;
            string draftBody = copy?.Description ?? string.Empty;

            if (mode == UploadMode.Create)
            {
                if (isPrimary)
                    return (draftTitle.Length > 0 ? draftTitle : null, draftBody);
                return (draftTitle.Length > 0 ? draftTitle : null, draftBody.Length > 0 ? draftBody : null);
            }

            (string Title, string Body)? baseline = baselines.TryGetValue(lang, out WorkshopItemMetadata? b)
                ? (b.Title, b.Description)
                : null;
            var diff = WorkshopLanguages.DiffLocalizedUpdate(draftTitle, draftBody, baseline, includeDescription);
            return (diff.SubmitTitle, diff.SubmitBody);
        }

        // Same primary-language rule as the GUI: prefer the remembered tab, but only if it carries something to
        // submit (a title when creating, a text change when updating); otherwise the first language that does.
        string preferred = !string.IsNullOrWhiteSpace(project.LastContentLanguage) && ContentLanguages.Contains(project.LastContentLanguage)
            ? project.LastContentLanguage
            : "english";
        bool Qualifies(string lang) => mode == UploadMode.Create
            ? copyMap.TryGetValue(lang, out LocalizedCopy? c) && !string.IsNullOrWhiteSpace(c.Title)
            : DiffLanguage(lang, isPrimary: false) is { } diff && (diff.title is not null || diff.body is not null);
        string primaryLang = Qualifies(preferred)
            ? preferred
            : ContentLanguages.FirstOrDefault(Qualifies) ?? preferred;

        List<string>? tagsToSend = mode == UploadMode.Create
            ? project.Tags.ToList()
            : (!baselines.TryGetValue(primaryLang, out var baseItem) || !WorkshopLanguages.TagsEqual(project.Tags, baseItem.Tags))
                ? project.Tags.ToList()
                : null;

        var (primaryTitle, primaryBody) = DiffLanguage(primaryLang, isPrimary: true);
        bool primaryHasPayload = mode == UploadMode.Create
            || !string.IsNullOrWhiteSpace(folder)
            || preview is not null
            || tagsToSend is not null
            || visibility.HasValue
            || primaryTitle is not null
            || primaryBody is not null
            || releaseNote.Length > 0;

        if (primaryHasPayload)
        {
            requests.Add(new UploadRequest(mode, project.WorkshopId, folder, preview, primaryTitle, tagsToSend, primaryBody, releaseNote, visibility)
            {
                Language = primaryLang
            });
        }

        foreach (string lang in ContentLanguages)
        {
            if (lang == primaryLang) continue;
            var (title, body) = DiffLanguage(lang, isPrimary: false);
            if (title is not null || body is not null)
            {
                requests.Add(new UploadRequest(UploadMode.Update, project.WorkshopId, string.Empty, null, title, null, body, string.Empty, null)
                {
                    Language = lang
                });
            }
        }

        return requests;
    }

    // Loads settings and reports on stderr (keeping JSON stdout clean) when an unreadable file had to be set aside.
    private static AppSettings LoadSettings(SettingsService settingsService)
    {
        AppSettings settings = settingsService.Load();
        if (settingsService.RecoveredBackupPath is { } backup)
            Console.Error.WriteLine($"warning: settings file could not be read; the original was backed up to '{backup}' and empty settings are used.");
        return settings;
    }

    private static RecentProject UpsertProject(AppSettings settings, string fullFolder)
    {
        RecentProject? existing = settings.RecentProjects.FirstOrDefault(p =>
            string.Equals(p.FolderPath, fullFolder, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            settings.RecentProjects.Remove(existing);
            settings.RecentProjects.Insert(0, existing);
            return existing;
        }

        RecentProject created = new() { FolderPath = fullFolder, IncludeDescription = true };
        settings.RecentProjects.Insert(0, created);
        return created;
    }

    private static bool TryParseVisibility(string raw, out WorkshopVisibility? visibility)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "keep" or "unchanged" or "null":
                visibility = null;
                return true;
            case "private":
                visibility = WorkshopVisibility.Private;
                return true;
            case "friends" or "friendsonly":
                visibility = WorkshopVisibility.FriendsOnly;
                return true;
            case "public":
                visibility = WorkshopVisibility.Public;
                return true;
            default:
                visibility = null;
                return false;
        }
    }

    private static ProjectSummaryDto ToProjectSummary(RecentProject p, bool includeCopies = true) => new()
    {
        FolderPath = p.FolderPath,
        WorkshopId = p.WorkshopId,
        Title = p.Title,
        PreviewPath = p.PreviewPath,
        PreviewImageUrl = p.PreviewImageUrl,
        LastContentLanguage = p.LastContentLanguage,
        PageOnly = p.PageOnly,
        IncludeDescription = p.IncludeDescription,
        Visibility = p.Visibility?.ToString() ?? "Keep",
        Tags = p.Tags.ToList(),
        ChangeLog = p.ReleaseNote,
        Copies = includeCopies
            ? p.Copies.Select(c => new CopyDto
            {
                Language = c.Language,
                Title = c.Title,
                Description = c.Description
            }).ToList()
            : [],
        LastUsedUtc = p.LastUsed.ToString("O")
    };

    private static string? GetOption(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static bool HasFlag(string[] args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    private static CliOutcome Fail(string message)
    {
        WriteJson(new ErrorResultDto { Ok = false, Error = message });
        return new CliOutcome(1);
    }

    private static void WriteJson<T>(T value)
    {
        DataContractJsonSerializer serializer = new(typeof(T), new DataContractJsonSerializerSettings
        {
            EmitTypeInformation = EmitTypeInformation.Never
        });
        using MemoryStream stream = new();
        using (XmlDictionaryWriter writer = JsonReaderWriterFactory.CreateJsonWriter(stream, new UTF8Encoding(false), ownsStream: false, indent: true, indentChars: "  "))
        {
            serializer.WriteObject(writer, value);
            writer.Flush();
        }
        string json = Encoding.UTF8.GetString(stream.ToArray());
        if (!string.IsNullOrWhiteSpace(_outFilePath))
        {
            string fullOut = Path.GetFullPath(_outFilePath!);
            string? dir = Path.GetDirectoryName(fullOut);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(fullOut, json, new UTF8Encoding(false));
        }
        WriteStdout(json);
    }

    private static T? ReadJson<T>(string json) where T : class
    {
        DataContractJsonSerializer serializer = new(typeof(T));
        using MemoryStream stream = new(Encoding.UTF8.GetBytes(json));
        return serializer.ReadObject(stream) as T;
    }

    private static string BuildGuideMarkdown() =>
"""
# SteamworkUploader CLI Guide (Library of Ruina / AppID 1256670)

All CLI commands output UTF-8 JSON (except `guide` / `help`) and return exit code `0` on success or `1` on error.
Launch without arguments to open the desktop GUI normally.
Tip for PowerShell callers: set `[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)` and pipe output (`| Out-String`) so PowerShell waits for the WinExe process and decodes UTF-8 CJK characters cleanly, or pass `--out <file.json>` to any JSON command.

## Data Storage
- Settings & project drafts: `%UserProfile%\AppData\LocalLow\Project Moon\LibraryOfRuina\SteamworkUploader\settings.json`

## Commands

1. **Show this guide or machine-readable schema**
   - `SteamworkUploader.exe guide`
   - `SteamworkUploader.exe schema` (or `help --json`)

2. **List remembered MOD projects**
   - `SteamworkUploader.exe list [--brief]` (`--brief` omits full localized `copies` text)

3. **Inspect a local MOD folder (`StageModInfo.xml`, cover, file count, size)**
   - `SteamworkUploader.exe inspect --folder "<mod-folder>"`

4. **Fetch all 5 languages from Steam Workshop** (requires Steam client running)
   - `SteamworkUploader.exe fetch --id <workshopId|url>`
   - `SteamworkUploader.exe fetch --folder "<mod-folder>" [--save]`
   - `SteamworkUploader.exe fetch --id <workshopId|url> --folder "<mod-folder>" --save` (link a new folder and save all 5 languages)

5. **Configure / write MOD draft into tool memory** (recommended for AI agents)
   - `SteamworkUploader.exe configure --folder "<mod-folder>" --json "<draft.json>" [--open]`
   - `SteamworkUploader.exe configure --folder "<mod-folder>" --json -` (read JSON from stdin)
   - `SteamworkUploader.exe configure --folder "<mod-folder>" --json-inline "{...}" [--open]`
   - Adding `--open` immediately opens the GUI on that MOD with your newly configured draft ready for human review.
   - Optional `"previewPath"` is validated immediately (must exist and be `< 1 MB`); send `"previewPath": ""` to clear a local cover override.

6. **Open GUI directly on a project**
   - `SteamworkUploader.exe open --folder "<mod-folder>"`
   - `SteamworkUploader.exe open --id <workshopId>`

7. **Validate (dry-run) or publish directly to Steam Workshop**
   - `SteamworkUploader.exe publish --folder "<mod-folder>" --dry-run` (default when `--confirm` is omitted)
   - `SteamworkUploader.exe publish --folder "<mod-folder>" --confirm [--page-only | --no-page-only] [--include-description | --no-include-description] [--visibility Keep|Private|FriendsOnly|Public] [--change-log "<text>" | --no-change-log]`
   - `includeDescription` defaults to `true` for new projects and after `fetch --save` (unchanged descriptions are still skipped automatically via baseline diff).
   - `--no-page-only` / `--no-include-description` override a saved `true` for this run only; conflicting flag pairs fail fast.
   - `--change-log` replaces the saved change note for this run only (the saved draft is kept); `--no-change-log` publishes without one.

## Change Log (release note)
- Steam keeps **one** change note per update; it is not localized. Use the top-level `changeLog` field, shared by all languages.
- Empty or omitted `changeLog` means **no change note is submitted**. Send `"changeLog": ""` to clear a saved note.
- After the request carrying the note succeeds, the saved note is cleared automatically so it is never posted twice.
- Deprecated: `copies[].changeLog` is still accepted when the top-level field is absent; the notes are merged in language order under language headings.

## Supported Languages & Limits
- Languages (`copies[].language` & `lastContentLanguage`): `schinese`, `tchinese`, `english`, `japanese`, `koreana`
- Visibility: `Keep` (update default), `Private` (create default), `FriendsOnly`, `Public`
- Limits: Title <= 128 chars, Description <= 8000 chars, ChangeLog <= 8000 chars, Preview < 1 MB
- Primary language: `lastContentLanguage` when it has something to submit (a title when creating, a text change when updating); otherwise the first language that does. Tags, cover, files and the change note ride on that request.

## Example `draft.json` for `configure`
```json
{
  "workshopId": 3826187488,
  "lastContentLanguage": "schinese",
  "pageOnly": true,
  "includeDescription": true,
  "visibility": "Keep",
  "tags": ["invitation", "reception"],
  "changeLog": "修复了若干问题 / Bug fixes",
  "copies": [
    {
      "language": "schinese",
      "title": "模组名称",
      "description": "[h1]简介[/h1]\n支持 Steam BBCode。"
    },
    {
      "language": "english",
      "title": "Mod Name",
      "description": "[h1]Overview[/h1]\nSupports Steam BBCode."
    }
  ]
}
```

## Recommended AI Workflow
1. Run `list` or `inspect --folder "<path>"` to discover the MOD folder and Workshop ID.
2. For existing Workshop items, run `fetch --id <id>` to read current 5-language copy before editing.
3. Generate updated 5-language `draft.json` (preserving BBCode formatting) and run `configure --folder "<path>" --json draft.json --open` so the user can review and publish in one click (or run `publish --dry-run` before `publish --confirm`).
""";

    // ================================================================ JSON DTOs

    [DataContract]
    private sealed class ErrorResultDto
    {
        [DataMember(Name = "ok")] public bool Ok { get; set; }
        [DataMember(Name = "error")] public string Error { get; set; } = string.Empty;
    }

    [DataContract]
    private sealed class CliLimitsDto
    {
        [DataMember(Name = "titleMaxLength")] public int TitleMaxLength { get; set; }
        [DataMember(Name = "descriptionMaxLength")] public int DescriptionMaxLength { get; set; }
        [DataMember(Name = "changeLogMaxLength")] public int ChangeLogMaxLength { get; set; }
        [DataMember(Name = "previewMaxBytes")] public long PreviewMaxBytes { get; set; }
    }

    [DataContract]
    private sealed class CliSchemaDto
    {
        [DataMember(Name = "ok")] public bool Ok { get; set; }
        [DataMember(Name = "appId")] public uint AppId { get; set; }
        [DataMember(Name = "settingsPath")] public string SettingsPath { get; set; } = string.Empty;
        [DataMember(Name = "supportedLanguages")] public string[] SupportedLanguages { get; set; } = [];
        [DataMember(Name = "supportedVisibilities")] public string[] SupportedVisibilities { get; set; } = [];
        [DataMember(Name = "limits")] public CliLimitsDto Limits { get; set; } = new();
        [DataMember(Name = "commands")] public string[] Commands { get; set; } = [];
        [DataMember(Name = "configurePayloadExample")] public ConfigurePayloadDto ConfigurePayloadExample { get; set; } = new();
    }

    [DataContract]
    private sealed class CopyDto
    {
        [DataMember(Name = "language")] public string Language { get; set; } = string.Empty;
        [DataMember(Name = "title")] public string? Title { get; set; }
        [DataMember(Name = "description")] public string? Description { get; set; }

        // Deprecated input only: per-language notes are merged into the shared top-level changeLog. Never emitted.
        [DataMember(Name = "changeLog", EmitDefaultValue = false)] public string? ChangeLog { get; set; }
    }

    [DataContract]
    private sealed class ProjectSummaryDto
    {
        [DataMember(Name = "folderPath")] public string FolderPath { get; set; } = string.Empty;
        [DataMember(Name = "workshopId")] public ulong WorkshopId { get; set; }
        [DataMember(Name = "title")] public string Title { get; set; } = string.Empty;
        [DataMember(Name = "previewPath")] public string PreviewPath { get; set; } = string.Empty;
        [DataMember(Name = "previewImageUrl")] public string PreviewImageUrl { get; set; } = string.Empty;
        [DataMember(Name = "lastContentLanguage")] public string LastContentLanguage { get; set; } = string.Empty;
        [DataMember(Name = "pageOnly")] public bool PageOnly { get; set; }
        [DataMember(Name = "includeDescription")] public bool IncludeDescription { get; set; }
        [DataMember(Name = "visibility")] public string Visibility { get; set; } = "Keep";
        [DataMember(Name = "tags")] public List<string> Tags { get; set; } = [];
        [DataMember(Name = "changeLog")] public string ChangeLog { get; set; } = string.Empty;
        [DataMember(Name = "copies")] public List<CopyDto> Copies { get; set; } = [];
        [DataMember(Name = "lastUsedUtc")] public string LastUsedUtc { get; set; } = string.Empty;
    }

    [DataContract]
    private sealed class ListResultDto
    {
        [DataMember(Name = "ok")] public bool Ok { get; set; }
        [DataMember(Name = "settingsPath")] public string SettingsPath { get; set; } = string.Empty;
        [DataMember(Name = "count")] public int Count { get; set; }
        [DataMember(Name = "projects")] public List<ProjectSummaryDto> Projects { get; set; } = [];
    }

    [DataContract]
    private sealed class InspectResultDto
    {
        [DataMember(Name = "ok")] public bool Ok { get; set; }
        [DataMember(Name = "folderPath")] public string FolderPath { get; set; } = string.Empty;
        [DataMember(Name = "infoStatus")] public string InfoStatus { get; set; } = string.Empty;
        [DataMember(Name = "title")] public string Title { get; set; } = string.Empty;
        [DataMember(Name = "description")] public string Description { get; set; } = string.Empty;
        [DataMember(Name = "tags")] public List<string> Tags { get; set; } = [];
        [DataMember(Name = "previewPath")] public string PreviewPath { get; set; } = string.Empty;
        [DataMember(Name = "fileCount")] public int FileCount { get; set; }
        [DataMember(Name = "totalBytes")] public long TotalBytes { get; set; }
        [DataMember(Name = "remembered")] public ProjectSummaryDto? Remembered { get; set; }
    }

    [DataContract]
    private sealed class FetchResultDto
    {
        [DataMember(Name = "ok")] public bool Ok { get; set; }
        [DataMember(Name = "itemId")] public ulong ItemId { get; set; }
        [DataMember(Name = "url")] public string Url { get; set; } = string.Empty;
        [DataMember(Name = "visibility")] public string Visibility { get; set; } = string.Empty;
        [DataMember(Name = "tags")] public List<string> Tags { get; set; } = [];
        [DataMember(Name = "previewImageUrl")] public string PreviewImageUrl { get; set; } = string.Empty;
        [DataMember(Name = "saved")] public bool Saved { get; set; }
        [DataMember(Name = "copies")] public List<CopyDto> Copies { get; set; } = [];
    }

    [DataContract]
    private sealed class ConfigurePayloadDto
    {
        [DataMember(Name = "workshopId")] public ulong? WorkshopId { get; set; }
        [DataMember(Name = "workshopUrl")] public string? WorkshopUrl { get; set; }
        [DataMember(Name = "title")] public string? Title { get; set; }
        [DataMember(Name = "previewPath")] public string? PreviewPath { get; set; }
        [DataMember(Name = "previewImageUrl")] public string? PreviewImageUrl { get; set; }
        [DataMember(Name = "lastContentLanguage")] public string? LastContentLanguage { get; set; }
        [DataMember(Name = "pageOnly")] public bool? PageOnly { get; set; }
        [DataMember(Name = "includeDescription")] public bool? IncludeDescription { get; set; }
        [DataMember(Name = "visibility")] public string? Visibility { get; set; }
        [DataMember(Name = "tags")] public List<string>? Tags { get; set; }
        [DataMember(Name = "changeLog", EmitDefaultValue = false)] public string? ChangeLog { get; set; }
        [DataMember(Name = "copies")] public List<CopyDto>? Copies { get; set; }
    }

    [DataContract]
    private sealed class ConfigureResultDto
    {
        [DataMember(Name = "ok")] public bool Ok { get; set; }
        [DataMember(Name = "action")] public string Action { get; set; } = string.Empty;
        [DataMember(Name = "settingsPath")] public string SettingsPath { get; set; } = string.Empty;
        [DataMember(Name = "updatedLanguages")] public List<string> UpdatedLanguages { get; set; } = [];
        [DataMember(Name = "project")] public ProjectSummaryDto Project { get; set; } = new();
    }

    [DataContract]
    private sealed class PlannedRequestDto
    {
        [DataMember(Name = "language")] public string Language { get; set; } = string.Empty;
        [DataMember(Name = "mode")] public string Mode { get; set; } = string.Empty;
        [DataMember(Name = "workshopItemId")] public ulong WorkshopItemId { get; set; }
        [DataMember(Name = "includesFolder")] public bool IncludesFolder { get; set; }
        [DataMember(Name = "includesPreview")] public bool IncludesPreview { get; set; }
        [DataMember(Name = "title")] public string? Title { get; set; }
        [DataMember(Name = "includesDescription")] public bool IncludesDescription { get; set; }
        [DataMember(Name = "tags")] public List<string>? Tags { get; set; }
        [DataMember(Name = "visibility")] public string Visibility { get; set; } = string.Empty;
        [DataMember(Name = "changeLog")] public string ChangeLog { get; set; } = string.Empty;
    }

    [DataContract]
    private sealed class LanguagePublishOutcomeDto
    {
        [DataMember(Name = "language")] public string Language { get; set; } = string.Empty;
        [DataMember(Name = "success")] public bool Success { get; set; }
        [DataMember(Name = "result")] public string Result { get; set; } = string.Empty;
        [DataMember(Name = "fileId")] public ulong FileId { get; set; }
        [DataMember(Name = "needsWorkshopAgreement")] public bool NeedsWorkshopAgreement { get; set; }
    }

    [DataContract]
    private sealed class PublishResultDto
    {
        [DataMember(Name = "ok")] public bool Ok { get; set; }
        [DataMember(Name = "dryRun")] public bool DryRun { get; set; }
        [DataMember(Name = "workshopItemId")] public ulong WorkshopItemId { get; set; }
        [DataMember(Name = "changeLog")] public string ChangeLog { get; set; } = string.Empty;
        [DataMember(Name = "errors")] public List<string> Errors { get; set; } = [];
        [DataMember(Name = "planned")] public List<PlannedRequestDto> Planned { get; set; } = [];
        [DataMember(Name = "results")] public List<LanguagePublishOutcomeDto> Results { get; set; } = [];
    }
}
