using System.Buffers;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;

namespace TinyDLNAServer;

internal sealed class Soap(int maxBrowse)
{
    private const string Envelope = "http://schemas.xmlsoap.org/soap/envelope/";
    internal const string Start = "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
        "<s:Envelope xmlns:s=\"" + Envelope + "\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>";
    internal const string End = "</s:Body></s:Envelope>";
    private static readonly byte[] ProtocolInfo = Reply(Descriptions.ConnectionService, "GetProtocolInfo",
        $"<Source>{VideoTypes.Protocols}</Source><Sink></Sink>");
    private readonly SemaphoreSlim _browse = new(maxBrowse, maxBrowse);
    private readonly SemaphoreSlim _queue = new(16, 16);

    internal async Task HandleAsync(HttpContext ctx, bool directory, MediaCatalogSnapshot snapshot, string origin,
        CancellationToken token)
    {
        var service = directory ? Descriptions.DirectoryService : Descriptions.ConnectionService;
        ctx.Response.ContentType = Descriptions.XmlType;
        try
        {
            var action = await ReadAction(ctx, service, token);
            var name = action.Name.LocalName;
            var args = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var arg in action.Elements())
                if (arg.HasElements || !args.TryAdd(arg.Name.LocalName, arg.Value.Trim())) throw new Fault(402);

            if (directory && name == "Browse")
            {
                if (!_browse.Wait(0))
                {
                    if (!_queue.Wait(0)) { ctx.Response.StatusCode = 503; return; }
                    try
                    {
                        if (!await _browse.WaitAsync(2000, token)) { ctx.Response.StatusCode = 503; return; }
                    }
                    finally { _queue.Release(); }
                }
                try { await Browse.WriteAsync(ctx.Response, snapshot, args, origin, token); }
                finally { _browse.Release(); }
                return;
            }

            if (args.Count != (name == "GetCurrentConnectionInfo" && !directory ? 1 : 0)) throw new Fault(402);
            var bytes = (directory, name) switch
            {
                (true, "GetSearchCapabilities") => Reply(service, name, "<SearchCaps></SearchCaps>"),
                (true, "GetSortCapabilities") => Reply(service, name, "<SortCaps></SortCaps>"),
                (true, "GetSystemUpdateID") => Reply(service, name, $"<Id>{snapshot.SystemUpdateId}</Id>"),
                (false, "GetProtocolInfo") => ProtocolInfo,
                (false, "GetCurrentConnectionIDs") => Reply(service, name, "<ConnectionIDs>0</ConnectionIDs>"),
                (false, "GetCurrentConnectionInfo") => ConnectionInfo(args),
                _ => throw new Fault(401)
            };
            await Send(ctx.Response, bytes, token);
        }
        catch (Exception ex) when (ex is Fault or XmlException)
        {
            var code = ex is Fault f ? f.Code : 402;
            string message = code switch
            {
                401 => "Invalid Action",
                701 => "No Such Object",
                706 => "Invalid Connection Reference",
                709 => "Unsupported or invalid sort criteria",
                710 => "No Such Container",
                _ => "Invalid Args"
            };
            ctx.Response.StatusCode = 500;
            await Send(ctx.Response, Encoding.UTF8.GetBytes(Start +
                "<s:Fault><faultcode>s:Client</faultcode><faultstring>UPnPError</faultstring><detail>" +
                $"<UPnPError xmlns=\"urn:schemas-upnp-org:control-1-0\"><errorCode>{code}</errorCode>" +
                $"<errorDescription>{message}</errorDescription></UPnPError></detail></s:Fault>" + End), token);
        }
    }

    private static byte[] ConnectionInfo(Dictionary<string, string> args)
    {
        if (!int.TryParse(args.GetValueOrDefault("ConnectionID"), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out int id)) throw new Fault(402);
        if (id != 0) throw new Fault(706);
        return Reply(Descriptions.ConnectionService, "GetCurrentConnectionInfo",
            "<RcsID>-1</RcsID><AVTransportID>-1</AVTransportID><ProtocolInfo></ProtocolInfo>" +
            "<PeerConnectionManager></PeerConnectionManager><PeerConnectionID>-1</PeerConnectionID>" +
            "<Direction>Output</Direction><Status>OK</Status>");
    }

    private static async Task<XElement> ReadAction(HttpContext ctx, string service, CancellationToken token)
    {
        const int limit = 65536;
        var data = ArrayPool<byte>.Shared.Rent(limit + 1);
        try
        {
            var used = await ctx.Request.Body.ReadAtLeastAsync(data.AsMemory(0, limit + 1), limit + 1, false, token);
            if (used > limit) throw new BadHttpRequestException("SOAP body too large", 413);
            using var stream = new MemoryStream(data, 0, used, writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = limit
            });
            XNamespace s = Envelope;
            var envelope = XElement.Load(reader);
            if (envelope.Name != s + "Envelope" || envelope.Elements(s + "Body").Count() != 1)
                throw new Fault(402);
            var body = envelope.Element(s + "Body")!;
            if (body.Elements().Count() != 1) throw new Fault(402);
            var action = body.Elements().First();
            if (action.Name.NamespaceName != service) throw new Fault(401);
            if (ctx.Request.Headers.TryGetValue("SOAPACTION", out var header) &&
                header.ToString().Trim().Trim('"') != $"{service}#{action.Name.LocalName}") throw new Fault(401);
            return action;
        }
        finally { ArrayPool<byte>.Shared.Return(data); }
    }

    private static byte[] Reply(string service, string action, string payload) =>
        Encoding.UTF8.GetBytes($"{Start}<u:{action}Response xmlns:u=\"{service}\">{payload}</u:{action}Response>{End}");

    private static Task Send(HttpResponse response, byte[] data, CancellationToken token)
    {
        response.ContentLength = data.Length;
        return response.Body.WriteAsync(data, token).AsTask();
    }
}

internal sealed class Fault(int code) : Exception
{
    internal int Code { get; } = code;
}
