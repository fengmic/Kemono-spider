using KemonoDownloader.Core;
using System.IO;

namespace KemonoDownloader.Wpf.ViewModels;

public sealed class MissingFilesViewModel : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    public MissingFilesViewModel(RepairScanResult scan, IReadOnlyList<RepairFile>? selected = null)
    {
        _groups = scan.Files
            .GroupBy(file => $"{file.AuthorBasePath}|{(string.IsNullOrWhiteSpace(file.PostKey) ? file.PostFolderName : file.PostKey)}", StringComparer.OrdinalIgnoreCase)
            .Select(group => new MissingPostGroupViewModel(group.ToArray()))
            .OrderByDescending(group => group.PostDate, StringComparer.Ordinal)
            .ThenBy(group => group.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Groups = _groups;
        _all = _groups.SelectMany(g => g.Files).ToArray();
        var set = selected?.ToHashSet();
        foreach (var item in _all)
        {
            item.Marked = set == null || set.Contains(item.File);
            if (item.Marked) _count++;
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(MissingFileViewModel.Marked)) return;
                _count += item.Marked ? 1 : -1;
                if (!_bulk) OnPropertyChanged(nameof(Summary));
            };
        }
        HasMissingFiles = scan.Files.Count > 0;
    }

    private readonly MissingFileViewModel[] _all;
    private readonly IReadOnlyList<MissingPostGroupViewModel> _groups;
    private int _count;
    private bool _bulk;
    public IReadOnlyList<MissingPostGroupViewModel> Groups { get; private set; }
    public string Summary => $"已选 {_count} / {_all.Length} 个文件 · 当前 {Groups.Count} 个作品";
    public RepairFile[] Selected => _all.Where(x => x.Marked).Select(x => x.File).ToArray();

    public void Filter(string text)
    {
        var query = text.Trim();
        Groups = query.Length == 0 ? _groups : _groups.Select(group => group.Filter(query))
            .Where(group => group.Files.Count != 0).ToArray();
        OnPropertyChanged(nameof(Groups));
        OnPropertyChanged(nameof(Summary));
    }

    public void MarkVisible(bool state)
    {
        _bulk = true;
        foreach (var file in Groups.SelectMany(g => g.Files)) file.Marked = state;
        _bulk = false;
        OnPropertyChanged(nameof(Summary));
    }
    public bool HasMissingFiles { get; }
}

public sealed class MissingPostGroupViewModel
{
    public MissingPostGroupViewModel(IReadOnlyList<RepairFile> files)
    {
        var first = files[0];
        Title = string.IsNullOrWhiteSpace(first.PostTitle) ? "未命名作品" : first.PostTitle;
        PostDate = first.PostDate;
        Subtitle = BuildSubtitle(first);
        Files = files
            .OrderBy(file => GetSequence(file.Name))
            .ThenBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .Select(file => new MissingFileViewModel(file))
            .ToArray();
    }

    private MissingPostGroupViewModel(MissingPostGroupViewModel group, MissingFileViewModel[] files)
    {
        Title = group.Title;
        PostDate = group.PostDate;
        Subtitle = group.Subtitle;
        Files = files;
        Expanded = true;
    }

    public MissingPostGroupViewModel Filter(string term)
    {
        bool Matches(string s) => s.Contains(term, StringComparison.OrdinalIgnoreCase);
        var all = Matches(Title) || Matches(Subtitle);
        return new(this, Files.Where(x => all || Matches(x.OriginalName) || Matches(x.Name) || Matches(x.Path)).ToArray());
    }

    public bool Expanded { get; set; }
    public string Title { get; }
    public string PostDate { get; }
    public string Subtitle { get; }
    public IReadOnlyList<MissingFileViewModel> Files { get; }
    public string CountText => $"缺失 {Files.Count} 个";

    private static string BuildSubtitle(RepairFile file)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(file.AuthorName)) parts.Add(file.AuthorName);
        if (!string.IsNullOrWhiteSpace(file.PostDate)) parts.Add(file.PostDate);
        if (!string.IsNullOrWhiteSpace(file.PostId)) parts.Add($"作品 ID {file.PostId}");
        return string.Join(" · ", parts);
    }

    private static int GetSequence(string filename) =>
        int.TryParse(Path.GetFileNameWithoutExtension(filename), out var sequence) ? sequence : int.MaxValue;
}

public sealed partial class MissingFileViewModel : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private bool _marked;
    public RepairFile File { get; }
    public MissingFileViewModel(RepairFile file)
    {
        File = file;
        Name = file.Name;
        OriginalName = string.IsNullOrWhiteSpace(file.OriginalName) ? "未提供原始文件名" : file.OriginalName;
        Status = file.IsMissing ? "本地文件不存在" : "本地文件为零字节";
        Path = file.Path;
    }

    public string Name { get; }
    public string OriginalName { get; }
    public string Status { get; }
    public string Path { get; }
}
