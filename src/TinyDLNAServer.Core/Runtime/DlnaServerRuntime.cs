using System.Net.Sockets;

namespace TinyDLNAServer;

internal enum ServerState { Starting, Running, Degraded, WaitingForNetwork, Reloading, Error, Stopping, Stopped }
internal readonly record struct ServerUpdate(string Text, string? Notice, bool StartupError);

internal sealed class DlnaServerRuntime
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _scanning = new(1, 1);
    private readonly IFileBoundaryVerifier _boundary;
    private readonly ICatalogScanner _scanner;
    private readonly Func<NetworkSettings, Binding[]> _select;
    private readonly Func<HostContext, Task<IAsyncDisposable>> _listen;
    private readonly ServerLog _log;
    private readonly Action<ServerUpdate> _update;
    private readonly Timer _debounce;
    private readonly Lock _networkLock = new();
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, CancellationTokenSource> _streams = new();
    private volatile Publication _publication = new(MediaCatalogSnapshot.Empty, CancellationToken.None);
    private CancellationTokenSource _generation = new();
    private CancellationTokenSource _network = new();
    private volatile ServerState _state = ServerState.Stopped;
    private IAsyncDisposable? _host;
    private Settings? _settings;
    private SharedRoot[] _roots = [];
    private Binding[] _bindings = [];
    private volatile ScanSession? _session;
    private long _configGeneration;
    private int _shutdown;
    private int _boot = (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() & int.MaxValue);
    private int _configId;

    internal DlnaServerRuntime(IFileBoundaryVerifier boundary, Func<NetworkSettings, Binding[]> select,
        ServerLog log, Action<ServerUpdate> update, ICatalogScanner? scanner = null,
        Func<HostContext, Task<IAsyncDisposable>>? listen = null)
    {
        _boundary = boundary;
        _select = select;
        _log = log;
        _update = update;
        _scanner = scanner ?? new CatalogScanner(boundary, log);
        _listen = listen ?? (ctx => HttpHost.StartAsync(ctx));
        _debounce = new Timer(state => _ = HandleNetworkChangeAsync(), null, Timeout.Infinite, Timeout.Infinite);
    }

    internal ServerState State => _state;
    internal Publication Current => _publication;
    internal void Rescan() => _session?.Request(rebuild: true);
    internal Task StartAsync() => ReloadConfigAsync(() => Settings.Load(Settings.FileName));
    internal Task ReloadConfigAsync() => ReloadConfigAsync(() => Settings.Load(Settings.FileName));

    internal void NetworkChanged()
    {
        lock (_networkLock)
        {
            if (_shutdown != 0) return;
            _network.Cancel();
            _debounce.Change(2000, Timeout.Infinite);
        }
    }

    internal async Task HandleNetworkChangeAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_shutdown != 0 || _settings is null || _state == ServerState.Error) return;
            await CloseHostAsync();
            ResetNetwork();
            await BindAsync(_settings, _select(_settings.Network));
            Report();
        }
        catch (Exception ex) { await FailAsync(ex); }
        finally { _lifecycle.Release(); }
    }

    internal async Task ReloadConfigAsync(Func<Settings> load)
    {
        await _lifecycle.WaitAsync();
        bool starting = _state == ServerState.Stopped;
        try
        {
            if (_shutdown != 0) return;
            var old = _settings;
            var oldState = _state;
            Settings next;
            (Share Share, string Path)[] resolved;
            try
            {
                next = load();
                resolved = Resolve(next);
            }
            catch (Exception ex)
            {
                if (old == null) _state = ServerState.Error;
                _log.Write($"設定の読み込みに失敗しました {ex.Message}", Level.Error);
                Report("設定を確認してください。読み込みに失敗しました", starting);
                return;
            }

            _state = old is null ? ServerState.Starting : ServerState.Reloading;
            _log.Configure(next.Logging);
            bool sameRoots = resolved.Length == _roots.Length && resolved.All(pair =>
                _roots.Any(r => r.Share.Id == pair.Share.Id && r.Path == pair.Path));
            bool sameMedia = sameRoots && old != null && old.Media.Extensions.SequenceEqual(next.Media.Extensions)
                && old.Media.HideEmptyFolders == next.Media.HideEmptyFolders;
            bool sameScope = old != null && old.Network.SameScope(next.Network);
            bool sameDevice = old != null && old.FriendlyName == next.FriendlyName &&
                old.ServerUuid == next.ServerUuid && old.Network.Port == next.Network.Port;
            bool keepHost = _host != null && sameScope && sameDevice && old!.Limits == next.Limits &&
                !_network.IsCancellationRequested;
            var oldBindings = _bindings;
            var oldRoots = _roots;
            bool rollback = _host != null && sameScope && sameMedia && !_network.IsCancellationRequested;

            _settings = next;
            ReplaceCatalog(resolved, next.Media, sameMedia);
            if (keepHost)
            {
                _state = oldState;
                Report();
                return;
            }

            await CloseHostAsync();
            ResetNetwork();
            var selected = _select(next.Network);
            try
            {
                await BindAsync(next, selected);
            }
            catch (Exception ex) when (rollback && !_network.IsCancellationRequested &&
                selected.SequenceEqual(oldBindings) && _select(old!.Network).SequenceEqual(oldBindings))
            {
                _log.Write($"再起動失敗、以前の設定で再開します {ex.Message}", Level.Warning);
                _settings = old!;
                _log.Configure(old!.Logging);
                ReplaceCatalog(oldRoots.Select(r => (r.Share, r.Path)).ToArray(), old.Media, true);
                await BindAsync(old, oldBindings);
                Report("設定変更に失敗したため以前の設定で再開しました");
                return;
            }
            Report();
        }
        catch (Exception ex) { await FailAsync(ex, starting); }
        finally { _lifecycle.Release(); }
    }

    private (Share, string)[] Resolve(Settings config)
    {
        List<(Share, string)> result = [];
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var share in config.Shares)
        {
            var path = _boundary.ResolveDirectory(share.Path);
            if (path == null)
            {
                _log.Write($"共有を利用できません {share.Name}", Level.Warning);
                continue;
            }
            if (!paths.Add(path)) throw new InvalidDataException("共有先の実体が重複しています");
            result.Add((share, path));
        }
        return [.. result];
    }

    private void ReplaceCatalog((Share Share, string Path)[] resolved, MediaSettings media, bool keepSnapshot)
    {
        var version = ++_configGeneration;
        _generation.Cancel();
        _generation.Dispose();
        _generation = new();
        foreach (var root in _roots)
        {
            if (resolved.Any(p => p.Share.Id == root.Share.Id && p.Path == root.Path)) continue;
            var removed = _streams[root.Share.Id!];
            _streams.Remove(root.Share.Id!);
            removed.Cancel();
            removed.Dispose();
        }
        _roots = resolved.Select(p =>
        {
            if (!_streams.TryGetValue(p.Share.Id!, out var lifetime))
                _streams.Add(p.Share.Id!, lifetime = new());
            return new SharedRoot(p.Share, p.Path, lifetime.Token);
        }).ToArray();
        var previous = _publication.Snapshot;
        _publication = new Publication(keepSnapshot ? previous : MediaCatalogSnapshot.Empty.Following(previous),
            _generation.Token);
        _session?.Dispose();
        var roots = _roots;
        _session = new ScanSession(roots, media, ct => ScanAsync(version, roots, media, ct), _log);
        _session.Request(rebuild: true);
    }

    private async Task ScanAsync(long generation, SharedRoot[] roots, MediaSettings media, CancellationToken token)
    {
        await _scanning.WaitAsync(token);
        MediaCatalogSnapshot result;
        try { result = _scanner.Scan(roots, media, token); }
        finally { _scanning.Release(); }

        await _lifecycle.WaitAsync(token);
        try
        {
            if (_shutdown != 0 || generation != _configGeneration) return;
            _log.Sample("カタログ差し替え前");
            var updated = result.Following(_publication.Snapshot);
            _publication = new Publication(updated, _generation.Token);
            _log.Write($"カタログ更新完了 動画 {updated.Videos.Count} 件 UpdateID {updated.SystemUpdateId}");
            Report();
        }
        finally { _lifecycle.Release(); }
    }

    private async Task BindAsync(Settings settings, Binding[] selected)
    {
        bool retry = false;
        while (selected.Length > 0)
        {
            var token = _network.Token;
            token.ThrowIfCancellationRequested();
            _boot = _boot == int.MaxValue ? 1 : _boot + 1;
            _configId = _configId % 16777215 + 1;
            try
            {
                _host = await _listen(new HostContext(settings, selected, _boot, _configId,
                    () => _publication, _boundary, _log, token));
                _bindings = selected;
                _state = retry ? ServerState.Degraded : ServerState.Running;
                return;
            }
            catch (Exception ex) when (!retry && ex.GetBaseException() is SocketException
            { SocketErrorCode: SocketError.AddressNotAvailable })
            {
                retry = true;
                selected = _select(settings.Network);
            }
        }
        _state = ServerState.WaitingForNetwork;
    }

    private void Report(string? notice = null, bool starting = false)
    {
        string text = _state switch
        {
            ServerState.Running or ServerState.Degraded =>
                $"{(_state == ServerState.Running ? "稼働中" : "一部稼働")} - {_bindings[0].Address}:{_settings!.Network.Port} (動画 {_publication.Snapshot.Videos.Count} 件)",
            ServerState.WaitingForNetwork => "ネットワーク待機中 - 対象の接続がありません",
            ServerState.Error => "エラー - ログを確認してください",
            ServerState.Stopped => "停止中",
            _ => "準備中"
        };
        if (_bindings.Any(nic => !nic.CanMulticast)) text += " 自動検出制限あり";
        if (_state == ServerState.WaitingForNetwork) notice ??= text;
        _update(new ServerUpdate(text, notice, starting && _state == ServerState.Error));
    }

    private async Task FailAsync(Exception ex, bool starting = false)
    {
        await CloseHostAsync();
        _log.Write($"サーバー起動失敗 {ex.Message}", Level.Error);
        _state = ex is OperationCanceledException && _network.IsCancellationRequested
            ? ServerState.WaitingForNetwork : ServerState.Error;
        Report(_state == ServerState.Error ? "起動できません。設定とログを確認してください" : null, starting);
    }

    private void ResetNetwork()
    {
        lock (_networkLock)
        {
            _network.Dispose();
            _network = new();
        }
    }

    private async Task CloseHostAsync()
    {
        lock (_networkLock) _network.Cancel();
        var host = _host;
        _host = null;
        _bindings = [];
        if (host == null) return;
        try { await host.DisposeAsync(); }
        catch (Exception ex) { _log.Write($"サーバー停止処理でエラー {ex.Message}", Level.Error); }
    }

    internal async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _shutdown, 1) != 0) { await _stopped.Task; return; }
        await _lifecycle.WaitAsync();
        try
        {
            _state = ServerState.Stopping;
            _debounce.Dispose();
            _session?.Dispose();
            _session = null;
            _generation.Cancel();
            _generation.Dispose();
            foreach (var stream in _streams.Values) { stream.Cancel(); stream.Dispose(); }
            _streams.Clear();
            _publication = new(MediaCatalogSnapshot.Empty, new CancellationToken(true));
            await CloseHostAsync();
            _log.Sample("停止完了");
            _network.Dispose();
            _state = ServerState.Stopped;
        }
        finally
        {
            _lifecycle.Release();
            _stopped.TrySetResult();
        }
    }
}
