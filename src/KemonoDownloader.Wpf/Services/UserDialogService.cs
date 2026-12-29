using System.Windows;
using KemonoDownloader.Core;

namespace KemonoDownloader.Wpf.Services;

public interface IUserDialogService
{
    bool Confirm(string message, string title);
    IReadOnlyList<RepairFile>? ShowMissingFiles(RepairScanResult scan, IReadOnlyList<RepairFile>? selected);
}

public sealed class UserDialogService : IUserDialogService
{
    public bool Confirm(string message, string title) =>
        System.Windows.MessageBox.Show(message, title, MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;

    public IReadOnlyList<RepairFile>? ShowMissingFiles(RepairScanResult scan, IReadOnlyList<RepairFile>? selected)
    {
        var window = new MissingFilesWindow(scan, selected)
        {
            Owner = System.Windows.Application.Current.MainWindow
        };
        window.ShowDialog();
        return window.Selection;
    }
}
