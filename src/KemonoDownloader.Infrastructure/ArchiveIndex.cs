using System.Text.Json;
using KemonoDownloader.Core;

namespace KemonoDownloader.Infrastructure;

internal static class ArchivePath
{
    public static string Child(string root, params string[] parts)
    {
        var current = Path.GetFullPath(root);
        foreach (var part in parts)
        {
            if (string.IsNullOrWhiteSpace(part) || part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                part.Length > 240 || part.TrimEnd('.', ' ') != part)
                throw new IOException($"非法目录或文件名：{part}");
            current = Path.Combine(current, part);
            if (File.Exists(current) || Directory.Exists(current))
            {
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"请先确认重定向路径：{current}");
            }
        }
        return current;
    }

    public static string FilePath(string root, ArchivedPost post, ArchiveFile file)
        => Child(root, "src", post.Metadata.FolderName, file.Name);

    public static async Task SaveAsync<T>(string path, T value, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                await JsonSerializer.SerializeAsync(stream, value, JsonDefaults.Options, token);
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

// A folder and an ordinal never change owners, even after a title edit or attachment reordering.
internal sealed class ArchiveIndex
{
    private readonly Dictionary<string, string> _folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly ProgressDocument _document;
    private readonly string _root;

    private ArchiveIndex(string root, ProgressDocument document)
    {
        _root = root;
        _document = document;
        foreach (var (id, post) in document.Archive)
        {
            if (post?.Metadata is null || string.IsNullOrWhiteSpace(post.Metadata.FolderName) || post.Files is null || post.Metadata.PostId != id ||
                post.Metadata.Key != id || !_folders.TryAdd(post.Metadata.FolderName, id) ||
                post.Files.Any(f => f?.Attachment is null || string.IsNullOrWhiteSpace(f.Attachment.Path) ||
                    string.IsNullOrWhiteSpace(f.Attachment.Name) || f.Index < 0 || f.Length < 0 || !Enum.IsDefined(f.Quality)) ||
                post.Files.DistinctBy(f => f.Index).Count() != post.Files.Count ||
                post.Files.DistinctBy(f => f.Attachment.Path).Count() != post.Files.Count)
                throw new InvalidProgressFormatException($"归档索引无效或目录冲突：{id}");
            if (post.User != document.Config.Username || post.Service != document.Config.Service)
                throw new InvalidProgressFormatException($"作品 {id} 归属不符。");
            KemonoRules.RequireId(id);
            ArchivePath.Child(root, "src", post.Metadata.FolderName);
        }
    }

    public static async Task<ArchiveIndex> OpenAsync(string root, ProgressDocument document, CancellationToken token)
    {
        var index = new ArchiveIndex(root, document);
        if (document.Indexed) return index;
        var json = ArchivePath.Child(root, "json");
        // Import legacy pages once. The newest snapshot wins for each post ID.
        var posts = new Dictionary<string, KemonoPost>();
        foreach (var path in Directory.EnumerateFiles(json, "*.json").OrderBy(File.GetLastWriteTimeUtc).ThenBy(p => p, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await using var stream = File.OpenRead(ArchivePath.Child(json, Path.GetFileName(path)));
                using var data = await JsonDocument.ParseAsync(stream, cancellationToken: token);
                if (data.RootElement.ValueKind == JsonValueKind.Array)
                    foreach (var item in data.RootElement.EnumerateArray()) Read(item);
                else Read(data.RootElement);

                void Read(JsonElement element)
                {
                    var post = element.Deserialize<KemonoPost>(JsonDefaults.Options) ?? throw new JsonException();
                    KemonoRules.GetPostMetadata(post);
                    posts[post.Id] = post;
                }
            }
            catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
            {
                throw new InvalidProgressFormatException($"无法解析 {path}：{e.Message}", e);
            }
        }
        foreach (var post in posts.Values)
        {
            var oldKey = KemonoRules.GetPostMetadata(post).Key;
            var archived = index.Map(post, true);
            if (document.Records.Remove(oldKey, out var record)) document.Records[post.Id] = record;
            foreach (var file in archived.Files)
            {
                var path = ArchivePath.FilePath(root, archived, file);
                if (!File.Exists(path)) continue;
                file.Length = new FileInfo(path).Length;
                file.Quality = document.Config.UseThumbnail ? FileQuality.Preview : FileQuality.Unknown;
            }
        }
        document.Indexed = true;
        return index;
    }

    public ArchivedPost Map(KemonoPost post, bool legacy = false)
    {
        var meta = KemonoRules.GetPostMetadata(post);
        var config = _document.Config;
        if ((!string.IsNullOrEmpty(post.User) && post.User != config.Username) ||
            (!string.IsNullOrEmpty(post.Service) && post.Service != config.Service))
            throw new InvalidProgressFormatException($"作品 {post.Id} 的作者与此目录不匹配。");
        _document.Archive.TryGetValue(post.Id, out var previous);
        var folder = previous?.Metadata.FolderName ?? meta.FolderName;
        if (previous is null)
        {
            var occupied = _folders.ContainsKey(folder);
            if (legacy && occupied) throw new InvalidProgressFormatException($"旧作品目录归属冲突，请先核对：{folder}");
            if (occupied || (!legacy && Directory.Exists(ArchivePath.Child(_root, "src", folder))))
            {
                var suffix = $" [{post.Id}]";
                folder = meta.FolderName[..Math.Min(meta.FolderName.Length, 230 - suffix.Length)] + suffix;
                if (_folders.ContainsKey(folder) || Directory.Exists(ArchivePath.Child(_root, "src", folder)))
                    throw new IOException($"目标目录已存在，请核对归属：{folder}");
            }
            _folders.Add(folder, post.Id);
        }
        var files = previous?.Files ?? [];
        var byPath = files.ToDictionary(f => f.Attachment.Path, StringComparer.Ordinal);
        var next = files.Count == 0 ? 0 : checked(files.Max(f => f.Index) + 1);
        foreach (var file in files) file.Retired = true;
        var tasks = KemonoRules.GetDownloadTasks(post);
        if (legacy && tasks.DistinctBy(t => t.Attachment.Name).Count() != tasks.Count)
            throw new InvalidProgressFormatException($"旧作品 {post.Id} 有同名附件，请先核对文件序号。");
        foreach (var (attachment, _) in tasks)
        {
            if (byPath.TryGetValue(attachment.Path, out var known)) known.Retired = false;
            else files.Add(new ArchiveFile(attachment, next++));
        }
        var mapped = new ArchivedPost(meta with { Key = post.Id, FolderName = folder }, config.Service, config.Username, files);
        _document.Archive[post.Id] = mapped;
        return mapped;
    }

    public static bool Present(string path, ArchiveFile file)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length > 0 && (file.Length == 0 || info.Length == file.Length);
    }

    public static void Complete(ProgressDocument document, ArchivedPost post)
    {
        var count = post.Files.Count(f => !f.Retired);
        var m = post.Metadata;
        document.Records[m.Key] = new ProgressRecord
        {
            PostId = m.PostId, PostTitle = m.PostTitle, PostDate = m.PostDate,
            AttachmentsCount = count, DownloadedAttachments = count, CompletedTime = DateTimeOffset.UtcNow
        };
    }
}
