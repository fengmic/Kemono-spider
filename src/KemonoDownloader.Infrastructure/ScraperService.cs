using System.Text.Json;
using KemonoDownloader.Core;

namespace KemonoDownloader.Infrastructure;

public sealed class ScraperService : IScraperService
{
    private readonly IKemonoApiClient _apiClient;
    private readonly IFileDownloader _fileDownloader;
    private readonly IProgressStore _progressStore;
    private readonly ISettingsStore _settingsStore;
    private readonly object _stateLock = new();
    private CancellationTokenSource? _runCancellation;
    private IProgress<ScrapeEvent>? _progress;
    private int _adaptiveConcurrent;
    private int _requestedConcurrent;
    private int _successfulRequests;
    private long _recoverAfter;
    private TaskCompletionSource<bool> _drained = CreateConcurrencySignal();
    private TaskCompletionSource<bool> _concurrencyChanged = CreateConcurrencySignal();

    public ScraperService(IKemonoApiClient apiClient, IFileDownloader fileDownloader, IProgressStore progressStore, ISettingsStore settingsStore)
    {
        _apiClient = apiClient;
        _fileDownloader = fileDownloader;
        _progressStore = progressStore;
        _settingsStore = settingsStore;
        _apiClient.RateLimited += HandleRateLimited;
        _apiClient.RequestSucceeded += HandleRequestSucceeded;
        _fileDownloader.RateLimited += HandleRateLimited;
        _fileDownloader.RequestSucceeded += HandleRequestSucceeded;
        _fileDownloader.Retrying += HandleFileRetrying;
    }

    public bool IsRunning { get; private set; }

    public async Task<string?> ResolveAuthorNameAsync(string domain, string userId, string service, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!await _apiClient.VisitHomepageAsync(domain, userId, service, 0, cancellationToken)) return null;
            await Task.Delay(_settingsStore.Current.PageRequestDelayMs, cancellationToken);
            var result = await _apiClient.GetProfileAsync(domain, userId, service, cancellationToken);
            return result.IsSuccess ? GetAuthorName(result.Value!, userId) : null;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    public async Task<ScrapeResult> StartAsync(DownloadConfig config, IProgress<ScrapeEvent>? progress = null, CancellationToken cancellationToken = default)
    {
        KemonoRules.Validate(config);
        lock (_stateLock)
        {
            if (IsRunning) throw new InvalidOperationException("已有下载任务正在运行。");
            _drained = CreateConcurrencySignal();
            IsRunning = true;
            _runCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        _progress = progress;
        _requestedConcurrent = config.Concurrent > 0 ? config.Concurrent : _settingsStore.Current.DefaultConcurrent;
        _adaptiveConcurrent = _requestedConcurrent;
        _successfulRequests = 0;
        _recoverAfter = 0;
        _concurrencyChanged = CreateConcurrencySignal();
        Report(ScrapeEvent.StatusChanged(DownloadTaskStatus.Running));
        Report(ScrapeEvent.Log("========== 开始爬取任务 =========="));

        try
        {
            var result = await Task.Run(() => RunAsync(config, _runCancellation.Token));
            Report(ScrapeEvent.StatusChanged(result.Status));
            return result;
        }
        catch (OperationCanceledException) when (_runCancellation.IsCancellationRequested)
        {
            Report(ScrapeEvent.Log("任务已停止。", LogLevel.Warning));
            Report(ScrapeEvent.StatusChanged(DownloadTaskStatus.Stopped));
            return new ScrapeResult(DownloadTaskStatus.Stopped, 0, 0, 0);
        }
        catch (Exception error)
        {
            Report(ScrapeEvent.Log($"爬取任务失败：{error.Message}", LogLevel.Error));
            Report(ScrapeEvent.StatusChanged(DownloadTaskStatus.Failed, error.Message));
            return new ScrapeResult(DownloadTaskStatus.Failed, 0, 0, 0, error.Message);
        }
        finally
        {
            lock (_stateLock)
            {
                _progress = null;
                IsRunning = false;
                _drained.TrySetResult(true);
                _runCancellation?.Dispose();
                _runCancellation = null;
            }
        }
    }

    public Task StopAsync()
    {
        lock (_stateLock)
        {
            if (IsRunning)
            {
                Report(ScrapeEvent.Log("正在停止任务；已下载的部分文件将保留用于断点续传...", LogLevel.Warning));
                _runCancellation?.Cancel();
                return _drained.Task;
            }
        }
        return Task.CompletedTask;
    }

    private async Task<ScrapeResult> RunAsync(DownloadConfig config, CancellationToken token)
    {
        ParsedPostUrl? single = null;
        if (config.Mode == DownloadMode.SinglePost)
        {
            single = KemonoRules.ParsePostUrl(config.PostUrl, _settingsStore.Current.Domains.Append(config.Domain), config.Domain);
            config = config with { Username = single.UserId, Service = single.Service, PostUrl = single.CanonicalUri.ToString() };
        }
        var profile = await GetProfileAsync(config.Domain, config.Username, config.Service, token)
            ?? throw new IOException("获取用户资料失败。");
        var author = GetAuthorName(profile, config.Username);
        Report(ScrapeEvent.Author(author));
        var root = await ResolveDirectoryAsync(config, author, token);
        var path = ArchivePath.Child(root, "download_progress.json");
        Directory.CreateDirectory(ArchivePath.Child(root, "json"));
        Directory.CreateDirectory(ArchivePath.Child(root, "src"));
        await using var lease = new FileStream(ArchivePath.Child(root, ".download.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var exists = await _progressStore.ExistsAsync(path, token);
        var doc = exists ? await _progressStore.LoadAsync(path, token) : new ProgressDocument { Config = config };
        if (!Owns(doc.Config, config)) throw new IOException("作者目录归属不符，已停止写入。");
        var marker = ArchivePath.Child(root, ".kemono-owner");
        var identity = $"{config.Service}/{config.Username}";
        if (File.Exists(marker) && await File.ReadAllTextAsync(marker, token) != identity)
            throw new IOException("已有作者标记与当前任务不一致。");
        var index = await ArchiveIndex.OpenAsync(root, doc, token);
        if (config.ForceFresh && exists)
        {
            await ArchivePath.SaveAsync($"{path}.{Guid.NewGuid():N}.bak", doc, token);
            if (single is null) doc.Records.Clear();
            else doc.Records.Remove(single.PostId);
        }
        if (doc.Records.Count > 0) Report(ScrapeEvent.Incremental(doc.Records.Count));
        var saved = config with { ForceFresh = false, AuthorDirectoryOverride = "" };
        if (doc.Config.Mode == DownloadMode.SinglePost)
        {
            var previous = KemonoRules.ParsePostUrl(doc.Config.PostUrl, [doc.Config.Domain]);
            doc.SingleTasks[previous.PostId] = doc.Config;
        }
        if (single is null || doc.Config.Mode == DownloadMode.SinglePost) doc.Config = saved;
        if (single is not null) doc.SingleTasks[single.PostId] = saved;


        var oldSession = doc.Session;
        doc.Session = Guid.NewGuid();
        await _progressStore.SaveAsync(path, doc, token);
        ProgressStore.Cleanup(path, oldSession);
        if (!File.Exists(marker))
        {
            var temporary = $"{marker}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllTextAsync(temporary, identity, token);
                File.Move(temporary, marker);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        var totals = new DownloadTotals();
        var schedule = new DownloadScheduler(config, root, doc, totals, Report,
            () => Volatile.Read(ref _adaptiveConcurrent), () => Volatile.Read(ref _concurrencyChanged).Task);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var offset = 0;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                IReadOnlyList<KemonoPost>? page;
                if (single is not null)
                {
                    var target = await FindSinglePostAsync(config.Domain, single, token)
                        ?? throw new IOException($"未找到作品 {single.PostId}。");
                    page = [target];
                }
                else
                {
                    page = await FetchPageAsync(config, offset, token);
                    if (page is null) { doc.MissingOffset = offset; break; }
                    if (page.Count == 0) { doc.MissingOffset = null; break; }
                }
                if (page.Count > KemonoRules.PageSize || page.Any(p => p is null))
                    throw new IOException("服务器返回的分页格式无效，请检查归档。");
                var batch = page.Where(p => seen.Add(p.Id)).Take(config.Limit > 0 ? config.Limit - totals.Processed : KemonoRules.PageSize).ToArray();
                if (batch.Length == 0) { doc.MissingOffset = offset; break; }
                var posts = batch.Select(p => index.Map(p)).ToArray();
                foreach (var post in posts)
                {
                    doc.Records.Remove(post.Metadata.PostId);
                    // A crash after promotion but before the final page checkpoint must not turn a preview into an original.
                    if (config.UseThumbnail)
                        foreach (var file in post.Files.Where(f => !f.Retired && KemonoRules.IsImageFile(f.Name)))
                            if (!File.Exists(ArchivePath.FilePath(root, post, file))) file.Quality = FileQuality.Preview;
                }
                await ProgressStore.CheckpointAsync(path, doc, offset, posts, token);
                var json = single is null ? $"{offset / KemonoRules.PageSize + 1}.json" : $"post_{single.PostId}.json";
                var jsonPath = ArchivePath.Child(root, "json", json);
                if (single is null) await ArchivePath.SaveAsync(jsonPath, batch, token);
                else await ArchivePath.SaveAsync(jsonPath, batch[0], token);
                var transfer = new AttachmentTransfer(_apiClient, _fileDownloader, _settingsStore, config.Domain, Report);
                await schedule.RunPageAsync(posts, transfer, token);
                await ProgressStore.CheckpointAsync(path, doc, offset, posts, token);
                if (single is not null) break;
                if (doc.MissingOffset == offset) doc.MissingOffset = null;
                if (config.Limit > 0 && totals.Processed >= config.Limit) { doc.MissingOffset = null; break; }
                offset = checked(offset + KemonoRules.PageSize);
            }
        }
        finally
        {
            var session = doc.Session;
            doc.Session = Guid.Empty;
            await _progressStore.SaveAsync(path, doc, CancellationToken.None);
            ProgressStore.Cleanup(path, session);
        }
        var result = totals.Result(single is null ? doc.MissingOffset : null);
        var summary = result.Error ?? $"完成 {totals.Completed} 篇，跳过 {totals.Skipped} 篇，新下载 {totals.Downloaded}，已有 {totals.Existing}，未选 {totals.Excluded}";
        Report(ScrapeEvent.Progress(totals.Processed, totals.Processed + (result.MissingOffset.HasValue ? 1 : 0), totals.Downloaded, summary));
        Report(ScrapeEvent.Log(summary, result.Status == DownloadTaskStatus.Completed ? LogLevel.Success : LogLevel.Warning));
        return result;
    }

    private static bool Owns(DownloadConfig a, DownloadConfig b) => a.Service == b.Service && a.Username == b.Username;

    private async Task<string> ResolveDirectoryAsync(DownloadConfig config, string author, CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(config.AuthorDirectoryOverride)) return Path.GetFullPath(config.AuthorDirectoryOverride);
        var root = Path.GetFullPath(config.SavePath);
        Directory.CreateDirectory(root);
        var preferred = ArchivePath.Child(root, author);
        var fallback = ArchivePath.Child(root, $"user_{config.Username}");
        if (!Directory.Exists(preferred) && Directory.Exists(fallback) &&
            !File.Exists(Path.Combine(fallback, ".kemono-owner")) && !File.Exists(Path.Combine(fallback, "download_progress.json")) && !Directory.Exists(Path.Combine(fallback, "src")))
            Directory.Move(fallback, preferred);

        // The small owner marker lets renamed authors keep their archive without loading every progress file.
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) continue;
            var marker = Path.Combine(directory, ".kemono-owner");
            if (!File.Exists(marker) || File.GetAttributes(marker).HasFlag(FileAttributes.ReparsePoint)) continue;
            token.ThrowIfCancellationRequested();
            try
            {
                if (new FileInfo(marker).Length <= 1024 && await File.ReadAllTextAsync(marker, token) == $"{config.Service}/{config.Username}")
                    return directory;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Report(ScrapeEvent.Log($"无法读取作者标记 {marker}：{e.Message}", LogLevel.Warning));
            }
        }
        foreach (var candidate in new[] { preferred, fallback })
        {
            var candidateMarker = ArchivePath.Child(candidate, ".kemono-owner");
            if (File.Exists(candidateMarker)) continue;
            var progress = ArchivePath.Child(candidate, "download_progress.json");
            if (File.Exists(progress) && Owns((await _progressStore.LoadAsync(progress, token)).Config, config))
                return candidate;
        }
        if (Directory.Exists(preferred) && (File.Exists(Path.Combine(preferred, ".kemono-owner")) ||
            Directory.Exists(Path.Combine(preferred, "src")) ||
            Directory.Exists(Path.Combine(preferred, "json")) || File.Exists(Path.Combine(preferred, "download_progress.json"))))
        {
            var suffix = $" [{config.Service}-{config.Username}]";
            if (suffix.Length > 200) throw new IOException("作者标识过长。");
            preferred = ArchivePath.Child(root, author[..Math.Min(author.Length, 235 - suffix.Length)] + suffix);
            if (Directory.Exists(preferred)) throw new IOException($"作者目录归属不明：{preferred}");
        }
        return preferred;
    }

    private async Task<IReadOnlyList<KemonoPost>?> FetchPageAsync(DownloadConfig config, int offset, CancellationToken token)
    {
        for (var attempt = 1; attempt <= KemonoRules.MaxConsecutivePageErrors; attempt++)
        {
            try
            {
                if (await _apiClient.VisitHomepageAsync(config.Domain, config.Username, config.Service, offset, token))
                {
                    await Task.Delay(_settingsStore.Current.PageRequestDelayMs, token);
                    var response = await _apiClient.GetPostsPageAsync(config.Domain, config.Username, config.Service, offset, token);
                    if (response.IsSuccess) return response.Value;
                    Report(ScrapeEvent.Log($"分页偏移 {offset} 请求失败，HTTP {response.StatusCode}", LogLevel.Warning));
                    if (response.StatusCode is >= 400 and < 500 and not (408 or 429)) break;
                }
            }
            catch (Exception e) when (e is HttpRequestException or IOException or JsonException)
            {
                Report(ScrapeEvent.Log($"偏移 {offset} 第 {attempt} 次失败：{e.Message}", LogLevel.Warning));
            }
            if (attempt < KemonoRules.MaxConsecutivePageErrors)
                await Task.Delay(_settingsStore.Current.PageRequestDelayMs, token);
        }
        return null;
    }

    private async Task<KemonoProfile?> GetProfileAsync(string domain, string userId, string service, CancellationToken cancellationToken)
    {
        Report(ScrapeEvent.Log("正在访问用户主页以建立会话..."));
        if (!await _apiClient.VisitHomepageAsync(domain, userId, service, 0, cancellationToken)) return null;
        await Task.Delay(_settingsStore.Current.PageRequestDelayMs, cancellationToken);
        var result = await _apiClient.GetProfileAsync(domain, userId, service, cancellationToken);
        return result.IsSuccess ? result.Value : null;
    }

    private async Task<KemonoPost?> FindSinglePostAsync(string domain, ParsedPostUrl parsed, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _apiClient.GetPostDetailAsync(domain, parsed.Service, parsed.UserId, parsed.PostId, cancellationToken);
            var detail = response.Value?.Post;
            if (response.IsSuccess && detail is not null && detail.Id == parsed.PostId &&
                detail.User == parsed.UserId && detail.Service == parsed.Service && detail.HasAttachmentList &&
                KemonoRules.GetDownloadTasks(detail).Count > 0) return detail;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException)
        {
            Report(ScrapeEvent.Log($"详情不可用，改用分页：{e.Message}", LogLevel.Warning));
        }
        var config = new DownloadConfig { Domain = domain, Username = parsed.UserId, Service = parsed.Service };
        var seen = new HashSet<string>();
        for (var offset = 0; ; offset = checked(offset + KemonoRules.PageSize))
        {
            var page = await FetchPageAsync(config, offset, cancellationToken) ?? throw new IOException($"无法读取偏移 {offset}。");
            var match = page.FirstOrDefault(p => p.Id == parsed.PostId);
            if (match is not null) return match;
            if (page.Count < KemonoRules.PageSize || !seen.Add(page[0].Id)) return null;
        }
    }

    private static string GetAuthorName(KemonoProfile profile, string userId)
    {
        var name = KemonoRules.SanitizeFilename(profile.PublicId);
        if (string.IsNullOrWhiteSpace(name)) name = KemonoRules.SanitizeFilename(profile.Name);
        return string.IsNullOrWhiteSpace(name) ? $"user_{userId}" : name;
    }

    private void HandleRateLimited()
    {
        var current = Volatile.Read(ref _adaptiveConcurrent);
        Interlocked.Exchange(ref _recoverAfter, Environment.TickCount64 + 5000);
        var reduced = Math.Max(1, current / 2);
        Interlocked.Exchange(ref _adaptiveConcurrent, reduced);
        Interlocked.Exchange(ref _successfulRequests, 0);
        SignalConcurrencyChanged();
        Report(ScrapeEvent.Log($"收到 429 限流，并发已降至 {reduced}。", LogLevel.Warning));
    }

    private void HandleRequestSucceeded()
    {
        if (Environment.TickCount64 < Interlocked.Read(ref _recoverAfter)) return;
        if (Interlocked.Increment(ref _successfulRequests) < 2) return;
        Interlocked.Exchange(ref _successfulRequests, 0);
        var current = Volatile.Read(ref _adaptiveConcurrent);
        if (current >= _requestedConcurrent) return;
        var recovered = Math.Min(_requestedConcurrent, current + 1);
        Interlocked.Exchange(ref _adaptiveConcurrent, recovered);
        SignalConcurrencyChanged();
        Report(ScrapeEvent.Log($"请求恢复正常，并发已恢复至 {recovered}。"));
    }

    private void HandleFileRetrying(FileRetryEvent retry) =>
        Report(ScrapeEvent.Log($"文件 {retry.FileName} 下载失败（{retry.Reason}），{retry.Delay.TotalMilliseconds:F0}ms 后进行第 {retry.FailedAttempt + 1}/{retry.MaxAttempts} 次尝试。", LogLevel.Warning));

    private void SignalConcurrencyChanged()
    {
        var next = CreateConcurrencySignal();
        var previous = Interlocked.Exchange(ref _concurrencyChanged, next);
        previous.TrySetResult(true);
    }

    private static TaskCompletionSource<bool> CreateConcurrencySignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Report(ScrapeEvent value) => _progress?.Report(value);
}
