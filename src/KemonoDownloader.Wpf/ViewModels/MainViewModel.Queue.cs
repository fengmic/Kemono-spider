using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KemonoDownloader.Core;
using KemonoDownloader.Wpf.Services;

namespace KemonoDownloader.Wpf.ViewModels;

public partial class MainViewModel
{
    public bool HasPending => AuthorQueue.Any(x => x.IsPending);
    public bool CanPauseQueue => _authorQueueRunnerActive && !IsAuthorQueuePaused;
    public string StartLabel => SelectedTabIndex switch
    {
        2 => "继续下载",
        0 when HasPending => "启动队列",
        _ => "开始下载"
    };

    private void QueueStatusChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AuthorQueueItemViewModel.IsPending))
        {
            if (sender is AuthorQueueItemViewModel { IsPending: false } item) item.Marked = false;
            QueueChanged();
        }
    }

    partial void OnIsAuthorQueuePausedChanged(bool value) => QueueChanged();
    private void QueueChanged()
    {
        OnPropertyChanged(nameof(StartLabel));
        OnPropertyChanged(nameof(HasPending));
        OnPropertyChanged(nameof(CanPauseQueue));
    }

    [RelayCommand]
    private void PauseQueue()
    {
        if (!CanPauseQueue) return;
        IsAuthorQueuePaused = true;
        AddLog("当前任务结束后将暂停队列。", LogLevel.Warning);
    }

    [RelayCommand]
    private void TogglePending()
    {
        var mark = AuthorQueue.Any(x => x.IsPending && !x.Marked);
        foreach (var item in AuthorQueue.Where(x => x.IsPending)) item.Marked = mark;
    }

    [RelayCommand]
    private void RemoveMarked()
    {
        var items = AuthorQueue.Where(x => x.IsPending && x.Marked).ToArray();
        if (items.Length == 0) { Notice?.Invoke("请先勾选等待中的任务", LogLevel.Warning); return; }
        if (!_dialogService.Confirm($"从队列中移除 {items.Length} 项等待任务？不会删除文件。", "移除任务")) return;
        foreach (var item in items) if (item.IsPending) AuthorQueue.Remove(item);
        _ = SaveApplicationStateAsync();
    }

    public void Reorder(AuthorQueueItemViewModel source, AuthorQueueItemViewModel target)
    {
        if (source == target || !source.IsPending || !target.IsPending) return;
        int from = AuthorQueue.IndexOf(source), to = AuthorQueue.IndexOf(target);
        if (from < 0 || to < 0) return;
        AuthorQueue.Move(from, to);
        _ = SaveApplicationStateAsync();
    }

    [RelayCommand]
    private void AddAuthorToQueue()
    {
        if (!_shutdown.IsCancellationRequested && TryAddAuthorQueueItem()) _ = SaveApplicationStateAsync();
    }

    [RelayCommand]
    private void ResumeAuthorQueue()
    {
        if (!IsAuthorQueuePaused) return;
        IsAuthorQueuePaused = false;
        AddLog("作者下载队列已继续。", LogLevel.Information);
        _ = RunAuthorQueueAsync();
    }

    [RelayCommand]
    private void RemoveAuthorQueueItem(AuthorQueueItemViewModel? item)
    {
        if (item is null || !item.IsPending) return;
        AuthorQueue.Remove(item);
        if (!AuthorQueue.Any(x => x.IsPending)) IsAuthorQueuePaused = false;
        _ = SaveApplicationStateAsync();
        AddLog($"已从队列移除：{item.Title}", LogLevel.Information);
    }

    [RelayCommand]
    private void ClearFinishedAuthorQueueItems()
    {
        foreach (var item in AuthorQueue.Where(item => !item.IsPending && item.StatusText != "运行中").ToArray()) AuthorQueue.Remove(item);
    }

    private bool TryAddAuthorQueueItem()
    {
        if (ValidatePage?.Invoke(0) == false) return false;
        DownloadConfig config;
        try
        {
            KemonoRules.RequireId(Author.Username.Trim());
            config = BuildAuthorConfig();
            KemonoRules.Validate(config);
        }
        catch (Exception error) when (error is ArgumentException or UriFormatException or InvalidOperationException)
        {
            AddLog(Friendly(error), LogLevel.Error);
            return false;
        }

        var item = new AuthorQueueItemViewModel(config);
        AuthorQueue.Add(item);
        AddLog($"已加入作者队列：{item.Title}（{config.Domain}）", LogLevel.Success);
        if (_authorQueueRunnerActive && !IsAuthorQueuePaused)
        {
            item.AuthorName = "正在获取作者名称...";
            _ = ResolveQueueAuthorNameAsync(item);
        }
        return true;
    }

    private async Task ResolveQueueAuthorNameAsync(AuthorQueueItemViewModel item)
    {
        string? authorName;
        try { authorName = await _scraperService.ResolveAuthorNameAsync(item.Config.Domain, item.Config.Username, item.Config.Service, _shutdown.Token); }
        catch (Exception e) when (e is OperationCanceledException or IOException or HttpRequestException) { authorName = null; }
        if (!string.IsNullOrWhiteSpace(authorName)) item.AuthorName = authorName;
        else if (item.AuthorName == "正在获取作者名称...") item.AuthorName = "未获取到作者名称";
    }

    private async Task RunAuthorQueueAsync()
    {
        if (_shutdown.IsCancellationRequested || _authorQueueRunnerActive || IsBusy || IsAuthorQueuePaused) return;
        _authorQueueRunnerActive = true;
        IsBusy = true;
        try
        {
            while (!IsAuthorQueuePaused)
            {
                var item = AuthorQueue.FirstOrDefault(candidate => candidate.IsPending);
                if (item is null) break;
                item.StatusText = "运行中";
                item.AuthorName = "正在获取作者名称...";
                item.CurrentItem = "正在准备作者任务";
                Task.Title = item.Title;
                Task.StatusText = "运行中";
                Task.ProgressPercent = 0;
                Task.DownloadedFiles = 0;
                Task.IsIncremental = false;
                AddLog($"开始队列任务：{item.Title}（{item.Config.Domain}）", LogLevel.Information);

                var id = ++_operationId;
                var progress = new TaskProgress(value =>
                {
                    if (id != _operationId) return;
                    HandleScrapeEvent(value);
                    if (value.Kind == ScrapeEventKind.Progress)
                    {
                        item.ProgressPercent = value.Total > 0 ? value.Completed * 100d / value.Total : 0;
                        item.CurrentItem = string.IsNullOrWhiteSpace(value.CurrentItem) ? "处理中" : value.CurrentItem;
                    }
                    else if (value.Kind == ScrapeEventKind.AuthorResolved && !string.IsNullOrWhiteSpace(value.AuthorName))
                    {
                        item.AuthorName = value.AuthorName;
                    }
                });
                ScrapeResult result;
                try
                {
                    var operation = _scraperService.StartAsync(item.Config, progress);
                    _activeOperation = operation;
                    StopCommand.NotifyCanExecuteChanged();
                    result = await operation;
                }
                catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                {
                    item.StatusText = "失败";
                    item.CurrentItem = Friendly(error);
                    AddLog($"队列任务失败 {item.Title}：{Friendly(error)}", LogLevel.Error);
                    continue;
                }
                finally
                {
                    _activeOperation = null;
                }
                progress.Flush();
                _operationId++;
                Task.StatusText = StatusText(result.Status);
                Task.DownloadedFiles = result.DownloadedFiles;
                if (result.Status == DownloadTaskStatus.Stopped)
                {
                    item.StatusText = "等待中";
                    item.CurrentItem = "已停止，等待继续";
                    IsAuthorQueuePaused = true;
                    break;
                }
                if (result.Status == DownloadTaskStatus.Completed) Task.ProgressPercent = item.ProgressPercent = 100;
                item.StatusText = StatusText(result.Status);
                item.CurrentItem = result.Error ?? $"新下载 {result.DownloadedFiles}，已有 {result.ExistingFiles}，未选 {result.SkippedFiles}";
                Task.CurrentItem = item.CurrentItem;
                if (RememberQueue) await SaveApplicationStateAsync();
            }
        }
        finally
        {
            _activeOperation = null;
            _authorQueueRunnerActive = false;
            IsBusy = false;
            QueueChanged();
        }
    }
}
