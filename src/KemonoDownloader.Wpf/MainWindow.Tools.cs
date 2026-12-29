using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using KemonoDownloader.Core;
using KemonoDownloader.Wpf.ViewModels;
using MenuItem = System.Windows.Controls.MenuItem;
using TextBox = System.Windows.Controls.TextBox;
using System.Windows.Data;
using System.Windows.Controls.Primitives;

namespace KemonoDownloader.Wpf;

public partial class MainWindow
{
    private ListCollectionView? _logView;

    private void DropTask(object sender, DragCompletedEventArgs e)
    {
        if (e.Canceled || sender is not Thumb { DataContext: AuthorQueueItemViewModel source } handle) return;
        var point = handle.TranslatePoint(new System.Windows.Point(handle.ActualWidth / 2 + e.HorizontalChange,
            handle.ActualHeight / 2 + e.VerticalChange), QueueRows);
        if (point.X < 0 || point.X > QueueRows.ActualWidth) return;
        foreach (var item in _viewModel.AuthorQueue)
        {
            if (QueueRows.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement row) continue;
            double y = row.TranslatePoint(new System.Windows.Point(), QueueRows).Y;
            if (point.Y < y || point.Y >= y + row.ActualHeight) continue;
            _viewModel.Reorder(source, item);
            return;
        }
    }

    private void MoveTask(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down) || sender is not Thumb { DataContext: AuthorQueueItemViewModel source }) return;
        var pending = _viewModel.AuthorQueue.Where(x => x.IsPending).ToList();
        var next = pending.IndexOf(source) + (e.Key == Key.Up ? -1 : 1);
        if (next >= 0 && next < pending.Count) _viewModel.Reorder(source, pending[next]);
        e.Handled = true;
    }

    private static string Folder(object sender) =>
        ((System.Windows.Controls.ContextMenu)((MenuItem)sender).Parent).PlacementTarget is TextBox box ? box.Text : "";

    private void CopyPath(object sender, RoutedEventArgs e) => Copy(Folder(sender));
    private void OpenPath(object sender, RoutedEventArgs e)
    {
        try { Helpers.LocalPath.Open(Folder(sender)); }
        catch (Exception ex) when (Helpers.LocalPath.IsExpected(ex)) { Notify(ex.Message, LogLevel.Error); }
    }

    private void Copy(string text)
    {
        if (string.IsNullOrEmpty(text)) { Notify("没有可复制的内容", LogLevel.Warning); return; }
        try { System.Windows.Clipboard.SetText(text); Notify("已复制到剪贴板", LogLevel.Success); }
        catch (System.Runtime.InteropServices.ExternalException) { Notify("剪贴板忙，请重试", LogLevel.Warning); }
    }

    private bool MatchesLog(object value) => value is LogEntryViewModel entry &&
        (LevelFilter.SelectedIndex <= 0 || (int)entry.Level == LevelFilter.SelectedIndex - 1) &&
        entry.DisplayText.Contains(SearchLog.Text.Trim(), StringComparison.OrdinalIgnoreCase);

    private void FilterLevel(object sender, SelectionChangedEventArgs e) { _logView?.Refresh(); }
    private void FilterLogs(object sender, TextChangedEventArgs e) { _logView?.Refresh(); }
    private string[] FilteredLog() => LogList.Items.Cast<LogEntryViewModel>().Select(e => $"[{e.Level}] {e.DisplayText}").ToArray();
    private void CopyLogs(object sender, RoutedEventArgs e) => Copy(string.Join(Environment.NewLine, FilteredLog()));

    private async void ExportLogs(object sender, RoutedEventArgs e)
    {
        var lines = FilteredLog();
        if (lines.Length == 0) { Notify("没有匹配的日志", LogLevel.Warning); return; }
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"Kemono-{DateTime.Now:yyyyMMdd-HHmmss}.txt", Filter = "文本日志|*.txt"
        };
        if (dialog.ShowDialog(this) != true) return;
        try { await File.WriteAllLinesAsync(dialog.FileName, lines); Notify($"已导出 {lines.Length} 条日志", LogLevel.Success); }
        catch (Exception error) when (Helpers.LocalPath.IsExpected(error)) { Notify(error.Message, LogLevel.Error); }
    }
}
