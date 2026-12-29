using System.Net;
using System.Net.Http.Headers;
using System.Xml.Linq;
using KemonoDownloader.Core;
using KemonoDownloader.Infrastructure;
using KemonoDownloader.Wpf.Services;
using Xunit.Abstractions;

namespace KemonoDownloader.Tests;

public sealed class IntegrationTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1, 0)]
    [InlineData(1.5, -1920)]
    [InlineData(2, 0)]
    public void DisconnectedMonitorAndMixedDpiFitAvailableArea(double scale, int left)
    {
        var area = new System.Drawing.Rectangle(left, 0, 1920, 1040);
        var bounds = WindowStateStore.Fit(area, scale, 4000, -2000, 2200, 1500, 1100, 650);
        Assert.Equal(left / scale, bounds.X, 4);
        Assert.Equal(0, bounds.Top);
        Assert.Equal(1920 / scale, bounds.Width, 4);
        Assert.Equal(1040 / scale, bounds.Height, 4);
    }

    [Fact]
    public void ReducedMotionHasAllStoryboardKeysAndNoTimelines()
    {
        var ns = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        XElement[] Animations(string file) => XDocument.Load(Path.Combine(AppContext.BaseDirectory, file))
            .Root!.Elements().Where(x => x.Name.LocalName == "Storyboard").ToArray();
        var normal = Animations("Animations.xaml");
        var reduced = Animations("Animations.Reduced.xaml");
        Assert.NotEmpty(normal);
        Assert.Equal(normal.Select(x => x.Attribute(ns + "Key")!.Value).Order(),
            reduced.Select(x => x.Attribute(ns + "Key")!.Value).Order());
        Assert.All(reduced, x => Assert.Empty(x.Elements()));
    }

    [Fact]
    public async Task ProxyRebuildReplacesClientAndNegotiationReadsFragmentedResponses()
    {
        var store = new StubSettingsStore();
        using var provider = new NetworkClientProvider(store);
        var first = provider.Client;
        var proxy = new ProxySettings { Host = "localhost", Type = ProxyType.Socks5 };
        await store.SaveAsync(store.Current with { Proxy = proxy });
        provider.Rebuild();
        Assert.NotSame(first, provider.Client);
        using var stream = new ReplyStream([5, 0, 5, 0, 0, 1, 127, 0, 0, 1, 1, 187]);
        await new Socks5Proxy(proxy).NegotiateAsync(stream, new DnsEndPoint("example.org", 443), default);
        Assert.Equal(stream.Length, stream.Position);
        using var invalid = new ReplyStream([5, 2]);
        await Assert.ThrowsAsync<IOException>(() => new Socks5Proxy(proxy).NegotiateAsync(invalid, new DnsEndPoint("example.org", 443), default));
    }

    private sealed class ReplyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..1], cancellationToken);
    }

    [Fact]
    public async Task ApiRetries503AndHonorsBoundedRetryAfter()
    {
        var handler = new StubHttpMessageHandler((_, n) => n == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero) } }
            : StubHttpMessageHandler.Json(HttpStatusCode.OK, "{}"));
        using var client = new StubNetworkClientProvider(new HttpClient(handler));
        Assert.True((await new KemonoApiClient(client, new StubSettingsStore()).GetProfileAsync("kemono.cr", "1", "fanbox", default)).IsSuccess);
        Assert.Equal(2, handler.Requests.Count);
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(2));
        Assert.Equal(TimeSpan.FromMinutes(2), KemonoApiClient.RetryDelay(response, 1));
        Assert.True(KemonoApiClient.GetBackoff(20) <= TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task PageCheckpointsStayBelowFiveMiBFor500PostsWithFiveAttachments()
    {
        using var dir = new TemporaryDirectory();
        var doc = new ProgressDocument { Session = Guid.NewGuid(), Config = new DownloadConfig { Username = "42", SavePath = dir.Path } };
        var path = Path.Combine(dir.Path, "download_progress.json");
        var store = new ProgressStore();
        await store.SaveAsync(path, doc);
        long bytes = new FileInfo(path).Length;
        for (int offset = 0; offset < 500; offset += 50)
        {
            var page = Enumerable.Range(offset, 50).Select(n =>
            {
                var id = n.ToString();
                var files = Enumerable.Range(0, 5).Select(i => new ArchiveFile(new KemonoAttachment { Name = $"{i}.jpg", Path = $"/{n}/{i}" }, i)).ToList();
                return new ArchivedPost(new(id, "item", "2026-01-01", "item", $"item {id}", id), "fanbox", "42", files);
            }).ToArray();
            var checkpoint = Path.Combine(dir.Path, $".checkpoints-{doc.Session:N}", $"{offset:D10}.json");
            await ProgressStore.CheckpointAsync(path, doc, offset, page, default);
            bytes += new FileInfo(checkpoint).Length;
            foreach (var post in page)
            {
                doc.Archive.Add(post.Metadata.Key, post);
                foreach (var file in post.Files) { file.Length = 10; file.Quality = FileQuality.Original; }
                ArchiveIndex.Complete(doc, post);
            }
            await ProgressStore.CheckpointAsync(path, doc, offset, page, default);
            bytes += new FileInfo(checkpoint).Length;
        }
        Assert.Equal(500, (await store.LoadAsync(path)).Records.Count);
        doc.Session = Guid.Empty;
        await store.SaveAsync(path, doc);
        bytes += new FileInfo(path).Length;
        output.WriteLine($"Checkpoint and snapshot bytes: {bytes}");
        Assert.True(bytes < 5 * 1024 * 1024, $"Wrote {bytes} bytes");
    }

    [Fact]
    public async Task Streams10kPostsBeforeFetchingTheSecondPage()
    {
        using var temp = new TemporaryDirectory();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        long firstMs = -1;
        var settings = new StubSettingsStore(new AppSettings { PageRequestDelayMs = 0 });
        var files = new StubFileDownloader();
        var api = new StubApiClient
        {
            Page = offset =>
            {
                if (offset == 50)
                {
                    Assert.Single(files.Downloads);
                    firstMs = watch.ElapsedMilliseconds;
                }
                if (offset == 10000) return new(200, []);
                return new(200, Enumerable.Range(offset, 50).Select(n => new KemonoPost
                {
                    User = "42", Service = "fanbox", Id = n.ToString(), Title = $"post {n}",
                    File = n % 500 == 0 ? new KemonoAttachment { Name = "a.jpg", Path = $"/{n}" } : null
                }).ToArray());
            }
        };
        var result = await new ScraperService(api, files, new ProgressStore(), settings)
            .StartAsync(new DownloadConfig { Username = "42", BatchDelayMs = 0, SavePath = temp.Path });
        Assert.Equal(10000, result.CompletedPosts);
        Assert.Equal(20, result.DownloadedFiles);
        output.WriteLine($"10k posts, 20 files. First page {firstMs} ms, total {watch.ElapsedMilliseconds} ms, host peak {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64} bytes");
    }

    private static void Capture(System.Windows.FrameworkElement view, string name)
    {
        var path = Environment.GetEnvironmentVariable("KEMONO_CAPTURE_DIR");
        if (string.IsNullOrWhiteSpace(path)) return;
        Directory.CreateDirectory(path);
        var target = new System.Windows.Media.Imaging.RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight,
            96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        target.Render(view);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(target));
        using var stream = File.Create(Path.Combine(path, name + ".png"));
        encoder.Save(stream);
    }

    [Fact]
    public async Task WpfLoadsBothWindowsAndVirtualizes10kMissingGroups()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                var theme = new System.Windows.ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/KemonoDownloader;component/Themes/AnimeTheme.xaml")
                };
                theme.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/KemonoDownloader;component/Themes/Animations.Reduced.xaml")
                });
                app.Resources.MergedDictionaries.Add(theme);
                using var provider = new StubNetworkClientProvider(new HttpClient());
                var store = new StubSettingsStore();
                var progress = new ProgressStore();
                var files = new StubFileDownloader();
                var api = new StubApiClient();
                var vm = new KemonoDownloader.Wpf.ViewModels.MainViewModel(new ScraperService(api, files, progress, store),
                    new RepairService(progress, files, api, store), progress, store, provider, new FolderPickerService());
                var window = new KemonoDownloader.Wpf.MainWindow(vm, new WindowStateStore());
                vm.Logs.Add(new KemonoDownloader.Wpf.ViewModels.LogEntryViewModel(DateTimeOffset.Now, "test-filter", LogLevel.Error));
                window.SearchLog.Text = "TEST-FILTER";
                Assert.Single(window.LogList.Items.Cast<object>());
                window.LevelFilter.SelectedIndex = 2;
                Assert.Empty(window.LogList.Items.Cast<object>());
                window.LevelFilter.SelectedIndex = 4;
                Assert.Single(window.LogList.Items.Cast<object>());
                window.SearchLog.Clear();
                window.LevelFilter.SelectedIndex = 0;
                Assert.Equal(vm.Logs.Count, window.LogList.Items.Count);
                var size = new System.Windows.Size(960, 680);
                var content = (System.Windows.FrameworkElement)window.Content;
                for (int tab = 0; tab < 5; tab++)
                {
                    vm.SelectedTabIndex = tab;
                    content.Measure(size);
                    content.Arrange(new System.Windows.Rect(size));
                    content.UpdateLayout();
                    Assert.Equal(tab < 3, window.DownloadActions.Visibility == System.Windows.Visibility.Visible);
                    Assert.Equal(tab == 3, window.SettingsActions.Visibility == System.Windows.Visibility.Visible);
                    Assert.Equal(tab == 4, window.RepairActions.Visibility == System.Windows.Visibility.Visible);
                    Capture(content, $"page-{tab}");
                    if (tab == 3)
                    {
                        int previous = store.Current.Retries;
                        foreach (var invalid in new[] { "", "abc", "0", "21", "999999999999" })
                        {
                            window.RetryCount.Editor.Text = invalid;
                            Assert.False(window.RetryCount.Valid);
                            vm.SaveSettingsCommand.Execute(null);
                            Assert.Contains("未保存", vm.Settings.StatusMessage);
                            Assert.Equal(previous, store.Current.Retries);
                        }
                        window.RetryCount.Editor.Text = "8";
                        vm.Settings.Theme = "深海蓝";
                        vm.Settings.Compact = true;
                        vm.Settings.UiFontSize = 17;
                        vm.SaveSettingsCommand.Execute(null);
                        Assert.Equal(8, store.Current.Retries);
                        Assert.Equal("深海蓝", store.Current.Workspace.Theme);
                        Assert.True(store.Current.Workspace.Compact);
                        Assert.Equal(17, store.Current.Workspace.UiFontSize);
                    }
                }
                var missing = Enumerable.Range(0, 10000).Select(i => new RepairFile("1.jpg", "file", 0, true, PostKey: i.ToString())).ToArray();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var dialog = new KemonoDownloader.Wpf.MissingFilesWindow(new RepairScanResult("test", missing, missing.Length, 0));
                var view = (System.Windows.FrameworkElement)dialog.Content;
                view.Measure(size);
                view.Arrange(new System.Windows.Rect(size));
                view.UpdateLayout();
                var list = Assert.IsType<System.Windows.Controls.ListBox>(dialog.FindName("MissingGroups"));
                Assert.Equal(10000, list.Items.Count);
                Assert.NotNull(list.ItemContainerGenerator.ContainerFromIndex(0));
                Assert.Null(list.ItemContainerGenerator.ContainerFromIndex(9999));
                Capture(view, "missing");
                output.WriteLine($"10k missing groups, initial layout {watch.ElapsedMilliseconds} ms");
                watch.Restart();
                list.ScrollIntoView(list.Items[^1]);
                view.UpdateLayout();
                Assert.NotNull(list.ItemContainerGenerator.ContainerFromIndex(9999));
                output.WriteLine($"10k missing groups, scroll to end {watch.ElapsedMilliseconds} ms");
                finished.TrySetResult();
            }
            catch (Exception error) { finished.TrySetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(40));
    }
}
