using System.Collections.Concurrent;
using System.Text.Json;
using KemonoDownloader.Core;

namespace KemonoDownloader.Infrastructure;

// One resolver per page or repair batch. Only one detail request per post.
internal sealed class AttachmentTransfer(IKemonoApiClient api, IFileDownloader downloader, ISettingsStore settings,
    string domain, Action<ScrapeEvent> report)
{
    private readonly ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<KemonoPreview>>>> _details = new();

    private async Task<IReadOnlyList<KemonoPreview>> PreviewsAsync(ArchivedPost post, CancellationToken token)
    {
        var detail = await api.GetPostDetailAsync(domain, post.Service, post.User, post.Metadata.PostId, token);
        return detail.Value?.Previews ?? [];
    }

    private async Task<Uri> PreviewAsync(ArchivedPost post, ArchiveFile file, CancellationToken token)
    {
        if (domain.Equals("pawchive.pw", StringComparison.OrdinalIgnoreCase))
            return KemonoRules.BuildThumbnailUri(file.Attachment, domain);
        var previews = await _details.GetOrAdd(post.Metadata.PostId,
            _ => new Lazy<Task<IReadOnlyList<KemonoPreview>>>(() => PreviewsAsync(post, token))).Value;
        var matches = previews.Where(p => p is not null && string.Equals(p.Type, "thumbnail", StringComparison.OrdinalIgnoreCase)
            && p.Name == file.Attachment.Name && !string.IsNullOrWhiteSpace(p.Path)).ToArray();
        var sameName = post.Files.Where(f => !f.Retired && f.Attachment.Name == file.Attachment.Name).ToArray();
        var preview = matches.Length == 1 && sameName.Length == 1 ? matches[0]
            : matches.FirstOrDefault(p => p.Path == file.Attachment.Path);
        if (preview is null) throw new IOException("缺少可明确匹配的缩略图。");
        return KemonoRules.BuildThumbnailUri(file.Attachment with { Path = preview.Path }, domain);
    }

    public async Task<bool> DownloadAsync(string root, ArchivedPost post, ArchiveFile file, bool preview, CancellationToken token)
    {
        try
        {
            var path = ArchivePath.FilePath(root, post, file);
            var uri = preview ? await PreviewAsync(post, file, token) : KemonoRules.BuildDownloadUri(file.Attachment, domain);
            KemonoRules.ValidateSource(uri, domain);
            var result = await downloader.DownloadAsync(uri, domain, path, KemonoRules.GetDownloadTimeout(path, settings.Current), true, token);
            var info = new FileInfo(path);
            if (!result.Success || !info.Exists || info.Length == 0) throw new IOException("下载未生成有效文件。");
            file.Length = info.Length;
            file.Quality = preview ? FileQuality.Preview : FileQuality.Original;
            file.NeedsRetry = false;
            return true;
        }
        catch (Exception e) when (!token.IsCancellationRequested &&
            e is HttpRequestException or IOException or UnauthorizedAccessException or JsonException or
                ArgumentException or FormatException or OperationCanceledException)
        {
            file.NeedsRetry = true;
            report(ScrapeEvent.Log($"失败 {post.Metadata.FolderName}/{file.Name}：{e.Message}", LogLevel.Warning));
            return false;
        }
    }
}
