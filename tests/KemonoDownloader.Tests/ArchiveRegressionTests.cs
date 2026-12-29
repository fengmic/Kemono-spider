using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using KemonoDownloader.Core;
using KemonoDownloader.Infrastructure;

namespace KemonoDownloader.Tests;

public sealed class ArchiveRegressionTests : IDisposable
{
    private readonly TemporaryDirectory _directory = new();
    private readonly StubSettingsStore _settings = new(new AppSettings { PageRequestDelayMs = 0, Retries = 1, RequestTimeoutSeconds = 1 });
    private readonly ProgressStore _store = new();
    private readonly StubFileDownloader _files = new();
    private DownloadConfig Config => new() { SavePath = _directory.Path, Username = "42", BatchDelayMs = 0, Concurrent = 1 };
    private string Root => Path.Combine(_directory.Path, "test-author");
    private string Progress => Path.Combine(Root, "download_progress.json");
    private string[] Images => Directory.GetFiles(Root, "*.jpg", SearchOption.AllDirectories);
    private static KemonoAttachment Photo(string id) => new() { Name = "photo.jpg", Path = $"/{id}.jpg" };
    private static KemonoPost Post(string id = "1") => new()
    {
        Id = id, User = "42", Service = "fanbox", Published = "2026-08-01", Title = "same", File = Photo(id)
    };
    private ScraperService Service(StubApiClient api, IFileDownloader? files = null) => new(api, files ?? _files, _store, _settings);
    private Task<ScrapeResult> Run(params KemonoPost[] posts) => Service(new StubApiClient { Posts = posts }).StartAsync(Config);
    private static StubNetworkClientProvider Provider(Func<HttpRequestMessage, int, HttpResponseMessage> response) =>
        new(new HttpClient(new StubHttpMessageHandler(response)));

    [Fact]
    public async Task SubsetPreservesSnapshotAndOnlyRestoresCheckedAttachment()
    {
        await Run(Post("1"), Post("2"));
        foreach (var path in Images) File.Delete(path);
        var repair = new RepairService(_store, _files, new StubApiClient(), _settings);
        var scan = await repair.ScanAsync(Root, 1, RepairScanMode.Missing);
        Assert.Equal(2, scan.Files.Count);
        var one = scan.Files[1];
        Assert.Throws<InvalidOperationException>(() => repair.SelectFiles(scan, [one with { Path = "other" }]));
        Assert.Throws<InvalidOperationException>(() => repair.SelectFiles(scan, [one, one]));
        var subset = repair.SelectFiles(scan, [one]);
        Assert.Equal(1, (await repair.RepairConfirmedAsync(subset, 1, false)).RepairedFiles);
        Assert.True(File.Exists(one.Path));
        Assert.False(File.Exists(scan.Files[0].Path));
    }

    [Fact]
    public async Task FailedRepairLeavesOriginalAndRemovesCompletion()
    {
        await Run(Post());
        var file = Assert.Single(Images);
        var bytes = await File.ReadAllBytesAsync(file);
        using var provider = Provider((_, _) => new(HttpStatusCode.NotFound));
        var repair = new RepairService(_store, new FileDownloader(provider, _settings), new StubApiClient(), _settings);
        var result = await repair.RepairAsync(Root, 100, 1, RepairScanMode.Corrupted, false);
        Assert.Equal(1, result.FailedFiles);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(file));
        Assert.Empty((await _store.LoadAsync(Progress)).Records);
        Assert.Equal(1, (await Run(Post())).DownloadedFiles);
    }

    [Fact]
    public async Task ConfirmedRepairDoesNotReplaceChangedFileOrExpandSelection()
    {
        await Run(Post(), Post("2"));
        var files = Images;
        File.Delete(files[1]);
        var repair = new RepairService(_store, _files, new StubApiClient(), _settings);
        var scan = await repair.ScanAsync(Root, 1, RepairScanMode.Corrupted);
        Assert.Single(scan.Files);
        File.WriteAllText(files[0], "changed");
        File.WriteAllText(files[1], "outside");
        var result = await repair.RepairConfirmedAsync(scan, 2, false);
        Assert.Equal(1, result.FailedFiles);
        Assert.All(files, f => Assert.NotEqual("downloaded", File.ReadAllText(f)));
    }

    [Fact]
    public async Task CollisionsAndRenamesKeepStableIdentityAcrossRepairAndResume()
    {
        var first = Post() with { Attachments = [Photo("2"), Photo("1")] };
        var second = Post("3");
        var result = await Run(first, second);
        Assert.Equal(3, result.DownloadedFiles);
        Assert.Equal(3, Images.Length);
        var paths = Images.Order().ToArray();
        var scan = await new RepairService(_store, _files, new StubApiClient(), _settings).ScanAsync(Root, 1, RepairScanMode.Missing);
        Assert.Equal(3, scan.TotalCount);
        var reordered = first with { Title = "edited", File = Photo("2"), Attachments = [Photo("1")] };
        Assert.Equal(2, (await Run(second, reordered)).SkippedPosts);
        Assert.Equal(paths, Images.Order().ToArray());
        var doc = await _store.LoadAsync(Progress);
        Assert.Equal("/1.jpg", doc.Archive["1"].Files.Single(f => f.Index == 0).Attachment.Path);
    }

    [Fact]
    public async Task SameDisplayNameDoesNotMergeDifferentAuthors()
    {
        await Run(Post());
        var api = new StubApiClient { Posts = [Post() with { User = "43" }] };
        var result = await Service(api).StartAsync(Config with { Username = "43" });
        Assert.Equal(1, result.DownloadedFiles);
        Assert.Equal(2, Directory.GetFiles(_directory.Path, "download_progress.json", SearchOption.AllDirectories).Length);
        Assert.Equal("42", (await _store.LoadAsync(Progress)).Config.Username);
    }

    [Fact]
    public async Task IncrementalRechecksSizeDeletionAndAddedAttachments()
    {
        await Run(Post());
        var path = Assert.Single(Images);
        File.WriteAllText(path, "x");
        Assert.Equal(1, (await Run(Post())).DownloadedFiles);
        File.Delete(path);
        Assert.Equal(1, (await Run(Post())).DownloadedFiles);
        var update = await Run(Post() with { Attachments = [Photo("extra")] });
        Assert.Equal(1, update.DownloadedFiles);
        Assert.Equal(1, update.ExistingFiles);
        Assert.Equal(2, Images.Length);
    }

    [Theory]
    [InlineData(0, DownloadTaskStatus.Failed)]
    [InlineData(50, DownloadTaskStatus.Partial)]
    public async Task RetriesSameOffsetAndRecordsHole(int hole, DownloadTaskStatus expected)
    {
        var api = new StubApiClient { Page = i => i == hole ? new(503, null) : new(200, [Post()]) };
        var result = await Service(api).StartAsync(Config);
        Assert.Equal(expected, result.Status);
        Assert.Equal(hole, (await _store.LoadAsync(Progress)).MissingOffset);
        Assert.Equal(3, api.Offsets.Count(x => x == hole));
        Assert.DoesNotContain(api.Offsets, x => x > hole);
        await Run(Post());
        Assert.Null((await _store.LoadAsync(Progress)).MissingOffset);
    }

    [Theory]
    [InlineData(false, DownloadTaskStatus.Failed)]
    [InlineData(true, DownloadTaskStatus.Partial)]
    public async Task AttachmentFailuresAreVisible(bool includeSuccess, DownloadTaskStatus expected)
    {
        using var provider = Provider((_, n) => n == 2 ? new(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) } : new(HttpStatusCode.NotFound));
        var api = new StubApiClient { Posts = includeSuccess ? [Post(), Post("2")] : [Post()] };
        var result = await Service(api, new FileDownloader(provider, _settings)).StartAsync(Config);
        Assert.Equal(expected, result.Status);
        Assert.Equal(1, result.FailedFiles);
        Assert.Equal(includeSuccess ? 1 : 0, (await _store.LoadAsync(Progress)).Records.Count);
    }

    [Fact]
    public async Task PreviewUpgradesWithoutOverwritingOriginal()
    {
        var api = new StubApiClient { Posts = [Post()], PostDetail = new()
            { Previews = [new() { Name = "photo.jpg", Type = "thumbnail", Path = "/preview" }] } };
        var service = Service(api);
        var preview = Config with { UseThumbnail = true };
        Assert.Equal(1, (await service.StartAsync(preview)).DownloadedFiles);
        Assert.Contains("/thumbnail/", _files.Downloads.Single().Uri.AbsolutePath);
        Assert.Equal(1, (await service.StartAsync(Config)).DownloadedFiles);
        Assert.Equal(0, (await service.StartAsync(preview with { SkipExisting = false })).DownloadedFiles);
        Assert.Equal(FileQuality.Original, (await _store.LoadAsync(Progress)).Archive["1"].Files.Single().Quality);
    }

    [Fact]
    public async Task SingleDetailAvoidsPaginationAndPreservesCollection()
    {
        await Run(Post());
        var api = new StubApiClient { PostDetail = new() { Post = Post("99") with { Attachments = [] } } };
        var result = await Service(api).StartAsync(Config with { Mode = DownloadMode.SinglePost, PostUrl = "https://kemono.cr/fanbox/user/42/post/99" });
        Assert.Equal(1, result.DownloadedFiles);
        Assert.Empty(api.Offsets);
        var doc = await _store.LoadAsync(Progress);
        Assert.Equal(DownloadMode.Author, doc.Config.Mode);
        Assert.Contains("99", doc.SingleTasks.Keys);
        Assert.Equal(2, doc.Archive.Count);
    }

    [Fact]
    public async Task ProgressRecoversInterruptedPageAndKeepsBackupOnUpgrade()
    {
        Directory.CreateDirectory(Root);
        var doc = new ProgressDocument { Config = Config, Session = Guid.NewGuid(), SchemaVersion = 2 };
        await ArchivePath.SaveAsync(Progress, doc, default);
        var archive = new ArchivedPost(KemonoRules.GetPostMetadata(Post()) with { Key = "1" }, "fanbox", "42", []);
        await ProgressStore.CheckpointAsync(Progress, doc, 0, [archive], default);
        var reloaded = await _store.LoadAsync(Progress);
        Assert.Single(reloaded.Archive);
        await _store.SaveAsync(Progress, reloaded);
        Assert.Single(Directory.GetFiles(Root, "*.v2.bak"));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"schema_version\":\"2\"}")]
    [InlineData("{\"schema_version\":2,\"records\":null,\"config\":null}")]
    public async Task BrokenProgressIsReportedWithoutMutation(string json)
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Progress, json);
        await Assert.ThrowsAsync<InvalidProgressFormatException>(() => _store.LoadAsync(Progress));
        Assert.Equal(json, File.ReadAllText(Progress));
    }

    [Fact]
    public async Task ChangedEtagOn416ForcesCleanDownload()
    {
        Directory.CreateDirectory(Root);
        var path = Path.Combine(Root, "f.jpg");
        var uri = new Uri("https://kemono.cr/f.jpg");
        File.WriteAllText(path + ".part", "old");
        File.WriteAllText(path + ".part.meta.json", JsonSerializer.Serialize(new { Url = uri.AbsoluteUri, TotalLength = 3, ETag = "\"old\"" }));
        using var provider = Provider((request, n) =>
        {
            if (n > 1)
            {
                Assert.Null(request.Headers.Range);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent("new"u8.ToArray()) };
            }
            var response = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
            response.Headers.ETag = new EntityTagHeaderValue("\"new\"");
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(3);
            return response;
        });
        await new FileDownloader(provider, _settings).DownloadAsync(uri, Config.Domain, path, TimeSpan.FromSeconds(2), false, default);
        Assert.Equal("new", File.ReadAllText(path));
    }

    [Fact]
    public async Task RequestTimeoutIncludesBody()
    {
        using var provider = Provider((_, _) => new(HttpStatusCode.OK) { Content = new StreamContent(new StallAfterBytesStream([123])) });
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<IOException>(() => new KemonoApiClient(provider, _settings).GetProfileAsync(Config.Domain, "42", "fanbox", guard.Token));
        Assert.False(guard.IsCancellationRequested);
    }

    [Fact]
    public void InvalidPathsAndUnexpectedSourcesAreRejected()
    {
        Assert.Throws<ArgumentException>(() => KemonoRules.GetPostMetadata(Post() with { Published = "../bad" }));
        Assert.Throws<IOException>(() => ArchivePath.Child(Root, ".."));
        Assert.Throws<ArgumentException>(() => KemonoRules.BuildDownloadUri(Photo("1") with { Path = "https://elsewhere.example/photo" }));
        Assert.Equal("_CON", KemonoRules.SanitizeFilename("CON"));
    }

    [Fact]
    public async Task SnapshotRepairs100AuthorsWithoutReopeningLegacyPages()
    {
        for (int n = 0; n < 100; n++)
        {
            var dir = Path.Combine(_directory.Path, n.ToString());
            Directory.CreateDirectory(Path.Combine(dir, "src"));
            await ArchivePath.SaveAsync(Path.Combine(dir, "json", "1.json"), new[] { Post() }, default);
            await _store.SaveAsync(Path.Combine(dir, "download_progress.json"), new ProgressDocument { Config = Config });
        }
        var service = new RepairService(_store, _files, new StubApiClient(), _settings);
        var scan = await service.ScanBatchAsync(_directory.Path, 1, RepairScanMode.Missing);
        Assert.Equal(100, scan.ScannedAuthorCount);
        var locks = Directory.GetFiles(_directory.Path, "1.json", SearchOption.AllDirectories)
            .Select(path => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None)).ToArray();
        try
        {
            var result = await service.RepairConfirmedAsync(scan, 3, false);
            Assert.Equal(100, result.RepairedFiles);
        }
        finally { foreach (var file in locks) file.Dispose(); }
    }

    [Fact]
    public async Task VideoExcludedInPreviewModeAndSingleFallsBackWhenDetailIsIncomplete()
    {
        var post = Post() with { File = new() { Name = "video.mp4", Path = "/video.mp4" } };
        var api = new StubApiClient { Posts = [post], PostDetail = new() { Post = Post() } };
        var result = await Service(api).StartAsync(Config with
        {
            Mode = DownloadMode.SinglePost, PostUrl = "https://kemono.cr/fanbox/user/42/post/1", UseThumbnail = true
        });
        Assert.Equal([0], api.Offsets);
        Assert.Equal(1, result.SkippedFiles);
        Assert.Empty(_files.Downloads);
        Assert.Empty((await _store.LoadAsync(Progress)).Records);
    }

    [Fact]
    public async Task BrokenBatchDirectoryIsReportedAndOtherAuthorsSurvive()
    {
        await Run(Post());
        var other = Path.Combine(_directory.Path, "broken");
        Directory.CreateDirectory(Path.Combine(other, "src"));
        Directory.CreateDirectory(Path.Combine(other, "json"));
        await File.WriteAllTextAsync(Path.Combine(other, "json", "1.json"), "[");
        await _store.SaveAsync(Path.Combine(other, "download_progress.json"), new ProgressDocument { Config = Config });
        var service = new RepairService(_store, _files, new StubApiClient(), _settings);
        var result = await service.ScanBatchAsync(_directory.Path, 100, RepairScanMode.Missing);
        Assert.Equal(1, result.ScannedAuthorCount);
        Assert.Contains("broken", Assert.Single(result.Warnings));
    }

    [Fact]
    public async Task ConcurrentLocalEditIsNotOverwrittenByRepair()
    {
        await Run(Post());
        var path = Assert.Single(Images);
        using var provider = Provider((_, _) =>
        {
            File.WriteAllText(path, "local change");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        });
        var repair = new RepairService(_store, new FileDownloader(provider, _settings), new StubApiClient(), _settings);
        Assert.Equal(1, (await repair.RepairAsync(Root, 100, 1, RepairScanMode.Corrupted, false)).FailedFiles);
        Assert.Equal("local change", File.ReadAllText(path));
    }

    [Fact]
    public async Task CancelRepairKeepsOldDataAndRetriableStatus()
    {
        await Run(Post());
        var path = Assert.Single(Images);
        var previous = File.ReadAllBytes(path);
        var downloader = new ControlledFileDownloader();
        var repair = new RepairService(_store, downloader, new StubApiClient(), _settings);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var task = repair.RepairAsync(Root, 100, 1, RepairScanMode.Corrupted, false, cancellationToken: cancellation.Token);
        while (downloader.Started.Count == 0) await Task.Delay(10, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(previous, File.ReadAllBytes(path));
        Assert.Empty((await _store.LoadAsync(Progress)).Records);
    }

    public void Dispose() => _directory.Dispose();
}
