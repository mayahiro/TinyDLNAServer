using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;

namespace TinyDLNAServer.Tests;

internal static partial class Tests
{
    private static async Task DiscoveryChecks()
    {
        var packets = new Advertisements(Config(), Local.Address, 2, 3);
        Check(packets.Alive.Length == 5 && packets.Bye.Length == 5);
        foreach (var bytes in packets.Alive.Concat(packets.Bye).Concat(Enumerable.Range(0, 5).Select(packets.Response)))
        {
            var text = Encoding.ASCII.GetString(bytes);
            Check(text.Contains("BOOTID.UPNP.ORG: 2\r\nCONFIGID.UPNP.ORG: 3\r\n") && text.EndsWith("\r\n\r\n"));
        }
        byte[] message = "M-SEARCH * HTTP/1.1\r\nMAN: \"ssdp:discover\"\r\nST: ssdp:all\r\n\r\n"u8.ToArray();
        Check(Search.Parse(message, true, packets.Targets) == null);
        var unicast = Search.Parse(message, false, packets.Targets);
        Check(unicast == new Search(Search.All, 0));
        var multicast = Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(message)[..^2] + "MX: 3\r\n\r\n");
        var independent = Search.Parse(multicast, true, packets.Targets)!.Value;
        Array.Clear(multicast);
        Check(independent.Target == Search.All && independent.DelayMs is >= 0 and <= 3000);
        Check(Search.Parse(new byte[4097], true, packets.Targets) == null);
        var pending = new PendingSearches();
        List<int> sent = [];
        Task Capture(int i, CancellationToken _) { lock (sent) sent.Add(i); return Task.CompletedTask; }
        Check(pending.Schedule(unicast!.Value, default, default, Capture));
        Check(sent.SequenceEqual([0, 1, 2, 3, 4]));
        foreach (bool network in new[] { true, false })
        {
            using var stop = new CancellationTokenSource();
            pending.Schedule(new Search(Search.All, 100), network ? stop.Token : default,
                network ? default : stop.Token, Capture);
            stop.Cancel();
        }
        await Task.Delay(200);
        Check(sent.Count == 5);
        using var limit = new CancellationTokenSource();
        for (int i = 0; i < 64; i++) Check(pending.Schedule(new Search(0, 3000), limit.Token, default, Capture));
        Check(!pending.Schedule(new Search(0, 3000), limit.Token, default, Capture));
        limit.Cancel();
    }

    private static string Envelope(string action, string args, bool directory = true) =>
        "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body>" +
        $"<u:{action} xmlns:u=\"{(directory ? Descriptions.DirectoryService : Descriptions.ConnectionService)}\">" +
        $"{args}</u:{action}></s:Body></s:Envelope>";

    private static string BrowseBody(string id, string flag = "BrowseDirectChildren", string filter = "*",
        string start = "0", string count = "0", string sort = "") => Envelope("Browse",
        $"<ObjectID>{id}</ObjectID><BrowseFlag>{flag}</BrowseFlag><Filter>{filter}</Filter>" +
        $"<StartingIndex>{start}</StartingIndex><RequestedCount>{count}</RequestedCount><SortCriteria>{sort}</SortCriteria>");

    private static DefaultHttpContext SoapRequest(string body, bool directory = true, Stream? output = null)
    {
        var request = Request(directory ? "/control/ContentDirectory" : "/control/ConnectionManager", "POST", output);
        request.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        return request;
    }

    private static XElement Document(HttpContext ctx)
    {
        Check(ctx.Response.ContentLength == ctx.Response.Body.Length);
        return XElement.Parse(Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray()));
    }

    private static string Field(XElement xml, string name) => xml.Descendants().Single(e => e.Name.LocalName == name).Value;
    private static XElement Result(XElement xml) => XElement.Parse(Field(xml, "Result"));

    private static async Task SoapChecks()
    {
        var config = Config(Folder("video", "a & b 日本.mp4"));
        var snapshot = Scan(config);
        var dispatcher = new HttpDispatcher(Host(config, snapshot));
        async Task<XElement> Call(string body, bool directory = true, int fault = 0)
        {
            var ctx = SoapRequest(body, directory);
            await dispatcher.DispatchAsync(ctx);
            Check(ctx.Response.StatusCode == (fault == 0 ? 200 : 500));
            var doc = Document(ctx);
            if (fault != 0) Check(Field(doc, "errorCode") == fault.ToString());
            return doc;
        }
        var root = await Call(BrowseBody("0", "BrowseMetadata", "", "100"));
        Check(Field(root, "NumberReturned") == "1" && Field(root, "TotalMatches") == "1");
        var top = Result(root).Elements().Single();
        Check((string?)top.Attribute("parentID") == "-1" && (string?)top.Attribute("childCount") == "1");
        var id = snapshot.Videos.Values.Single().Parent;
        var video = Result(await Call(BrowseBody(id, count: "4294967295")));
        Check(Field(video, "title") == "a & b 日本");
        Check(Field(video, "res").StartsWith("http://127.0.0.1:8200/media/", StringComparison.Ordinal));
        var filtered = Result(await Call(BrowseBody(id, filter: "dc:date")));
        Check(filtered.Descendants().All(e => e.Name.LocalName != "res"));
        Check(Field(await Call(BrowseBody(id, start: "4294967295")), "NumberReturned") == "0");
        await Call(BrowseBody("0", sort: "+dc:title"), fault: 709);
        await Call(BrowseBody("0", start: "-1"), fault: 402);
        await Call(BrowseBody("bad"), fault: 701);
        await Call(Envelope("Unknown", ""), fault: 401);
        await Call("<!DOCTYPE test>" + BrowseBody("0"), fault: 402);
        await Call(Envelope("GetCurrentConnectionInfo", "<ConnectionID>1</ConnectionID>", false), false, 706);
        Check(Field(await Call(Envelope("GetProtocolInfo", "", false), false), "Source").Contains("video/mp4"));
        var large = SoapRequest(new string('x', 65537));
        await dispatcher.DispatchAsync(large);
        Check(large.Response.StatusCode == 413);
    }

    private static async Task LargeBrowse()
    {
        var config = Config(Folder("data"));
        var item = Scan(config).Videos.Values.Single();
        var items = Enumerable.Range(0, 1500).Select(i => item with
        {
            Id = $"v_{i:D22}",
            Title = $"第{i}話 <&>\u0001",
            Parent = "0"
        }).ToArray<Entry>();
        var snapshot = MediaCatalogSnapshot.Create(new Container("0", "-1", "root", items)) with { SystemUpdateId = 42 };
        var dispatcher = new HttpDispatcher(Host(config, snapshot));
        var gates = Enumerable.Range(0, 8).Select(_ => new GateStream()).ToArray();
        var active = gates.Select(gate => SoapRequest(BrowseBody("0"), output: gate)).ToArray();
        var running = active.Select(dispatcher.DispatchAsync).ToArray();
        try
        {
            await Task.WhenAll(gates.Select(g => g.Entered.Task)).WaitAsync(TimeSpan.FromSeconds(10));
            var queued = Enumerable.Range(0, 16).Select(_ => SoapRequest(BrowseBody("0", count: "1"))).ToArray();
            var waiting = queued.Select(dispatcher.DispatchAsync).ToArray();
            var excess = SoapRequest(BrowseBody("0"));
            await dispatcher.DispatchAsync(excess).WaitAsync(TimeSpan.FromSeconds(1));
            Check(excess.Response.StatusCode == 503);
            await Task.WhenAll(waiting);
            Check(queued.All(c => c.Response.StatusCode == 503));
        }
        finally { foreach (var gate in gates) gate.Resume.TrySetResult(); }
        await Task.WhenAll(running);
        foreach (var ctx in active)
        {
            Check(ctx.Response.ContentLength == ctx.Response.Body.Length);
            Check(((GateStream)ctx.Response.Body).LargestWrite <= 16384);
        }
        var xml = Document(active[0]);
        Check(Field(xml, "UpdateID") == "42" && Field(xml, "TotalMatches") == "1500");
        var result = Result(xml);
        Check(result.Elements().Count() == 1500 && Field(result.Elements().First(), "title") == "第0話 <&>");
    }

    private sealed class CountingDestination : Stream
    {
        internal int LargestWrite;
        internal long Total;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Total += bytes.Length;
            LargestWrite = Math.Max(LargestWrite, bytes.Length);
            return ValueTask.CompletedTask;
        }

        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override bool CanRead => false;
        public override long Length => Total;
        public override long Position { get => Total; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long length) => throw new NotSupportedException();
    }

    private static async Task FullCatalog()
    {
        var config = Config(Folder("data"));
        var item = Scan(config).Videos.Values.Single();
        var items = new Entry[100000];
        for (int i = 0; i < items.Length; i++)
            items[i] = item with { Id = $"v_{i:D22}", Title = $"動画 {i} & <sample>", Parent = "0" };
        var snapshot = MediaCatalogSnapshot.Create(new Container("0", "-1", "root", items));
        var output = new CountingDestination();
        var context = SoapRequest(BrowseBody("0"), output: output);
        await new HttpDispatcher(Host(config, snapshot)).DispatchAsync(context);
        Check(context.Response.StatusCode == 200 && output.Total > 100000 * 300);
        Check(context.Response.ContentLength == output.Total && output.LargestWrite <= 16384);
    }

    private static async Task Loopback()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var config = Config(Folder("data")) with { Network = new NetworkSettings { Port = port } };
        var snapshot = Scan(config);
        await using var server = await HttpHost.StartAsync(Host(config, snapshot), discover: false);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(5)
        };
        client.DefaultRequestHeaders.Host = "untrusted.invalid";
        var device = XElement.Parse(await client.GetStringAsync("/device.xml"));
        Check((string?)device.Attribute("configId") == "23" && Field(device, "URLBase") == client.BaseAddress.ToString());
        foreach (var name in new[] { "ContentDirectory", "ConnectionManager" })
            Check(XElement.Parse(await client.GetStringAsync($"/scpd/{name}.xml")).Name.LocalName == "scpd");
        foreach (var size in new[] { 48, 120 }) Check((await client.GetByteArrayAsync($"/icons/icon-{size}.png"))[0] == 137);
        var id = snapshot.Videos.Values.Single().Parent;
        using var response = await client.PostAsync("/control/ContentDirectory",
            new StringContent(BrowseBody(id), Encoding.UTF8, "text/xml"));
        Check(response.IsSuccessStatusCode && response.Content.Headers.ContentLength > 0 &&
            response.Headers.TransferEncodingChunked != true);
        var url = Field(Result(XElement.Parse(await response.Content.ReadAsStringAsync())), "res");
        Check(url.StartsWith(client.BaseAddress.ToString(), StringComparison.Ordinal));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(2, 5);
        using var media = await client.SendAsync(request);
        Check(media.StatusCode == HttpStatusCode.PartialContent && await media.Content.ReadAsStringAsync() == "2345");
    }
}
