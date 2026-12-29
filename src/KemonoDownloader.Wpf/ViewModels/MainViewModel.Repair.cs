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
    private IReadOnlyList<RepairFile>? _selectedFiles;

    private void ClearSelection()
    {
        _selectedFiles = null;
        Repair.SelectionText = "";
    }

    [RelayCommand]
    private void ParentFolder()
    {
        try
        {
            if (Repair.IsBatchMode && Path.IsPathFullyQualified(Repair.BasePath) &&
                Directory.GetParent(Repair.BasePath) is { } parent)
            {
                Repair.BasePath = parent.FullName;
                _ = SaveApplicationStateAsync();
            }
            else AddLog("请先选择作者目录。", LogLevel.Warning);
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        {
            AddLog(Friendly(error), LogLevel.Error);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunRepairOperation))]
    private async Task ScanRepairAsync()
    {
        if (ValidatePage?.Invoke(4) == false) return;
        if (string.IsNullOrWhiteSpace(Repair.BasePath))
        {
            AddLog("请先选择修复路径。", LogLevel.Error);
            return;
        }
        IsBusy = true;
        _operationCancellation = new CancellationTokenSource();
        StopCommand.NotifyCanExecuteChanged();
        try
        {
            var revision = _scanRevision;
            var mode = Repair.SelectedMode.Mode;
            _lastScan = null;
            ClearSelection();
            Repair.CanRepair = false;
            Repair.CanViewMissingFiles = false;
            Repair.ResultText = mode == RepairScanMode.Missing ? "正在扫描缺失文件..." : "正在扫描损坏文件...";
            var operation = Repair.IsBatchMode
                ? _repairService.ScanBatchAsync(Repair.BasePath, Repair.FileSizeLimitKb, mode, _operationCancellation.Token)
                : _repairService.ScanAsync(Repair.BasePath, Repair.FileSizeLimitKb, mode, _operationCancellation.Token);
            _activeOperation = operation;
            var scan = await operation;
            if (revision != _scanRevision) return;
            _lastScan = scan;
            foreach (var warning in scan.Warnings) AddLog(warning, LogLevel.Warning);
            Repair.CorruptedCount = _lastScan.Files.Count;
            Repair.CanRepair = _lastScan.Files.Count > 0;
            Repair.CanViewMissingFiles = mode == RepairScanMode.Missing;
            RepairFilesCommand.NotifyCanExecuteChanged();
            ViewMissingFilesCommand.NotifyCanExecuteChanged();
            var label = mode == RepairScanMode.Missing ? "缺失" : "疑似损坏";
            var authorSummary = Repair.IsBatchMode ? $"，作者 {_lastScan.ScannedAuthorCount} 个" : string.Empty;
            Repair.ResultText = $"应有附件 {_lastScan.TotalCount} 个，{label} {_lastScan.Files.Count} 个{authorSummary}，本地大小 {_lastScan.TotalSize / 1024d / 1024d:F2} MB";
            if (scan.Warnings.Count > 0) Repair.ResultText += $"，跳过 {scan.Warnings.Count} 个目录，详见日志";
            AddLog($"扫描完成，发现 {_lastScan.Files.Count} 个{label}文件{authorSummary}。", _lastScan.Files.Count > 0 ? LogLevel.Warning : LogLevel.Success);
        }
        catch (OperationCanceledException)
        {
            Repair.ResultText = "扫描已停止";
            AddLog("扫描已停止。", LogLevel.Warning);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Repair.ResultText = Friendly(error);
            AddLog($"扫描失败：{Friendly(error)}", LogLevel.Error);
        }
        finally
        {
            _operationCancellation.Dispose();
            _operationCancellation = null;
            _activeOperation = null;
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanViewMissingFiles))]
    private void ViewMissingFiles()
    {
        if (_lastScan is null || !Repair.IsMissingMode) return;
        var selection = _dialogService.ShowMissingFiles(_lastScan, _selectedFiles);
        if (selection == null) return;
        _selectedFiles = selection;
        Repair.SelectionText = $"已选 {selection.Count} / {_lastScan.Files.Count} 个文件";
        Repair.CanRepair = selection.Count > 0;
    }

    [RelayCommand(CanExecute = nameof(CanRepair))]
    private async Task RepairFilesAsync()
    {
        if (_lastScan is null || _lastScan.Files.Count == 0) return;
        var mode = Repair.SelectedMode.Mode;
        if (ValidatePage?.Invoke(4) == false) return;
        var selected = _selectedFiles;
        var actionText = mode == RepairScanMode.Missing ? "补足" : "下载验证后替换";
        if (!_dialogService.Confirm($"将{actionText} {selected?.Count ?? _lastScan.Files.Count} 个文件，是否继续？", Repair.RepairButtonText)) return;
        IsBusy = true;
        _operationCancellation = new CancellationTokenSource();
        StopCommand.NotifyCanExecuteChanged();
        Task.Title = mode == RepairScanMode.Missing ? "缺失文件补足" : "损坏文件修复";
        Task.StatusText = "运行中";
        try
        {
            if (_repairService is not IConfirmedRepairService service)
                throw new InvalidOperationException("当前修复服务不支持按清单执行。");
            var revision = _scanRevision;
            var updates = new TaskProgress(HandleScrapeEvent);
            var confirmed = selected is null ? _lastScan : service.SelectFiles(_lastScan, selected);
            var operation = service.RepairConfirmedAsync(confirmed, Repair.Concurrent,
                mode == RepairScanMode.Missing && Repair.UseThumbnail, updates, _operationCancellation.Token);
            _activeOperation = operation;
            var result = await operation;
            updates.Flush();
            Task.StatusText = result.FailedFiles == 0 ? "已完成" : result.RepairedFiles > 0 ? "部分完成" : "失败";
            if (revision != _scanRevision) return;
            Repair.CanRepair = Repair.CanViewMissingFiles = false;
            _lastScan = null;
            ClearSelection();
            Repair.ResultText = $"修复完成：成功 {result.RepairedFiles}，失败 {result.FailedFiles}，匹配 {result.MatchedFiles}";
            RepairFilesCommand.NotifyCanExecuteChanged();
            ViewMissingFilesCommand.NotifyCanExecuteChanged();
            if (result.FailedFiles > 0) Repair.ResultText += "。请重新扫描后重试";
            AddLog(Repair.ResultText, result.FailedFiles == 0 ? LogLevel.Success : LogLevel.Warning);
        }
        catch (OperationCanceledException)
        {
            Repair.ResultText = "修复已停止";
            Task.StatusText = "已停止";
            AddLog("修复任务已停止。", LogLevel.Warning);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or ArgumentException or InvalidOperationException)
        {
            Repair.ResultText = Friendly(error);
            Task.StatusText = "失败";
            AddLog($"修复失败：{Friendly(error)}", LogLevel.Error);
        }
        finally
        {
            _operationCancellation.Dispose();
            _operationCancellation = null;
            _activeOperation = null;
            IsBusy = false;
        }
    }
}
