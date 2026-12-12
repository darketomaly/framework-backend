namespace framework_backend;

public sealed class NotesAssetWorkLimiter
{
    private readonly object _gate = new();
    private readonly Dictionary<(long Actor, bool Write), int> _actors = [];
    private int _reads;
    private int _writes;
    private readonly NotesAssetOptions _options;

    public NotesAssetWorkLimiter(NotesAssetOptions options) => _options = options;

    public IDisposable Enter(long actor, bool write)
    {
        lock (_gate)
        {
            var count = _actors.GetValueOrDefault((actor, write));
            if ((write ? _writes : _reads) >= (write ? _options.MaxConcurrentWrites : _options.MaxConcurrentReads) ||
                count >= (write ? _options.MaxWritesPerActor : _options.MaxReadsPerActor))
                throw new NotesAssetException("asset_busy", "Too many simultaneous asset operations. Retry shortly.", 429);
            _actors[(actor, write)] = count + 1;
            if (write) _writes++;
            else _reads++;
        }
        return new Lease(this, actor, write);
    }

    private sealed class Lease(NotesAssetWorkLimiter owner, long actor, bool write) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (owner._gate)
            {
                var count = owner._actors[(actor, write)] - 1;
                if (count == 0) owner._actors.Remove((actor, write));
                else owner._actors[(actor, write)] = count;
                if (write) owner._writes--;
                else owner._reads--;
            }
        }
    }
}
