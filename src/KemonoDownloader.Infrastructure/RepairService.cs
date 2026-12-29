using System.Text.Json;
using KemonoDownloader.Core;

namespace KemonoDownloader.Infrastructure;

public sealed class RepairService(IProgressStore progressStore, IFileDownloader downloader,
    IKemonoApiClient apiClient, ISettingsStore settingsStore) : IConfirmedRepairService
{
    private sealed record Target(ArchivedPost Post, ArchiveFile File, RepairFile Display, DateTime Modified);
    private sealed record Author(string Root, ProgressDocument Document, DateTime ProgressTime, List<Target> Targets);
    private sealed record Snapshot(string Root, Author[] Authors, RepairScanMode Mode, int Count, long Bytes)
        : RepairScanResult(Root, Authors.SelectMany(a => a.Targets.Select(t => t.Display)).ToArray(), Count, Bytes, Authors.Length);

    public Task<RepairScanResult> ScanAsync(string basePath, int fileSizeLimitKb, RepairScanMode mode, CancellationToken cancellationToken = default)
        => Task.Run(() => ScanCoreAsync(basePath, fileSizeLimitKb, mode, false, cancellationToken), cancellationToken);

    public Task<RepairScanResult> ScanBatchAsync(string parentPath, int fileSizeLimitKb, RepairScanMode mode, CancellationToken cancellationToken = default)
        => Task.Run(() => ScanCoreAsync(parentPath, fileSizeLimitKb, mode, true, cancellationToken), cancellationToken);

    private async Task<RepairScanResult> ScanCoreAsync(string path, int limit, RepairScanMode mode, bool batch, CancellationToken token)
    {
        if (mode == RepairScanMode.Corrupted && limit is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(limit));
        var root = Path.GetFullPath(path);
        var directories = batch ? Directory.EnumerateDirectories(root).Where(d =>
            File.Exists(Path.Combine(d, "download_progress.json")) || Directory.Exists(Path.Combine(d, "json")))
            .Order(StringComparer.OrdinalIgnoreCase).ToArray() : [root];
        var authors = new List<Author>();
        var warnings = new List<string>();
        var count = 0;
        long bytes = 0;
        foreach (var dir in directories)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint) ||
                    !Directory.Exists(ArchivePath.Child(dir, "json")) || !Directory.Exists(ArchivePath.Child(dir, "src")))
                    throw new DirectoryNotFoundException($"请核对作者目录：{dir}");
                var progress = ArchivePath.Child(dir, "download_progress.json");
                var stamp = File.GetLastWriteTimeUtc(progress);
                var doc = await progressStore.LoadAsync(progress, token);
                await ArchiveIndex.OpenAsync(dir, doc, token);
                var targets = new List<Target>();
                var authorCount = 0;
                long authorBytes = 0;
                foreach (var post in doc.Archive.Values)
                {
                    var m = post.Metadata;
                    foreach (var file in post.Files.Where(f => !f.Retired))
                    {
                        token.ThrowIfCancellationRequested();
                        var destination = ArchivePath.FilePath(dir, post, file);
                        var info = new FileInfo(destination);
                        var size = info.Exists ? info.Length : 0;
                        authorCount++;
                        authorBytes += size;
                        if (mode == RepairScanMode.Missing ? size != 0 :
                            !info.Exists || (size >= limit * 1024L && !file.NeedsRetry && (file.Length == 0 || size == file.Length))) continue;
                        var display = new RepairFile(file.Name, destination, size, !info.Exists, m.Key, m.PostId,
                            m.PostTitle, m.PostDate, m.FolderName, file.Attachment.Name,
                            Path.GetFileName(Path.TrimEndingDirectorySeparator(dir)), dir);
                        targets.Add(new Target(post, file, display, info.LastWriteTimeUtc));
                    }
                }
                count += authorCount;
                bytes += authorBytes;
                authors.Add(new(dir, doc, stamp, targets));
            }
            catch (Exception e) when (batch && e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException)
            {
                warnings.Add($"{dir}：{e.Message}");
            }
        }
        if (authors.Count == 0) throw new IOException(warnings.FirstOrDefault() ?? "没有可读取的作者目录。");
        return new Snapshot(root, authors.ToArray(), mode, count, bytes) { Warnings = warnings };
    }

    public async Task<RepairResult> RepairAsync(string basePath, int fileSizeLimitKb, int concurrent, RepairScanMode mode,
        bool useThumbnail, IProgress<ScrapeEvent>? progress = null, CancellationToken cancellationToken = default)
        => await RepairConfirmedAsync(await ScanAsync(basePath, fileSizeLimitKb, mode, cancellationToken),
            concurrent, useThumbnail, progress, cancellationToken);

    public async Task<RepairResult> RepairBatchAsync(string parentPath, int fileSizeLimitKb, int concurrent, RepairScanMode mode,
        bool useThumbnail, IProgress<ScrapeEvent>? progress = null, CancellationToken cancellationToken = default)
        => await RepairConfirmedAsync(await ScanBatchAsync(parentPath, fileSizeLimitKb, mode, cancellationToken),
            concurrent, useThumbnail, progress, cancellationToken);

    public RepairScanResult SelectFiles(RepairScanResult scan, IReadOnlyList<RepairFile> selected)
    {
        // Keep the original author, file and archive stamps. Never reconstruct targets from UI paths.
        if (scan is not Snapshot snapshot || snapshot.Mode != RepairScanMode.Missing || selected.Count == 0)
            throw new InvalidOperationException("请先扫描并选择缺失文件。");
        var remaining = new HashSet<RepairFile>(selected, ReferenceEqualityComparer.Instance);
        var authors = snapshot.Authors.Select(a => a with
        {
            Targets = a.Targets.Where(t => remaining.Remove(t.Display)).ToList()
        }).Where(a => a.Targets.Count != 0).ToArray();
        if (remaining.Count != 0 || authors.Sum(a => a.Targets.Count) != selected.Count)
            throw new InvalidOperationException("选择已失效，请重新扫描。");
        return new Snapshot(snapshot.Root, authors, snapshot.Mode, snapshot.Count, snapshot.Bytes)
            { Warnings = scan.Warnings };
    }

    public Task<RepairResult> RepairConfirmedAsync(RepairScanResult scan, int concurrent, bool useThumbnail,
        IProgress<ScrapeEvent>? progress = null, CancellationToken cancellationToken = default)
        => Task.Run(() => ExecuteAsync(scan, concurrent, useThumbnail, progress, cancellationToken), cancellationToken);

    private async Task<RepairResult> ExecuteAsync(RepairScanResult scan, int concurrent, bool thumbnail,
        IProgress<ScrapeEvent>? progress, CancellationToken token)
    {
        if (scan is not Snapshot snapshot || !snapshot.Authors.SelectMany(a => a.Targets.Select(t => t.Display)).SequenceEqual(scan.Files))
            throw new InvalidOperationException("清单已变更，请重新扫描。");
        if (concurrent is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(concurrent));
        var completed = 0;
        var repaired = 0;
        void Report(ScrapeEvent value) => progress?.Report(value);
        foreach (var warning in scan.Warnings) Report(ScrapeEvent.Log(warning, LogLevel.Warning));
        foreach (var author in snapshot.Authors)
        {
            token.ThrowIfCancellationRequested();
            if (author.Targets.Count == 0) continue;
            var before = completed;
            try
            {
                var root = author.Root;
                var doc = author.Document;
                var path = ArchivePath.Child(root, "download_progress.json");
                await using var lease = new FileStream(ArchivePath.Child(root, ".download.lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                if (File.GetLastWriteTimeUtc(path) != author.ProgressTime)
                    throw new IOException("进度已变更，请重新扫描。");
                var transfer = new AttachmentTransfer(apiClient, downloader, settingsStore, doc.Config.Domain, Report);
                var affected = author.Targets.Select(t => t.Post).DistinctBy(p => p.Metadata.Key).ToArray();
                foreach (var post in affected) doc.Records.Remove(post.Metadata.Key);
                var session = doc.Session;
                doc.Session = Guid.Empty;
                foreach (var target in author.Targets) target.File.NeedsRetry = true;
                await progressStore.SaveAsync(path, doc, token);
                ProgressStore.Cleanup(path, session);
                try
                {
                    await Parallel.ForEachAsync(author.Targets, new ParallelOptions { MaxDegreeOfParallelism = concurrent, CancellationToken = token },
                        async (target, ct) =>
                        {
                            var info = new FileInfo(ArchivePath.FilePath(root, target.Post, target.File));
                            var preview = thumbnail && snapshot.Mode == RepairScanMode.Missing && KemonoRules.IsImageFile(info.Name);
                            if (info.Exists == target.Display.IsMissing || info.Exists &&
                                (info.Length != target.Display.Size || info.LastWriteTimeUtc != target.Modified))
                                Report(ScrapeEvent.Log($"文件已变更，请重新扫描：{info.FullName}", LogLevel.Warning));
                            else if (await transfer.DownloadAsync(root, target.Post, target.File, preview, ct))
                                Interlocked.Increment(ref repaired);
                            Report(ScrapeEvent.Progress(Interlocked.Increment(ref completed), scan.Files.Count, Volatile.Read(ref repaired), info.Name));
                        });
                }
                finally
                {
                    foreach (var post in affected)
                        if (post.Files.Where(f => !f.Retired).All(f => !f.NeedsRetry && ArchiveIndex.Present(ArchivePath.FilePath(root, post, f), f)))
                            ArchiveIndex.Complete(doc, post);
                    await progressStore.SaveAsync(path, doc, CancellationToken.None);
                }
            }
            catch (Exception e) when (snapshot.Authors.Length > 1 && e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                completed = before + author.Targets.Count;
                Report(ScrapeEvent.Log($"跳过 {author.Root}：{e.Message}", LogLevel.Warning));
            }
        }
        return new RepairResult(scan.Files.Count, repaired, scan.Files.Count - repaired, snapshot.Authors.Length);
    }
}
