using System.ComponentModel;
using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using KemonoDownloader.Wpf.Services;
using KemonoDownloader.Wpf.ViewModels;

namespace KemonoDownloader.Wpf;

public partial class MainWindow : Window
{
    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;
    private readonly WindowStateStore _windowStateStore;
    private readonly MainViewModel _viewModel;
    private bool _shutdownCompleted;
    private bool _logScrollPending;
    private bool _followLogs = true;
    private bool _closing;

    private void LogScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange == 0 && e.VerticalChange != 0)
            _followLogs = e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 0.5;
    }

    public MainWindow(MainViewModel viewModel, WindowStateStore windowStateStore)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        ConnectWorkspace();
        _windowStateStore = windowStateStore;
        StateChanged += (_, _) => UpdateMaximizeButton();
        viewModel.Logs.CollectionChanged += ScrollLogsToEnd;
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void UpdateMaximizeButton()
    {
        MaximizeButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "还原" : "最大化";
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var windowHandle = new WindowInteropHelper(this).Handle;
        // 先套用 DWM 外观再摆窗口，避免用户看到一次无背衬的初始绘制。
        ApplyWindowAppearance(windowHandle);
        var source = HwndSource.FromHwnd(windowHandle);
        FitToWorkArea();
        // HWND 已存在但尚未渲染，此时应用上次的尺寸与位置不会闪。
        _windowStateStore.Restore(this);
        source?.AddHook(WindowProcedure);
    }

    /// <summary>
    /// 在 Win11 22H2 及以上套用系统外观：深色沉浸标题栏与圆角窗口。
    /// 每项都按 <see cref="DwmSetWindowAttribute"/> 的返回值判断，Win10 / Win11 21H2 返回
    /// E_INVALIDARG 时静默跳过，观感与改动前一致。
    /// </summary>
    /// <remarks>
    /// 不设置 DWMWA_SYSTEMBACKDROP_TYPE（Mica）：本窗口是 WindowStyle=None + WindowChrome 的自绘标题栏。
    /// 实测三种接通方式（GlassFrameThickness 取 1 / 取 -1 / 显式 DwmExtendFrameIntoClientArea）
    /// 都无法让 Mica 参与合成——客户区像素在不同壁纸下完全一致，始终是 DWM 的实色回退。
    /// 与其保留一条“看起来接上了但实际不透”的代码，不如只留确实生效的两项。
    /// </remarks>
    private void ApplyWindowAppearance(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero) return;

        var enabled = 1;
        _ = DwmSetWindowAttribute(windowHandle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));

        var cornerPreference = DwmwcpRound;
        _ = DwmSetWindowAttribute(windowHandle, DwmwaWindowCornerPreference, ref cornerPreference, sizeof(int));
    }

    private IntPtr WindowProcedure(IntPtr windowHandle, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmGetMinMaxInfo)
        {
            ApplyMonitorWorkArea(windowHandle, lParam);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void ApplyMonitorWorkArea(IntPtr windowHandle, IntPtr minMaxInfoPointer)
    {
        var monitor = MonitorFromWindow(windowHandle, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return;

        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return;

        var workWidth = monitorInfo.WorkArea.Right - monitorInfo.WorkArea.Left;
        var workHeight = monitorInfo.WorkArea.Bottom - monitorInfo.WorkArea.Top;
        var scale = GetDpiForWindow(windowHandle) / 96.0;
        if (scale <= 0) scale = 1.0;

        var minMaxInfo = Marshal.PtrToStructure<MinMaxInfo>(minMaxInfoPointer);
        minMaxInfo.MaxPosition.X = monitorInfo.WorkArea.Left - monitorInfo.MonitorArea.Left;
        minMaxInfo.MaxPosition.Y = monitorInfo.WorkArea.Top - monitorInfo.MonitorArea.Top;
        minMaxInfo.MaxSize.X = workWidth;
        minMaxInfo.MaxSize.Y = workHeight;
        minMaxInfo.MaxTrackSize.X = workWidth;
        minMaxInfo.MaxTrackSize.Y = workHeight;
        minMaxInfo.MinTrackSize.X = (int)Math.Min(Math.Round(MinWidth * scale), workWidth);
        minMaxInfo.MinTrackSize.Y = (int)Math.Min(Math.Round(MinHeight * scale), workHeight);
        Marshal.StructureToPtr(minMaxInfo, minMaxInfoPointer, false);
    }

    private void FitToWorkArea()
    {
        var windowHandle = new WindowInteropHelper(this).Handle;
        if (windowHandle == IntPtr.Zero) return;

        var monitor = MonitorFromWindow(windowHandle, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return;

        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return;

        var scale = GetDpiForWindow(windowHandle) / 96.0;
        if (scale <= 0) scale = 1.0;

        var workLeft = monitorInfo.WorkArea.Left / scale;
        var workTop = monitorInfo.WorkArea.Top / scale;
        var workWidth = (monitorInfo.WorkArea.Right - monitorInfo.WorkArea.Left) / scale;
        var workHeight = (monitorInfo.WorkArea.Bottom - monitorInfo.WorkArea.Top) / scale;

        MinWidth = Math.Min(MinWidth, workWidth);
        MinHeight = Math.Min(MinHeight, workHeight);
        Width = Math.Min(Width, workWidth);
        Height = Math.Min(Height, workHeight);
        Left = workLeft + Math.Max(0, (workWidth - Width) / 2);
        Top = workTop + Math.Max(0, (workHeight - Height) / 2);
    }

    private void ScrollLogsToEnd(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset) _followLogs = true;
        if (_logScrollPending || !_followLogs) return;
        _logScrollPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _logScrollPending = false;
            if (_followLogs && LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]);
        });
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (!_shutdownCompleted)
        {
            e.Cancel = true;
            if (_closing) return;
            _closing = true;
            IsEnabled = false;
            await Dispatcher.Yield(DispatcherPriority.Background);
            await _viewModel.ShutdownAsync();
            await _viewModel.SaveApplicationStateAsync();
            _shutdownCompleted = true;
            Close();
            return;
        }
        _windowStateStore.Save(this);
        base.OnClosing(e);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr windowHandle, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitorHandle, ref MonitorInfo monitorInfo);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr windowHandle);

    /// <summary>
    /// 返回 0 表示当前系统的 DWM 接受该属性；Win10 与 Win11 21H2 对圆角属性返回 E_INVALIDARG。
    /// </summary>
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr windowHandle, int attribute, ref int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRectangle MonitorArea;
        public NativeRectangle WorkArea;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRectangle
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
