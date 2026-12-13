using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Http.Features;

namespace TinyDLNAServer.Tests;

internal static partial class Tests
{
    private sealed class Lifetime : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }
        internal bool Aborted;
        public void Abort() => Aborted = true;
    }

    private sealed class GateStream : MemoryStream
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int LargestWrite;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken token = default)
        {
            LargestWrite = Math.Max(LargestWrite, data.Length);
            Entered.TrySetResult();
            await Resume.Task.WaitAsync(token);
            await base.WriteAsync(data, token);
        }
    }

    private static async Task Ranges()
    {
        var config = Config(Folder("data"));
        var snapshot = Scan(config);
        var app = new HttpDispatcher(Host(config, snapshot));
        var path = $"/media/{snapshot.Videos.Keys.Single()}.mp4";
        foreach (var (range, status, body) in new[]
        {
            ("bytes=3-4", 206, "34"), ("bytes=0-999", 206, "0123456789"), ("bytes=8-", 206, "89"),
            ("bytes=-3", 206, "789"), ("bytes=-100", 206, "0123456789"), ("bytes=-0", 416, ""),
            ("bytes=10-", 416, ""), ("bytes=8-3", 200, "0123456789"), ("items=2-5", 200, "0123456789"),
            ("bytes=0-1,3-4", 200, "0123456789"), ("bytes=9223372036854775808-", 200, "0123456789")
        })
        {
            var req = Request(path);
            req.Request.Headers.Range = range;
            await app.DispatchAsync(req);
            Check(req.Response.StatusCode == status && req.Response.ContentLength == body.Length);
            Check(Encoding.ASCII.GetString(((MemoryStream)req.Response.Body).ToArray()) == body);
            if (status == 416) Check(req.Response.Headers.ContentRange == "bytes */10");
        }
        Check(ByteRange.Parse("bytes=0-1", 0).Status == 416);
        var head = Request(path, "HEAD");
        head.Request.Headers.Range = "bytes=1-3";
        await app.DispatchAsync(head);
        Check(head.Response.StatusCode == 200 && head.Response.ContentLength == 10 && head.Response.Body.Length == 0);
        foreach (var validator in new[] { head.Response.Headers.ETag.ToString(), head.Response.Headers.LastModified.ToString(), "other" })
        {
            var req = Request(path);
            req.Request.Headers.Range = "bytes=1-3";
            req.Request.Headers.IfRange = validator;
            await app.DispatchAsync(req);
            Check(req.Response.StatusCode == (validator == "other" ? 200 : 206));
        }
    }

    private static async Task Shrink()
    {
        var config = Config(Folder("data"));
        var snapshot = Scan(config);
        var video = snapshot.Videos.Values.Single();
        using (var file = File.OpenWrite(video.Path)) file.SetLength(4 * MediaSender.MaxChunkSize);
        string path = $"/media/{video.Id}.mp4";
        var sender = new MediaSender(1, Boundary, _log);
        var gate = new GateStream();
        var req = Request(path, output: gate);
        var lifetime = new Lifetime();
        req.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        var sending = sender.SendAsync(req, snapshot, path, default);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var full = Request(path);
        await sender.SendAsync(full, snapshot, path, default);
        Check(full.Response.StatusCode == 503);
        using (var truncate = new FileStream(video.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            truncate.SetLength(0);
        gate.Resume.SetResult();
        await sending.WaitAsync(TimeSpan.FromSeconds(2));
        Check(lifetime.Aborted && gate.Length < req.Response.ContentLength);
        using var exclusive = File.Open(video.Path, FileMode.Open, FileAccess.Read, FileShare.None);
    }

    private sealed class FakeHost : IAsyncDisposable
    {
        internal bool Stopped;
        public ValueTask DisposeAsync() { Stopped = true; return ValueTask.CompletedTask; }
    }

    private sealed class PausedScanner : ICatalogScanner
    {
        internal int Count;
        internal readonly ManualResetEventSlim Resume = new();
        internal readonly TaskCompletionSource Paused = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MediaCatalogSnapshot Scan(SharedRoot[] roots, MediaSettings media, CancellationToken token)
        {
            var result = new CatalogScanner(Boundary, _log).Scan(roots, media, token);
            if (Interlocked.Increment(ref Count) == 2)
            {
                Paused.SetResult();
                Check(Resume.Wait(TimeSpan.FromSeconds(5)));
            }
            return result;
        }
    }

    private static DlnaServerRuntime Runtime(ICatalogScanner? scanner = null, Func<NetworkSettings, Binding[]>? select = null,
        Func<HostContext, Task<IAsyncDisposable>>? listen = null) =>
        new(Boundary, select ?? (_ => [Local]), _log, _ => { }, scanner,
            listen ?? (_ => Task.FromResult<IAsyncDisposable>(new FakeHost())));

    private static async Task TrayBehavior()
    {
        var file = Path.Combine(_root, "Folder with spaces", "config.jsonc");
        var system = Path.Combine(_root, "System");
        foreach (int code in new[] { 33, 31, 5, 2, 0, 32 })
        {
            int calls = 0;
            nint result = TrayFiles.OpenConfiguration(file, system, (path, args) =>
            {
                if (++calls == 1)
                {
                    Check(path == file && args == null);
                    return code;
                }
                Check(path == Path.Combine(system, "notepad.exe") && args == $"\"{file}\"");
                return 42;
            });
            Check(code == 31 ? calls == 2 && result == 42 : calls == 1 && result == code);
        }
        Check(TrayFiles.OpenConfiguration(file, "relative", (_, args) => args == null ? 31 : 42) == 31);

        var updates = new System.Collections.Concurrent.ConcurrentQueue<ServerUpdate>();
        bool fail = false;
        var lan = new Binding(IPAddress.Parse("192.0.2.1"), 2, IPNetwork.Parse("192.0.2.0/24"), true);
        var runtime = new DlnaServerRuntime(Boundary, _ => [Local, lan], _log, updates.Enqueue,
            listen: _ => fail ? throw new IOException() : Task.FromResult<IAsyncDisposable>(new FakeHost()));
        try
        {
            await runtime.ReloadConfigAsync(() => throw new InvalidDataException());
            Check(updates.TryDequeue(out var first) && first.StartupError && first.Notice != null);
            await runtime.ReloadConfigAsync(() => throw new InvalidDataException());
            Check(updates.TryDequeue(out var retry) && !retry.StartupError && retry.Notice != null);
            await runtime.ReloadConfigAsync(() => Config());
            Check(updates.TryDequeue(out var running) && running.Text.Contains("自動検出制限あり"));
            await runtime.ReloadConfigAsync(() => throw new InvalidDataException());
            Check(runtime.State == ServerState.Running && updates.Any(u => u.Notice != null));
            fail = true;
            await runtime.HandleNetworkChangeAsync();
            Check(runtime.State == ServerState.Error && updates.Last().Notice != null);
            Check(updates.All(u => !u.StartupError));
        }
        finally { await runtime.StopAsync(); }
    }

    private static async Task Revocation()
    {
        var scanner = new PausedScanner();
        var runtime = Runtime(scanner);
        var gate = new GateStream();
        try
        {
            var share = Folder("a");
            var keep = Folder("keep");
            await runtime.ReloadConfigAsync(() => Config(share, keep));
            await Until(() => runtime.Current.Snapshot.Videos.Count == 2);
            var before = runtime.Current;
            var video = before.Snapshot.Videos.Values.Single(v => v.Root.Share.Name == "a");
            var other = before.Snapshot.Videos.Values.Single(v => v.Root.Share.Name == "keep");
            var path = $"/media/{video.Id}.mp4";
            var req = Request(path, output: gate);
            var life = new Lifetime();
            req.Features.Set<IHttpRequestLifetimeFeature>(life);
            var sending = new MediaSender(1, Boundary, _log).SendAsync(req, before.Snapshot, path, default);
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            runtime.Rescan();
            await scanner.Paused.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await runtime.ReloadConfigAsync(() => Config(keep)).WaitAsync(TimeSpan.FromSeconds(2));
            await sending.WaitAsync(TimeSpan.FromSeconds(2));
            Check(life.Aborted && video.Root.Revoked.IsCancellationRequested && before.Generation.IsCancellationRequested);
            Check(!other.Root.Revoked.IsCancellationRequested && !runtime.Current.Snapshot.Videos.ContainsKey(video.Id));
            scanner.Resume.Set();
            await Until(() => runtime.Current.Snapshot.Videos.Count == 1);
            Check(runtime.Current.Snapshot.Videos.ContainsKey(other.Id));
        }
        finally { gate.Resume.TrySetResult(); scanner.Resume.Set(); await runtime.StopAsync(); }
    }

    private static async Task ReloadFailure()
    {
        var original = Config(Folder("old"));
        var changed = original with { Network = original.Network with { Port = 9000 } };
        var host = new FakeHost();
        int attempts = 0;
        var runtime = Runtime(listen: context =>
        {
            attempts++;
            if (context.Settings.Network.Port == 9000) throw new SocketException((int)SocketError.AddressAlreadyInUse);
            host = new FakeHost();
            return Task.FromResult<IAsyncDisposable>(host);
        });
        try
        {
            await runtime.ReloadConfigAsync(() => original);
            await runtime.ReloadConfigAsync(() => throw new InvalidDataException());
            Check(runtime.State == ServerState.Running && attempts == 1 && !host.Stopped);
            await runtime.ReloadConfigAsync(() => changed);
            Check(runtime.State == ServerState.Running && attempts == 3);
            await runtime.ReloadConfigAsync(() => changed with { Shares = [] });
            Check(runtime.State == ServerState.Error && attempts == 4 && host.Stopped);
            await runtime.HandleNetworkChangeAsync();
            Check(attempts == 4);
        }
        finally { await runtime.StopAsync(); }

        attempts = 0;
        bool missing = false;
        var second = new Binding(IPAddress.Parse("127.0.0.2"), 2, Local.Subnet, false);
        var partial = Runtime(select: _ => missing ? [] : attempts == 0 ? [Local, second] : [Local], listen: context =>
        {
            if (++attempts == 1) throw new SocketException((int)SocketError.AddressNotAvailable);
            Check(context.Bindings.SequenceEqual([Local]));
            return Task.FromResult<IAsyncDisposable>(new FakeHost());
        });
        try
        {
            await partial.ReloadConfigAsync(() => original);
            Check(partial.State == ServerState.Degraded && attempts == 2);
            missing = true;
            await partial.HandleNetworkChangeAsync();
            Check(partial.State == ServerState.WaitingForNetwork);
            missing = false;
            await partial.HandleNetworkChangeAsync();
            Check(partial.State == ServerState.Running);
        }
        finally { await partial.StopAsync(); }
    }

    private static async Task PortConflict()
    {
        using var busy = new TcpListener(IPAddress.Loopback, 0);
        busy.Start();
        using var candidate = new TcpListener(IPAddress.Loopback, 0);
        candidate.Start();
        int port = ((IPEndPoint)candidate.LocalEndpoint).Port;
        candidate.Stop();
        var initial = Config(Folder("shared")) with { Network = new NetworkSettings { Port = port } };
        var conflict = initial with
        {
            Network = initial.Network with { Port = ((IPEndPoint)busy.LocalEndpoint).Port }
        };
        var runtime = Runtime(listen: context => HttpHost.StartAsync(context, discover: false));
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
        string location = $"http://127.0.0.1:{port}/device.xml";
        try
        {
            await runtime.ReloadConfigAsync(() => initial);
            Check(runtime.State == ServerState.Running);
            await runtime.ReloadConfigAsync(() => conflict);
            Check(runtime.State == ServerState.Running);
            Check((await http.GetStringAsync(location)).Contains("MediaServer:1", StringComparison.Ordinal));
            await runtime.ReloadConfigAsync(() => conflict with { Shares = [] });
            Check(runtime.State == ServerState.Error && runtime.Current.Snapshot.Videos.Count == 0);
            try
            {
                await http.GetStringAsync(location);
                throw new InvalidOperationException("Previous port remained accessible");
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConnectionError) { }
        }
        finally { await runtime.StopAsync(); }
    }

    private static async Task Watcher()
    {
        var folder = Folder("watched");
        var config = Config(folder);
        int scans = 0;
        var scanner = new CatalogScanner(Boundary, _log);
        SharedRoot[] roots = [new(config.Shares[0], folder.Path, default)];
        var snapshot = MediaCatalogSnapshot.Empty;
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new ScanSession(roots, config.Media, async token =>
        {
            var next = scanner.Scan(roots, config.Media, token);
            snapshot = next.Following(snapshot);
            if (Interlocked.Increment(ref scans) == 1) await resume.Task.WaitAsync(token);
        }, _log);
        watcher.Request(true);
        await Until(() => Volatile.Read(ref scans) == 1);
        File.WriteAllText(Path.Combine(folder.Path, "new.mkv"), "new");
        watcher.Changed();
        resume.SetResult();
        await Until(() => Volatile.Read(ref scans) >= 2 && snapshot.Videos.Count == 2);
        File.Delete(Path.Combine(folder.Path, "sample.mp4"));
        watcher.Overflow();
        await Until(() => snapshot.Videos.Count == 1 && snapshot.Videos.Values.Single().Title == "new");
        Check(snapshot.SystemUpdateId == 3);
    }

    private static async Task LiveChanges()
    {
        var share = Folder("watch");
        HostContext? active = null;
        var runtime = Runtime(listen: ctx =>
        {
            active = ctx;
            return Task.FromResult<IAsyncDisposable>(new FakeHost());
        });
        try
        {
            await runtime.ReloadConfigAsync(() => Config(share));
            await Until(() => runtime.Current.Snapshot.Videos.Count == 1);
            var old = active!;
            var previous = runtime.Current.Snapshot.SystemUpdateId;
            File.WriteAllText(Path.Combine(share.Path, "created.mp4"), "live");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            while (runtime.Current.Snapshot.Videos.Count != 2) await Task.Delay(50, timeout.Token);
            Check(runtime.Current.Snapshot.SystemUpdateId > previous);
            runtime.NetworkChanged();
            Check(old.Stop.IsCancellationRequested);
            var request = Request("/device.xml");
            await new HttpDispatcher(old).DispatchAsync(request);
            Check(request.Response.StatusCode == 403);
            await Until(() => runtime.State == ServerState.Running && active != old);
            Check(active!.BootId > old.BootId && !active.Stop.IsCancellationRequested);
        }
        finally { await runtime.StopAsync(); }
    }

    private static async Task ShutdownRace()
    {
        HostContext? active = null;
        var runtime = Runtime(listen: ctx =>
        {
            active = ctx;
            return Task.FromResult<IAsyncDisposable>(new FakeHost());
        });
        using var resume = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await runtime.ReloadConfigAsync(() => Config());
            using var registration = active!.Stop.Register(() =>
            {
                entered.TrySetResult();
                Check(resume.Wait(TimeSpan.FromSeconds(10)));
            });
            var changing = Task.Run(runtime.NetworkChanged);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var stopping = Task.Run(runtime.StopAsync);
            try
            {
                await Until(() => runtime.State == ServerState.Stopping);
                Check(!stopping.IsCompleted);
            }
            finally { resume.Set(); }
            await Task.WhenAll(changing, stopping).WaitAsync(TimeSpan.FromSeconds(3));
            runtime.NetworkChanged();
            Check(runtime.State == ServerState.Stopped);
        }
        finally { resume.Set(); await runtime.StopAsync(); }
    }

    private static async Task Shutdown()
    {
        var runtime = Runtime();
        await runtime.ReloadConfigAsync(() => Config());
        Check(!SessionEnd.Confirmed(SessionEnd.Query, 1));
        if (SessionEnd.Confirmed(SessionEnd.End, 0)) await runtime.StopAsync();
        Check(runtime.State == ServerState.Running && SessionEnd.Confirmed(SessionEnd.End, 1));
        await Task.WhenAll(runtime.StopAsync(), runtime.StopAsync());
        await runtime.ReloadConfigAsync(() => Config());
        Check(runtime.State == ServerState.Stopped);
    }
}
