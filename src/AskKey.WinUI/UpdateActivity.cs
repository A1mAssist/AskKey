namespace AskKeyApp;

/// <summary>Serializes the final update handoff against new requests and authentication.</summary>
internal sealed class UpdateActivity
{
    private readonly object _gate = new();
    private int _active;
    private bool _installing;

    public IDisposable? TryEnter()
    {
        lock (_gate)
        {
            if (_installing) return null;
            _active++;
            return new Lease(() => { lock (_gate) _active--; });
        }
    }

    public IDisposable Enter() => TryEnter()
        ?? throw new InvalidOperationException("Ask Key is restarting to install an update. Try again after it opens.");

    public IDisposable? TryBeginInstall(Func<bool> hasPendingWork)
    {
        lock (_gate)
        {
            if (_installing || _active != 0 || hasPendingWork()) return null;
            _installing = true;
            return new Lease(() => { lock (_gate) _installing = false; });
        }
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
