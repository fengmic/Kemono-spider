using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KemonoDownloader.Core;
using KemonoDownloader.Wpf.Services;

namespace KemonoDownloader.Wpf.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly IScraperService _scraperService;
    private readonly IRepairService _repairService;
    private readonly IProgressStore _progressStore;
    private readonly ISettingsStore _settingsStore;
    private readonly INetworkClientProvider _networkClientProvider;
    private readonly IFolderPickerService _folderPicker;
    private readonly IUserDialogService _dialogService;
    private RepairScanResult? _lastScan;
    private CancellationTokenSource? _operationCancellation;
    private Task? _activeOperation;
    private bool _authorQueueRunnerActive;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private int _scanRevision;
    private int _operationId;
    [ObservableProperty] private bool _rememberQueue;
    public string VersionLabel => $"v{typeof(MainViewModel).Assembly.GetName().Version?.ToString(3)}";


    public MainViewModel(
        IScraperService scraperService,
        IRepairService repairService,
        IProgressStore progressStore,
        ISettingsStore settingsStore,
        INetworkClientProvider networkClientProvider,
        IFolderPickerService folderPicker,
        IUserDialogService? dialogService = null)
    {
        _scraperService = scraperService;
        _repairService = repairService;
        _progressStore = progressStore;
        _settingsStore = settingsStore;
        _networkClientProvider = networkClientProvider;
        _folderPicker = folderPicker;
        _dialogService = dialogService ?? new UserDialogService();

        Author = new AuthorDownloadViewModel();
        SinglePost = new SinglePostViewModel();
        Resume = new ResumeViewModel();
        Settings = new SettingsViewModel();
        Repair = new RepairViewModel();
        Repair.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(RepairViewModel.SelectedMode) or nameof(RepairViewModel.IsBatchMode)
                or nameof(RepairViewModel.BasePath) or nameof(RepairViewModel.FileSizeLimitKb))
            {
                _scanRevision++;
                _lastScan = null;
                Repair.CanRepair = Repair.CanViewMissingFiles = false;
                Repair.CorruptedCount = 0;
                ClearSelection();
                if (!string.IsNullOrEmpty(Repair.BasePath)) Repair.ResultText = "条件已更改，请重新扫描";
            }
            if (args.PropertyName is nameof(RepairViewModel.SelectedMode) or nameof(RepairViewModel.CanRepair)) RepairFilesCommand.NotifyCanExecuteChanged();
            if (args.PropertyName is nameof(RepairViewModel.SelectedMode) or nameof(RepairViewModel.CanViewMissingFiles)) ViewMissingFilesCommand.NotifyCanExecuteChanged();
        };
        Task = new TaskViewModel();
        Settings.Load(settingsStore.Current);
        ApplyDefaults(settingsStore.Current);
        ApplyWorkspace(settingsStore.Current.Workspace);
        Resume.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ResumeViewModel.Config)) StartCommand.NotifyCanExecuteChanged();
        };
        AuthorQueue.CollectionChanged += (_, e) =>
        {
            if (e.OldItems != null) foreach (AuthorQueueItemViewModel item in e.OldItems) item.PropertyChanged -= QueueStatusChanged;
            if (e.NewItems != null) foreach (AuthorQueueItemViewModel item in e.NewItems) item.PropertyChanged += QueueStatusChanged;
            QueueChanged();
        };
        foreach (var item in AuthorQueue) item.PropertyChanged += QueueStatusChanged;
        _initialized = true;
        AddLog("应用已启动，.NET 10 / WPF 原生模式。", LogLevel.Success);
    }

    public AuthorDownloadViewModel Author { get; }
    public SinglePostViewModel SinglePost { get; }
    public ResumeViewModel Resume { get; }
    public SettingsViewModel Settings { get; }
    public RepairViewModel Repair { get; }
    public TaskViewModel Task { get; }
    public ObservableCollection<LogEntryViewModel> Logs { get; } = [];
    public ObservableCollection<AuthorQueueItemViewModel> AuthorQueue { get; } = [];

    [ObservableProperty] private int _selectedTabIndex;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isAuthorQueuePaused;

    [RelayCommand]
    private async Task SelectAuthorPathAsync()
    {
        var path = _folderPicker.PickFolder("选择作者集合下载保存路径", Author.SavePath);
        if (path is not null)
        {
            Author.SavePath = path;
            await SaveApplicationStateAsync();
        }
    }

    [RelayCommand]
    private async Task SelectSinglePostPathAsync()
    {
        var path = _folderPicker.PickFolder("选择单作品下载保存路径", SinglePost.SavePath);
        if (path is not null)
        {
            SinglePost.SavePath = path;
            await SaveApplicationStateAsync();
        }
    }

    [RelayCommand]
    private async Task SelectResumePathAsync()
    {
        var path = _folderPicker.PickFolder("选择包含 download_progress.json 的作者目录", Resume.BasePath);
        if (path is null) return;
        await LoadResumeAsync(path);
        await SaveApplicationStateAsync();
    }

    private int _resumeRequest;
    public async Task LoadResumeAsync(string path)
    {
        var request = ++_resumeRequest;
        Resume.BasePath = path;
        Resume.TaskInfo = "正在读取进度文件…";
        Resume.CompletedCount = Resume.TotalCount = 0;
        Resume.Options.Clear();
        Resume.Config = null;
        try
        {
            var document = await _progressStore.LoadAsync(Path.Combine(path, "download_progress.json"));
            if (request != _resumeRequest || _shutdown.IsCancellationRequested) return;
            Resume.Options.Add(document.Config);
            foreach (var item in document.SingleTasks.Values.Where(c => c.PostUrl != document.Config.PostUrl))
                Resume.Options.Add(item);
            Resume.Config = document.Config;
            Resume.CompletedCount = document.Records.Count;
            Resume.TotalCount = Math.Max(document.Archive.Count, document.Records.Count);
            Resume.TaskInfo = $"归档已完成 {document.Records.Count} 篇，找到 {Resume.Options.Count} 个可恢复任务" +
                (document.MissingOffset is int offset ? $"，上次缺页偏移 {offset}，将重新核对分页" : "");
            AddLog("进度文件加载成功。", LogLevel.Success);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or System.Text.Json.JsonException)
        {
            if (request != _resumeRequest || _shutdown.IsCancellationRequested) return;
            Resume.Config = null;
            Resume.TaskInfo = Friendly(error) + " 请重新选择进度目录。";
            AddLog($"进度文件加载失败：{Friendly(error)}", LogLevel.Error);
        }
    }

    [RelayCommand]
    private async Task SelectRepairPathAsync()
    {
        var title = Repair.IsBatchMode
            ? "选择包含多个作者合集目录的上一级文件夹"
            : "选择包含 json、src 和 download_progress.json 的作者目录";
        var path = _folderPicker.PickFolder(title, Repair.BasePath);
        if (path is null) return;
        Repair.BasePath = path;
        Repair.ResultText = Repair.IsMissingMode ? "路径已选择，请扫描缺失文件" : "路径已选择，请扫描损坏文件";
        Repair.CanRepair = false;
        Repair.CanViewMissingFiles = false;
        _lastScan = null;
        await SaveApplicationStateAsync();
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (SelectedTabIndex == 0)
        {
            if (!HasPending && !TryAddAuthorQueueItem()) return;
            IsAuthorQueuePaused = false;
            _ = RunAuthorQueueAsync();
            await SaveApplicationStateAsync();
            return;
        }

        if (ValidatePage?.Invoke(SelectedTabIndex) == false) return;
        DownloadConfig config;
        try
        {
            config = BuildSelectedConfig();
            KemonoRules.Validate(config);
        }
        catch (Exception error) when (error is ArgumentException or UriFormatException or InvalidOperationException)
        {
            AddLog(Friendly(error), LogLevel.Error);
            return;
        }

        IsBusy = true;
        await SaveApplicationStateAsync();
        if (_shutdown.IsCancellationRequested) { IsBusy = false; return; }
        Task.Title = config.Mode == DownloadMode.Author ? $"{config.Service} / {config.Username}" : config.PostUrl;
        Task.StatusText = "运行中";
        Task.ProgressPercent = 0;
        Task.DownloadedFiles = 0;
        Task.IsIncremental = false;
        try
        {
            var id = ++_operationId;
            var progress = new TaskProgress(e =>
            {
                if (id == _operationId) HandleScrapeEvent(e);
            });
            var operation = _scraperService.StartAsync(config, progress);
            _activeOperation = operation;
            StopCommand.NotifyCanExecuteChanged();
            var result = await operation;
            progress.Flush();
            _operationId++;
            Task.StatusText = StatusText(result.Status);
            Task.DownloadedFiles = result.DownloadedFiles;
            if (result.Status == DownloadTaskStatus.Completed) Task.ProgressPercent = 100;
            Task.CurrentItem = result.Error ?? $"新下载 {result.DownloadedFiles}，已有 {result.ExistingFiles}，未选 {result.SkippedFiles}";
        }
        finally
        {
            _activeOperation = null;
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopAsync()
    {
        if (_authorQueueRunnerActive || AuthorQueue.Any(item => item.IsPending)) IsAuthorQueuePaused = true;
        _operationCancellation?.Cancel();
        await _scraperService.StopAsync();
    }

    [RelayCommand]
    private void ClearLogs()
    {
        Logs.Clear();
    }

    private DownloadConfig BuildSelectedConfig() => SelectedTabIndex switch
    {
        0 => BuildAuthorConfig(),
        1 => BuildSinglePostConfig(),
        2 when Resume.Config is not null => BuildResumeConfig(Resume.Config),
        2 => throw new InvalidOperationException("请先加载新版进度文件。"),
        _ => throw new InvalidOperationException("当前页面不能启动下载任务。")
    };

    private DownloadConfig BuildAuthorConfig() => new()
    {
        Domain = KemonoRules.NormalizeDomain(Author.Domain),
        Mode = DownloadMode.Author,
        Service = Author.Service,
        Username = Author.Username.Trim(),
        SavePath = Author.SavePath.Trim(),
        Limit = Author.Limit,
        Concurrent = Author.Concurrent,
        SkipExisting = Author.SkipExisting,
        UseThumbnail = Author.UseThumbnail,
        BatchDelayMs = _settingsStore.Current.BatchDelayMs,
        ForceFresh = Author.ForceFresh
    };

    private DownloadConfig BuildSinglePostConfig()
    {
        var parsedInput = KemonoRules.ParsePostUrl(SinglePost.PostUrl.Trim(), Settings.Domains);
        var domain = KemonoRules.ResolveTaskDomain(parsedInput.CanonicalUri.Host, _settingsStore.Current.Domain);
        var canonical = KemonoRules.ParsePostUrl(SinglePost.PostUrl.Trim(), Settings.Domains, domain);
        return new DownloadConfig
        {
            Domain = domain,
            Mode = DownloadMode.SinglePost,
            PostUrl = canonical.CanonicalUri.ToString(),
            SavePath = SinglePost.SavePath.Trim(),
            Concurrent = SinglePost.Concurrent,
            SkipExisting = SinglePost.SkipExisting,
            UseThumbnail = SinglePost.UseThumbnail,
            BatchDelayMs = _settingsStore.Current.BatchDelayMs,
            ForceFresh = SinglePost.ForceFresh
        };
    }

    private DownloadConfig BuildResumeConfig(DownloadConfig savedConfig)
    {
        var domain = _settingsStore.Current.Domain;
        var authorDirectory = Path.GetFullPath(Resume.BasePath.Trim());
        var saveRoot = Directory.GetParent(authorDirectory)?.FullName
            ?? throw new InvalidOperationException("无法确定续传作者目录的上一级保存路径。");
        var postUrl = savedConfig.Mode == DownloadMode.SinglePost
            ? KemonoRules.ParsePostUrl(savedConfig.PostUrl, Settings.Domains.Append(savedConfig.Domain), domain).CanonicalUri.ToString()
            : savedConfig.PostUrl;
        return savedConfig with
        {
            Domain = domain,
            PostUrl = postUrl,
            SavePath = saveRoot,
            AuthorDirectoryOverride = authorDirectory,
            ForceFresh = Resume.ResetProgress
        };
    }

    private static string StatusText(DownloadTaskStatus status) => status switch
    {
        DownloadTaskStatus.Running => "运行中",
        DownloadTaskStatus.Completed => "已完成",
        DownloadTaskStatus.Stopped => "已停止",
        DownloadTaskStatus.Failed => "失败",
        DownloadTaskStatus.Partial => "部分完成",
        _ => "空闲"
    };

    private void HandleScrapeEvent(ScrapeEvent value)
    {
        switch (value.Kind)
        {
            case ScrapeEventKind.Log:
                AddLog(value.Message, value.Level);
                break;
            case ScrapeEventKind.Progress:
                Task.ProgressPercent = value.Total > 0 ? value.Completed * 100d / value.Total : 0;
                Task.CurrentItem = string.IsNullOrWhiteSpace(value.CurrentItem) ? "处理中" : value.CurrentItem;
                Task.DownloadedFiles = value.DownloadedFiles;
                break;
            case ScrapeEventKind.Status:
                Task.StatusText = StatusText(value.Status);
                break;
            case ScrapeEventKind.Incremental:
                Task.IsIncremental = true;
                Task.IncrementalText = $"检测到 {value.PreviouslyCompleted} 个已完成作品，将执行增量下载";
                break;
            case ScrapeEventKind.AuthorResolved:
                if (!string.IsNullOrWhiteSpace(value.AuthorName)) Task.Title = value.AuthorName;
                break;
        }
    }

    private void ApplyDefaults(AppSettings settings)
    {
        Author.Domain = settings.Domains.Contains(settings.Domain, StringComparer.OrdinalIgnoreCase) ? settings.Domain : settings.Domains[0];
        Author.Concurrent = settings.DefaultConcurrent;
        SinglePost.Concurrent = settings.DefaultConcurrent;
        Author.SkipExisting = settings.SkipExistingDefault;
        SinglePost.SkipExisting = settings.SkipExistingDefault;
        Repair.Concurrent = settings.DefaultConcurrent;
    }

    private void ApplyWorkspace(WorkspaceSettings workspace)
    {
        RememberQueue = workspace.RememberQueue;
        if (RememberQueue)
        {
            foreach (var saved in workspace.PendingQueue ?? [])
            {
                if (saved?.Config is not { Mode: DownloadMode.Author } config) continue;
                try { KemonoRules.Validate(config); }
                catch (ArgumentException) { continue; }
                AuthorQueue.Add(new AuthorQueueItemViewModel(config with { ForceFresh = saved.ForceFresh })
                    { AuthorName = "等待恢复" });
            }
            IsAuthorQueuePaused = AuthorQueue.Count > 0;
        }
        SelectedTabIndex = Math.Clamp(workspace.SelectedTab, 0, 4);
        Author.Service = Author.Services.Contains(workspace.AuthorService) ? workspace.AuthorService : "fanbox";
        Author.Domain = Settings.Domains.Contains(workspace.AuthorDomain, StringComparer.OrdinalIgnoreCase) ? workspace.AuthorDomain : _settingsStore.Current.Domain;
        Author.Username = workspace.AuthorId;
        Author.SavePath = workspace.AuthorSavePath;
        Author.Limit = Math.Max(0, workspace.AuthorLimit);
        Author.Concurrent = Math.Clamp(workspace.AuthorConcurrent, 1, 20);
        Author.SkipExisting = workspace.AuthorSkipExisting;
        Author.UseThumbnail = workspace.AuthorUseThumbnail;
        SinglePost.PostUrl = workspace.SinglePostUrl;
        SinglePost.SavePath = workspace.SingleSavePath;
        SinglePost.Concurrent = Math.Clamp(workspace.SingleConcurrent, 1, 20);
        SinglePost.SkipExisting = workspace.SingleSkipExisting;
        SinglePost.UseThumbnail = workspace.SingleUseThumbnail;
        Resume.BasePath = workspace.ResumePath;
        Repair.BasePath = workspace.RepairPath;
        Repair.FileSizeLimitKb = Math.Clamp(workspace.RepairSizeLimitKb, 1, 10000);
        Repair.Concurrent = Math.Clamp(workspace.RepairConcurrent, 1, 20);
        Repair.SelectedMode = Repair.Modes.FirstOrDefault(mode => mode.Mode == workspace.RepairScanMode) ?? Repair.Modes[0];
        Repair.UseThumbnail = workspace.RepairUseThumbnail;
        Repair.IsBatchMode = workspace.RepairBatchMode;
    }

    private WorkspaceSettings BuildWorkspace(AppSettings? committed) => new()
    {
        Theme = committed is null ? _settingsStore.Current.Workspace.Theme : committed.Workspace.Theme,
        Compact = (committed ?? _settingsStore.Current).Workspace.Compact,
        UiFontSize = (committed ?? _settingsStore.Current).Workspace.UiFontSize,
        RememberQueue = RememberQueue,
        PendingQueue = RememberQueue ? AuthorQueue.Where(x => x.IsPending || x.StatusText == "运行中")
            .Select(x => new QueuedTask(x.Config, x.IsPending && x.Config.ForceFresh)).ToArray() : [],
        SelectedTab = SelectedTabIndex,
        AuthorService = Author.Service,
        AuthorDomain = Author.Domain,
        AuthorId = Author.Username.Trim(),
        AuthorSavePath = Author.SavePath.Trim(),
        AuthorLimit = Author.Limit,
        AuthorConcurrent = Author.Concurrent,
        AuthorSkipExisting = Author.SkipExisting,
        AuthorUseThumbnail = Author.UseThumbnail,
        SinglePostUrl = SinglePost.PostUrl.Trim(),
        SingleSavePath = SinglePost.SavePath.Trim(),
        SingleConcurrent = SinglePost.Concurrent,
        SingleSkipExisting = SinglePost.SkipExisting,
        SingleUseThumbnail = SinglePost.UseThumbnail,
        ResumePath = Resume.BasePath.Trim(),
        RepairPath = Repair.BasePath.Trim(),
        RepairSizeLimitKb = Repair.FileSizeLimitKb,
        RepairConcurrent = Repair.Concurrent,
        RepairScanMode = Repair.SelectedMode.Mode,
        RepairUseThumbnail = Repair.UseThumbnail,
        RepairBatchMode = Repair.IsBatchMode
    };

    partial void OnRememberQueueChanged(bool value)
    {
        if (_initialized) _ = SaveApplicationStateAsync();
    }

    private bool _initialized;

    private void AddLog(string message, LogLevel level)
    {
        if (level != LogLevel.Information && (!IsBusy || level == LogLevel.Error || message.StartsWith("扫描完成") || message.StartsWith("修复完成")))
            Notice?.Invoke(message, level);
        Logs.Add(new LogEntryViewModel(DateTimeOffset.Now, message, level));
        while (Logs.Count > 500) Logs.RemoveAt(0);
    }

    public async Task ShutdownAsync()
    {
        try
        {
            _shutdown.Cancel();
            IsAuthorQueuePaused = true;
            _operationCancellation?.Cancel();
            var operation = _activeOperation;
            await _scraperService.StopAsync();
            if (operation is not null) await operation;
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            AddLog(e.Message, LogLevel.Warning);
        }
    }

    private async Task PersistAsync(AppSettings? committed)
    {
        await _saveGate.WaitAsync();
        try
        {
            await _settingsStore.SaveAsync((committed ?? _settingsStore.Current) with { Workspace = BuildWorkspace(committed) });
        }
        finally { _saveGate.Release(); }
    }

    public async Task SaveApplicationStateAsync()
    {
        try
        {
            await PersistAsync(null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AddLog($"保存界面配置失败：{error.Message}", LogLevel.Warning);
        }
    }

    private bool CanStart() => !IsBusy && (SelectedTabIndex is 0 or 1 || SelectedTabIndex == 2 && Resume.HasTask);
    private bool CanStop() => IsBusy && (_scraperService.IsRunning || _operationCancellation is not null);
    private bool CanRunRepairOperation() => !IsBusy;
    private bool CanRepair() => !IsBusy && Repair.CanRepair;
    private bool CanViewMissingFiles() => !IsBusy && Repair.IsMissingMode && Repair.CanViewMissingFiles;
    private bool CanRunSettingsOperation() => !IsBusy;

    partial void OnIsBusyChanged(bool value)
    {
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        ScanRepairCommand.NotifyCanExecuteChanged();
        RepairFilesCommand.NotifyCanExecuteChanged();
        ViewMissingFilesCommand.NotifyCanExecuteChanged();
        SaveSettingsCommand.NotifyCanExecuteChanged();
        ResetSettingsCommand.NotifyCanExecuteChanged();
        AddDomainCommand.NotifyCanExecuteChanged();
        RemoveDomainCommand.NotifyCanExecuteChanged();
        QueueChanged();
    }

    partial void OnSelectedTabIndexChanged(int value)
    {
        StartCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(StartLabel));
    }

    public Func<int, bool>? ValidatePage { get; set; }
    public event Action<string, LogLevel>? Notice;
    public event Action? SettingsApplied;
    public static string Friendly(Exception error)
    {
        var text = error.Message;
        if (error is ArgumentException { ParamName: { Length: > 0 } name })
        {
            var i = text.LastIndexOf(name, StringComparison.Ordinal);
            if (i > 0 && text.LastIndexOf('(', i) is var open && open > 0) text = text[..open].TrimEnd();
        }
        return text.Split('\n')[0].Trim();
    }
}
