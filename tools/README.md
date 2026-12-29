# WPF 界面检查

在 Windows 项目根目录运行以下命令。它会使用内存中的示例归档，在后台渲染主窗口五个页面与缺失清单。默认输出到已忽略的 artifacts/screenshots，不读取用户桌面、下载库或代理设置。

    ./tools/capture.ps1

需要指定目录时使用 -OutputDirectory。README 的正式图片保存在 img 目录。临时截图不提交。

MotionProbe、ThemeProbe、UiProbe 和 WindowProbe2 用于单独检查主题、按钮动效和窗口布局。发布入口固定为 src/KemonoDownloader.Wpf/KemonoDownloader.Wpf.csproj。
