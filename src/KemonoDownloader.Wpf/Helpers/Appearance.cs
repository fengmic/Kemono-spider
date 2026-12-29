using System.Windows.Media;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace KemonoDownloader.Wpf.Helpers;

internal static class Appearance
{
    private static readonly string[] Keys =
    [
        "WindowGradientBrush", "SidebarGradientBrush", "SurfaceBrush", "SurfaceRaisedBrush",
        "SurfaceHoverBrush", "BorderBrush", "AccentBrush", "AccentSoftBrush", "AccentHoverBrush"
    ];

    public static void Apply(string name, bool compact, int font)
    {
        var resources = System.Windows.Application.Current.Resources;
        resources["FieldHeight"] = (double)((compact ? 32 : 38) + Math.Max(0, font - 15));
        string[] colors = name switch
        {
            "深海蓝" => ["#101B2B","#13243A","#192B41","#243B54","#314861","#456480","#74D8FF","#214664","#A0E5FF"],
            "石墨灰" => ["#18191E","#202126","#262830","#353740","#444651","#565B67","#81E3C0","#24463E","#ACF5D4"],
            _ => []
        };
        for (int i = 0; i < Keys.Length; i++)
        {
            if (colors.Length == 0) resources.Remove(Keys[i]);
            else resources[Keys[i]] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i]));
        }
    }
}
