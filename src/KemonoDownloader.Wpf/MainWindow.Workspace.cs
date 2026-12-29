using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using KemonoDownloader.Core;
using KemonoDownloader.Wpf.Helpers;
using KemonoDownloader.Wpf.ViewModels;
using TextBox = System.Windows.Controls.TextBox;
using Brush = System.Windows.Media.Brush;
using Visibility = System.Windows.Visibility;

namespace KemonoDownloader.Wpf;

public partial class MainWindow
{
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private double _lastHeight = 204;
    private bool _autoExpanded;
    private bool _parsing;
    private bool _ready;

    private void ConnectWorkspace()
    {
        UpdateActions();
        _logView = new System.Windows.Data.ListCollectionView(_viewModel.Logs) { Filter = MatchesLog };
        LogList.ItemsSource = _logView;
        _viewModel.ValidatePage = ValidatePage;
        _viewModel.Notice += Notify;
        _viewModel.SettingsApplied += ApplyAppearance;
        _toastTimer.Tick += (_, _) => HideNotice();
        Closed += (_, _) => _toastTimer.Stop();
        PreviewKeyDown += Shortcut;
        SizeChanged += (_, _) => LimitPanel();
        _viewModel.PropertyChanged += OnWorkspaceChanged;
        _viewModel.Repair.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RepairViewModel.ResultText) && RepairPage.IsVisible)
                Dispatcher.InvokeAsync(() => RepairPage.ScrollToEnd(), DispatcherPriority.Loaded);
        };
        _viewModel.Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.ProxyType)) CheckText(ProxyHost, false);
            if (e.PropertyName != nameof(SettingsViewModel.StatusMessage) && _ready)
                _viewModel.Settings.StatusMessage = "";
        };
        Loaded += async (_, _) =>
        {
            if (_ready) return;
            ApplyAppearance();
            UpdateActions();
            _ready = true;
            if (!string.IsNullOrWhiteSpace(_viewModel.Resume.BasePath))
                await _viewModel.LoadResumeAsync(_viewModel.Resume.BasePath);
        };
    }

    private void ApplyAppearance()
    {
        var s = _viewModel.Settings;
        Helpers.Appearance.Apply(s.Theme, s.Compact, s.UiFontSize);
        FontSize = s.UiFontSize;
        foreach (var page in new[] { AuthorPage, SinglePage, ResumePage, SettingsPage, RepairPage })
            ((FrameworkElement)page.Content).Margin = s.Compact ? new Thickness(16,10,16,12) : new Thickness(24,16,24,18);
        foreach (var f in Numbers(SettingsPage)) f.Refresh();
    }

    private void OnWorkspaceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedTabIndex))
        {
            UpdateActions();
            HideNotice();
            Motion.FadeIn(Pages);
        }
        if (e.PropertyName != nameof(MainViewModel.IsBusy)) return;
        if (_viewModel.IsBusy && Details.Visibility != Visibility.Visible && _viewModel.SelectedTabIndex != 4)
        {
            _autoExpanded = true;
            SetPanel(true);
        }
        else if (!_viewModel.IsBusy && _autoExpanded)
        {
            _autoExpanded = false;
            SetPanel(false);
        }
    }

    private void UpdateActions()
    {
        var index = _viewModel.SelectedTabIndex;
        DownloadActions.Visibility = VisibleIf(index is >= 0 and <= 2);
        SettingsActions.Visibility = SettingsStatus.Visibility = VisibleIf(index == 3);
        RepairActions.Visibility = VisibleIf(index == 4);
        StatusLine.Visibility = VisibleIf(index != 3);
    }

    private static Visibility VisibleIf(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;

    private void LimitPanel()
    {
        DetailsRow.MaxHeight = Math.Max(180, Workspace.ActualHeight * 0.48);
    }

    private void ResizeDetails(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        _autoExpanded = false;
        DetailsRow.Height = new GridLength(Math.Clamp(DetailsRow.ActualHeight - e.VerticalChange,
            DetailsRow.MinHeight, DetailsRow.MaxHeight));
    }

    private void TogglePanel(object sender, RoutedEventArgs e)
    {
        _autoExpanded = false;
        SetPanel(Details.Visibility != Visibility.Visible);
    }

    private void SetPanel(bool show)
    {
        if (!show && DetailsRow.ActualHeight > 0) _lastHeight = DetailsRow.ActualHeight;
        LimitPanel();
        DetailsRow.MinHeight = show ? 180 : 0;
        DetailsRow.Height = new GridLength(show ? Math.Min(DetailsRow.MaxHeight, _lastHeight) : 0);
        SplitterRow.Height = new GridLength(show ? 6 : 0);
        Details.Visibility = VisibleIf(show);
        ToggleDetails.Content = show ? "收起日志" : "任务与日志";
        if (show && _followLogs && LogList.Items.Count != 0) LogList.ScrollIntoView(LogList.Items[^1]);
    }

    private void Shortcut(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { HideNotice(); return; }
        if (Keyboard.Modifiers != ModifierKeys.Control || e.IsRepeat) return;
        switch (e.Key)
        {
            case Key.Tab: _viewModel.SelectedTabIndex = (_viewModel.SelectedTabIndex + 1) % Pages.Items.Count; break;
            case >= Key.D1 and <= Key.D5: _viewModel.SelectedTabIndex = e.Key - Key.D1; break;
            case Key.S when _viewModel.SelectedTabIndex == 3 && _viewModel.SaveSettingsCommand.CanExecute(null):
                _viewModel.SaveSettingsCommand.Execute(null); break;
            case Key.Enter when _viewModel.SelectedTabIndex == 0:
                _viewModel.AddAuthorToQueueCommand.Execute(null); break;
            case Key.L: TogglePanel(sender, e); break;
            case Key.F:
                _autoExpanded = false;
                SetPanel(true);
                SearchLog.Focus();
                SearchLog.SelectAll();
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void Notify(string message, LogLevel level)
    {
        ToastText.Text = message;
        Toast.BorderBrush = ToastText.Foreground = (Brush)FindResource(level switch
        {
            LogLevel.Error => "DangerBrush", LogLevel.Warning => "WarningBrush",
            LogLevel.Success => "AccentBrush", _ => "TextBrush"
        });
        Toast.Visibility = Visibility.Visible;
        Motion.FadeIn(Toast);
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void Dismiss(object sender, MouseButtonEventArgs e) => HideNotice();
    private void HideNotice()
    {
        _toastTimer.Stop();
        Toast.Visibility = Visibility.Collapsed;
    }

    private static IEnumerable<NumberField> Numbers(DependencyObject root)
    {
        if (root is NumberField field) { yield return field; yield break; }
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var number in Numbers(child)) yield return number;
    }

    private void InputChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready || _parsing) return;
        var box = (TextBox)sender;
        if (box == AuthorId && box.Text.Contains("://"))
        {
            try
            {
                var parsed = KemonoRules.ParseAuthorUrl(box.Text, _viewModel.Settings.Domains);
                if (!_viewModel.Author.Services.Contains(parsed.Service)) throw new ArgumentException();
                _parsing = true;
                _viewModel.Author.Domain = parsed.Domain;
                _viewModel.Author.Service = parsed.Service;
                box.SetCurrentValue(TextBox.TextProperty, parsed.Id);
                _viewModel.Author.Username = parsed.Id;
                box.CaretIndex = box.Text.Length;
                Notify($"已识别 {parsed.Service} / {parsed.Id}", LogLevel.Success);
            }
            catch (ArgumentException) { /* CheckText shows an inline explanation. */ }
            finally { _parsing = false; }
        }
        CheckText(box, true);
    }

    private bool CheckText(TextBox box, bool required)
    {
        var error = box == AuthorId ? AuthorIdError : box == PostLink ? PostLinkError : ProxyHostError;
        var text = box.Text.Trim();
        string message = "";
        try
        {
            if (box == ProxyHost)
            {
                if (required && _viewModel.Settings.ProxyEnabled && text.Length == 0) message = "请输入代理主机";
            }
            else if (text.Length != 0 || required)
            {
                if (box == AuthorId) KemonoRules.RequireId(text);
                else KemonoRules.ParsePostUrl(text, _viewModel.Settings.Domains);
            }
        }
        catch (ArgumentException)
        {
            message = box == AuthorId ? "请输入作者 ID 或受支持的作者主页链接" : "请填写完整作品链接，例如 https://kemono.cr/fanbox/user/12345/post/67890";
        }
        error.Text = message;
        error.Visibility = VisibleIf(message.Length > 0);
        return message.Length == 0;
    }

    private bool ValidatePage(int index)
    {
        var page = new[] { AuthorPage, SinglePage, ResumePage, SettingsPage, RepairPage }[index];
        var box = index switch { 0 => AuthorId, 1 => PostLink, 3 => ProxyHost, _ => null };
        FrameworkElement? invalid = null;
        string hint = "请先修正标出的输入项。";
        if (box != null && !CheckText(box, true)) invalid = box;
        var folder = index switch { 0 => AuthorFolder, 1 => SingleFolder, 4 => RepairFolder, _ => null };
        if (folder != null && string.IsNullOrWhiteSpace(folder.Text))
        {
            if (invalid == null) hint = "请点击文件夹按钮选择目录。";
            invalid ??= folder;
            folder.Tag = "请选择目录 →";
        }
        foreach (var field in Numbers(page))
        {
            if (invalid != null || !field.IsEnabled || field.Valid) continue;
            if (index == 3 && Numbers(Advanced).Contains(field)) Advanced.IsExpanded = true;
            invalid = field.Editor;
            hint = $"请输入 {field.Minimum} – {field.Maximum} 范围内的整数";
        }
        if (invalid == null) return true;
        if (index == 3) _viewModel.Settings.StatusMessage = "未保存，请检查输入";
        Notify(hint, LogLevel.Error);
        Dispatcher.InvokeAsync(() => { invalid.BringIntoView(); invalid.Focus(); }, DispatcherPriority.Loaded);
        return false;
    }
}
