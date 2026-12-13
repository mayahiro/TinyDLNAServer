using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Win32.SafeHandles;

namespace TinyDLNAServer.Tests;

internal static partial class Tests
{
    private static readonly IFileBoundaryVerifier Boundary = OperatingSystem.IsWindows()
        ? new WindowsBoundary() : new DevelopmentPlatform();
    private static readonly Binding Local = new(IPAddress.Loopback, 1, IPNetwork.Parse("127.0.0.0/8"), true);
    private static string _root = "";
    private static ServerLog _log = null!;

    private static async Task<int> Main()
    {
        (string Name, Func<Task> Run)[] tests =
        [
            ("JSONC defaults, validation and logging", Configuration),
            ("Tray editor fallback and runtime notifications", TrayBehavior),
            ("Private profile, explicit selection and subnets", Network),
            ("Connected NLM profiles and explicit loopback selection", ProfileSelection),
            ("Stable IDs, fingerprints and share order", StableIds),
            ("Handle boundary and post-scan replacement", BoundaryChecks),
            ("HTTP byte ranges and validators", Ranges),
            ("Static HEAD, allowed methods and access checks", StaticMethods),
            ("DLNA transfer modes for full and ranged media", TransferModes),
            ("File shrink, early EOF and cleanup", Shrink),
            ("Rescan, revocation and stale publication", Revocation),
            ("Rollback, partial binding and network loss", ReloadFailure),
            ("Real Kestrel port conflict and fail-closed reload", PortConflict),
            ("Watcher overflow and changes during scans", Watcher),
            ("Live file system changes and network revocation", LiveChanges),
            ("SSDP parsing, delayed responses and cancellation", DiscoveryChecks),
            ("SSDP admission and in-flight response drain", SearchShutdown),
            ("SOAP contracts, metadata, faults and escaping", SoapChecks),
            ("Concurrent two-pass Browse and bounded queue", LargeBrowse),
            ("Browse 100,000 videos with a counting destination", FullCatalog),
            ("Kestrel loopback discovery documents, Browse and media", Loopback),
            ("Cancelled shutdown and idempotent stop", Shutdown),
            ("Network callback overlapping shutdown", ShutdownRace)
        ];
        int failed = 0;
        foreach (var test in tests)
        {
            var temp = Directory.CreateTempSubdirectory("tinydlna-tests-");
            try
            {
                _root = Boundary.ResolveDirectory(temp.FullName) ?? throw new IOException("Cannot resolve fixture");
                _log = new ServerLog(Path.Combine(_root, "logs"));
                await test.Run().WaitAsync(TimeSpan.FromSeconds(30));
                Console.WriteLine($"PASS {test.Name}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"FAIL {test.Name} {ex}");
                failed++;
            }
            finally { temp.Delete(true); }
        }
        Console.WriteLine($"Passed {tests.Length - failed}/{tests.Length}, failed {failed}");
        return failed == 0 ? 0 : 1;
    }

    private static void Check(bool ok, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ok))] string? expression = null)
    {
        if (!ok) throw new InvalidOperationException(expression);
    }

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(5000);
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private static Settings Config(params Share[] shares) => new Settings { Shares = shares }.Validate(_root);

    private static Share Folder(string name, string file = "sample.mp4")
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        File.WriteAllBytes(Path.Combine(directory, file), "0123456789"u8.ToArray());
        return new Share(name, directory);
    }

    private static MediaCatalogSnapshot Scan(Settings config) =>
        new CatalogScanner(Boundary, _log).Scan(config.Shares.Select(s =>
            new SharedRoot(s, Boundary.ResolveDirectory(s.Path)!, default)).ToArray(), config.Media, default);

    private static HostContext Host(Settings config, MediaCatalogSnapshot snapshot, Binding? binding = null) =>
        new(config, [binding ?? Local], 71, 23, () => new Publication(snapshot, default), Boundary, _log, default);

    private static DefaultHttpContext Request(string path, string method = "GET", Stream? output = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = context.Connection.LocalIpAddress = IPAddress.Loopback;
        context.Request.Path = path;
        context.Request.Method = method;
        context.Request.Host = new HostString("untrusted.invalid");
        context.Response.Body = output ?? new MemoryStream();
        return context;
    }

    private static Task Configuration()
    {
        string path = Path.Combine(_root, "config.jsonc");
        Check(Settings.CreateTemplate(path));
        Check(!Settings.CreateTemplate(path));
        var first = Settings.Load(path);
        Check(File.ReadAllText(path).Contains("// 共有例", StringComparison.Ordinal));
        Check(first.ServerUuid!.Value.Version == 4 && first.Shares.Length == 0 && first.Network.Port == 8200);
        File.WriteAllText(path, "{/* test */ \"FriendlyName\":\"test\", \"limits\":{\"maxConcurrentMediaStreams\":2,},}");
        var config = Settings.Load(path);
        Check(config.Network.Port == 8200 && config.Media.WatchFileSystem && config.Media.HideEmptyFolders);
        Check(config.Limits.MaxConcurrentMediaStreams == 2 && config.Limits.MaxConcurrentBrowseRequests == 8);
        Check(config.ServerUuid == Settings.Load(path).ServerUuid && config.ServerUuid!.Value.Version == 5);
        foreach (string invalid in new[]
        {
            """{"typo":true}""", """{"network":{"port":0}}""", """{"network":{"mode":"explicit"}}""",
            """{"shares":[{"name":"a","path":"x"},{"name":"b","path":"./x"}]}""",
            """{"shares":[{"name":"a","path":"x","id":"b"},{"name":"b","path":"y","id":"B"}]}""",
            """{"network":{"allowedCidrs":["0.0.0.0/0"]}}""", """{"media":{"followSymlinks":true}}""",
            """{"logging":{"level":"off"}}""", """{"network":null}""", """{"limits":{"maxConcurrentConnections":-1}}""",
            """{"network":{"port":8200,"port":80}}""", """{"serverUuid":"bad"}""",
            """{"friendlyName":"\uD800"}""", """{"shares":[{"name":"\uFFFE","path":"x"}]}"""
        })
        {
            File.WriteAllText(path, invalid);
            try { Settings.Load(path); throw new InvalidOperationException(invalid); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { }
        }
        File.WriteAllText(path, """{"friendlyName":"\uFFFF"}""");
        try { Settings.Load(path); throw new InvalidOperationException("Invalid XML label accepted"); }
        catch (InvalidDataException ex) { Check(ex.Message.Contains("friendlyName", StringComparison.Ordinal)); }
        File.WriteAllText(path, """{"friendlyName":"\uD840\uDC00"}""");
        Check(Settings.Load(path).FriendlyName == "\U00020000");
        _log.Configure(new LogSettings("Information", 1, 3));
        for (int i = 0; i < 5; i++) _log.Write(new string('a', 600000));
        Check(Directory.GetFiles(_log.Folder).Length == 3);
        return Task.CompletedTask;
    }

    private static Task Network()
    {
        var ip = IPAddress.Parse("192.0.2.2");
        var nic = new Adapter("vEthernet (External)", 7, ip, 24, Profile.Private, true, true, true,
            NetworkInterfaceType.Ethernet);
        var auto = new NetworkSettings();
        Check(NetworkSelection.Exclusion(nic, auto) == null);
        foreach (var profile in new[] { Profile.Unknown, Profile.Public, Profile.DomainAuthenticated })
            Check(NetworkSelection.Exclusion(nic with { Profile = profile }, auto) != null);
        Check(NetworkSelection.Exclusion(nic with { Gateway = false }, auto) != null);
        Check(NetworkSelection.Exclusion(nic with { Multicast = false }, auto) != null);
        Check(NetworkSelection.Exclusion(nic with { Multicast = false },
            auto with { Mode = "explicit", BindAddresses = [ip.ToString()] }) == null);
        Check(NetworkSelection.Exclusion(nic with { Gateway = false, Profile = Profile.Public },
            auto with { Mode = "explicit", Interfaces = [nic.Name] }) == null);
        foreach (var bad in new[] { "0.0.0.0", "255.255.255.255", "224.0.0.1", "169.254.1.2", "::1", "1.1" })
            Check(!Ipv4.IsBinding(bad));
        var link = new Binding(ip, 7, Ipv4.Subnet(ip, 24), true);
        Check(link.CanMulticast && !(link with { SupportsMulticast = false }).CanMulticast && !Local.CanMulticast);
        Check(link.Allows(IPAddress.Parse("::ffff:192.0.2.20"), []));
        var remote = IPAddress.Parse("198.51.100.9");
        Check(!link.Allows(remote, []) && link.Allows(remote, [IPNetwork.Parse("198.51.100.0/24")]));
        var ctx = Request("/device.xml");
        ctx.Connection.LocalIpAddress = ip;
        ctx.Connection.RemoteIpAddress = remote;
        new HttpDispatcher(Host(Config(), MediaCatalogSnapshot.Empty, link)).DispatchAsync(ctx).GetAwaiter().GetResult();
        Check(ctx.Response.StatusCode == 403);
        return Task.CompletedTask;
    }

    private sealed class ProfileProvider : INetworkProfileProvider
    {
        internal int Reads;
        public IReadOnlyDictionary<Guid, Profile> Read()
        {
            Reads++;
            return new Dictionary<Guid, Profile>();
        }
    }

    // Model the NLM interfaces without requiring Windows or changing any adapter settings.
    private sealed class Connection(Guid adapter, int connectivity, int category) : INetworkConnection, INetwork
    {
        public void GetConnectivity(out int value) => value = connectivity;
        public void GetAdapterId(out Guid value) => value = adapter;
        public void GetNetwork(out INetwork network)
        {
            Check(connectivity != 0);
            network = this;
        }
        public void GetCategory(out int value) => value = category;
        public void GetTypeInfoCount() => throw new NotSupportedException();
        public void GetTypeInfo() => throw new NotSupportedException();
        public void GetIdsOfNames() => throw new NotSupportedException();
        public void Invoke() => throw new NotSupportedException();
        public void IsConnectedToInternet() => throw new NotSupportedException();
        public void IsConnected() => throw new NotSupportedException();
        public void GetConnectionId() => throw new NotSupportedException();
        public void GetName() => throw new NotSupportedException();
        public void SetName() => throw new NotSupportedException();
        public void GetDescription() => throw new NotSupportedException();
        public void SetDescription() => throw new NotSupportedException();
        public void GetNetworkId() => throw new NotSupportedException();
        public void GetDomainType() => throw new NotSupportedException();
        public void GetNetworkConnections() => throw new NotSupportedException();
        public void GetTimeCreatedAndConnected() => throw new NotSupportedException();
        public void GetConnectivity() => throw new NotSupportedException();
    }

    private static Task ProfileSelection()
    {
        var profiles = new Dictionary<Guid, Profile>();
        foreach (int category in new[] { 0, 2, 99 })
        {
            var adapter = Guid.NewGuid();
            NetworkProfiles.AddConnection(profiles, new Connection(adapter, 0, category));
            Check(!profiles.ContainsKey(adapter));
            NetworkProfiles.AddConnection(profiles, new Connection(adapter, 0x20, 1));
            NetworkProfiles.AddConnection(profiles, new Connection(adapter, 0, category));
            Check(profiles[adapter] == Profile.Private);
            NetworkProfiles.AddConnection(profiles, new Connection(adapter, 1, category));
            NetworkProfiles.AddConnection(profiles, new Connection(adapter, 0x40, 1));
            Check(profiles[adapter] == Profile.Unknown);
        }
        var provider = new ProfileProvider();
        var selector = new NetworkSelection(provider, _log);
        var loopback = selector.Select(new NetworkSettings { Mode = "explicit", BindAddresses = ["127.0.0.1"] });
        Check(provider.Reads == 0 && loopback.Length == 1 && !loopback[0].CanMulticast);
        Check(selector.Select(new NetworkSettings()).Length == 0 && provider.Reads == 1);
        return Task.CompletedTask;
    }

    private static Task StableIds()
    {
        var a = Folder("one");
        var b = Folder("two");
        var first = Scan(Config(a, b));
        var second = Scan(Config(b, a));
        Check(first.Videos.Count == 2 && first.Videos.All(k => second.Videos[k.Key].Path == k.Value.Path && k.Key.Length == 24));
        Check(first.Following(first).SystemUpdateId == first.SystemUpdateId);
        Check(second.Following(first).SystemUpdateId == 1);
        return Task.CompletedTask;
    }

    private static async Task BoundaryChecks()
    {
        var share = Folder("Videos");
        var other = Folder("Videos2");
        string outside = Path.Combine(other.Path, "sample.mp4");
        var before = Scan(Config(share));
        var video = before.Videos.Values.Single();
        using (var handle = File.OpenHandle(outside))
        {
            Check(!Boundary.IsWithinRoot(handle, video.Root.Path, video.Path));
            Check(!Boundary.IsWithinRoot(handle, video.Root.Path, outside));
        }
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(video.Path);
            File.CreateSymbolicLink(video.Path, outside);
            Directory.CreateSymbolicLink(Path.Combine(share.Path, "child"), other.Path);
            Check(Scan(Config(share)).Videos.Count == 0);
            var context = Request($"/media/{video.Id}.mp4");
            await new HttpDispatcher(Host(Config(share), before)).DispatchAsync(context);
            Check(context.Response.StatusCode == 404 && context.Response.Body.Length == 0);
            Directory.CreateSymbolicLink(Path.Combine(_root, "alias"), other.Path);
            Check(Scan(Config(new Share("root", Path.Combine(_root, "alias")))).Videos.Count == 1);
        }
        var deny = new Deny();
        var denied = Request($"/media/{video.Id}.mp4");
        await new MediaSender(1, deny, _log).SendAsync(denied, before, denied.Request.Path.Value!, default);
        Check(denied.Response.StatusCode == 404 && deny.Handle is { IsClosed: true });
    }

    private sealed class Deny : IFileBoundaryVerifier
    {
        internal SafeFileHandle? Handle;
        public string? ResolveDirectory(string path) => null;
        public bool IsWithinRoot(SafeFileHandle handle, string root, string expected)
        {
            Handle = handle;
            return false;
        }
    }
}
