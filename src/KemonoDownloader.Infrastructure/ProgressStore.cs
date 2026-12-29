using System.Text.Json;
using KemonoDownloader.Core;

namespace KemonoDownloader.Infrastructure;

public sealed class ProgressStore : IProgressStore
{
    public Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(File.Exists(path));

    public async Task<ProgressDocument> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("进度根节点必须是对象。");
            if (!root.TryGetProperty("schema_version", out var schema))
                throw new LegacyProgressFormatException($"{path} 来自旧 Electron 版本，请创建新任务。");
            if (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) ||
                version is not (2 or ProgressDocument.CurrentSchemaVersion)) throw new JsonException("进度版本无效。");
            if (!root.TryGetProperty("config", out _) || !root.TryGetProperty("records", out _))
                throw new JsonException("进度缺少配置或记录。");
            var doc = root.Deserialize<ProgressDocument>(JsonDefaults.Options)!;
            if (doc.Config is null || doc.Records is null || doc.Archive is null || doc.SingleTasks is null ||
                doc.Records.Values.Any(r => r is null) || doc.SingleTasks.Values.Any(c => c is null || c.Mode != DownloadMode.SinglePost))
                throw new JsonException("进度字段不能为空。");
            KemonoRules.Validate(doc.Config);
            KemonoRules.RequireId(doc.Config.Service);
            KemonoRules.RequireId(doc.Config.Username);
            foreach (var config in doc.SingleTasks.Values)
            {
                KemonoRules.Validate(config);
                if (config.Username != doc.Config.Username || config.Service != doc.Config.Service)
                    throw new JsonException("单篇任务归属不符。");
            }
            if (doc.Session != Guid.Empty)
            {
                var dir = JournalPath(path, doc.Session);
                if (Directory.Exists(dir))
                {
                    foreach (var file in Directory.EnumerateFiles(dir, "*.json").Order(StringComparer.Ordinal))
                    {
                        await using var page = File.OpenRead(ArchivePath.Child(dir, Path.GetFileName(file)));
                        var changes = await JsonSerializer.DeserializeAsync<Change[]>(page, JsonDefaults.Options, cancellationToken);
                        foreach (var change in changes ?? throw new JsonException("空检查点"))
                        {
                            if (change?.Post?.Metadata?.PostId is not { Length: > 0 } id) throw new JsonException("检查点无效。");
                            doc.Archive[id] = change.Post;
                            if (change.Record is null) doc.Records.Remove(id);
                            else doc.Records[id] = change.Record;
                        }
                    }
                }
            }
            return doc;
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            throw new InvalidProgressFormatException($"无法读取进度 {path}：{error.Message}", error);
        }
    }

    private sealed record Change(ArchivedPost Post, ProgressRecord? Record);
    private static string JournalPath(string path, Guid id) =>
        ArchivePath.Child(Path.GetDirectoryName(path)!, $".checkpoints-{id:N}");

    internal static Task CheckpointAsync(string path, ProgressDocument doc, int offset,
        IEnumerable<ArchivedPost> posts, CancellationToken token)
    {
        var changes = posts.Select(p => new Change(p, doc.Records.GetValueOrDefault(p.Metadata.Key))).ToArray();
        return ArchivePath.SaveAsync(ArchivePath.Child(JournalPath(path, doc.Session), $"{offset:D10}.json"), changes, token);
    }

    public async Task SaveAsync(string path, ProgressDocument document, CancellationToken cancellationToken = default)
    {
        if (document.SchemaVersion == 2 && File.Exists(path))
        {
            File.Copy(path, $"{path}.{Guid.NewGuid():N}.v2.bak");
            document.SchemaVersion = ProgressDocument.CurrentSchemaVersion;
        }
        await ArchivePath.SaveAsync(path, document, cancellationToken);
    }

    internal static void Cleanup(string path, Guid id)
    {
        if (id == Guid.Empty) return;
        try
        {
            var dir = JournalPath(path, id);
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
                if (Path.GetFileNameWithoutExtension(file) is { Length: 10 } name && name.All(char.IsAsciiDigit))
                    File.Delete(file);
            Directory.Delete(dir, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Unreferenced after commit. */ }
    }
}
