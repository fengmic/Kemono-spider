using KemonoDownloader.Core;

namespace KemonoDownloader.Infrastructure;

internal sealed class DownloadTotals
{
    public int Completed;
    public int Skipped;
    public int Downloaded;
    public int Existing;
    public int Failed;
    public int Excluded;
    public int Processed;

    public ScrapeResult Result(int? missingOffset)
    {
        var status = Failed == 0 && missingOffset is null ? DownloadTaskStatus.Completed :
            Completed + Skipped + Existing + Downloaded == 0 ? DownloadTaskStatus.Failed : DownloadTaskStatus.Partial;
        var message = $"完成 {Completed} 篇，跳过 {Skipped} 篇，新下载 {Downloaded}，已有 {Existing}，未选 {Excluded}，失败 {Failed}" +
            (missingOffset is int offset ? $"，缺页偏移 {offset}" : "");
        return new ScrapeResult(status, Completed, Skipped, Downloaded, status == DownloadTaskStatus.Completed ? null : message,
            Existing, Failed, missingOffset, Excluded);
    }
}

// Only the current API page is admitted. Round-robin refill avoids one large post monopolizing all later slots.
internal sealed class DownloadScheduler(DownloadConfig config, string root, ProgressDocument document,
    DownloadTotals totals, Action<ScrapeEvent> report, Func<int> concurrency, Func<Task> changed)
{
    private sealed class Plan(ArchivedPost post)
    {
        public ArchivedPost Post { get; } = post;
        public Queue<ArchiveFile> Pending { get; } = new();
        public int Active;
        public bool Failed;
        public bool Excluded;
        public bool Unchanged = true;
    }

    public async Task RunPageAsync(ArchivedPost[] page, AttachmentTransfer transfer, CancellationToken cancellationToken)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = source.Token;
        var ready = new Queue<Plan>();
        var pending = new Queue<Plan>();
        var running = new Dictionary<Task<bool>, Queue<Plan>>();
        var active = 0;
        // Unknown total until pagination ends. Reserve the final step for a verified end of collection.
        var total = config.Mode == DownloadMode.SinglePost ? 1 : config.Limit > 0 ? config.Limit : totals.Processed + page.Length + 1;

        void Finish(Plan plan)
        {
            if (!plan.Failed && !plan.Excluded)
            {
                ArchiveIndex.Complete(document, plan.Post);
                if (plan.Unchanged && plan.Post.Files.Any(f => !f.Retired)) totals.Skipped++;
                else totals.Completed++;
            }
            report(ScrapeEvent.Progress(++totals.Processed, total, totals.Downloaded, plan.Post.Metadata.FolderName));
        }

        foreach (var post in page)
        {
            token.ThrowIfCancellationRequested();
            var plan = new Plan(post);
            document.Records.Remove(post.Metadata.Key);
            foreach (var file in post.Files.Where(f => !f.Retired))
            {
                var path = ArchivePath.FilePath(root, post, file);
                if (config.UseThumbnail && !KemonoRules.IsImageFile(path))
                {
                    totals.Excluded++;
                    plan.Excluded = true;
                    report(ScrapeEvent.Log($"缩略图模式跳过非图片：{post.Metadata.FolderName}/{file.Name}"));
                    continue;
                }
                var hasFile = ArchiveIndex.Present(path, file);
                var protectOriginal = config.UseThumbnail && file.Quality != FileQuality.Preview &&
                    File.Exists(path) && new FileInfo(path).Length > 0;
                var suitable = config.UseThumbnail || file.Quality != FileQuality.Preview;
                if (protectOriginal || (hasFile && config.SkipExisting && !file.NeedsRetry && suitable))
                {
                    totals.Existing++;
                    continue;
                }
                plan.Unchanged = false;
                plan.Pending.Enqueue(file);
            }
            if (plan.Pending.Count == 0) Finish(plan);
            else pending.Enqueue(plan);
        }

        try
        {
            Task admission = Task.CompletedTask;
            var initial = 0;
            while (ready.Count + active + pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                while (admission.IsCompleted && pending.TryDequeue(out var plan))
                {
                    ready.Enqueue(plan);
                    initial += plan.Pending.Count;
                    if (initial >= config.Concurrent && pending.Count > 0 && config.BatchDelayMs > 0)
                        admission = Task.Delay(config.BatchDelayMs, token);
                }
                var signal = changed();
                while (active < concurrency() && ready.TryDequeue(out var plan))
                {
                    token.ThrowIfCancellationRequested();
                    var file = plan.Pending.Dequeue();
                    if (plan.Pending.Count > 0) ready.Enqueue(plan);
                    plan.Active++;
                    active++;
                    report(ScrapeEvent.Progress(totals.Processed, total, totals.Downloaded, $"{plan.Post.Metadata.FolderName}/{file.Name}"));
                    var task = transfer.DownloadAsync(root, plan.Post, file, config.UseThumbnail, token);
                    // Synchronously completed Task<bool> instances can be shared by the runtime.
                    if (!running.TryGetValue(task, out var owners)) running[task] = owners = new();
                    owners.Enqueue(plan);
                }

                var wait = new List<Task>(running.Keys);
                if (pending.Count > 0) wait.Add(admission);
                if (ready.Count > 0) wait.Add(signal);
                var finished = await Task.WhenAny(wait);
                if (finished is not Task<bool> done || !running.TryGetValue(done, out var queue)) continue;
                var owner = queue.Dequeue();
                if (queue.Count == 0) running.Remove(done);
                active--;
                owner.Active--;
                if (await done) totals.Downloaded++;
                else { owner.Failed = true; totals.Failed++; }
                if (owner.Active == 0 && owner.Pending.Count == 0) Finish(owner);
            }
        }
        finally
        {
            source.Cancel();
            try { await Task.WhenAll(running.Keys); }
            catch (Exception) when (source.IsCancellationRequested) { /* Preserve the original error after draining siblings. */ }
        }
    }
}
