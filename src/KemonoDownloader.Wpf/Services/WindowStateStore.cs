using System.Text.Json;
using System.IO;
using System.Windows;
using FormsScreen = System.Windows.Forms.Screen;

namespace KemonoDownloader.Wpf.Services;

public sealed class WindowStateStore
{
    private readonly string _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KemonoDownloader", "window-state.json");

    public void Restore(Window window)
    {
        try
        {
            if (!File.Exists(_path)) return;
            var state = JsonSerializer.Deserialize<SavedWindowState>(File.ReadAllText(_path));
            if (state is null) return;

            // Screen.WorkingArea 是物理像素，窗口尺寸是 DIP；按当前显示器缩放比换算后再比较。
            var scale = PresentationSource.FromVisual(window)?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            if (scale <= 0) scale = 1.0;

            var screen = FindScreen(state.Left * scale, state.Top * scale) ?? FormsScreen.PrimaryScreen;
            if (screen is null) return;

            var area = screen.WorkingArea;
            var fit = Fit(area, scale, state.Left, state.Top, state.Width, state.Height, window.MinWidth, window.MinHeight);
            window.MinWidth = Math.Min(window.MinWidth, fit.Width);
            window.MinHeight = Math.Min(window.MinHeight, fit.Height);

            // 尺寸变化会触发一次布局，把 Left/Top 回写成改动前的值，因此先让布局落定再定位。
            window.Width = fit.Width;
            window.Height = fit.Height;
            window.UpdateLayout();
            window.Left = fit.Left;
            window.Top = fit.Top;

            if (state.IsMaximized) window.WindowState = WindowState.Maximized;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
        }
    }

    internal static Rect Fit(System.Drawing.Rectangle area, double scale, double left, double top,
        double width, double height, double minWidth, double minHeight)
    {
        var x = area.Left / scale;
        var y = area.Top / scale;
        var w = area.Width / scale;
        var h = area.Height / scale;
        width = Math.Clamp(width, Math.Min(minWidth, w), w);
        height = Math.Clamp(height, Math.Min(minHeight, h), h);
        return new Rect(Math.Clamp(left, x, x + (w - width)), Math.Clamp(top, y, y + (h - height)), width, height);
    }

    private static FormsScreen? FindScreen(double left, double top)
    {
        foreach (var screen in FormsScreen.AllScreens)
        {
            var area = screen.WorkingArea;
            if (left >= area.Left && left < area.Right && top >= area.Top && top < area.Bottom) return screen;
        }
        return null;
    }

    public void Save(Window window)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var bounds = window.RestoreBounds;
            var state = new SavedWindowState(bounds.Left, bounds.Top, bounds.Width, bounds.Height, window.WindowState == WindowState.Maximized);
            File.WriteAllText(_path, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record SavedWindowState(double Left, double Top, double Width, double Height, bool IsMaximized);
}
