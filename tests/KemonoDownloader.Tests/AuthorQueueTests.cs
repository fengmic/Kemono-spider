using KemonoDownloader.Core;
using KemonoDownloader.Infrastructure;
using KemonoDownloader.Wpf.Services;
using KemonoDownloader.Wpf.ViewModels;

namespace KemonoDownloader.Tests;

public sealed class AuthorQueueTests
{
    [Theory]
    [InlineData(DownloadMode.Author)]
    [InlineData(DownloadMode.SinglePost)]
    public async Task Resume_OverridesStoredSavePathWithSelectedAuthorDirectory(DownloadMode mode)
    {
        using var directory = new TemporaryDirectory();
        var selectedAuthorDirectory = Path.Combine(directory.Path, "A");
        var staleSavePath = Path.Combine(directory.Path, "B");
        Directory.CreateDirectory(selectedAuthorDirectory);
        var progressStore = new ProgressStore();
        await progressStore.SaveAsync(Path.Combine(selectedAuthorDirectory, "download_progress.json"), new ProgressDocument
        {
            Config = new DownloadConfig
            {
                Domain = "kemono.cr",
                Mode = mode,
                Service = "fanbox",
                Username = "42",
                PostUrl = mode == DownloadMode.SinglePost ? "https://kemono.cr/fanbox/user/42/post/10" : string.Empty,
                SavePath = staleSavePath,
                Concurrent = 2
            }
        });
        using var clientProvider = new StubNetworkClientProvider(new HttpClient(new StubHttpMessageHandler((_, _) => new HttpResponseMessage())));
        var scraper = new ControlledScraperService();
        var viewModel = new MainViewModel(
            scraper,
            new NoopRepairService(),
            progressStore,
            new StubSettingsStore(new AppSettings { Domain = "kemono.cr" }),
            clientProvider,
            new FixedFolderPicker(selectedAuthorDirectory),
            new NoopDialogService());
        viewModel.SelectedTabIndex = 2;

        await viewModel.SelectResumePathCommand.ExecuteAsync(null);
        var startTask = viewModel.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => scraper.Started.Count == 1);

        var started = scraper.Started[0];
        Assert.Equal(directory.Path, started.SavePath);
        Assert.Equal(Path.GetFullPath(selectedAuthorDirectory), started.AuthorDirectoryOverride);
        Assert.NotEqual(staleSavePath, started.SavePath);
        scraper.CompleteCurrent();
        await startTask;
    }

    [Fact]
    public async Task Queue_StartsNextAuthorOnlyAfterCurrentCompletesAndKeepsSnapshot()
    {
        using var clientProvider = new StubNetworkClientProvider(new HttpClient(new StubHttpMessageHandler((_, _) => new HttpResponseMessage())));
        var scraper = new ControlledScraperService();
        var settings = new StubSettingsStore(new AppSettings { Domain = "kemono.cr", Domains = ["kemono.cr", "pawchive.pw"] });
        var viewModel = new MainViewModel(
            scraper,
            new NoopRepairService(),
            new ProgressStore(),
            settings,
            clientProvider,
            new NoopFolderPicker(),
            new NoopDialogService());
        viewModel.SelectedTabIndex = 0;
        viewModel.Author.SavePath = "D:\\downloads";
        viewModel.Author.Domain = "kemono.cr";
        viewModel.Author.Username = "first";

        viewModel.AddAuthorToQueueCommand.Execute(null);
        Assert.Empty(scraper.Started);
        await viewModel.StartCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => scraper.Started.Count == 1);
        viewModel.Author.Domain = "pawchive.pw";
        viewModel.Author.Username = "second";
        viewModel.AddAuthorToQueueCommand.Execute(null);

        await Task.Delay(100);
        Assert.Single(scraper.Started);
        Assert.Equal("kemono.cr", scraper.Started[0].Domain);
        Assert.Equal("first", scraper.Started[0].Username);
        await WaitUntilAsync(() => viewModel.AuthorQueue.All(item => !item.AuthorName.StartsWith("正在", StringComparison.Ordinal)));
        Assert.Equal(["Author first", "Author second"], viewModel.AuthorQueue.Select(item => item.AuthorName).ToArray());

        scraper.CompleteCurrent();
        await WaitUntilAsync(() => scraper.Started.Count == 2);
        Assert.Equal("pawchive.pw", scraper.Started[1].Domain);
        Assert.Equal("second", scraper.Started[1].Username);
        scraper.CompleteCurrent();
        await WaitUntilAsync(() => !viewModel.IsBusy);

        Assert.Equal(["已完成", "已完成"], viewModel.AuthorQueue.Select(item => item.StatusText).ToArray());
    }

    [Fact]
    public async Task SavedQueueRestartsPausedAndAutoSaveIgnoresProxyDraft()
    {
        using var directory = new TemporaryDirectory();
        var settings = new SettingsStore(directory.Path);
        await settings.InitializeAsync();
        using var provider = new StubNetworkClientProvider(new HttpClient());
        var scraper = new ControlledScraperService();
        MainViewModel Create(ISettingsStore store) => new(scraper, new NoopRepairService(), new ProgressStore(),
            store, provider, new NoopFolderPicker(), new NoopDialogService());
        var vm = Create(settings);
        vm.Settings.ProxyHost = "draft.example";
        vm.RememberQueue = true;
        vm.IsAuthorQueuePaused = true;
        vm.Author.SavePath = directory.Path;
        vm.Author.Username = "a";
        vm.AddAuthorToQueueCommand.Execute(null);
        vm.Author.Username = "b";
        vm.AddAuthorToQueueCommand.Execute(null);
        await vm.SaveApplicationStateAsync();
        var restored = new SettingsStore(directory.Path);
        await restored.InitializeAsync();
        var next = Create(restored);
        Assert.Equal("", next.Settings.ProxyHost);
        Assert.True(next.IsAuthorQueuePaused);
        Assert.Equal(["a", "b"], next.AuthorQueue.Select(q => q.Config.Username).ToArray());
        Assert.Empty(scraper.Started);
        next.RememberQueue = false;
        await next.SaveApplicationStateAsync();
        Assert.Empty(restored.Current.Workspace.PendingQueue);
    }

    [Fact]
    public async Task ShutdownDrainsActiveQueueWithoutStartingNextAuthor()
    {
        using var provider = new StubNetworkClientProvider(new HttpClient());
        var scraper = new ControlledScraperService();
        var vm = new MainViewModel(scraper, new NoopRepairService(), new ProgressStore(), new StubSettingsStore(),
            provider, new NoopFolderPicker(), new NoopDialogService());
        vm.Author.SavePath = Path.GetTempPath();
        vm.Author.Username = "one";
        vm.AddAuthorToQueueCommand.Execute(null);
        await vm.StartCommand.ExecuteAsync(null);
        vm.Author.Username = "two";
        vm.AddAuthorToQueueCommand.Execute(null);
        await vm.ShutdownAsync();
        await WaitUntilAsync(() => !vm.IsBusy);
        Assert.Single(scraper.Started);
        Assert.True(vm.IsAuthorQueuePaused);
    }

    [Fact]
    public async Task PendingQueueCanReorderPauseAndRemoveWithoutImplicitExecution()
    {
        using var provider = new StubNetworkClientProvider(new HttpClient());
        var scraper = new ControlledScraperService();
        var vm = new MainViewModel(scraper, new NoopRepairService(), new ProgressStore(), new StubSettingsStore(),
            provider, new NoopFolderPicker(), new NoopDialogService());
        vm.Author.SavePath = Path.GetTempPath();
        foreach (var id in new[] { "1", "2", "3" })
        {
            vm.Author.Username = id;
            vm.AddAuthorToQueueCommand.Execute(null);
        }
        vm.Reorder(vm.AuthorQueue[2], vm.AuthorQueue[0]);
        Assert.Empty(scraper.Started);
        await vm.StartCommand.ExecuteAsync(null);
        Assert.Equal("3", Assert.Single(scraper.Started).Username);
        vm.PauseQueueCommand.Execute(null);
        scraper.CompleteCurrent();
        await WaitUntilAsync(() => !vm.IsBusy);
        Assert.Single(scraper.Started);
        vm.TogglePendingCommand.Execute(null);
        vm.RemoveMarkedCommand.Execute(null);
        Assert.False(vm.HasPending);
        Assert.Equal("已完成", Assert.Single(vm.AuthorQueue).StatusText);
    }

    [Fact]
    public async Task ResumeOnlyStartsAfterValidProgressAndClearsStaleState()
    {
        using var dir = new TemporaryDirectory();
        using var provider = new StubNetworkClientProvider(new HttpClient());
        var progress = new ProgressStore();
        var vm = new MainViewModel(new ControlledScraperService(), new NoopRepairService(), progress, new StubSettingsStore(),
            provider, new NoopFolderPicker(), new NoopDialogService()) { SelectedTabIndex = 2 };
        Assert.False(vm.StartCommand.CanExecute(null));
        await progress.SaveAsync(Path.Combine(dir.Path, "download_progress.json"), new ProgressDocument
        {
            Config = new DownloadConfig { Username = "abc", SavePath = dir.Path }
        });
        await vm.LoadResumeAsync(dir.Path);
        Assert.True(vm.StartCommand.CanExecute(null));
        Assert.Contains("abc", vm.Resume.Config!.Label);
        await vm.LoadResumeAsync(Path.Combine(dir.Path, "not-found"));
        Assert.False(vm.StartCommand.CanExecute(null));
        Assert.Empty(vm.Resume.Options);
    }

    [Fact]
    public void AuthorUrlAndErrorMessagesUseDisplayValues()
    {
        var parsed = KemonoRules.ParseAuthorUrl("https://kemono.cr/fanbox/user/12345/?o=1", []);
        Assert.Equal(("fanbox", "12345", "kemono.cr"), parsed);
        Assert.Throws<ArgumentException>(() => KemonoRules.ParseAuthorUrl("https://example.org/fanbox/user/1", []));
        Assert.Throws<ArgumentException>(() => KemonoRules.ParseAuthorUrl("https://kemono.cr/fanbox/user/1/post/2", []));
        Assert.Equal("错误", MainViewModel.Friendly(new ArgumentException("错误", "input")));
    }

    [Fact]
    public void MissingFileFilterRetainsHiddenSelections()
    {
        var files = new[] { new RepairFile("a", "a", 0, true, "1"), new RepairFile("b", "b", 0, true, "2") };
        var dialog = new MissingFilesViewModel(new RepairScanResult("", files, 2, 0));
        dialog.Filter("a");
        Assert.Single(dialog.Groups);
        dialog.MarkVisible(false);
        dialog.Filter("");
        Assert.Same(files[1], Assert.Single(dialog.Selected));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!condition() && Environment.TickCount64 < deadline) await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class ControlledScraperService : IScraperService
    {
        private TaskCompletionSource<ScrapeResult>? _current;
        public bool IsRunning { get; private set; }
        public List<DownloadConfig> Started { get; } = [];

        public Task<string?> ResolveAuthorNameAsync(string domain, string userId, string service, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>($"Author {userId}");

        public async Task<ScrapeResult> StartAsync(DownloadConfig config, IProgress<ScrapeEvent>? progress = null, CancellationToken cancellationToken = default)
        {
            Started.Add(config);
            IsRunning = true;
            progress?.Report(ScrapeEvent.Author($"Author {config.Username}"));
            _current = new TaskCompletionSource<ScrapeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(() => _current.TrySetCanceled(cancellationToken));
            try { return await _current.Task; }
            finally { IsRunning = false; }
        }

        public Task StopAsync()
        {
            _current?.TrySetResult(new ScrapeResult(DownloadTaskStatus.Stopped, 0, 0, 0));
            return Task.CompletedTask;
        }

        public void CompleteCurrent() => _current?.TrySetResult(new ScrapeResult(DownloadTaskStatus.Completed, 1, 0, 1));
    }

    private sealed class NoopRepairService : IRepairService
    {
        public Task<RepairScanResult> ScanAsync(string basePath, int fileSizeLimitKb, RepairScanMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RepairScanResult> ScanBatchAsync(string parentPath, int fileSizeLimitKb, RepairScanMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RepairResult> RepairAsync(string basePath, int fileSizeLimitKb, int concurrent, RepairScanMode mode, bool useThumbnail, IProgress<ScrapeEvent>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RepairResult> RepairBatchAsync(string parentPath, int fileSizeLimitKb, int concurrent, RepairScanMode mode, bool useThumbnail, IProgress<ScrapeEvent>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class NoopFolderPicker : IFolderPickerService
    {
        public string? PickFolder(string description, string? initialPath = null) => null;
    }

    private sealed class FixedFolderPicker(string path) : IFolderPickerService
    {
        public string? PickFolder(string description, string? initialPath = null) => path;
    }

    private sealed class NoopDialogService : IUserDialogService
    {
        public bool Confirm(string message, string title) => true;
        public IReadOnlyList<RepairFile>? ShowMissingFiles(RepairScanResult scan, IReadOnlyList<RepairFile>? selected) => null;
    }
}
