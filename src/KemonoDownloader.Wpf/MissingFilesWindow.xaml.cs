using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Controls;
using KemonoDownloader.Core;
using KemonoDownloader.Wpf.ViewModels;
using KemonoDownloader.Wpf.Helpers;
using System.IO;

namespace KemonoDownloader.Wpf;

public partial class MissingFilesWindow : Window
{
    public IReadOnlyList<RepairFile>? Selection { get; private set; }
    private MissingFilesViewModel Model => (MissingFilesViewModel)DataContext;
    private bool _closing;

    public MissingFilesWindow(RepairScanResult scan, IReadOnlyList<RepairFile>? selected = null)
    {
        InitializeComponent();
        DataContext = new MissingFilesViewModel(scan, selected);
        Loaded += (_, _) => { FontSize = Owner?.FontSize ?? 14; Motion.FadeIn(this); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { Search.Focus(); e.Handled = true; }
        };
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_closing && Motion.AnimationsEnabled)
        {
            e.Cancel = true;
            _closing = true;
            IsEnabled = false;
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(125));
            fade.Completed += (_, _) => Close();
            BeginAnimation(OpacityProperty, fade);
            return;
        }
        base.OnClosing(e);
    }

    private void Mark(object sender, RoutedEventArgs e) => Model.MarkVisible(true);
    private void Unmark(object sender, RoutedEventArgs e) => Model.MarkVisible(false);
    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (DataContext is not MissingFilesViewModel model) return;
        model.Filter(Search.Text);
        Feedback.Text = model.Groups.Count == 0 ? "没有匹配结果" : "";
    }

    private void Apply(object sender, RoutedEventArgs e)
    {
        Selection = Model.Selected;
        Close();
    }

    private void CopyFile(object sender, RoutedEventArgs e) => FileAction(sender, true);
    private void Locate(object sender, RoutedEventArgs e) => FileAction(sender, false);
    private void FileAction(object sender, bool copy)
    {
        if (sender is not FrameworkElement { DataContext: MissingFileViewModel item }) return;
        try
        {
            if (copy) System.Windows.Clipboard.SetText(item.Path);
            else LocalPath.Open(Path.GetDirectoryName(item.Path) ?? "");
            Feedback.Text = copy ? "路径已复制" : "已打开目录";
        }
        catch (Exception ex) when (LocalPath.IsExpected(ex)) { Feedback.Text = ex.Message; }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
