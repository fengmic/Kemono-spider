using KemonoDownloader.Core;

namespace KemonoDownloader.Wpf.ViewModels;

// Progress updates supersede one another. Logs and changes of state must retain their order.
internal sealed class TaskProgress(Action<ScrapeEvent> apply) : IProgress<ScrapeEvent>
{
    private readonly SynchronizationContext _context = SynchronizationContext.Current ?? new SynchronizationContext();
    private readonly object _gate = new();
    private readonly List<ScrapeEvent> _events = [];
    private bool _scheduled;

    public void Report(ScrapeEvent value)
    {
        lock (_gate)
        {
            if (value.Kind == ScrapeEventKind.Progress && _events.Count != 0 && _events[^1].Kind == value.Kind)
                _events[^1] = value;
            else _events.Add(value);
            if (_scheduled) return;
            _scheduled = true;
        }
        _context.Post(_ => Flush(), null);
    }

    public void Flush()
    {
        ScrapeEvent[] pending;
        lock (_gate)
        {
            pending = _events.ToArray();
            _events.Clear();
            _scheduled = false;
        }
        foreach (var item in pending) apply(item);
    }
}
