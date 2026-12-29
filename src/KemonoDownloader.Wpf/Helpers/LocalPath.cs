using System.Diagnostics;
using System.IO;

namespace KemonoDownloader.Wpf.Helpers;

internal static class LocalPath
{
    public static void Open(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path))
            throw new DirectoryNotFoundException("目录尚不存在，请先检查路径。");
        Process.Start(new ProcessStartInfo(Path.GetFullPath(path)) { UseShellExecute = true });
    }

    public static bool IsExpected(Exception e) => e is IOException or UnauthorizedAccessException
        or ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException
        or System.Runtime.InteropServices.ExternalException;
}
