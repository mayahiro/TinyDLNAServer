namespace TinyDLNAServer;

// Each configuration has its own watchers. Publishing and scanning use separate locks.
internal sealed class ScanSession : IDisposable
{
    private readonly Lock _sync = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly Timer _timer;
    private readonly SharedRoot[] _roots;
    private readonly MediaSettings _settings;
    private readonly Func<CancellationToken, Task> _scan;
    private readonly ServerLog _log;
    private long? _firstChange;
    private bool _dirty, _rebuild, _running, _disposed;

    internal ScanSession(SharedRoot[] roots, MediaSettings settings, Func<CancellationToken, Task> scan, ServerLog log)
    {
        (_roots, _settings, _scan, _log) = (roots, settings, scan, log);
        _timer = new Timer(_ => Request(), null, Timeout.Infinite, Timeout.Infinite);
    }

    internal void Request(bool rebuild = false)
    {
        lock (_sync)
        {
            if (_disposed) return;
            _rebuild |= rebuild;
            _firstChange = null;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            if (_running) { _dirty = true; return; }
            _running = true;
            _ = Task.Run(RunAsync);
        }
    }

    internal void Changed()
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (_running) { _dirty = true; return; }
            var now = Environment.TickCount64;
            _firstChange ??= now;
            _timer.Change(Math.Clamp(15000 - (now - _firstChange.Value), 0, 3000), Timeout.Infinite);
        }
    }

    internal void Overflow() => Request(rebuild: true);

    private async Task RunAsync()
    {
        while (true)
        {
            bool rebuild;
            lock (_sync)
            {
                if (_disposed) { _stop.Dispose(); return; }
                rebuild = _rebuild;
                _rebuild = _dirty = false;
            }
            try
            {
                if (rebuild) Watch();
                await _scan(_stop.Token);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception ex) { _log.Write($"再走査に失敗しました {ex.Message}", Level.Error); }
            lock (_sync)
            {
                if (_dirty && !_disposed) continue;
                _running = false;
                if (_disposed) _stop.Dispose();
                return;
            }
        }
    }

    private void Watch()
    {
        ClearWatchers();
        if (!_settings.WatchFileSystem) return;
        foreach (var root in _roots)
        {
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(root.Path)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.Size |
                                   NotifyFilters.LastWrite
                };
                watcher.Created += OnChange;
                watcher.Deleted += OnChange;
                watcher.Changed += OnChange;
                watcher.Renamed += OnChange;
                watcher.Error += (_, _) => Overflow();
                watcher.EnableRaisingEvents = true;
                lock (_sync)
                {
                    if (_disposed) return;
                    _watchers.Add(watcher);
                    watcher = null;
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                _log.Write($"共有の監視を開始できません {ex.Message}", Level.Warning);
            }
            finally { watcher?.Dispose(); }
        }
    }

    private void OnChange(object sender, FileSystemEventArgs args) => Changed();

    private void ClearWatchers()
    {
        FileSystemWatcher[] old;
        lock (_sync)
        {
            old = [.. _watchers];
            _watchers.Clear();
        }
        foreach (var watcher in old) watcher.Dispose();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
            _stop.Cancel();
            if (!_running) _stop.Dispose();
        }
        ClearWatchers();
    }
}
