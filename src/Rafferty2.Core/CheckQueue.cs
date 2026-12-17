namespace Rafferty2.Core;

/// <summary>
/// Keeps track of which services are being checked. Switching an alt restarts the engine, so a
/// check running at that moment is dropped and its services are checked again with the new alt.
/// Quick repeated switches end in one check of everything they touched.
/// </summary>
internal sealed class CheckQueue
{
    public sealed class Run(IReadOnlyList<string> ids)
    {
        internal CancellationTokenSource Source { get; } = new();
        public IReadOnlyList<string> Ids { get; } = ids;
        public CancellationToken Token => Source.Token;
    }

    private readonly Lock _lock = new();
    private readonly HashSet<string> _waiting = new(StringComparer.Ordinal);
    private Run? _current;
    private int _ticket;

    /// <summary>Ids of the services being checked right now.</summary>
    public IReadOnlyList<string> Running { get { lock (_lock) return _current?.Ids ?? []; } }

    public bool IsCurrent(Run run) { lock (_lock) return ReferenceEquals(_current, run); }

    public Run Begin(IReadOnlyList<string> ids)
    {
        lock (_lock)
        {
            _current?.Source.Cancel();
            return _current = new Run(ids);
        }
    }

    /// <summary>Returns false when a newer check has already taken over.</summary>
    public bool End(Run run)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_current, run)) return false;
            _current = null;
            return true;
        }
    }

    /// <summary>Drops the running check; its services wait for the next one.</summary>
    public void Interrupt()
    {
        lock (_lock)
        {
            _ticket++;
            if (_current is null) return;
            _waiting.UnionWith(_current.Ids);
            _current.Source.Cancel();
            _current = null;
        }
    }

    public int Schedule(IEnumerable<string> ids)
    {
        lock (_lock)
        {
            _waiting.UnionWith(ids);
            return ++_ticket;
        }
    }

    /// <summary>Everything waiting, or null when a later call has taken over.</summary>
    public IReadOnlyCollection<string>? Take(int ticket)
    {
        lock (_lock)
        {
            if (ticket != _ticket) return null;
            if (_current is not null) _waiting.UnionWith(_current.Ids);
            var ids = _waiting.ToArray();
            _waiting.Clear();
            return ids;
        }
    }
}
